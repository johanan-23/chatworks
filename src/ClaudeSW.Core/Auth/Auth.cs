using System;
using System.IO;
using System.Collections.Generic;
using ClaudeSW.Core.Agent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeSW.Core.Auth
{
    /// <summary>What a model client needs to authenticate a request.</summary>
    public sealed class AuthCredentials
    {
        public string Provider { get; set; } = "openai";
        public string ApiKey { get; set; }
        public override string ToString() => "AuthCredentials(***)"; // never leak secrets into logs
    }

    public sealed class AuthResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public IReadOnlyList<ModelInfoLite> Models { get; set; }
        public static AuthResult Success(IReadOnlyList<ModelInfoLite> models = null) => new AuthResult { Ok = true, Models = models };
        public static AuthResult Fail(string error) => new AuthResult { Ok = false, Error = error };
    }

    /// <summary>
    /// Built-in chat credentials are kept separate from external MCP clients.
    /// </summary>
    public interface IAuthProvider
    {
        string Id { get; }
        string DisplayName { get; }
        bool IsSignedIn { get; }
        /// <summary>Masked hint safe to show in the UI, e.g. "sk-…9f2c".</summary>
        string Hint { get; }
        /// <summary>Account a signed-out provider can sign back in to, or null.</summary>
        string Remembered { get; }
        /// <summary><paramref name="credential"/> is an API key, or a provider-specific sign-in choice.</summary>
        Task<AuthResult> SignInAsync(string credential, CancellationToken ct);
        /// <summary>Returns a notice for the user, or null.</summary>
        Task<string> SignOutAsync(CancellationToken ct);
        /// <summary>Returns credentials (renewed when needed) or null if not signed in.</summary>
        Task<AuthCredentials> GetCredentialsAsync(CancellationToken ct);
    }

    /// <summary>Persists small secrets for the current Windows user.</summary>
    public interface ISecretStore
    {
        void Save(string name, string secret);
        string Load(string name);
        void Delete(string name);
    }

    /// <summary>Validates a credential against the service (e.g. GET /v1/models).</summary>
    public interface ICredentialValidator
    {
        Task<AuthResult> ValidateAsync(AuthCredentials credentials, CancellationToken ct);
    }

    /// <summary>DPAPI (CurrentUser scope) encrypted files under %APPDATA%\ClaudeForSolidWorks\secrets.</summary>
    public sealed class DpapiSecretStore : ISecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ClaudeForSolidWorks.v1");
        private readonly string _dir;

        public DpapiSecretStore(string directory) { _dir = directory; }

        private string PathFor(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return Path.Combine(_dir, name + ".bin");
        }

        public void Save(string name, string secret)
        {
            Directory.CreateDirectory(_dir);
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(PathFor(name), data);
        }

        public string Load(string name)
        {
            var p = PathFor(name);
            if (!File.Exists(p)) return null;
            try
            {
                var data = ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch (CryptographicException) { return null; } // other user / corrupted
        }

        public void Delete(string name)
        {
            var p = PathFor(name);
            if (File.Exists(p)) File.Delete(p);
        }
    }

    /// <summary>In-memory store for tests.</summary>
    public sealed class MemorySecretStore : ISecretStore
    {
        private readonly System.Collections.Generic.Dictionary<string, string> _d = new System.Collections.Generic.Dictionary<string, string>();
        public void Save(string name, string secret) => _d[name] = secret;
        public string Load(string name) => _d.TryGetValue(name, out var v) ? v : null;
        public void Delete(string name) => _d.Remove(name);
    }

    /// <summary>Provider-specific API key, validated once on sign-in and stored with DPAPI.</summary>
    public sealed class ApiKeyAuthProvider : IAuthProvider
    {
        internal const string SecretName = "openai_api_key";
        private readonly string _slot;
        private readonly ISecretStore _store;
        private readonly ICredentialValidator _validator;
        private string _cached;

        public ApiKeyAuthProvider(ISecretStore store, ICredentialValidator validator, string provider = "openai")
        {
            if (!Providers.UsesApiKey(provider)) throw new ArgumentException("Unknown provider.");
            Id = provider;
            // Never implicitly reactivate a legacy ClaudeWorks credential.
            _slot = provider == "openai" ? SecretName : "chatworks_" + provider + "_api_key";
            _store = store;
            _validator = validator;
            _cached = _store.Load(_slot);
        }

        public string Id { get; }
        public string DisplayName => Id + " API key";
        public bool IsSignedIn => !string.IsNullOrEmpty(_cached);
        public string Hint => Mask(_cached);
        public string Remembered => null;

        public static string Mask(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            var tail = key.Length > 4 ? key.Substring(key.Length - 4) : "";
            var head = key.StartsWith("sk-", StringComparison.Ordinal) ? "sk-" : "";
            return head + "…" + tail;
        }

        /// <summary>Basic shape check so obvious paste mistakes fail fast without a network call.</summary>
        public static string ShapeError(string key, string provider = "openai")
        {
            if (string.IsNullOrWhiteSpace(key)) return "Paste your API key.";
            key = key.Trim();
            var detected = key.StartsWith("sk-ant-", StringComparison.OrdinalIgnoreCase) ? "anthropic"
                : key.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase) ? "openrouter"
                : key.StartsWith("AIza", StringComparison.Ordinal) || key.StartsWith("AQ.", StringComparison.Ordinal) ? "google"
                : key.StartsWith("sk-", StringComparison.Ordinal) ? "openai" : null;
            if (detected == null || detected != provider) return "Check the selected provider and API key.";
            if (key.Trim().Length < 20) return "That key looks too short.";
            if (key.Trim().IndexOfAny(new[] { ' ', '\n', '\r', '\t' }) >= 0) return "The key must not contain spaces.";
            return null;
        }

        public async Task<AuthResult> SignInAsync(string credential, CancellationToken ct)
        {
            var key = (credential ?? "").Trim();
            var shape = ShapeError(key, Id);
            if (shape != null) return AuthResult.Fail(shape);
            var result = _validator == null
                ? AuthResult.Success()
                : await _validator.ValidateAsync(new AuthCredentials { Provider = Id, ApiKey = key }, ct).ConfigureAwait(false);
            if (!result.Ok) return result;
            _store.Save(_slot, key);
            _cached = key;
            return result;
        }

        public void SignOut()
        {
            _store.Delete(_slot);
            _cached = null;
        }

        public Task<string> SignOutAsync(CancellationToken ct)
        {
            SignOut();
            return Task.FromResult<string>(null);
        }

        public Task<AuthCredentials> GetCredentialsAsync(CancellationToken ct) => Task.FromResult(GetCredentials());

        public AuthCredentials GetCredentials() => IsSignedIn ? new AuthCredentials { Provider = Id, ApiKey = _cached } : null;
    }
}
