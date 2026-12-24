using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Auth
{
    /// <summary>
    /// "Sign in with ChatGPT" for open-source, locally hosted apps: OAuth with PKCE in the system browser,
    /// then the user's ChatGPT plan pays for Responses API calls.
    /// Spec: https://developers.openai.com/siwc/token-sharing-open-source
    /// </summary>
    public sealed class ChatGptAuthProvider : IAuthProvider
    {
        internal const string AuthorizeUrl = "https://auth.openai.com/api/accounts/authorize";
        internal const string TokenUrl = "https://auth.openai.com/api/accounts/oauth/token";
        internal const string RevokeUrl = "https://auth.openai.com/api/accounts/oauth/revoke";
        internal const string JwksUrl = "https://auth.openai.com/.well-known/jwks.json";
        internal const string Issuer = "https://auth.openai.com";
        internal const string Resource = "https://api.openai.com/v1";
        internal const string PlanScope = "chatgpt.tokens.use.direct";
        internal const string Scopes = "openid profile email offline_access resource.invoke " + PlanScope;
        internal const string NewClient = "dynamic_agent_client";
        internal const string SessionSlot = "chatgpt_session";
        internal const string HostSlot = "chatgpt_host_id";
        /// <summary>Pass to <see cref="SignInAsync"/> to register another account instead of the remembered one.</summary>
        public const string AnotherAccount = "new";

        private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RenewalMargin = TimeSpan.FromMinutes(5);
        private static readonly HttpClient Shared = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12
        }) { Timeout = TimeSpan.FromSeconds(30) };

        /// <summary>One registration. Signing out clears the tokens but keeps the client ID for the next sign-in.</summary>
        internal sealed class Session
        {
            [JsonPropertyName("client_id")] public string ClientId { get; set; }
            [JsonPropertyName("subject")] public string Subject { get; set; }
            [JsonPropertyName("email")] public string Email { get; set; }
            [JsonPropertyName("id_token")] public string IdToken { get; set; }
            [JsonPropertyName("access_token")] public string AccessToken { get; set; }
            [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; }
            [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
            [JsonPropertyName("needs_consent")] public bool NeedsConsent { get; set; }
        }

        private readonly ISecretStore _store;
        private readonly ICredentialValidator _validator;
        private readonly Action<string> _openBrowser;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private volatile Session _session;

        public ChatGptAuthProvider(ISecretStore store, ICredentialValidator validator, Action<string> openBrowser, HttpClient http = null)
        {
            _store = store;
            _validator = validator;
            _openBrowser = openBrowser;
            _http = http ?? Shared;
            _session = Load();
        }

        public string Id => Providers.ChatGpt;
        public string DisplayName => "ChatGPT plan";
        public bool IsSignedIn => !string.IsNullOrEmpty(_session?.AccessToken);
        public string Hint => IsSignedIn ? _session.Email ?? "ChatGPT account" : null;
        public string Remembered => IsSignedIn ? null : _session?.Email;
        /// <summary>True after a sign-in that registered ChatWorks for the first time with this account.</summary>
        public bool FirstSignIn { get; private set; }

        private Session Load()
        {
            var json = _store.Load(SessionSlot);
            if (string.IsNullOrEmpty(json)) return null;
            try { return Json.Deserialize<Session>(json); } catch (JsonException) { return null; }
        }

        private void Save(Session s)
        {
            _store.Save(SessionSlot, Json.Serialize(s));
            _session = s;
        }

        private string HostId()
        {
            var id = _store.Load(HostSlot);
            if (string.IsNullOrEmpty(id)) _store.Save(HostSlot, id = "urn:uuid:" + Guid.NewGuid().ToString("D"));
            return id;
        }

        // ------------------------------------------------------------------ sign in

        public async Task<AuthResult> SignInAsync(string credential, CancellationToken ct)
        {
            FirstSignIn = false;
            var known = credential == AnotherAccount || string.IsNullOrEmpty(_session?.ClientId) ? null : _session;
            var state = RandomText();
            var nonce = RandomText();
            var verifier = RandomText();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var listener = Listen(out var redirect))
            {
                timeout.CancelAfter(SignInTimeout);
                _openBrowser(BuildAuthorizeUrl(known, HostId(), redirect, state, nonce, verifier));
                try
                {
                    var query = await WaitForCallbackAsync(listener, state, timeout.Token).ConfigureAwait(false);
                    if (query.TryGetValue("error", out var error))
                        return AuthResult.Fail(error == "access_denied" ? "ChatGPT sign-in was declined." : "ChatGPT could not finish sign-in (" + Safe(error) + ").");
                    query.TryGetValue("client_id", out var issued);
                    var clientId = known?.ClientId ?? issued;
                    if (string.IsNullOrEmpty(clientId) || clientId == NewClient || !query.TryGetValue("code", out var code))
                        return AuthResult.Fail("ChatGPT did not complete the registration. Try again.");
                    if (known != null && !string.IsNullOrEmpty(issued) && issued != known.ClientId)
                        return AuthResult.Fail("ChatGPT returned a different registration. Choose \"Use a different account\".");

                    var tokens = await PostFormAsync(TokenUrl, new Dictionary<string, string>
                    {
                        ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
                        ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = Resource,
                    }, timeout.Token).ConfigureAwait(false);
                    var claims = VerifyIdToken((string)tokens["id_token"], await GetAsync(JwksUrl, timeout.Token).ConfigureAwait(false), clientId, nonce, DateTimeOffset.UtcNow);
                    var subject = (string)claims["sub"];
                    if (known?.Subject != null && known.Subject != subject)
                        return AuthResult.Fail("That is a different ChatGPT account. Choose \"Use a different account\".");

                    var session = new Session
                    {
                        ClientId = clientId, Subject = subject, Email = (string)claims["email"], IdToken = (string)tokens["id_token"],
                    };
                    if (!((string)tokens["scope"] ?? "").Split(' ').Contains(PlanScope))
                    {
                        session.NeedsConsent = true;
                        Save(session);
                        return AuthResult.Fail("ChatWorks needs permission to use your ChatGPT plan. Continue with ChatGPT again and allow it, or use an API key.");
                    }
                    ApplyTokens(session, tokens);
                    Save(session);
                    FirstSignIn = known == null;
                }
                catch (OperationCanceledException)
                {
                    return AuthResult.Fail(ct.IsCancellationRequested ? null : "ChatGPT sign-in timed out. Try again.");
                }
                catch (OAuthException e) { return AuthResult.Fail("ChatGPT sign-in failed (" + Safe(e.Code) + "). Try again."); }
                catch (Exception e) when (e is CryptographicException || e is JsonException || e is FormatException || e is InvalidOperationException)
                {
                    return AuthResult.Fail("ChatGPT returned a sign-in response that could not be verified. Try again.");
                }
                catch (HttpRequestException) { return AuthResult.Fail("Couldn't reach OpenAI. Check your connection and try again."); }
            }
            if (_validator == null) return AuthResult.Success();
            // The account is signed in even when its model list can't be read; show why and keep the session.
            var check = await _validator.ValidateAsync(await GetCredentialsAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return new AuthResult { Ok = true, Models = check.Models, Error = check.Error };
        }

        internal static string BuildAuthorizeUrl(Session known, string hostId, string redirect, string state, string nonce, string verifier)
        {
            string challenge;
            using (var sha = SHA256.Create()) challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var q = new Dictionary<string, string>
            {
                ["client_id"] = known?.ClientId ?? NewClient,
                ["ext_agent_host_id"] = hostId,
                ["response_type"] = "code",
                ["redirect_uri"] = redirect,
                ["scope"] = Scopes,
                ["resource"] = Resource,
                ["state"] = state,
                ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge,
            };
            if (known == null) q["agent_name_hint"] = "ChatWorks";
            else
            {
                if (known.IdToken != null) q["id_token_hint"] = known.IdToken;
                if (known.Email != null) q["login_hint"] = known.Email;
                if (known.NeedsConsent) q["prompt"] = "consent";
            }
            return AuthorizeUrl + "?" + string.Join("&", q.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
        }

        private static HttpListener Listen(out string redirect)
        {
            for (var attempt = 0; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try { listener.Start(); }
                catch (HttpListenerException) when (attempt < 5) { continue; } // the port was taken in between
                redirect = $"http://127.0.0.1:{port}/auth/callback";
                return listener;
            }
        }

        private static async Task<Dictionary<string, string>> WaitForCallbackAsync(HttpListener listener, string state, CancellationToken ct)
        {
            using (ct.Register(() => { try { listener.Abort(); } catch { } }))
            {
                while (true)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync().ConfigureAwait(false); }
                    catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                    var query = ParseQuery(context.Request.Url.Query);
                    // Other local pages can call this port, so ignore everything without our state.
                    var ours = context.Request.HttpMethod == "GET" && context.Request.Url.AbsolutePath == "/auth/callback" &&
                               query.TryGetValue("state", out var got) && got == state;
                    var ok = ours && !query.ContainsKey("error");
                    try { Reply(context.Response, ours ? 200 : 404, !ours ? "Not found." : ok ? "You can close this tab and return to SOLIDWORKS." : "Sign-in did not finish. Return to SOLIDWORKS to try again."); }
                    catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException) { /* the browser went away */ }
                    if (ours) return query;
                }
            }
        }

        private static void Reply(HttpListenerResponse response, int status, string text)
        {
            var body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>ChatWorks</title><body style=\"font:16px system-ui;margin:4em auto;max-width:30em\"><h1>ChatWorks</h1><p>" + text);
            response.StatusCode = status;
            response.ContentType = "text/html; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.ContentLength64 = body.Length;
            response.OutputStream.Write(body, 0, body.Length);
            response.Close();
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var i = pair.IndexOf('=');
                var key = WebUtility.UrlDecode(i < 0 ? pair : pair.Substring(0, i));
                result[key] = i < 0 ? "" : WebUtility.UrlDecode(pair.Substring(i + 1));
            }
            return result;
        }

        // ------------------------------------------------------------------ ID token

        /// <summary>Checks signature (RS256 against OpenAI's keys), issuer, audience, expiry and nonce.</summary>
        internal static JsonObject VerifyIdToken(string jwt, string jwks, string clientId, string nonce, DateTimeOffset now)
        {
            var parts = (jwt ?? "").Split('.');
            if (parts.Length != 3) throw new CryptographicException("Malformed ID token.");
            var header = JsonNode.Parse(FromBase64Url(parts[0])).AsObject();
            if ((string)header["alg"] != "RS256") throw new CryptographicException("Unexpected ID token algorithm.");
            var key = JsonNode.Parse(jwks)["keys"].AsArray().FirstOrDefault(k => (string)k["kty"] == "RSA" && (string)k["kid"] == (string)header["kid"])
                ?? throw new CryptographicException("Unknown ID token key.");
            using (var rsa = new RSACng())
            {
                rsa.ImportParameters(new RSAParameters { Modulus = FromBase64Url((string)key["n"]), Exponent = FromBase64Url((string)key["e"]) });
                if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw new CryptographicException("Bad ID token signature.");
            }
            var claims = JsonNode.Parse(FromBase64Url(parts[1])).AsObject();
            var audience = claims["aud"] is JsonArray many ? many.Select(a => (string)a).ToArray() : new[] { (string)claims["aud"] };
            if ((string)claims["iss"] != Issuer || !audience.Contains(clientId) ||
                (audience.Length > 1 && (string)claims["azp"] != clientId) ||
                DateTimeOffset.FromUnixTimeSeconds((long)claims["exp"]) < now.AddMinutes(-1) ||
                (string)claims["nonce"] != nonce || string.IsNullOrEmpty((string)claims["sub"]))
                throw new CryptographicException("The ID token is not for this sign-in.");
            return claims;
        }

        // ------------------------------------------------------------------ tokens

        private static void ApplyTokens(Session s, JsonObject tokens)
        {
            s.AccessToken = (string)tokens["access_token"] ?? throw new JsonException("No access token.");
            s.RefreshToken = (string)tokens["refresh_token"] ?? s.RefreshToken;
            s.IdToken = (string)tokens["id_token"] ?? s.IdToken;
            s.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds((double?)tokens["expires_in"] ?? 3600);
        }

        public async Task<AuthCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            var s = _session;
            if (string.IsNullOrEmpty(s?.AccessToken)) return null;
            if (s.ExpiresAt - DateTimeOffset.UtcNow > RenewalMargin) return Credentials(s);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Refresh tokens rotate: a second SOLIDWORKS must not spend the same one.
                using (var others = new Semaphore(1, 1, @"Local\ChatWorks.ChatGptRefresh"))
                {
                    var owned = await Task.Run(() => others.WaitOne(TimeSpan.FromSeconds(40))).ConfigureAwait(false);
                    try
                    {
                        s = Load();
                        _session = s;
                        if (string.IsNullOrEmpty(s?.AccessToken)) return null;
                        if (s.ExpiresAt - DateTimeOffset.UtcNow > RenewalMargin) return Credentials(s);
                        return await RefreshAsync(s, ct).ConfigureAwait(false);
                    }
                    finally { if (owned) others.Release(); }
                }
            }
            finally { _gate.Release(); }
        }

        private static AuthCredentials Credentials(Session s) => new AuthCredentials { Provider = Providers.ChatGpt, ApiKey = s.AccessToken };

        private async Task<AuthCredentials> RefreshAsync(Session s, CancellationToken ct)
        {
            try
            {
                if (s.RefreshToken == null) throw new OAuthException("invalid_grant");
                // Not cancellable: losing the reply would lose the rotated refresh token.
                ApplyTokens(s, await PostFormAsync(TokenUrl, new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token", ["client_id"] = s.ClientId, ["refresh_token"] = s.RefreshToken, ["resource"] = Resource,
                }, CancellationToken.None).ConfigureAwait(false));
                Save(s);
                return Credentials(s);
            }
            catch (OAuthException e) when (Unusable.Contains(e.Code))
            {
                ClearTokens(s);
                throw new ModelApiException(ModelErrorKind.Auth, "Your ChatGPT sign-in expired. Continue with ChatGPT again in Settings.");
            }
            catch (Exception e) when (e is OAuthException || e is HttpRequestException || e is JsonException || e is OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                if (s.ExpiresAt > DateTimeOffset.UtcNow) return Credentials(s);
                throw new ModelApiException(ModelErrorKind.Network, "Couldn't renew your ChatGPT sign-in. Try again shortly.", e);
            }
        }

        private static readonly HashSet<string> Unusable = new HashSet<string>
        {
            "invalid_grant", "invalid_refresh_token", "token_expired", "refresh_token_expired", "refresh_token_invalidated", "refresh_token_reused"
        };

        private void ClearTokens(Session s) => Save(new Session { ClientId = s.ClientId, Subject = s.Subject, Email = s.Email });

        public async Task<string> SignOutAsync(CancellationToken ct)
        {
            var s = _session;
            if (s == null) return null;
            var revoked = s.RefreshToken == null;
            for (var attempt = 0; attempt < 3 && !revoked; attempt++)
            {
                if (attempt > 0) await Task.Delay(500 * attempt).ConfigureAwait(false);
                try
                {
                    await PostFormAsync(RevokeUrl, new Dictionary<string, string>
                    {
                        ["token"] = s.RefreshToken, ["token_type_hint"] = "refresh_token", ["client_id"] = s.ClientId,
                    }, ct).ConfigureAwait(false);
                    revoked = true;
                }
                catch (OAuthException e) when (!e.Transient) { break; }
                catch (Exception e) when (e is OAuthException || e is HttpRequestException || e is OperationCanceledException) { }
            }
            ClearTokens(s);
            return revoked ? null : "Signed out on this PC, but OpenAI did not confirm it. You can disconnect ChatWorks in ChatGPT Settings.";
        }

        // ------------------------------------------------------------------ http

        /// <summary>Carries only the machine-readable code; response bodies may hold tokens.</summary>
        private sealed class OAuthException : Exception
        {
            public string Code { get; }
            public bool Transient { get; }
            public OAuthException(string code, bool transient = false) : base("OAuth error") { Code = code; Transient = transient; }
        }

        private async Task<JsonObject> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false))
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text).AsObject();
                string code = null;
                try
                {
                    var error = (JsonNode.Parse(text) as JsonObject)?["error"];
                    code = error is JsonObject o ? (string)o["code"] : (string)error;
                }
                catch (Exception e) when (e is JsonException || e is InvalidOperationException) { }
                var status = (int)response.StatusCode;
                throw new OAuthException(code ?? "HTTP " + status, status >= 500 || status == 429);
            }
        }

        private async Task<string> GetAsync(string url, CancellationToken ct)
        {
            using (var response = await _http.GetAsync(url, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        private static string Safe(string code) => new string((code ?? "unknown").Where(c => char.IsLetterOrDigit(c) || c == '_' || c == ' ').Take(60).ToArray());

        private static string RandomText()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Base64Url(bytes);
        }

        internal static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        internal static byte[] FromBase64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
