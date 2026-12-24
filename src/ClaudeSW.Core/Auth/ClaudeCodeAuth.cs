using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;

namespace ClaudeSW.Core.Auth
{
    /// <summary>
    /// Uses the user's own, unmodified Claude Code. Sign-in is Claude Code's `claude auth login`;
    /// ChatWorks never reads, stores or sends Claude credentials. It only remembers that the user connected it.
    /// </summary>
    public sealed class ClaudeCodeAuthProvider : IAuthProvider
    {
        internal const string Slot = "claude_code_connected";
        private readonly ISecretStore _store;
        private readonly ClaudeCodeCli _cli;
        private string _account;

        public ClaudeCodeAuthProvider(ISecretStore store, ClaudeCodeCli cli)
        {
            _store = store;
            _cli = cli;
            _account = store.Load(Slot);
        }

        public string Id => Providers.ClaudeCode;
        public string DisplayName => "Claude Code";
        public bool IsSignedIn => !string.IsNullOrEmpty(_account);
        public string Hint => _account;
        public string Remembered => null;

        /// <param name="credential">"console" signs in for API billing; anything else uses Claude Code's default.</param>
        public async Task<AuthResult> SignInAsync(string credential, CancellationToken ct)
        {
            if (_cli.FindExecutable() == null)
                return AuthResult.Fail("Claude Code isn't installed on this PC. Install it from claude.com/claude-code, then try again.");
            try
            {
                var status = await _cli.StatusAsync(ct).ConfigureAwait(false);
                if (!status.LoggedIn)
                {
                    await _cli.LoginAsync(credential == "console", ct).ConfigureAwait(false);
                    status = await _cli.StatusAsync(ct).ConfigureAwait(false);
                }
                if (!status.LoggedIn)
                    return AuthResult.Fail("Claude Code sign-in did not finish. Try again, or run \"claude auth login\" in a terminal.");
                _account = status.Label;
                _store.Save(Slot, _account);
                return AuthResult.Success(await ListModelsAsync(ct).ConfigureAwait(false));
            }
            catch (System.OperationCanceledException) when (ct.IsCancellationRequested) { return AuthResult.Fail(null); }
            catch (ModelApiException e) { return new AuthResult { Ok = IsSignedIn, Error = e.Message }; }
        }

        public Task<IReadOnlyList<ModelInfoLite>> ListModelsAsync(CancellationToken ct) => _cli.ListModelsAsync(ct);

        /// <summary>Only disconnects ChatWorks: signing out of Claude Code would affect the user's other work.</summary>
        public Task<string> SignOutAsync(CancellationToken ct)
        {
            _store.Delete(Slot);
            _account = null;
            return Task.FromResult("ChatWorks no longer uses Claude Code. Claude Code itself is still signed in.");
        }

        public Task<AuthCredentials> GetCredentialsAsync(CancellationToken ct) =>
            Task.FromResult(IsSignedIn ? new AuthCredentials { Provider = Id } : null);
    }
}
