using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using Xunit;

namespace ClaudeSW.Core.Tests
{
    /// <summary>Fake HTTP handler: records requests and replies with canned SSE / JSON.</summary>
    internal sealed class FakeHandler : HttpMessageHandler
    {
        public List<(HttpRequestMessage req, string body)> Requests { get; } = new List<(HttpRequestMessage, string)>();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string ResponseBody { get; set; }
        public string ContentType { get; set; } = "text/event-stream";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            Requests.Add((request, (string)body));
            var resp = new HttpResponseMessage(Status) { Content = new StringContent(ResponseBody ?? "", Encoding.UTF8, ContentType) };
            resp.Headers.Add("request-id", "req_test");
            return resp;
        }
    }

    public class OpenAIClientTests
    {
        private static string Sse(params object[] events) =>
            string.Concat(events.Select(e =>
            {
                var json = JsonSerializer.Serialize(e);
                var type = JsonDocument.Parse(json).RootElement.GetProperty("type").GetString();
                return $"event: {type}\ndata: {json}\n\n";
            }));

        private sealed class Sink : IStreamSink
        {
            public StringBuilder Text = new StringBuilder();
            public StringBuilder Thinking = new StringBuilder();
            public string Model;
            public void OnMessageStart(string model) => Model = model;
            public void OnBlockStart(int index, Block block) { }
            public void OnTextDelta(int index, string text) => Text.Append(text);
            public void OnThinkingDelta(int index, string text) => Thinking.Append(text);
            public void OnToolInputDelta(int index, string partialJson) { }
            public void OnBlockStop(int index) { }
        }

        private static readonly AuthCredentials Key = new AuthCredentials { ApiKey = "sk-proj-test-key-not-a-real-credential" };
        private static ModelRequest Request() => new ModelRequest
        {
            Model = KnownModels.Default, Effort = "high",
            Tools = new[] { new ToolSpec { Name = "capture_view" } },
            Messages = new[] { ChatMessage.User(Block.OfText("inspect")) }
        };

        [Fact]
        public void SharedDesignRulesAndGuideStayCompact()
        {
            Assert.Contains(SystemPrompt.DesignIntent, SystemPrompt.Build("user preferences"));
            Assert.Contains(SystemPrompt.DesignIntent, SystemPrompt.Mcp);
            Assert.True(SystemPrompt.Base.Length < 2000);
            Assert.True(SystemPrompt.Mcp.Length < 1500);
            Assert.Equal(5, DesignGuide.Topics.Count());
            Assert.All(DesignGuide.Topics, t => Assert.InRange(DesignGuide.Read(t).Length, 50, 600));
            Assert.Contains("circular_pattern", DesignGuide.Read("repeats"));
            Assert.DoesNotContain("check_interference", DesignGuide.Read("repeats"));
            Assert.Throws<ToolException>(() => DesignGuide.Read("missing"));
        }

        [Fact]
        public void SnapshotPruningPreservesTranscriptAndLatestContextAcrossToolCalls()
        {
            Block Context(string doc) => new Block { Type = Block.TextType, UiHidden = true, Text = "<solidworks_context>" + doc };
            var request = Request();
            request.Messages = new[] {
                ChatMessage.User(Context("oldDoc"), Block.OfText("old request")),
                ChatMessage.User(Context("newDoc"), Block.OfText("new request")),
                ChatMessage.Assistant(Block.OfToolUse("call_A","capture_view","{}")),
                ChatMessage.User(new Block { Type = Block.ToolResultType, ToolUseId = "call_A" }) };
            var body = ProviderModelClient.BuildBody(request);
            Assert.DoesNotContain("oldDoc", body);
            Assert.Contains("newDoc", body);
            Assert.Contains("old request", body);
            Assert.Contains("oldDoc", request.Messages[0].Content[0].Text);
        }

        [Fact]
        public async Task StreamsTextAndFinalizesCall()
        {
            var h = new FakeHandler { ResponseBody = Sse(
                new { type = "response.output_text.delta", delta = "Inspecting" },
                new { type = "response.completed", response = new {
                    model = "gpt-5-mini", usage = new { input_tokens = 50, output_tokens = 8, input_tokens_details = new { cached_tokens = 20 } },
                    output = new object[] {
                        new { type = "reasoning", id = "rs_1", encrypted_content = "encrypted" },
                        new { type = "message", content = new[] { new { type = "output_text", text = "Inspecting" } } },
                        new { type = "function_call", status = "completed", name = "capture_view", call_id = "call_1", arguments = "{}" }
                    }
                } }) };
            var sink = new Sink();
            var reply = await new ProviderModelClient(new HttpClient(h)).StreamAsync(Request(), Key, sink, default);
            Assert.Equal("Inspecting", sink.Text.ToString());
            Assert.Equal(50, reply.Usage.PromptTokens);
            Assert.Equal("call_1", reply.Content.Last().Id);
            Assert.Equal("tool_use", reply.StopReason);
            var sent = h.Requests.Single();
            Assert.Equal("https://api.openai.com/v1/responses", sent.req.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer " + Key.ApiKey, sent.req.Headers.Authorization.ToString());
            Assert.DoesNotContain(Key.ApiKey, sent.body);
            var body = JsonDocument.Parse(sent.body).RootElement;
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.False(body.GetProperty("tools")[0].GetProperty("strict").GetBoolean());
            Assert.Equal("high", body.GetProperty("reasoning").GetProperty("effort").GetString());
        }

        [Fact]
        public void EncodesToolImagesAndPdf()
        {
            var request = Request();
            request.Model = "gpt-4.1";
            request.Messages = new[] {
                ChatMessage.User(Block.OfDocument("YWJj","part.pdf")),
                ChatMessage.Assistant(Block.OfToolUse("call_A","capture_view","{}")),
                ChatMessage.User(new Block { Type = Block.ToolResultType, ToolUseId = "call_A",
                    Content = new List<Block>{ Block.OfImage("image/png","YWJj") } }) };
            var body = ProviderModelClient.BuildBody(request);
            Assert.Contains("data:image/png;base64,YWJj", body);
            Assert.Contains("data:application/pdf;base64,YWJj", body);
            Assert.Contains("function_call_output", body);
            Assert.DoesNotContain("reasoning", body);
        }

        [Fact]
        public async Task PartialCallsNeverRun()
        {
            var h = new FakeHandler { ResponseBody = Sse(new { type = "response.incomplete", response = new {
                output = new[] { new { type = "function_call", arguments = "{" } } } }) };
            var client = new ProviderModelClient(new HttpClient(h));
            var reply = await client.StreamAsync(Request(), Key, null, default);
            Assert.Empty(reply.Content);
            Assert.Equal("max_tokens", reply.StopReason);
            h.ResponseBody = "";
            await Assert.ThrowsAsync<ModelApiException>(() => client.StreamAsync(Request(), Key, null, default));
        }

        [Fact]
        public async Task FiltersModels()
        {
            var h = new FakeHandler { ResponseBody = "{\"data\":[{\"id\":\"gpt-4.1\"},{\"id\":\"embedding\"}]}" };
            var models = await new ProviderModelClient(new HttpClient(h)).ListModelsAsync(Key, default);
            Assert.Equal("gpt-4.1", Assert.Single(models).Id);
        }

        [Fact]
        public async Task LegacyKeysStayLocal()
        {
            var store = new MemorySecretStore();
            store.Save("anthropic_api_key", "sk-ant-12345678901234567890");
            var h = new FakeHandler();
            var provider = new ApiKeyAuthProvider(store, new ProviderModelClient(new HttpClient(h)));
            Assert.False(provider.IsSignedIn);
            Assert.False((await provider.SignInAsync(store.Load("anthropic_api_key"), default)).Ok);
            Assert.Empty(h.Requests);
        }

        [Theory]
        [InlineData(401, ModelErrorKind.Auth)]
        [InlineData(429, ModelErrorKind.RateLimit)]
        [InlineData(500, ModelErrorKind.Server)]
        public async Task SafeErrors(int code, ModelErrorKind kind)
        {
            var h = new FakeHandler { Status = (HttpStatusCode)code, ResponseBody = Key.ApiKey };
            var client = new ProviderModelClient(new HttpClient(h));
            var ex = await Assert.ThrowsAsync<ModelApiException>(() => client.ListModelsAsync(Key, default));
            Assert.Equal(kind, ex.Kind);
            Assert.DoesNotContain(Key.ApiKey, ex.Message);
        }
    }
}
