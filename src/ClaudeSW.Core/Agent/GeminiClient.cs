using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    public sealed partial class ProviderModelClient
    {
        private static object GeminiMedia(Block b) => new { inlineData = new { mimeType = b.MediaType, data = b.Base64 } };

        private static IEnumerable<object> Contents(ModelRequest req)
        {
            var calls = new Dictionary<string, Block>();
            foreach (var m in History(req))
            {
                var parts = new List<object>();
                foreach (var b in m.blocks)
                {
                    switch (b.Type)
                    {
                        case Block.TextType:
                            if (!string.IsNullOrEmpty(b.Text)) parts.Add(new { text = b.Text, thoughtSignature = b.Signature });
                            break;
                        case Block.ImageType:
                        case Block.DocumentType: parts.Add(GeminiMedia(b)); break;
                        case Block.ToolUseType:
                            calls[b.Id] = b;
                            parts.Add(new { functionCall = new { name = b.Name, args = JsonNode.Parse(b.InputJson), id = b.Data }, thoughtSignature = b.Signature });
                            break;
                        case Block.ToolResultType:
                            if (!calls.TryGetValue(b.ToolUseId, out var original)) throw new ModelApiException(ModelErrorKind.BadRequest, "Missing Gemini tool call. Start a new chat.");
                            var results = b.Content ?? new List<Block>();
                            var output = string.Join("\n", results.Where(x => x.Type == Block.TextType).Select(x => x.Text));
                            parts.Add(new { functionResponse = new { name = original.Name, id = original.Data, response = new { output, isError = b.IsError == true } } });
                            parts.AddRange(results.Where(x => x.Type == Block.ImageType || x.Type == Block.DocumentType).Select(GeminiMedia));
                            break;
                    }
                }
                if (parts.Count > 0) yield return new { role = m.role == "assistant" ? "model" : "user", parts };
            }
        }

        private Task<ModelResponse> GeminiAsync(ModelRequest req, AuthCredentials key, IStreamSink sink, CancellationToken ct)
        {
            var body = Json.Serialize(new
            {
                systemInstruction = new { parts = new[] { new { text = req.SystemPrompt ?? "" } } },
                contents = Contents(req),
                tools = new[] { new { functionDeclarations = req.Tools.Select(t => new {
                    name = t.Name, description = t.Description ?? "", parametersJsonSchema = JsonNode.Parse(t.InputSchemaJson)
                }) } },
                generationConfig = new { maxOutputTokens = req.MaxTokens }
            });
            return Send("models/" + Uri.EscapeDataString(req.Model) + ":streamGenerateContent?alt=sse", body, key, async reader =>
            {
                var reply = new ModelResponse { Model = req.Model };
                sink?.OnMessageStart(req.Model);
                string line, finish = null;
                Block text = null;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line.Substring(5).Trim();
                    var ev = JsonNode.Parse(data);
                    if (ev["error"] != null) throw Error(500, data);
                    if (ev["promptFeedback"]?["blockReason"] != null) finish = "SAFETY";
                    var usage = ev["usageMetadata"];
                    if (usage != null)
                    {
                        reply.Usage.InputTokens = (long?)usage["promptTokenCount"] ?? 0;
                        reply.Usage.OutputTokens = ((long?)usage["candidatesTokenCount"] ?? 0) + ((long?)usage["thoughtsTokenCount"] ?? 0);
                    }
                    var candidate = ev["candidates"]?.AsArray().FirstOrDefault();
                    if (candidate == null) continue;
                    finish = (string)candidate["finishReason"] ?? finish;
                    foreach (var part in candidate["content"]?["parts"]?.AsArray() ?? new JsonArray())
                    {
                        if ((bool?)part["thought"] == true) continue;
                        var signature = (string)part["thoughtSignature"];
                        if (part["functionCall"] is JsonObject call)
                        {
                            if (text != null) sink?.OnBlockStop(reply.Content.Count - 1);
                            text = null;
                            var id = (string)call["id"];
                            var block = Block.OfToolUse(id ?? Guid.NewGuid().ToString("N"), (string)call["name"], call["args"]?.ToJsonString());
                            block.Signature = signature;
                            block.Data = id;
                            sink?.OnBlockStart(reply.Content.Count, block);
                            sink?.OnBlockStop(reply.Content.Count);
                            reply.Content.Add(block);
                        }
                        else if (part["text"] != null)
                        {
                            if (text == null || signature != null)
                            {
                                if (text != null) sink?.OnBlockStop(reply.Content.Count - 1);
                                text = Block.OfText("");
                                text.Signature = signature;
                                sink?.OnBlockStart(reply.Content.Count, text.Clone());
                                reply.Content.Add(text);
                            }
                            var delta = (string)part["text"];
                            text.Text += delta;
                            sink?.OnTextDelta(reply.Content.Count - 1, delta);
                        }
                    }
                }
                if (text != null) sink?.OnBlockStop(reply.Content.Count - 1);
                if (finish == null) throw new ModelApiException(ModelErrorKind.Network, "Gemini disconnected before the reply finished.");
                if (finish != "STOP") reply.Content.RemoveAll(b => b.Type == Block.ToolUseType);
                if (finish == "MALFORMED_FUNCTION_CALL") throw new ModelApiException(ModelErrorKind.BadRequest, "Gemini returned an invalid tool call. Try again.");
                reply.StopReason = finish == "STOP" ? (reply.Content.Any(b => b.Type == Block.ToolUseType) ? "tool_use" : "end_turn")
                    : finish == "MAX_TOKENS" ? "max_tokens" : "refusal";
                return reply;
            }, ct);
        }
    }
}
