using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    public sealed partial class ProviderModelClient
    {
        private const string ToolNamespace = "solidworks";

        // Responses API, stateless. Preserve encrypted reasoning between tool calls.
        // A ChatGPT plan accepts fewer fields and wants tools grouped in a namespace.
        internal static string BuildBody(ModelRequest request, bool plan = false)
        {
            var reasoning = plan || request.Model.StartsWith("gpt-5", StringComparison.Ordinal);
            var input = new List<object>();
            foreach (var message in History(request))
            {
                foreach (var b in message.blocks)
                {
                    switch (b.Type)
                    {
                        case Block.TextType:
                            if (!string.IsNullOrEmpty(b.Text)) input.Add(new { role = message.role, content = b.Text });
                            break;
                        case Block.ImageType:
                        case Block.DocumentType:
                            input.Add(new { role = "user", content = new[] { Part(b) } });
                            break;
                        case Block.RedactedThinkingType:
                            if (reasoning && b.Data != null && b.Id?.StartsWith("rs_") == true)
                                input.Add(new { type = "reasoning", id = b.Id, encrypted_content = b.Data, summary = new object[0] });
                            break;
                        case Block.ToolUseType:
                            input.Add(plan ? new { type = "function_call", call_id = b.Id, name = b.Name, @namespace = ToolNamespace, arguments = b.InputJson }
                                : (object)new { type = "function_call", call_id = b.Id, name = b.Name, arguments = b.InputJson });
                            break;
                        case Block.ToolResultType:
                            var parts = (b.Content ?? new List<Block>()).Select(Part).ToList();
                            if (b.IsError == true) parts.Insert(0, new { type = "input_text", text = "Tool failed." });
                            if (parts.Count == 0) parts.Add(new { type = "input_text", text = "Done." });
                            input.Add(new { type = "function_call_output", call_id = b.ToolUseId, output = parts });
                            break;
                    }
                }
            }
            var tools = request.Tools.Select(t => new
            {
                type = "function", name = t.Name, description = t.Description ?? "",
                parameters = JsonNode.Parse(t.InputSchemaJson), strict = false
            }).ToList();
            var body = new Dictionary<string, object>
            {
                ["model"] = request.Model, ["instructions"] = request.SystemPrompt ?? "",
                ["input"] = input, ["stream"] = true, ["store"] = false,
                ["parallel_tool_calls"] = false,
                ["tools"] = !plan ? tools : tools.Count == 0 ? new object[0]
                    : (object)new[] { new { type = "namespace", name = ToolNamespace, description = "Inspect and edit the open SOLIDWORKS documents.", tools } }
            };
            if (!plan) body["max_output_tokens"] = request.MaxTokens;
            if (reasoning)
            {
                body["include"] = new[] { "reasoning.encrypted_content" };
                if (request.Effort != null) body["reasoning"] = new { effort = request.Effort };
            }
            return JsonSerializer.Serialize(body);
        }

        private static object Part(Block b)
        {
            var data = $"data:{b.MediaType};base64,{b.Base64}";
            if (b.Type == Block.ImageType) return new { type = "input_image", image_url = data };
            if (b.Type == Block.DocumentType) return new { type = "input_file", filename = b.FileName ?? "document.pdf", file_data = data };
            return new { type = "input_text", text = b.Text ?? "" };
        }

        // Only execute calls from a complete response. Deltas are for display only.
        private static ModelResponse Finish(JsonNode response, bool incomplete)
        {
            var usage = response["usage"];
            long cached = (long?)usage?["input_tokens_details"]?["cached_tokens"] ?? 0;
            var result = new ModelResponse
            {
                Model = (string)response["model"], StopReason = incomplete ? "max_tokens" : "end_turn",
                Usage = new Usage { InputTokens = ((long?)usage?["input_tokens"] ?? 0) - cached,
                    CacheReadInputTokens = cached, OutputTokens = (long?)usage?["output_tokens"] ?? 0 }
            };
            foreach (var item in response["output"].AsArray())
            {
                switch ((string)item["type"])
                {
                    case "reasoning":
                        if (item["encrypted_content"] != null)
                            result.Content.Add(new Block { Type = Block.RedactedThinkingType, Id = (string)item["id"], Data = (string)item["encrypted_content"], UiHidden = true });
                        break;
                    case "function_call":
                        if (incomplete || (string)item["status"] != "completed") break;
                        var args = (string)item["arguments"];
                        if (!(JsonNode.Parse(args ?? "null") is JsonObject)) throw new JsonException();
                        result.Content.Add(Block.OfToolUse((string)item["call_id"], (string)item["name"], args));
                        result.StopReason = "tool_use";
                        break;
                    case "message":
                        foreach (var part in item["content"].AsArray())
                        {
                            if ((string)part["type"] == "output_text") result.Content.Add(Block.OfText((string)part["text"]));
                            if ((string)part["type"] == "refusal")
                            {
                                result.StopReason = "refusal";
                                result.RefusalExplanation = (string)part["refusal"];
                                result.Content.Add(Block.OfText(result.RefusalExplanation));
                            }
                        }
                        break;
                }
            }
            return result;
        }
    }
}
