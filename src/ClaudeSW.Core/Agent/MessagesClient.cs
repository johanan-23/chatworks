using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    public sealed partial class ProviderModelClient
    {
        private static object MessagePart(Block b)
        {
            switch (b.Type)
            {
                case Block.TextType: return string.IsNullOrEmpty(b.Text) ? null : new { type = "text", text = b.Text };
                case Block.ImageType:
                case Block.DocumentType:
                    return new { type = b.Type, source = new { type = "base64", media_type = b.MediaType, data = b.Base64 } };
                case Block.ToolUseType:
                    return new { type = "tool_use", id = b.Id, name = b.Name, input = JsonNode.Parse(b.InputJson) };
                case Block.ToolResultType:
                    return new { type = "tool_result", tool_use_id = b.ToolUseId, is_error = b.IsError == true,
                        content = (b.Content ?? new List<Block>()).Select(MessagePart).Where(x => x != null).ToList() };
                default: return null;
            }
        }

        // Anthropic and OpenRouter both accept the Messages wire format.
        private Task<ModelResponse> MessagesAsync(ModelRequest req, AuthCredentials key, IStreamSink sink, CancellationToken ct)
        {
            var body = JsonSerializer.Serialize(new
            {
                model = req.Model, system = req.SystemPrompt ?? "", stream = true, max_tokens = Math.Min(req.MaxTokens, 8192),
                messages = History(req).Select(m => new { role = m.role, content = m.blocks.Select(MessagePart).Where(p => p != null).ToList() })
                    .Where(m => m.content.Count > 0),
                tools = req.Tools.Select(t => new { name = t.Name, description = t.Description ?? "", input_schema = JsonNode.Parse(t.InputSchemaJson) })
            });
            return Send("messages", body, key, async reader =>
            {
                var reply = new ModelResponse { Model = req.Model };
                var pending = new Dictionary<int, (Block block, StringBuilder data)>();
                string line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]") break;
                    var ev = JsonNode.Parse(data);
                    var i = (int?)ev["index"] ?? 0;
                    switch ((string)ev["type"])
                    {
                        case "message_start":
                            var usage = ev["message"]?["usage"];
                            reply.Usage.InputTokens = (long?)usage?["input_tokens"] ?? 0;
                            reply.Usage.CacheReadInputTokens = (long?)usage?["cache_read_input_tokens"] ?? 0;
                            sink?.OnMessageStart(req.Model);
                            break;
                        case "content_block_start":
                            var item = ev["content_block"];
                            var type = (string)item["type"];
                            if (type != "text" && type != "tool_use") break;
                            var block = type == "text" ? Block.OfText((string)item["text"] ?? "") :
                                Block.OfToolUse((string)item["id"], (string)item["name"], item["input"]?.ToJsonString());
                            pending.Add(i, (block, new StringBuilder()));
                            sink?.OnBlockStart(i, block.Clone());
                            break;
                        case "content_block_delta":
                            if (!pending.TryGetValue(i, out var part)) break;
                            var delta = ev["delta"];
                            if ((string)delta["type"] == "text_delta")
                            {
                                part.data.Append((string)delta["text"]);
                                sink?.OnTextDelta(i, (string)delta["text"]);
                            }
                            else if ((string)delta["type"] == "input_json_delta")
                            {
                                part.data.Append((string)delta["partial_json"]);
                                sink?.OnToolInputDelta(i, (string)delta["partial_json"]);
                            }
                            break;
                        case "content_block_stop":
                            if (!pending.TryGetValue(i, out var done)) break;
                            pending.Remove(i);
                            if (done.block.Type == Block.TextType) done.block.Text += done.data.ToString();
                            else if (done.data.Length > 0) done.block.InputJson = done.data.ToString();
                            reply.Content.Add(done.block);
                            sink?.OnBlockStop(i);
                            break;
                        case "message_delta":
                            reply.StopReason = (string)ev["delta"]?["stop_reason"] ?? reply.StopReason;
                            reply.Usage.OutputTokens = (long?)ev["usage"]?["output_tokens"] ?? reply.Usage.OutputTokens;
                            break;
                        case "message_stop":
                            if (pending.Count != 0 || reply.StopReason == null) throw new JsonException();
                            if (reply.StopReason != "tool_use") reply.Content.RemoveAll(b => b.Type == Block.ToolUseType);
                            return reply;
                        case "error": throw Error(500, data);
                    }
                }
                throw new ModelApiException(ModelErrorKind.Network, "The message stream ended early.");
            }, ct);
        }
    }
}
