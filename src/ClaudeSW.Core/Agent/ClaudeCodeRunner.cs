using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using ClaudeSW.Core.Storage;

namespace ClaudeSW.Core.Agent
{
    /// <summary>
    /// Runs a chat turn with the user's Claude Code in print mode. Claude Code owns the model loop; its only
    /// tools are ours, which come back through <see cref="ChatToolPipe"/> into <see cref="AgentLoop"/>.
    /// </summary>
    public sealed class ClaudeCodeRunner
    {
        private const string Server = "solidworks-addin";
        private const int MaxTranscript = 60000;
        private readonly ClaudeCodeCli _cli;
        private readonly AgentLoop _loop;
        private readonly string _mcpExe;

        public ClaudeCodeRunner(ClaudeCodeCli cli, AgentLoop loop, string mcpExe)
        {
            _cli = cli;
            _loop = loop;
            _mcpExe = mcpExe;
        }

        public async Task<TurnResult> RunAsync(Conversation conv, AgentOptions opts, IAgentObserver obs, CancellationToken ct)
        {
            if (!KnownModels.BelongsTo(Providers.ClaudeCode, opts.Model))
                return Failed(ModelErrorKind.BadRequest, "Select a Claude Code model in Settings.");
            if (!File.Exists(_mcpExe))
                return Failed(ModelErrorKind.Unknown, "ChatWorks.Mcp.exe is missing from the install folder. Reinstall ChatWorks.");
            // Continue the saved session only if nothing before this message was edited or retried since.
            var resume = conv.ClaudeSession != null && conv.ClaudeSessionMessages == conv.Messages.Count - 1 ? conv.ClaudeSession : null;
            conv.ClaudeSession = null;
            var turn = new Turn(conv, opts, obs);
            try
            {
                var result = await RunOnceAsync(turn, resume, ct).ConfigureAwait(false);
                if (resume != null && turn.SessionMissing)
                {
                    turn = new Turn(conv, opts, obs); // Claude Code removes old sessions; start again with the transcript
                    result = await RunOnceAsync(turn, null, ct).ConfigureAwait(false);
                }
                if (result.Outcome == TurnOutcome.Completed)
                {
                    conv.ClaudeSession = turn.SessionId;
                    conv.ClaudeSessionMessages = conv.Messages.Count;
                }
                return result;
            }
            catch (ModelApiException e) { return new TurnResult { Outcome = TurnOutcome.Failed, Message = e.Message, Error = e }; }
        }

        private async Task<TurnResult> RunOnceAsync(Turn turn, string resume, CancellationToken ct)
        {
            Directory.CreateDirectory(AppPaths.ClaudeCode);
            var stem = Path.Combine(AppPaths.ClaudeCode, "turn-" + Guid.NewGuid().ToString("N"));
            var config = stem + ".json";
            var prompt = stem + ".txt";
            var one = new SemaphoreSlim(1, 1);
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var pipe = new ChatToolPipe(_loop, async call =>
            {
                await one.WaitAsync().ConfigureAwait(false); // SOLIDWORKS runs one tool at a time
                try
                {
                    var result = stop.IsCancellationRequested
                        ? AgentLoop.ErrorResult(call.Id, "Cancelled by the user before this tool ran.")
                        : await _loop.RunToolAsync(call, turn.Observer, stop.Token).ConfigureAwait(false);
                    turn.Results[call.Id] = result;
                    return result;
                }
                finally { one.Release(); }
            }))
            {
                try
                {
                    var utf8 = new UTF8Encoding(false);
                    File.WriteAllText(prompt, turn.Options.SystemPrompt ?? "", utf8);
                    File.WriteAllText(config, JsonSerializer.Serialize(new
                    {
                        mcpServers = new Dictionary<string, object>
                        {
                            [Server] = new { type = "stdio", command = _mcpExe, args = new string[0], env = new Dictionary<string, string> { ["CHATWORKS_PIPE"] = pipe.Name } }
                        }
                    }), utf8);
                    var args = new List<string>
                    {
                        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--include-partial-messages", "--verbose",
                        "--model", turn.Options.Model, "--system-prompt-file", prompt,
                        // Nothing but our tools: no shell or file access, no other servers, settings or slash commands.
                        "--tools", "", "--strict-mcp-config", "--mcp-config", config, "--allowedTools", "mcp__" + Server,
                        "--setting-sources", "", "--disable-slash-commands",
                    };
                    if (turn.Options.Effort != null) args.AddRange(new[] { "--effort", turn.Options.Effort });
                    if (resume != null) args.AddRange(new[] { "--resume", resume });

                    turn.Observer?.OnRequestStart(0);
                    using (var p = _cli.Start(args))
                    using (stop.Token.Register(() => ClaudeCodeCli.Kill(p)))
                    {
                        var errors = p.StandardError.ReadToEndAsync();
                        try
                        {
                            ClaudeCodeCli.WriteLine(p, UserMessage(turn.Conversation, resume == null));
                            p.StandardInput.Close();
                        }
                        catch (IOException) { /* it exited early; its output says why */ }
                        string line;
                        while ((line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            if (stop.IsCancellationRequested) continue;
                            try { turn.Handle(line); }
                            catch (Exception e) when (e is InvalidOperationException || e is NullReferenceException || e is FormatException)
                            {
                                Log.Warn("Unexpected Claude Code event: " + e.Message);
                            }
                            if (turn.LimitReached || turn.ToolsFailed) stop.Cancel();
                        }
                        turn.ErrorText = (await errors.ConfigureAwait(false)).Trim();
                    }
                }
                finally
                {
                    stop.Cancel();
                    await one.WaitAsync().ConfigureAwait(false); // let a running tool finish inside this undo step
                    foreach (var f in new[] { config, prompt })
                        try { File.Delete(f); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Warn("Temp file: " + e.Message); }
                }
            }
            return turn.Finish(ct.IsCancellationRequested);
        }

        // ------------------------------------------------------------------ input

        internal static string UserMessage(Conversation conv, bool includeHistory)
        {
            var content = new List<object>();
            var history = includeHistory ? Transcript(conv.Messages.Take(conv.Messages.Count - 1)) : "";
            if (history.Length > 0) content.Add(new { type = "text", text = "<earlier_conversation>\n" + history + "</earlier_conversation>" });
            foreach (var b in conv.Messages.Last().Content)
            {
                if (b.Type == Block.TextType && !string.IsNullOrEmpty(b.Text)) content.Add(new { type = "text", text = b.Text });
                if (b.Type == Block.ImageType || b.Type == Block.DocumentType)
                    content.Add(new { type = b.Type, source = new { type = "base64", media_type = b.MediaType, data = b.Base64 } });
            }
            return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } });
        }

        /// <summary>Text of earlier messages, for when Claude Code has no session holding them.</summary>
        internal static string Transcript(IEnumerable<ChatMessage> messages)
        {
            var sb = new StringBuilder();
            foreach (var m in messages)
                foreach (var b in m.Content.Where(b => b.UiHidden != true))
                {
                    if (b.Type == Block.TextType) sb.Append(m.Role == "user" ? "User: " : "Assistant: ").Append(b.Text).Append('\n');
                    else if (b.Type == Block.ToolUseType) sb.Append("Tool call: ").Append(b.Name).Append(' ').Append(b.InputJson).Append('\n');
                    else if (b.Type == Block.ToolResultType) sb.Append(b.IsError == true ? "Tool failed: " : "Tool result: ").Append(b.UiSummary ?? "done").Append('\n');
                    else if (b.Type == Block.ImageType || b.Type == Block.DocumentType) sb.Append("User attached ").Append(b.FileName ?? b.Type).Append('\n');
                }
            return sb.Length <= MaxTranscript ? sb.ToString() : "[older messages omitted]\n" + sb.ToString(sb.Length - MaxTranscript, MaxTranscript);
        }

        private static TurnResult Failed(ModelErrorKind kind, string message) =>
            new TurnResult { Outcome = TurnOutcome.Failed, Message = message, Error = new ModelApiException(kind, message) };

        // ------------------------------------------------------------------ output

        /// <summary>Turns Claude Code's event stream into conversation messages and UI events.</summary>
        internal sealed class Turn
        {
            private const string Prefix = "mcp__" + Server + "__";
            private readonly SortedDictionary<int, Block> _blocks = new SortedDictionary<int, Block>();
            private readonly Dictionary<int, StringBuilder> _input = new Dictionary<int, StringBuilder>();
            private readonly List<string> _waiting = new List<string>();
            private readonly Dictionary<string, Block> _finished = new Dictionary<string, Block>();
            private Usage _usage = new Usage();
            private string _model, _stop;
            private int _requests = 1;
            private JsonNode _result;
            private DateTimeOffset? _limitReset;
            private bool _limited, _ending;

            public Conversation Conversation { get; }
            public AgentOptions Options { get; }
            public IAgentObserver Observer { get; }
            public ConcurrentDictionary<string, Block> Results { get; } = new ConcurrentDictionary<string, Block>();
            public string SessionId { get; private set; }
            public string ErrorText { get; set; }
            public bool LimitReached { get; private set; }
            public bool ToolsFailed { get; private set; }
            public bool SessionMissing => _model == null && (ErrorText + ResultText).Contains("No conversation found");

            public Turn(Conversation conversation, AgentOptions options, IAgentObserver observer)
            {
                Conversation = conversation;
                Options = options;
                Observer = observer;
            }

            private string ResultText => (string)_result?["result"] ?? string.Join(" ", (_result?["errors"] as JsonArray)?.Select(e => (string)e) ?? new string[0]);

            public void Handle(string line)
            {
                JsonObject m;
                try { m = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { return; }
                if (m == null || m["parent_tool_use_id"] != null) return;
                SessionId = (string)m["session_id"] ?? SessionId;
                switch ((string)m["type"])
                {
                    case "system":
                        // Without its tools the model could only pretend to edit the document.
                        if ((string)m["subtype"] == "init" && (m["mcp_servers"] as JsonArray)?.Any(x => (string)x["name"] == Server && (string)x["status"] == "failed") == true)
                            ToolsFailed = true;
                        break;
                    case "stream_event": Stream(m["event"]); break;
                    case "user": ToolResults(m["message"]?["content"] as JsonArray); break;
                    case "rate_limit_event":
                        _limited = (string)m["rate_limit_info"]?["status"] == "rejected";
                        var reset = (long?)m["rate_limit_info"]?["resetsAt"];
                        _limitReset = reset == null ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeSeconds(reset.Value);
                        break;
                    case "result": _result = m; break;
                }
            }

            private void Stream(JsonNode e)
            {
                var i = (int?)e["index"] ?? 0;
                switch ((string)e["type"])
                {
                    case "message_start":
                        _blocks.Clear();
                        _input.Clear();
                        _stop = null;
                        _model = (string)e["message"]["model"];
                        _usage = ReadUsage(e["message"]["usage"]);
                        Observer?.OnMessageStart(_model);
                        break;
                    case "content_block_start":
                        var b = e["content_block"];
                        var type = (string)b["type"];
                        if (type == Block.TextType) _blocks[i] = Block.OfText("");
                        else if (type == Block.ThinkingType) _blocks[i] = new Block { Type = type, Thinking = "" };
                        else if (type == Block.ToolUseType)
                        {
                            var name = (string)b["name"];
                            if (name.StartsWith(Prefix, StringComparison.Ordinal)) name = name.Substring(Prefix.Length);
                            _blocks[i] = Block.OfToolUse((string)b["id"], name, "{}");
                            _input[i] = new StringBuilder();
                        }
                        else break;
                        Observer?.OnBlockStart(i, _blocks[i].Clone());
                        break;
                    case "content_block_delta":
                        if (!_blocks.TryGetValue(i, out var block)) break;
                        var d = e["delta"];
                        switch ((string)d["type"])
                        {
                            case "text_delta":
                                block.Text += (string)d["text"];
                                Observer?.OnTextDelta(i, (string)d["text"]);
                                break;
                            case "thinking_delta":
                                block.Thinking += (string)d["thinking"];
                                Observer?.OnThinkingDelta(i, (string)d["thinking"]);
                                break;
                            case "input_json_delta":
                                _input[i].Append((string)d["partial_json"]);
                                Observer?.OnToolInputDelta(i, (string)d["partial_json"]);
                                break;
                        }
                        break;
                    case "content_block_stop":
                        if (_input.TryGetValue(i, out var json) && json.Length > 0) _blocks[i].InputJson = json.ToString();
                        if (_blocks.ContainsKey(i)) Observer?.OnBlockStop(i);
                        break;
                    case "message_delta":
                        _stop = (string)e["delta"]?["stop_reason"];
                        var usage = ReadUsage(e["usage"]);
                        if (usage.PromptTokens > 0) _usage = usage; else _usage.OutputTokens = usage.OutputTokens;
                        break;
                    case "message_stop":
                        Append(_blocks.Values, _stop);
                        _blocks.Clear();
                        Conversation.LastUsage = _usage;
                        Conversation.TotalUsage.Add(_usage);
                        Observer?.OnUsage(_usage, Conversation.TotalUsage);
                        break;
                }
            }

            private static Usage ReadUsage(JsonNode u) => new Usage
            {
                InputTokens = (long?)u?["input_tokens"] ?? 0, OutputTokens = (long?)u?["output_tokens"] ?? 0,
                CacheReadInputTokens = (long?)u?["cache_read_input_tokens"] ?? 0,
                CacheCreationInputTokens = (long?)u?["cache_creation_input_tokens"] ?? 0,
            };

            private void Append(IEnumerable<Block> blocks, string stop)
            {
                // Claude Code keeps signed reasoning in its own session; only show what is readable.
                var content = blocks.Where(b => b.Type == Block.ToolUseType || !string.IsNullOrWhiteSpace(b.Text ?? b.Thinking)).ToList();
                if (content.Count == 0) return;
                AddMessage(new ChatMessage { Role = "assistant", Content = content, Model = _model, Usage = _usage, StopReason = stop });
                _waiting.AddRange(content.Where(b => b.Type == Block.ToolUseType).Select(b => b.Id));
                FlushResults();
            }

            private void AddMessage(ChatMessage message)
            {
                Conversation.Messages.Add(message);
                Conversation.Updated = DateTimeOffset.UtcNow;
                Observer?.OnMessageAppended(message);
            }

            private void ToolResults(JsonArray content)
            {
                foreach (var r in content ?? new JsonArray())
                {
                    if (r is not JsonObject || (string)r["type"] != Block.ToolResultType) continue;
                    var id = (string)r["tool_use_id"];
                    // Ours has the images and summary. A call Claude Code rejected itself never reached us.
                    if (!Results.TryGetValue(id, out var result))
                    {
                        var text = r["content"] is JsonArray parts ? string.Join("\n", parts.Select(p => (string)p["text"]).Where(t => t != null)) : (string)r["content"];
                        result = AgentLoop.ErrorResult(id, text);
                        if ((bool?)r["is_error"] != true) result.IsError = null;
                    }
                    _finished[id] = result;
                }
                FlushResults();
            }

            /// <summary>
            /// Adds the results once every call of the last message has one. Claude Code starts tools while
            /// it is still streaming, so results can arrive before the message that asked for them ends.
            /// </summary>
            private void FlushResults()
            {
                if (_waiting.Count == 0 || !_waiting.All(_finished.ContainsKey)) return;
                AddMessage(new ChatMessage { Role = "user", Content = _waiting.Select(id => _finished[id]).ToList() });
                _waiting.Clear();
                _finished.Clear();
                if (_requests >= Options.MaxIterations) LimitReached = true;
                else if (!_ending) Observer?.OnRequestStart(_requests++);
            }

            public TurnResult Finish(bool cancelled)
            {
                var limit = LimitReached;
                var done = _result != null && (bool?)_result["is_error"] != true && !ToolsFailed && !limit && !cancelled;
                if (!done)
                {
                    // Keep streamed text and tools that already ran, and pair every tool call with a result.
                    _ending = true;
                    foreach (var r in Results) _finished[r.Key] = r.Value;
                    foreach (var id in _waiting.Where(id => !_finished.ContainsKey(id)).ToList())
                        _finished[id] = AgentLoop.ErrorResult(id, "Stopped before this tool finished.");
                    FlushResults();
                    Append(_blocks.Values.Where(b => b.Type == Block.TextType || b.Type == Block.ToolUseType && _finished.ContainsKey(b.Id)), cancelled ? "cancelled" : "error");
                }
                if (cancelled) return new TurnResult { Outcome = TurnOutcome.Cancelled, Message = "Stopped." };
                if (ToolsFailed) return Failed(ModelErrorKind.Unknown, "Claude Code could not load the SOLIDWORKS tools. Try again, or reinstall ChatWorks.");
                if (limit) return new TurnResult { Outcome = TurnOutcome.IterationLimit, Message = $"Stopped after {Options.MaxIterations} steps. Say \"continue\" to keep going." };
                if (_result == null || !done) return Error();
                if (_stop == "refusal") return new TurnResult { Outcome = TurnOutcome.Refused, Message = "ChatWorks declined this request." };
                if (_stop == "max_tokens") return new TurnResult { Outcome = TurnOutcome.MaxTokens, Message = "The response hit the length limit. Ask ChatWorks to continue." };
                return new TurnResult { Outcome = TurnOutcome.Completed };
            }

            private TurnResult Error()
            {
                var detail = string.IsNullOrWhiteSpace(ResultText) ? ErrorText ?? "" : ResultText;
                bool Has(string s) => detail.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0;
                Log.Warn("Claude Code: " + (detail.Length > 500 ? detail.Substring(0, 500) : detail));
                if (_limited || Has("usage limit") || Has("hit your limit"))
                    return Failed(ModelErrorKind.Billing, "Claude Code reached its usage limit" + (_limitReset == null ? "." : $". It resets {_limitReset.Value.ToLocalTime():ddd HH:mm}."));
                if (Has("/login") || Has("not logged in") || Has("authentication_error") || Has("invalid api key") || (int?)_result?["api_error_status"] == 401)
                    return Failed(ModelErrorKind.Auth, "Claude Code is not signed in. Disconnect and connect it again in Settings.");
                if (detail.Length == 0) return Failed(ModelErrorKind.Unknown, "Claude Code stopped unexpectedly.");
                return Failed(ModelErrorKind.Unknown, "Claude Code: " + (detail.Length > 300 ? detail.Substring(0, 300) + "…" : detail));
            }
        }
    }
}
