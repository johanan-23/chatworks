using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Storage;

namespace ClaudeSW.Core.Agent
{
    /// <summary>
    /// Starts the Claude Code program the user installed, as published by Anthropic and with its own sign-in.
    /// Its environment is passed through unchanged, so it uses whichever account the user set up for it.
    /// </summary>
    public sealed class ClaudeCodeCli
    {
        public sealed class AuthStatus
        {
            public bool LoggedIn { get; set; }
            /// <summary>Account text for the settings panel, e.g. "you@example.com (pro)".</summary>
            public string Label { get; set; }
        }

        private readonly string _path;
        public ClaudeCodeCli(string path = null) { _path = path; }

        public string FindExecutable()
        {
            if (_path != null) return File.Exists(_path) ? _path : null;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(d => d.Trim().Trim('"'))
                .Concat(new[] { Path.Combine(home, ".local", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm") });
            foreach (var dir in dirs)
            {
                try
                {
                    // Only absolute folders: a relative PATH entry would search the current CAD folder.
                    if (dir.Length < 3 || dir[1] != ':' && !dir.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                    foreach (var name in new[] { "claude.exe", "claude.cmd" })
                        if (File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
            return null;
        }

        internal Process Start(IEnumerable<string> args)
        {
            var exe = FindExecutable() ?? throw new ModelApiException(ModelErrorKind.Auth, "Claude Code isn't installed on this PC. Install it from claude.com/claude-code.");
            var line = string.Join(" ", args.Select(Quote));
            var script = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(AppPaths.ClaudeCode);
            var info = new ProcessStartInfo(script ? "cmd.exe" : exe, script ? "/d /s /c \"\"" + exe + "\" " + line + "\"" : line)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.ClaudeCode,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            };
            try { return Process.Start(info); }
            catch (System.ComponentModel.Win32Exception e) { throw new ModelApiException(ModelErrorKind.Unknown, "Could not start Claude Code: " + e.Message, e); }
        }

        /// <summary>Quotes one argument by the rules of CommandLineToArgvW.</summary>
        internal static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            var slashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
                slashes = 0;
            }
            return sb.Append('\\', slashes * 2).Append('"').ToString();
        }

        internal static void WriteLine(Process p, string json)
        {
            var bytes = new UTF8Encoding(false).GetBytes(json + "\n"); // StandardInput would use the OEM code page
            p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            p.StandardInput.BaseStream.Flush();
        }

        /// <summary>Stops the program and everything it started.</summary>
        internal static void Kill(Process p)
        {
            try
            {
                if (p.HasExited) return;
                using (var k = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/T /F /PID " + p.Id) { UseShellExecute = false, CreateNoWindow = true }))
                    k.WaitForExit(5000);
                if (!p.HasExited) p.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { /* already gone */ }
        }

        private async Task<string> RunAsync(string[] args, string input, bool closeInput, TimeSpan limit, CancellationToken ct)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var p = Start(args))
            {
                timeout.CancelAfter(limit);
                using (timeout.Token.Register(() => Kill(p)))
                {
                    var errors = p.StandardError.ReadToEndAsync();
                    try
                    {
                        if (input != null) WriteLine(p, input);
                        if (closeInput) p.StandardInput.Close();
                    }
                    catch (IOException) { /* it exited early; the output says why */ }
                    var output = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await errors.ConfigureAwait(false);
                    await Task.Run(() => p.WaitForExit()).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested) throw new ModelApiException(ModelErrorKind.Network, "Claude Code did not answer in time. Try again.");
                    return output;
                }
            }
        }

        public async Task<AuthStatus> StatusAsync(CancellationToken ct) =>
            ParseStatus(await RunAsync(new[] { "auth", "status", "--json" }, null, true, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false));

        internal static AuthStatus ParseStatus(string json)
        {
            try
            {
                var s = JsonNode.Parse(json);
                if ((bool?)s["loggedIn"] != true) return new AuthStatus();
                var who = (string)s["email"] ?? "Claude Code account";
                var plan = (string)s["subscriptionType"] ?? (string)s["authMethod"];
                return new AuthStatus { LoggedIn = true, Label = plan == null ? who : who + " (" + plan + ")" };
            }
            catch (Exception e) when (e is JsonException || e is InvalidOperationException || e is NullReferenceException)
            {
                throw new ModelApiException(ModelErrorKind.Unknown, "Claude Code did not report its sign-in status. Update Claude Code, then try again.", e);
            }
        }

        /// <summary>Runs Claude Code's own browser sign-in and waits for it to finish.</summary>
        public Task LoginAsync(bool console, CancellationToken ct) =>
            // Standard input stays open: the program treats a closed one as a cancelled sign-in.
            RunAsync(console ? new[] { "auth", "login", "--console" } : new[] { "auth", "login" }, null, false, TimeSpan.FromMinutes(10), ct);

        private static readonly IReadOnlyList<ModelInfoLite> Aliases = new[] { "default", "opus", "sonnet", "haiku" }
            .Select(m => new ModelInfoLite { Id = m, DisplayName = char.ToUpperInvariant(m[0]) + m.Substring(1), Efforts = EffortLevels.Common }).ToList();

        /// <summary>Asks Claude Code which models the account offers. This does not use the plan.</summary>
        public async Task<IReadOnlyList<ModelInfoLite>> ListModelsAsync(CancellationToken ct) =>
            ParseModels(await RunAsync(new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--tools", "", "--strict-mcp-config", "--setting-sources", "", "--no-session-persistence" },
                "{\"type\":\"control_request\",\"request_id\":\"models\",\"request\":{\"subtype\":\"initialize\"}}", true, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));

        internal static IReadOnlyList<ModelInfoLite> ParseModels(string output)
        {
            foreach (var line in output.Split('\n'))
            {
                try
                {
                    var m = JsonNode.Parse(line);
                    if ((string)m["type"] != "control_response") continue;
                    var all = m["response"]["response"]["models"].AsArray();
                    var reportsEffort = all.Any(x => x["supportedEffortLevels"] != null); // older versions don't say
                    var models = all
                        .Where(x => (bool?)x["overflow"] != true && KnownModels.BelongsTo(Auth.Providers.ClaudeCode, (string)x["value"]))
                        .Select(x => new ModelInfoLite { Id = (string)x["value"], DisplayName = (string)x["displayName"] ?? (string)x["value"],
                            Efforts = x["supportedEffortLevels"] is JsonArray levels ? EffortLevels.Known(levels.Select(l => (string)l)) : reportsEffort ? null : EffortLevels.Common }).ToList();
                    if (models.Count > 0) return models;
                }
                catch (Exception e) when (e is JsonException || e is InvalidOperationException || e is NullReferenceException) { }
            }
            return Aliases; // names every version accepts
        }
    }
}
