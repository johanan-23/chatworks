using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using ClaudeSW.Core.Storage;
using Xunit;

namespace ClaudeSW.Core.Tests
{
    /// <summary>Sign in with ChatGPT against a fake OpenAI, including a real loopback callback.</summary>
    public class ChatGptAuthTests
    {
        private sealed class FakeOpenAI : HttpMessageHandler
        {
            public readonly RSACng Rsa = new RSACng(2048);
            public readonly List<(string url, Dictionary<string, string> form)> Posts = new List<(string, Dictionary<string, string>)>();
            public string Nonce, Subject = "user-1", Scope = ChatGptAuthProvider.Scopes, ClientId = "oaiapp_1", Fail;
            public int ExpiresIn = 3600, Issued;

            public string IdToken(string aud = null, string nonce = null, long? exp = null, string alg = "RS256", string iss = ChatGptAuthProvider.Issuer)
            {
                string Part(object o) => ChatGptAuthProvider.Base64Url(JsonSerializer.SerializeToUtf8Bytes(o));
                var body = Part(new { alg, kid = "k1" }) + "." + Part(new { iss, aud = aud ?? ClientId, sub = Subject, email = "a@example.com",
                    nonce = nonce ?? Nonce, exp = exp ?? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
                return body + "." + ChatGptAuthProvider.Base64Url(Rsa.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }

            public string Jwks()
            {
                var p = Rsa.ExportParameters(false);
                return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "k1", n = ChatGptAuthProvider.Base64Url(p.Modulus), e = ChatGptAuthProvider.Base64Url(p.Exponent) } } });
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            {
                var url = r.RequestUri.AbsoluteUri;
                HttpResponseMessage Json(string s, HttpStatusCode c = HttpStatusCode.OK) => new HttpResponseMessage(c) { Content = new StringContent(s) };
                if (url == ChatGptAuthProvider.JwksUrl) return Json(Jwks());
                var form = (await r.Content.ReadAsStringAsync()).Split('&').Select(x => x.Split('=')).ToDictionary(x => x[0], x => WebUtility.UrlDecode(x[1]));
                lock (Posts) Posts.Add((url, form));
                if (Fail != null) return Json("{\"error\":\"" + Fail + "\"}", HttpStatusCode.BadRequest);
                if (url == ChatGptAuthProvider.RevokeUrl) return Json("");
                await Task.Delay(30);
                var n = Interlocked.Increment(ref Issued);
                return Json(JsonSerializer.Serialize(new { access_token = "access-" + n, refresh_token = "refresh-" + n, id_token = IdToken(), token_type = "Bearer", expires_in = ExpiresIn, scope = Scope }));
            }
        }

        private static Dictionary<string, string> Query(string url) =>
            new Uri(url).Query.TrimStart('?').Split('&').Select(x => x.Split('=')).ToDictionary(x => x[0], x => WebUtility.UrlDecode(x[1]));

        private readonly FakeOpenAI _openai = new FakeOpenAI();
        private readonly MemorySecretStore _store = new MemorySecretStore();
        private readonly List<string> _opened = new List<string>();
        private readonly List<HttpStatusCode> _stray = new List<HttpStatusCode>();

        /// <summary>Plays the browser: follows the redirect back to the listener.</summary>
        private ChatGptAuthProvider Provider(Func<Dictionary<string, string>, string> reply = null) =>
            new ChatGptAuthProvider(_store, null, url =>
            {
                _opened.Add(url);
                var q = Query(url);
                _openai.Nonce = q["nonce"];
                Task.Run(async () =>
                {
                    using (var http = new HttpClient())
                    {
                        _stray.Add((await http.GetAsync(q["redirect_uri"] + "?code=evil&state=wrong")).StatusCode);
                        await http.GetAsync(q["redirect_uri"] + "?" + (reply?.Invoke(q) ?? "code=c1&client_id=" + _openai.ClientId + "&state=" + q["state"]));
                    }
                });
            }, new HttpClient(_openai));

        [Fact]
        public async Task RegistersOnceThenReusesTheClient()
        {
            var p = Provider();
            var r = await p.SignInAsync(null, default);
            Assert.True(r.Ok, r.Error);
            Assert.True(p.FirstSignIn);
            Assert.Equal("a@example.com", p.Hint);
            Assert.Equal(HttpStatusCode.NotFound, Assert.Single(_stray)); // a callback without our state is ignored
            var q = Query(_opened[0]);
            Assert.Equal(ChatGptAuthProvider.NewClient, q["client_id"]);
            Assert.Equal("ChatWorks", q["agent_name_hint"]);
            Assert.StartsWith("urn:uuid:", q["ext_agent_host_id"]);
            Assert.StartsWith("http://127.0.0.1:", q["redirect_uri"]);
            var (url, form) = _openai.Posts.Single();
            Assert.Equal(ChatGptAuthProvider.TokenUrl, url);
            Assert.Equal("oaiapp_1", form["client_id"]);
            Assert.Equal(q["redirect_uri"], form["redirect_uri"]);
            using (var sha = SHA256.Create())
                Assert.Equal(q["code_challenge"], ChatGptAuthProvider.Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(form["code_verifier"]))));
            Assert.Equal("access-1", (await Provider().GetCredentialsAsync(default)).ApiKey); // survives a restart

            Assert.Null(await p.SignOutAsync(default));
            Assert.Equal((ChatGptAuthProvider.RevokeUrl, "refresh-1"), (_openai.Posts.Last().url, _openai.Posts.Last().form["token"]));
            Assert.False(p.IsSignedIn);
            Assert.Null(await p.GetCredentialsAsync(default));
            Assert.Equal("a@example.com", p.Remembered);
            Assert.DoesNotContain("access-1", _store.Load(ChatGptAuthProvider.SessionSlot));

            p = Provider(x => "code=c2&state=" + x["state"]); // a returning callback may omit client_id
            Assert.True((await p.SignInAsync(null, default)).Ok);
            Assert.False(p.FirstSignIn);
            var again = Query(_opened.Last());
            Assert.Equal("oaiapp_1", again["client_id"]);
            Assert.False(again.ContainsKey("agent_name_hint"));
            Assert.Equal(q["ext_agent_host_id"], again["ext_agent_host_id"]);

            await p.SignInAsync(ChatGptAuthProvider.AnotherAccount, default);
            Assert.Equal(ChatGptAuthProvider.NewClient, Query(_opened.Last())["client_id"]);
        }

        [Fact]
        public async Task RejectsDeclinedMismatchedAndUnscopedSignIns()
        {
            Assert.False((await Provider(q => "error=access_denied&state=" + q["state"]).SignInAsync(null, default)).Ok);
            Assert.Empty(_openai.Posts);
            Assert.False((await Provider(q => "code=c&state=" + q["state"]).SignInAsync(null, default)).Ok); // no issued client

            _openai.Scope = "openid email";
            var p = Provider();
            Assert.False((await p.SignInAsync(null, default)).Ok);
            Assert.False(p.IsSignedIn);
            _openai.Scope = ChatGptAuthProvider.Scopes;
            Assert.True((await p.SignInAsync(null, default)).Ok);
            Assert.Equal("consent", Query(_opened.Last())["prompt"]);

            _openai.Subject = "someone-else";
            Assert.Contains("different ChatGPT account", (await p.SignInAsync(null, default)).Error);
            Assert.Equal("access-2", (await p.GetCredentialsAsync(default)).ApiKey); // the working session is kept
        }

        [Fact]
        public async Task CancelStopsWaiting()
        {
            using (var cts = new CancellationTokenSource(200))
            {
                var p = new ChatGptAuthProvider(_store, null, _ => { }, new HttpClient(_openai));
                var r = await p.SignInAsync(null, cts.Token);
                Assert.False(r.Ok);
                Assert.Null(r.Error);
            }
        }

        [Fact]
        public void VerifiesEveryIdTokenClaim()
        {
            _openai.Nonce = "n";
            var now = DateTimeOffset.UtcNow;
            void Check(string jwt) => ChatGptAuthProvider.VerifyIdToken(jwt, _openai.Jwks(), "oaiapp_1", "n", now);
            Check(_openai.IdToken());
            var good = _openai.IdToken().Split('.');
            var forged = ChatGptAuthProvider.Base64Url(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ChatGptAuthProvider.FromBase64Url(good[1])).Replace("user-1", "user-2")));
            foreach (var bad in new[]
            {
                _openai.IdToken(aud: "other"), _openai.IdToken(nonce: "other"), _openai.IdToken(iss: "https://evil.example"),
                _openai.IdToken(alg: "none"), _openai.IdToken(exp: now.AddHours(-1).ToUnixTimeSeconds()), good[0] + "." + forged + "." + good[2], "x.y",
            })
                Assert.ThrowsAny<CryptographicException>(() => Check(bad));
        }

        [Fact]
        public async Task RefreshRotatesOnceAndHandlesFailure()
        {
            _openai.ExpiresIn = 60; // inside the renewal margin
            var p = Provider();
            await p.SignInAsync(null, default);
            _openai.ExpiresIn = 3600;
            var other = Provider(); // a second SOLIDWORKS with the same store
            var all = await Task.WhenAll(p.GetCredentialsAsync(default), other.GetCredentialsAsync(default), p.GetCredentialsAsync(default));
            Assert.All(all, c => Assert.Equal("access-2", c.ApiKey));
            var refresh = Assert.Single(_openai.Posts, x => x.form["grant_type"] == "refresh_token").form;
            Assert.Equal(("refresh-1", "oaiapp_1"), (refresh["refresh_token"], refresh["client_id"]));

            void Expire(DateTimeOffset at)
            {
                var s = JsonNode.Parse(_store.Load(ChatGptAuthProvider.SessionSlot));
                s["expires_at"] = at;
                _store.Save(ChatGptAuthProvider.SessionSlot, s.ToJsonString());
            }
            Expire(DateTimeOffset.UtcNow.AddMinutes(2));
            _openai.Fail = "temporarily_unavailable";
            Assert.Equal("access-2", (await Provider().GetCredentialsAsync(default)).ApiKey); // still valid
            _openai.Fail = "invalid_grant";
            p = Provider();
            var e = await Assert.ThrowsAsync<ModelApiException>(() => p.GetCredentialsAsync(default));
            Assert.Equal(ModelErrorKind.Auth, e.Kind);
            Assert.False(p.IsSignedIn);
            Assert.Equal("a@example.com", p.Remembered);
        }

        [Fact]
        public async Task PlanRequestsFollowPreviewLimits()
        {
            var plan = new AuthCredentials { Provider = Providers.ChatGpt, ApiKey = "eyJhbGciOi.access" };
            string Ev(object o) => "data: " + JsonSerializer.Serialize(o) + "\n\n";
            var h = new FakeHandler { ResponseBody = Ev(new { type = "response.completed", response = new { model = "gpt-6.1-sol", output = new object[] {
                new { type = "function_call", status = "completed", call_id = "c1", name = "capture_view", @namespace = "solidworks", arguments = "{}" } } } }) };
            var client = new ProviderModelClient(new HttpClient(h));
            var req = new ModelRequest { Model = "gpt-6.1-sol", SystemPrompt = "s", Tools = new[] { new ToolSpec { Name = "capture_view" } }, Messages = new[] { ChatMessage.User(Block.OfText("hi")) } };
            var call = Assert.Single((await client.StreamAsync(req, plan, null, default)).Content);
            Assert.Equal("capture_view", call.Name);
            req.Messages = req.Messages.Concat(new[] { ChatMessage.Assistant(call), ChatMessage.User(new Block { Type = Block.ToolResultType, ToolUseId = "c1" }) }).ToList();
            await client.StreamAsync(req, plan, null, default);
            var (sent, body) = h.Requests.Last();
            Assert.Equal("https://api.openai.com/v1/responses", sent.RequestUri.AbsoluteUri);
            Assert.Equal(plan.ApiKey, sent.Headers.Authorization.Parameter);
            var json = JsonNode.Parse(body);
            Assert.Null(json["max_output_tokens"]);
            Assert.False((bool)json["store"]);
            Assert.Equal("namespace", (string)json["tools"][0]["type"]);
            Assert.Equal("capture_view", (string)json["tools"][0]["tools"][0]["name"]);
            Assert.Equal("solidworks", (string)json["input"][1]["namespace"]);

            h.ResponseBody = Ev(new { type = "response.failed", response = new { error = new { code = "subscription_sharing_usage_limit_exceeded" } } });
            Assert.Equal(ModelErrorKind.Billing, (await Assert.ThrowsAsync<ModelApiException>(() => client.StreamAsync(req, plan, null, default))).Kind);

            h.ResponseBody = "{\"models\":[{\"slug\":\"b\",\"display_name\":\"B\",\"visibility\":\"list\"},{\"slug\":\"x\",\"visibility\":\"hide\"},{\"slug\":\"a\",\"display_name\":\"A\",\"visibility\":\"list\"}]}";
            Assert.Equal(new[] { "b", "a" }, (await client.ListModelsAsync(plan, default)).Select(m => m.Id));
        }

        [Fact]
        public void LogRedactsTokens() => Assert.DoesNotContain("eyJhbGciOiJSUzI1NiJ9", Log.Redact("Bearer eyJhbGciOiJSUzI1NiJ9.abc.def"));
    }

    public class ClaudeCodeTests
    {
        private static string Event(object e) => JsonSerializer.Serialize(new { type = "stream_event", session_id = "s1", @event = e });
        private static object Start => new { type = "message_start", message = new { model = "claude-x", usage = new { input_tokens = 5 } } };

        private static ClaudeCodeRunner.Turn NewTurn(int max = 40)
        {
            var conv = new Conversation();
            conv.Messages.Add(ChatMessage.User(Block.OfText("mass?")));
            return new ClaudeCodeRunner.Turn(conv, new AgentOptions { Model = "default", MaxIterations = max }, null);
        }

        private static void ToolCall(ClaudeCodeRunner.Turn t, Action beforeStop = null)
        {
            t.Handle(Event(Start));
            t.Handle(Event(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }));
            t.Handle(Event(new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = "t1", name = "mcp__solidworks-addin__get_mass", input = new { } } }));
            t.Handle(Event(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "{\"unit\":" } }));
            t.Handle(Event(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "\"g\"}" } }));
            t.Handle(Event(new { type = "content_block_stop", index = 1 }));
            beforeStop?.Invoke();
            t.Handle(Event(new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { input_tokens = 5, output_tokens = 9 } }));
            t.Handle(Event(new { type = "message_stop" }));
        }

        private static readonly string ToolDone = JsonSerializer.Serialize(new { type = "user", session_id = "s1", message = new { role = "user", content = new[] {
            new { type = "tool_result", tool_use_id = "t1", content = new[] { new { type = "text", text = "42" } } } } } });

        [Fact]
        public void EventsBecomeConversationMessages()
        {
            var t = NewTurn();
            ToolCall(t);
            t.Results["t1"] = new Block { Type = Block.ToolResultType, ToolUseId = "t1", UiSummary = "Read mass", Content = new List<Block> { Block.OfImage("image/png", "YWJj") } };
            t.Handle(ToolDone);
            t.Handle(Event(Start));
            t.Handle(Event(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }));
            t.Handle(Event(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "42 g" } }));
            t.Handle(Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { input_tokens = 7, output_tokens = 2 } }));
            t.Handle(Event(new { type = "message_stop" }));
            t.Handle("{\"type\":\"result\",\"is_error\":false,\"result\":\"42 g\",\"session_id\":\"s1\"}");
            Assert.Equal(TurnOutcome.Completed, t.Finish(false).Outcome);
            var m = t.Conversation.Messages;
            Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, m.Select(x => x.Role));
            var use = Assert.Single(m[1].Content); // unreadable reasoning is dropped
            Assert.Equal(("get_mass", "{\"unit\":\"g\"}"), (use.Name, use.InputJson));
            Assert.Equal("Read mass", m[2].Content[0].UiSummary);
            Assert.Equal("42 g", m[3].Content[0].Text);
            Assert.Equal(11, t.Conversation.TotalUsage.OutputTokens);
            Assert.Equal("s1", t.SessionId);
        }

        [Fact]
        public void ResultsThatArriveBeforeTheMessageEndsAreKept()
        {
            var t = NewTurn();
            ToolCall(t, () => t.Handle(ToolDone));
            var m = t.Conversation.Messages;
            Assert.Equal(new[] { "user", "assistant", "user" }, m.Select(x => x.Role));
            Assert.Equal("t1", m[2].Content.Single().ToolUseId);

            // Stopped while streaming, after the tool already changed something.
            t = NewTurn();
            Assert.Throws<OperationCanceledException>(() => ToolCall(t, () => throw new OperationCanceledException()));
            t.Results["t1"] = new Block { Type = Block.ToolResultType, ToolUseId = "t1", UiSummary = "Extruded" };
            Assert.Equal(TurnOutcome.Cancelled, t.Finish(true).Outcome);
            m = t.Conversation.Messages;
            Assert.Equal("get_mass", m[1].Content.Single().Name);
            Assert.Equal("Extruded", m[2].Content.Single().UiSummary);
        }

        [Fact]
        public void StoppedTurnsPairEveryToolCall()
        {
            var t = NewTurn();
            ToolCall(t);
            Assert.Equal(TurnOutcome.Cancelled, t.Finish(true).Outcome);
            Assert.True(t.Conversation.Messages.Last().Content.Single().IsError);

            t = NewTurn(1);
            ToolCall(t);
            t.Handle(ToolDone);
            Assert.True(t.LimitReached);
            Assert.Equal(TurnOutcome.IterationLimit, t.Finish(false).Outcome);
        }

        [Fact]
        public void MissingToolsStopTheTurn()
        {
            var t = NewTurn();
            t.Handle("{\"type\":\"system\",\"subtype\":\"init\",\"mcp_servers\":[{\"name\":\"solidworks-addin\",\"status\":\"failed\"}]}");
            Assert.True(t.ToolsFailed);
            Assert.Contains("tools", t.Finish(false).Message);
        }

        [Theory]
        [InlineData("Not logged in · Please run /login", ModelErrorKind.Auth)]
        [InlineData("You've hit your limit", ModelErrorKind.Billing)]
        [InlineData("Something else", ModelErrorKind.Unknown)]
        public void ResultErrorsAreClassified(string text, ModelErrorKind kind)
        {
            var t = NewTurn();
            t.Handle(JsonSerializer.Serialize(new { type = "result", is_error = true, result = text }));
            Assert.Equal(kind, t.Finish(false).Error.Kind);
        }

        [Fact]
        public void ParsesStatusAndModels()
        {
            Assert.False(ClaudeCodeCli.ParseStatus("{\"loggedIn\":false}").LoggedIn);
            Assert.Equal("a@example.com (pro)", ClaudeCodeCli.ParseStatus("{\"loggedIn\":true,\"email\":\"a@example.com\",\"subscriptionType\":\"pro\"}").Label);
            Assert.Throws<ModelApiException>(() => ClaudeCodeCli.ParseStatus("oops"));
            var models = ClaudeCodeCli.ParseModels("noise\n{\"type\":\"control_response\",\"response\":{\"response\":{\"models\":[{\"value\":\"opus\",\"displayName\":\"Opus\"},{\"value\":\"old\",\"overflow\":true},{\"value\":\"bad arg\"}]}}}");
            Assert.Equal("opus", Assert.Single(models).Id);
            Assert.Contains(ClaudeCodeCli.ParseModels(""), m => m.Id == "default");
        }

        [Fact]
        public void HistoryIsReplayedAsTextWithoutHiddenContext()
        {
            var conv = new Conversation();
            conv.Messages.Add(ChatMessage.User(new Block { Type = Block.TextType, Text = "old context", UiHidden = true }, Block.OfText("make a plate")));
            conv.Messages.Add(ChatMessage.Assistant(Block.OfText("Done.")));
            conv.Messages.Add(ChatMessage.User(Block.OfText("thicker"), Block.OfImage("image/png", "YWJj")));
            var first = ClaudeCodeRunner.UserMessage(conv, true);
            Assert.Contains("make a plate", first);
            Assert.Contains("YWJj", first);
            Assert.DoesNotContain("old context", first);
            Assert.DoesNotContain("make a plate", ClaudeCodeRunner.UserMessage(conv, false));
        }

        [Theory]
        [InlineData("", "\"\"")]
        [InlineData("plain", "plain")]
        [InlineData("a b\\", "\"a b\\\\\"")]
        [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
        public void QuotesArguments(string arg, string expected) => Assert.Equal(expected, ClaudeCodeCli.Quote(arg));

        [Fact]
        public async Task ConnectsAndDisconnectsWithoutTouchingClaudeCredentials()
        {
            var dir = Path.Combine(Path.GetTempPath(), "csw claude " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var exe = Path.Combine(dir, "claude.cmd");
                File.WriteAllText(exe, "@echo off\r\necho %*>>\"%~dp0calls.txt\"\r\nif \"%2\"==\"status\" echo {\"loggedIn\":true,\"email\":\"a@example.com\",\"subscriptionType\":\"max\"}\r\n");
                var store = new MemorySecretStore();
                var p = new ClaudeCodeAuthProvider(store, new ClaudeCodeCli(exe));
                var r = await p.SignInAsync(null, default);
                Assert.True(r.Ok, r.Error);
                Assert.Equal("a@example.com (max)", p.Hint);
                Assert.Equal("a@example.com (max)", store.Load(ClaudeCodeAuthProvider.Slot));
                await p.SignOutAsync(default);
                Assert.False(p.IsSignedIn);
                var calls = File.ReadAllText(Path.Combine(dir, "calls.txt"));
                Assert.DoesNotContain("login", calls);
                Assert.DoesNotContain("logout", calls);
                Assert.False((await new ClaudeCodeAuthProvider(store, new ClaudeCodeCli(exe + "x")).SignInAsync(null, default)).Ok);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void SettingsAcceptAccountProviders()
        {
            var s = new Settings();
            s.SelectProvider(Providers.ClaudeCode);
            Assert.Equal("default", s.Model);
            s.SelectProvider(Providers.ChatGpt);
            Assert.True(KnownModels.BelongsTo(Providers.ChatGpt, s.Model));
            Assert.False(KnownModels.BelongsTo(Providers.ClaudeCode, "opus --dangerously"));
            Assert.True(KnownModels.BelongsTo(Providers.ClaudeCode, "opus[1m]"));
        }
    }
}
