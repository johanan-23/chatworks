using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.AddIn.Sw;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using ClaudeSW.Core.Storage;

namespace ClaudeSW.AddIn.Host
{
    /// <summary>
    /// Mediates between the web UI (JSON messages), the agent loop (background thread) and
    /// SOLIDWORKS (UI thread). Message handlers run on the SOLIDWORKS UI thread.
    /// </summary>
    public sealed class AppController
    {
        private readonly SwSession _sw;
        private readonly TaskPaneHost _host;
        private readonly ConversationStore _store = new ConversationStore();
        private readonly SettingsStore _settingsStore = new SettingsStore();
        private IAuthProvider _auth;
        private bool _checkingKey;
        private int _refreshId;
        private CancellationTokenSource _signInCts;
        private readonly ClaudeCodeCli _claudeCli = new ClaudeCodeCli();
        private readonly ClaudeCodeRunner _claude;
        private IAuthProvider CreateAuth(IModelClient client)
        {
            var store = new DpapiSecretStore(AppPaths.Secrets);
            if (_settings.Provider == Providers.ChatGpt) return new ChatGptAuthProvider(store, (ICredentialValidator)client, TaskPaneHost.OpenExternal);
            if (_settings.Provider == Providers.ClaudeCode) return new ClaudeCodeAuthProvider(store, _claudeCli);
            return new ApiKeyAuthProvider(store, (ICredentialValidator)client, _settings.Provider);
        }
        private readonly IModelClient _client;
        private readonly SwToolExecutor _tools;
        private readonly AgentLoop _loop;
        private readonly bool _demo;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _confirms = new ConcurrentDictionary<string, TaskCompletionSource<bool>>();

        private Settings _settings;
        private Conversation _conv = new Conversation();
        private CancellationTokenSource _cts;
        private bool _busy;
        private IReadOnlyList<ModelInfoLite> _models = KnownModels.Fallback;
        private string _lastStatusJson;
        private string _lastThemeJson;

        public string Version { get; } = typeof(AppController).Assembly.GetName().Version.ToString(3);
        public bool Busy => _busy;
        public Conversation Current => _conv;
        public SwToolExecutor Tools => _tools;
        public Settings CurrentSettings => _settings;
        public SwSession Session => _sw;

        public AppController(SwSession sw, TaskPaneHost host)
        {
            _sw = sw;
            _host = host;
            _settings = _settingsStore.Load();
            var client = CreateModelClient();
            _auth = CreateAuth(client);
            _models = KnownModels.For(_settings.Provider, _settings.Model);
            var demoScript = Environment.GetEnvironmentVariable("CLAUDESW_DEMO_SCRIPT");
            _client = client;
            if (!string.IsNullOrEmpty(demoScript) && File.Exists(demoScript))
            {
                try
                {
                    var outDir = System.Environment.GetEnvironmentVariable("CLAUDESW_DEMO_OUT") ?? Path.Combine(Path.GetTempPath(), "ClaudeForSolidWorks-demo");
                    Directory.CreateDirectory(outDir);
                    _client = ScriptedModelClient.FromJson(File.ReadAllText(demoScript).Replace("%DEMO_OUT%", outDir.Replace('\\', '/')));
                    _demo = true;
                    Log.Info("Demo mode: replaying " + demoScript);
                }
                catch (Exception e) { Log.Error("Demo script unreadable; using the real API", e); }
            }
            _tools = new SwToolExecutor(sw, host, () => _settings.AllowAdvancedApi);
            _loop = new AgentLoop(_client, _tools, ct => _demo ? Task.FromResult(new AuthCredentials { ApiKey = "demo" }) : _auth.GetCredentialsAsync(ct));
            _claude = new ClaudeCodeRunner(_claudeCli, _loop, Path.Combine(AssemblyResolver.Dir, "ChatWorks.Mcp.exe"));
            _host.MessageReceived += json => Handle(json);
        }

        private bool SignedIn => _demo || _auth.IsSignedIn;

        /// <summary>
        /// The SDK runs in a private AppDomain so other add-ins' copies of shared .NET libraries
        /// can't break it. Falls back to in-domain if the private domain can't be created.
        /// </summary>
        private static IModelClient CreateModelClient()
        {
            var dir = AssemblyResolver.Dir;
            var config = Path.Combine(dir, "ClaudeSW.AddIn.dll.config");
            try
            {
                var c = new IsolatedModelClient(dir, File.Exists(config) ? config : null);
                Log.Info("Model client: isolated AppDomain" + (File.Exists(config) ? "" : " (no binding redirect file!)"));
                return c;
            }
            catch (Exception e)
            {
                Log.Error("Isolated model client unavailable; using in-domain client", e);
                return new ProviderModelClient();
            }
        }

        // ------------------------------------------------------------------ outbound

        public void Post(string type, object payload = null)
        {
            var dict = new Dictionary<string, object> { ["type"] = type };
            if (payload != null)
            {
                using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload, Json.Options)))
                    foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
            }
            _host.Post(JsonSerializer.Serialize(dict, Json.Options));
        }

        private void Toast(string message, string kind = "info") => Post("toast", new { message, kind });

        private object SettingsDto() => new
        {
            model = _settings.Model,
            effort = _settings.Effort,
            theme = _settings.Theme,
            autoContext = _settings.AutoContext,
            allowAdvancedApi = _settings.AllowAdvancedApi,
            confirmDestructive = _settings.ConfirmDestructive,
            allowExternalClients = _settings.AllowExternalClients,
            customInstructions = _settings.CustomInstructions,
        };

        private object AuthDto(string error = null, bool busy = false) => new
        {
            signedIn = SignedIn,
            provider = _demo ? "demo" : _auth.Id,
            hint = _demo ? "Demo mode (scripted, offline)" : _auth.Hint,
            remembered = _demo ? null : _auth.Remembered,
            error,
            busy,
        };

        private void PostConversation() => Post("conversation", new { conversation = _conv, busy = _busy });
        private void PostConversations(string search = null) => Post("conversations", new { items = _store.List(search), search });

        // ------------------------------------------------------------------ inbound

        public void Handle(string json)
        {
            JsonElement m;
            try { using (var d = JsonDocument.Parse(json)) m = d.RootElement.Clone(); }
            catch (JsonException) { return; }
            var type = m.TryGetProperty("type", out var t) ? t.GetString() : null;
            string S(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool B(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            try
            {
                switch (type)
                {
                    case "ready": OnReady(); break;
                    case "auth.select": SelectProvider(S("provider")); break;
                    case "auth.signIn":
                        if (!_demo && !_busy && !_checkingKey && S("provider") == _auth.Id) _ = SignInAsync(S("key"));
                        break;
                    case "auth.cancel": _signInCts?.Cancel(); break;
                    case "auth.signOut":
                        if (!_demo && !_busy && !_checkingKey && S("provider") == _auth.Id)
                            _ = SignOutAsync();
                        break;
                    case "chat.send": _ = SendAsync(S("text"), m.TryGetProperty("attachments", out var att) ? att : default, B("useSelection")); break;
                    case "chat.stop": Stop(); break;
                    case "chat.regenerate": _ = RegenerateAsync(); break;
                    case "chat.edit": _ = EditAsync(m.GetProperty("messageIndex").GetInt32(), S("text")); break;
                    case "conv.new": NewConversation(); break;
                    case "conv.open": OpenConversation(S("id")); break;
                    case "conv.rename": _store.Rename(S("id"), S("title")); if (_conv.Id == S("id")) { _conv.Title = S("title"); } PostConversations(); break;
                    case "conv.delete": DeleteConversation(S("id")); break;
                    case "conv.list": PostConversations(S("search")); break;
                    case "settings.set": UpdateSettings(m.GetProperty("settings")); break;
                    case "models.refresh": _ = RefreshModelsAsync(); break;
                    case "confirm.answer":
                        if (_confirms.TryRemove(S("id") ?? "", out var tcs)) tcs.TrySetResult(B("approved"));
                        break;
                    case "undo.last": _ = UndoLastAsync(); break;
                    case "context.get": PushStatus(force: true); break;
                    case "sw.dark": SetSolidWorksDark(B("on")); break;
                    case "link.open": TaskPaneHost.OpenExternal(S("url")); break;
                    case "log": Log.Info("UI: " + S("message")); break;
                }
            }
            catch (Exception e)
            {
                Log.Error("Handling " + type, e);
                Post("error", new { kind = "internal", message = "Something went wrong: " + e.Message });
            }
        }

        private void OnReady()
        {
            Post("init", new
            {
                version = Version,
                auth = AuthDto(),
                settings = SettingsDto(),
                models = _models,
                conversations = _store.List(),
                conversation = _conv,
                demo = _demo,
                theme = ThemeDto(),
            });
            PushStatus(force: true);
        }

        private object ThemeDto()
        {
            var t = _sw.DetectTheme();
            return new { mode = t?.mode, background = t?.background, swDark = _sw.DarkInterface };
        }

        /// <summary>Switches SOLIDWORKS' own interface theme and viewport background. Turning it off goes back to what they were before.</summary>
        private void SetSolidWorksDark(bool on)
        {
            if (on != _sw.DarkInterface)
            {
                var before = _sw.InterfaceBrightness;
                if (!_sw.SetInterfaceBrightness(on ? SwSession.DarkBrightness : _settings.SwBrightnessBeforeDark ?? SwSession.LightBrightness))
                    Toast("SOLIDWORKS didn't change its theme. Try System Options > Colors > Background.", "error");
                else
                {
                    _settings.SwBrightnessBeforeDark = on ? before : (int?)null;
                    SetDarkViewport(on);
                    _settingsStore.Save(_settings);
                    SyncSketchColors();
                }
            }
            PushStatus(force: true);
        }

        private bool? _sketchDark; // null until the first sync, so colours left by a crash get corrected

        /// <summary>Light sketch colours for parts and assemblies in the dark viewport, the user's own ones for drawings.</summary>
        public void SyncSketchColors()
        {
            var active = _settings.SwViewportBeforeDark != null && _sw.DarkInterface;
            var saved = _settings.SwColorsBeforeDark;
            if (!active && saved == null) return;
            if (active && _sketchDark == null)
            {
                // Before changing anything. Colours already saved are the originals; an update may add more.
                saved = _sw.ReadSketchColors();
                foreach (var c in _settings.SwColorsBeforeDark ?? new Dictionary<string, int>()) saved[c.Key] = c.Value;
                _settings.SwColorsBeforeDark = saved;
                _settingsStore.Save(_settings);
            }
            var dark = active && !_sw.DrawingActive;
            if (dark != _sketchDark)
            {
                _sw.SetSketchColors(dark, saved);
                _sketchDark = dark;
            }
            if (active) return;
            _settings.SwColorsBeforeDark = null;
            _sketchDark = null;
            _settingsStore.Save(_settings);
        }

        private void SetDarkViewport(bool on)
        {
            var current = _sw.Viewport;
            var isOurs = current.Matches(SwSession.DarkViewport);
            var ok = true;
            if (on)
            {
                if (isOurs) return; // keep the background saved earlier
                _settings.SwViewportBeforeDark = current;
                ok = _sw.SetViewport(SwSession.DarkViewport);
            }
            else
            {
                // A background the user picked while dark was on stays.
                if (isOurs && _settings.SwViewportBeforeDark != null) ok = _sw.SetViewport(_settings.SwViewportBeforeDark);
                if (ok) _settings.SwViewportBeforeDark = null;
            }
            if (!ok) Toast("SOLIDWORKS didn't change the viewport background. Try System Options > Colors.", "error");
        }

        /// <summary>Called periodically on the UI thread: pushes doc/selection status and theme when changed.</summary>
        public void PushStatus(bool force = false)
        {
            try
            {
                var json = JsonSerializer.Serialize(_sw.QuickStatus());
                if (force || json != _lastStatusJson)
                {
                    _lastStatusJson = json;
                    Post("context", JsonDocument.Parse(json).RootElement);
                }
                var theme = JsonSerializer.Serialize(ThemeDto());
                if (force || theme != _lastThemeJson)
                {
                    _lastThemeJson = theme;
                    Post("theme", JsonDocument.Parse(theme).RootElement);
                }
            }
            catch (Exception e) { Log.Warn("Status push failed: " + e.Message); }
        }

        // ------------------------------------------------------------------ auth & models

        private void SelectProvider(string provider)
        {
            if (_demo || _busy || _checkingKey || provider == _auth.Id || !Providers.IsKnown(provider)) return;
            _settings.SelectProvider(provider);
            _auth = CreateAuth(_client);
            _models = KnownModels.For(provider, _settings.Model);
            NewConversation();
            Post("settings", new { settings = SettingsDto() });
            Post("auth", AuthDto());
            Post("models", new { items = _models });
            if (_auth.IsSignedIn) _ = RefreshModelsAsync();
            _settingsStore.Save(_settings);
        }

        private async Task SignInAsync(string key)
        {
            _checkingKey = true;
            _signInCts = new CancellationTokenSource();
            Post("auth", AuthDto(busy: true));
            try
            {
                var result = await _auth.SignInAsync(key, _signInCts.Token);
                if (result.Ok && result.Models != null) SetModels(result.Models);
                Post("auth", AuthDto(error: result.Error));
                if (result.Ok && (_auth as ChatGptAuthProvider)?.FirstSignIn == true) Post("auth.welcome");
            }
            catch (Exception e)
            {
                Log.Warn("Sign-in failed: " + e.GetType().Name);
                Post("auth", AuthDto(error: "Could not finish or save this sign-in. Check your connection and Windows profile."));
            }
            finally { _checkingKey = false; _signInCts = null; }
        }

        private async Task SignOutAsync()
        {
            _checkingKey = true;
            _refreshId++;
            Post("auth", AuthDto(busy: true));
            string notice = null;
            try { notice = await _auth.SignOutAsync(CancellationToken.None); }
            catch (Exception e)
            {
                Log.Warn("Sign-out failed: " + e.GetType().Name);
                notice = "Could not finish signing out. Try again.";
            }
            finally { _checkingKey = false; }
            Post("auth", AuthDto());
            if (notice != null) Toast(notice);
        }

        private void SetModels(IReadOnlyList<ModelInfoLite> models)
        {
            if (models.Count == 0) return;
            _models = models;
            if (!_models.Any(m => m.Id == _settings.Model))
            {
                _settings.Model = _models[0].Id;
                _settingsStore.Save(_settings);
                Post("settings", new { settings = SettingsDto() });
            }
            Post("models", new { items = _models });
        }

        private async Task RefreshModelsAsync()
        {
            if (_demo || !_auth.IsSignedIn) return;
            var id = ++_refreshId;
            try
            {
                var list = _auth is ClaudeCodeAuthProvider claude
                    ? await claude.ListModelsAsync(CancellationToken.None)
                    : await _client.ListModelsAsync(await _auth.GetCredentialsAsync(CancellationToken.None), CancellationToken.None);
                if (id == _refreshId) SetModels(list);
            }
            catch (Exception e)
            {
                if (id == _refreshId)
                    Post("auth", AuthDto(error: e is ModelApiException ? e.Message : "Unable to refresh models."));
            }
        }

        // ------------------------------------------------------------------ conversations

        private void NewConversation()
        {
            if (_busy) { Toast("Wait for ChatWorks to finish, or press Stop."); return; }
            _conv = new Conversation { Model = _settings.Model };
            PostConversation();
        }

        private void OpenConversation(string id)
        {
            if (_busy) { Toast("Wait for ChatWorks to finish, or press Stop."); return; }
            var c = _store.Load(id);
            if (c == null) { Toast("That chat no longer exists."); PostConversations(); return; }
            var owner = c.Provider ?? (c.Model?.StartsWith("claude-", StringComparison.Ordinal) == true ? "anthropic" : "openai");
            if (!_demo && owner != _auth.Id)
            {
                Toast("Switch to " + owner + " in Settings to open this chat.");
                return;
            }
            _conv = c;
            PostConversation();
        }

        private void DeleteConversation(string id)
        {
            if (_busy && _conv.Id == id) { Toast("Stop the current reply before deleting this chat."); return; }
            _store.Delete(id);
            if (_conv.Id == id) { _conv = new Conversation { Model = _settings.Model }; PostConversation(); }
            PostConversations();
        }

        private void UpdateSettings(JsonElement s)
        {
            if (!_busy && s.TryGetProperty("model", out var v) && v.ValueKind == JsonValueKind.String && _models.Any(m => m.Id == v.GetString())) _settings.Model = v.GetString();
            if (s.TryGetProperty("effort", out v))
                _settings.Effort = v.ValueKind == JsonValueKind.String && EffortLevels.IsKnown(v.GetString()) ? v.GetString() : null;
            if (s.TryGetProperty("theme", out v) && v.ValueKind == JsonValueKind.String) _settings.Theme = v.GetString();
            if (s.TryGetProperty("autoContext", out v)) _settings.AutoContext = v.ValueKind == JsonValueKind.True;
            if (s.TryGetProperty("allowAdvancedApi", out v)) _settings.AllowAdvancedApi = v.ValueKind == JsonValueKind.True;
            if (s.TryGetProperty("confirmDestructive", out v)) _settings.ConfirmDestructive = v.ValueKind == JsonValueKind.True;
            if (s.TryGetProperty("allowExternalClients", out v)) _settings.AllowExternalClients = v.ValueKind == JsonValueKind.True;
            if (s.TryGetProperty("customInstructions", out v) && v.ValueKind == JsonValueKind.String) _settings.CustomInstructions = v.GetString();
            _settingsStore.Save(_settings);
            Post("settings", new { settings = SettingsDto() });
        }

        // ------------------------------------------------------------------ chat

        private Block ContextBlock(bool shareSelection)
        {
            if (!_settings.AutoContext && !shareSelection) return null;
            try
            {
                var text = _sw.BuildContext(shareSelection);
                return new Block { Type = Block.TextType, Text = text, UiHidden = true };
            }
            catch (Exception e)
            {
                Log.Warn("Context failed: " + e.Message);
                return null;
            }
        }

        private static IEnumerable<Block> Attachments(JsonElement att)
        {
            if (att.ValueKind != JsonValueKind.Array) yield break;
            foreach (var a in att.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() : "file";
                var mt = a.TryGetProperty("mediaType", out var m) ? m.GetString() : "";
                var b64 = a.TryGetProperty("base64", out var b) ? b.GetString() : null;
                if (string.IsNullOrEmpty(b64)) continue;
                if (mt.StartsWith("image/")) yield return Block.OfImage(mt, b64, name);
                else if (mt == "application/pdf") yield return Block.OfDocument(b64, name);
                else
                {
                    string text;
                    try { text = Encoding.UTF8.GetString(Convert.FromBase64String(b64)); } catch { continue; }
                    yield return new Block { Type = Block.TextType, Text = $"<attached_file name=\"{name}\">\n{text}\n</attached_file>", FileName = name };
                }
            }
        }

        private async Task SendAsync(string text, JsonElement attachments, bool useSelection)
        {
            if (_busy) { Toast("ChatWorks is still working. Press Stop to interrupt."); return; }
            if (!SignedIn) { Post("auth", AuthDto(error: "Sign in to start chatting.")); return; }
            var blocks = new List<Block>();
            var ctx = ContextBlock(useSelection);
            if (ctx != null) blocks.Add(ctx);
            if (!string.IsNullOrWhiteSpace(text)) blocks.Add(Block.OfText(text.Trim()));
            blocks.AddRange(Attachments(attachments));
            if (!blocks.Any(b => b.UiHidden != true)) return;
            _conv.Provider = _auth.Id;
            if (_conv.Model == null) _conv.Model = _settings.Model;
            _conv.Messages.Add(new ChatMessage { Role = "user", Content = blocks });
            Post("message", new { index = _conv.Messages.Count - 1, message = _conv.Messages.Last() });
            await RunTurnAsync(text);
        }

        private int LastHumanIndex() => _conv.Messages.FindLastIndex(x => x.IsHumanTurn);

        private void RefreshContext(ChatMessage human)
        {
            var hidden = human.Content.FindIndex(b => b.UiHidden == true);
            // A selection the user removed from this message stays out when it is sent again.
            var ctx = ContextBlock(_settings.AutoContext && (hidden < 0 || human.Content[hidden].Text?.Contains(SwSession.SelectionNotShared) != true));
            if (hidden >= 0 && ctx != null) human.Content[hidden] = ctx;
        }

        private async Task RegenerateAsync()
        {
            if (_busy) return;
            var i = LastHumanIndex();
            if (i < 0) return;
            _conv.Messages.RemoveRange(i + 1, _conv.Messages.Count - i - 1);
            RefreshContext(_conv.Messages[i]);
            PostConversation();
            await RunTurnAsync("regenerate");
        }

        private async Task EditAsync(int index, string text)
        {
            if (_busy || index < 0 || index >= _conv.Messages.Count || !_conv.Messages[index].IsHumanTurn || string.IsNullOrWhiteSpace(text)) return;
            var msg = _conv.Messages[index];
            _conv.Messages.RemoveRange(index + 1, _conv.Messages.Count - index - 1);
            var visible = msg.Content.FindIndex(b => b.Type == Block.TextType && b.UiHidden != true && b.FileName == null);
            if (visible >= 0) msg.Content[visible] = Block.OfText(text.Trim());
            else msg.Content.Add(Block.OfText(text.Trim()));
            RefreshContext(msg);
            PostConversation();
            await RunTurnAsync(text);
        }

        /// <summary>SOLIDWORKS is closing: end a running reply or sign-in and the programs they started.</summary>
        public void Shutdown()
        {
            _signInCts?.Cancel();
            Stop();
        }

        private void Stop()
        {
            _cts?.Cancel();
            foreach (var kv in _confirms) kv.Value.TrySetResult(false);
            _confirms.Clear();
        }

        private async Task RunTurnAsync(string label)
        {
            _busy = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Post("turn.start", null);
            var opts = new AgentOptions
            {
                Model = _demo ? "demo" : _settings.Model,
                Effort = EffortLevels.For(_models.FirstOrDefault(m => m.Id == _settings.Model), _settings.Effort),
                SystemPrompt = SystemPrompt.Build(_settings.CustomInstructions),
                MaxTokens = _settings.MaxTokens,
            };
            _conv.Model = opts.Model;
            var observer = new Observer(this, _settings.ConfirmDestructive);
            TurnResult result;
            var grouped = false;
            try
            {
                await _tools.BeginTurnAsync(label);
                result = await Task.Run(() => !_demo && _auth.Id == Providers.ClaudeCode
                    ? _claude.RunAsync(_conv, opts, observer, ct)
                    : _loop.RunAsync(_conv, opts, observer, ct));
            }
            catch (Exception e)
            {
                Log.Error("Turn failed", e);
                result = new TurnResult { Outcome = TurnOutcome.Failed, Message = "Unexpected error: " + e.Message };
            }
            finally
            {
                try { grouped = await _tools.EndTurnAsync(); } catch (Exception e) { Log.Warn("Undo grouping end failed: " + e.Message); }
                _busy = false;
            }

            if (_conv.Title == "New chat") _conv.Title = AgentLoop.TitleFrom(_conv);
            _conv.Updated = DateTimeOffset.UtcNow;
            try { _store.Save(_conv); } catch (Exception e) { Log.Error("Saving conversation failed", e); }
            Post("turn.end", new
            {
                outcome = result.Outcome.ToString().ToLowerInvariant(),
                message = result.Message,
                errorKind = result.Error?.Kind.ToString().ToLowerInvariant(),
                canUndo = grouped,
                usage = _conv.LastUsage,
                totalUsage = _conv.TotalUsage,
                title = _conv.Title,
            });
            PostConversations();
            PushStatus(force: true);
            if (result.Error?.Kind == ModelErrorKind.Auth) Post("auth", AuthDto(error: result.Error.Message));
        }

        private async Task UndoLastAsync()
        {
            if (_busy) { Toast("Wait for ChatWorks to finish first."); return; }
            try { Toast(await _tools.UndoLastAsync()); }
            catch (Exception e) { Toast("Undo failed: " + e.Message, "error"); }
            Post("undo.state", new { canUndo = _tools.Undo.CanUndo });
        }

        // ------------------------------------------------------------------ agent events -> UI

        private sealed class Observer : IAgentObserver
        {
            private readonly AppController _c;
            private readonly bool _confirm;
            public Observer(AppController c, bool confirm) { _c = c; _confirm = confirm; }

            public void OnRequestStart(int iteration) => _c.Post("stream.request", new { iteration });
            public void OnMessageStart(string model) => _c.Post("stream.start", new { model });
            public void OnBlockStart(int index, Block block) => _c.Post("stream.block", new { index, block });
            public void OnTextDelta(int index, string text) => _c.Post("stream.text", new { index, text });
            public void OnThinkingDelta(int index, string text) => _c.Post("stream.thinking", new { index, text });
            public void OnToolInputDelta(int index, string partialJson) { }
            public void OnBlockStop(int index) { }

            public void OnMessageAppended(ChatMessage message) =>
                _c.Post("message", new { index = _c._conv.Messages.IndexOf(message), message });

            public void OnToolStart(Block toolUse, string description) =>
                _c.Post("tool.start", new { id = toolUse.Id, name = toolUse.Name, description });

            public void OnToolEnd(string toolUseId, ToolOutput output) => _c.Post("tool.end", new
            {
                id = toolUseId,
                isError = output.IsError,
                summary = output.Summary,
            });

            public async Task<bool> ConfirmAsync(string toolUseId, string toolName, string question, CancellationToken ct)
            {
                if (!_confirm) return true;
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _c._confirms[toolUseId] = tcs;
                _c.Post("confirm", new { id = toolUseId, tool = toolName, question });
                using (ct.Register(() => tcs.TrySetResult(false)))
                {
                    var ok = await tcs.Task.ConfigureAwait(false);
                    _c._confirms.TryRemove(toolUseId, out _);
                    _c.Post("confirm.done", new { id = toolUseId, approved = ok });
                    return ok;
                }
            }

            public void OnUsage(Usage last, Usage total) => _c.Post("usage", new { last, total });
        }
    }
}
