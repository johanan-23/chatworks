using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    /// <summary>
    /// Serves this chat turn's tools to the ChatWorks.Mcp.exe that Claude Code starts. The random name ties
    /// the program to this SOLIDWORKS window and turn; only the current Windows user can connect.
    /// Speaks the same line protocol as the add-in's shared pipe.
    /// </summary>
    internal sealed class ChatToolPipe : IDisposable
    {
        private readonly AgentLoop _loop;
        private readonly Func<Block, Task<Block>> _call;
        private readonly NamedPipeServerStream _server;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        public string Name { get; } = "ChatWorks.Chat." + Guid.NewGuid().ToString("N");

        public ChatToolPipe(AgentLoop loop, Func<Block, Task<Block>> call)
        {
            _loop = loop;
            _call = call;
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            _server = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 16, 1 << 16, security);
            Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            var utf8 = new UTF8Encoding(false);
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await _server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                    var reader = new StreamReader(_server, utf8, false, 1 << 12, true);
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        string reply;
                        try { reply = await HandleAsync(JsonNode.Parse(line)).ConfigureAwait(false); }
                        catch (Exception e) { reply = JsonSerializer.Serialize(new { ok = false, error = e.Message }); }
                        var bytes = utf8.GetBytes(reply + "\n");
                        await _server.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    }
                    _server.Disconnect();
                }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is OperationCanceledException || e is InvalidOperationException)
                {
                    if (_cts.IsCancellationRequested) return;
                    try { _server.Disconnect(); } catch (Exception x) when (x is InvalidOperationException || x is ObjectDisposedException) { }
                }
            }
        }

        private async Task<string> HandleAsync(JsonNode request)
        {
            switch ((string)request["op"])
            {
                case "hello": return "{\"ok\":true}";
                case "list":
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        instructions = "", // the system prompt already covers them
                        tools = _loop.Tools.Select(t => new
                        {
                            name = t.Name, description = t.Description, schema = JsonNode.Parse(t.InputSchemaJson),
                            destructive = t.Destructive, modifies = t.Modifies,
                        }),
                    });
                case "call":
                    var id = (string)request["tool_use_id"] ?? "mcp_" + Guid.NewGuid().ToString("N");
                    var result = await _call(Block.OfToolUse(id, (string)request["name"], request["input"]?.ToJsonString())).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        is_error = result.IsError == true,
                        summary = result.UiSummary,
                        content = result.Content.Select(b => b.Type == Block.ImageType
                            ? (object)new { type = "image", media_type = b.MediaType, base64 = b.Base64 }
                            : new { type = "text", text = b.Text }),
                    });
                default: return "{\"ok\":false,\"error\":\"unknown op\"}";
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _server.Dispose();
        }
    }
}
