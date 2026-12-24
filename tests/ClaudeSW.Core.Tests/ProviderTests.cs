using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using ClaudeSW.Core.Storage;
using Xunit;

namespace ClaudeSW.Core.Tests
{
    public class ProviderTests
    {
        private static AuthCredentials Key(string provider) => new AuthCredentials
        {
            Provider = provider,
            ApiKey = (provider == "google" ? "AQ." : provider == "anthropic" ? "sk-ant-" :
                provider == "openrouter" ? "sk-or-v1-" : "sk-proj-") + "test-only-1234567890"
        };

        private static string Events(params object[] events) =>
            string.Concat(events.Select(e => "data: " + JsonSerializer.Serialize(e) + "\n\n"));

        private static ModelRequest Request(string model) => new ModelRequest
        {
            Model = model, SystemPrompt = SystemPrompt.Base,
            Tools = new[] { new ToolSpec { Name = "capture_view" } },
            Messages = new[] { ChatMessage.User(Block.OfText("Show me")) }
        };

        private static void AddReply(ModelRequest req, ModelResponse response)
        {
            var call = Assert.Single(response.Content);
            Assert.Equal("capture_view", call.Name);
            req.Messages = req.Messages.Concat(new[] { ChatMessage.Assistant(call), ChatMessage.User(new Block
            {
                Type = Block.ToolResultType, ToolUseId = call.Id,
                Content = new System.Collections.Generic.List<Block> { Block.OfImage("image/png", "YWJj") }
            }) }).ToList();
        }

        [Fact]
        public async Task ProviderSlotsAreIndependent()
        {
            var store = new MemorySecretStore();
            var providers = new[] { "openai", "google", "anthropic", "openrouter" };
            foreach (var id in providers)
            {
                var auth = new ApiKeyAuthProvider(store, null, id);
                Assert.False(auth.IsSignedIn);
                Assert.True((await auth.SignInAsync(Key(id).ApiKey, default)).Ok);
                Assert.DoesNotContain(Key(id).ApiKey, Log.Redact(Key(id).ApiKey));
                foreach (var other in providers.Where(x => x != id))
                    Assert.False((await auth.SignInAsync(Key(other).ApiKey, default)).Ok);
            }
            new ApiKeyAuthProvider(store, null, "google").SignOut();
            foreach (var id in providers)
                Assert.Equal(id == "google" ? null : Key(id).ApiKey, new ApiKeyAuthProvider(store, null, id).GetCredentials()?.ApiKey);
            Assert.Null(ApiKeyAuthProvider.ShapeError("AIza12345678901234567890", "google"));
        }

        [Fact]
        public void ModelChoiceSurvivesProviderSwitch()
        {
            var settings = new Settings { Model = "gpt-4.1" };
            settings.SelectProvider("google");
            settings.Model = "gemini-3.1-pro-preview";
            settings = Json.Deserialize<Settings>(Json.Serialize(settings));
            settings.SelectProvider("openai");
            Assert.Equal("gpt-4.1", settings.Model);
            settings.SelectProvider("google");
            Assert.Equal("gemini-3.1-pro-preview", settings.Model);
            Assert.Throws<ArgumentException>(() => settings.SelectProvider("other"));
        }

        [Theory]
        [InlineData("anthropic", "claude-sonnet-4-6", "api.anthropic.com")]
        [InlineData("openrouter", "anthropic/claude-sonnet-4.6", "openrouter.ai")]
        public async Task MessagesRoundTrip(string provider, string model, string host)
        {
            var h = new FakeHandler { ResponseBody = Events(
                new { type = "message_start" },
                new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "tool_1", name = "capture_view" } },
                new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "{\"size\":200}" } },
                new { type = "content_block_stop", index = 0 },
                new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { output_tokens = 7 } },
                new { type = "message_stop" }) };
            var client = new ProviderModelClient(new HttpClient(h));
            var req = Request(model);
            var reply = await client.StreamAsync(req, Key(provider), null, default);
            Assert.Equal(7, reply.Usage.OutputTokens);
            Assert.Equal("{\"size\":200}", reply.Content[0].InputJson);
            AddReply(req, reply);
            await client.StreamAsync(req, Key(provider), null, default);
            var (sent, body) = h.Requests.Last();
            Assert.Equal(host, sent.RequestUri.Host);
            Assert.Equal(Key(provider).ApiKey, provider == "anthropic" ? sent.Headers.GetValues("x-api-key").Single() : sent.Headers.Authorization.Parameter);
            Assert.Contains("tool_result", body);
            Assert.Contains("YWJj", body);
            Assert.DoesNotContain(Key(provider).ApiKey, body);
        }

        [Fact]
        public async Task GeminiRestoresSignatureAndToolResponse()
        {
            var h = new FakeHandler { ResponseBody = Events(new { candidates = new[] { new {
                content = new { parts = new[] { new { functionCall = new { name = "capture_view", args = new { } }, thoughtSignature = "signed" } } },
                finishReason = "STOP" } } }) };
            var req = Request("gemini-2.5-flash");
            var client = new ProviderModelClient(new HttpClient(h));
            AddReply(req, await client.StreamAsync(req, Key("google"), null, default));
            await client.StreamAsync(req, Key("google"), null, default);
            var (sent, body) = h.Requests.Last();
            Assert.Equal("generativelanguage.googleapis.com", sent.RequestUri.Host);
            Assert.Equal(Key("google").ApiKey, sent.Headers.GetValues("x-goog-api-key").Single());
            Assert.DoesNotContain(Key("google").ApiKey, sent.RequestUri.AbsoluteUri);
            Assert.Contains("functionResponse", body);
            Assert.Contains("thoughtSignature\":\"signed", body);
            Assert.Contains("YWJj", body);
        }

        [Fact]
        public async Task GeminiFiltersCatalogAndRejectsTruncatedCalls()
        {
            var h = new FakeHandler { ResponseBody = "{\"models\":[{\"name\":\"models/gemini-3.1-flash-lite-preview\",\"supportedGenerationMethods\":[\"generateContent\"]},{\"name\":\"models/gemini-2.5-flash-image\",\"supportedGenerationMethods\":[\"generateContent\"]}]}" };
            var client = new ProviderModelClient(new HttpClient(h));
            var model = Assert.Single(await client.ListModelsAsync(Key("google"), default));
            Assert.Equal("gemini-3.1-flash-lite-preview", model.Id);
            h.ResponseBody = Events(new { candidates = new[] { new { finishReason = "MAX_TOKENS",
                content = new { parts = new[] { new { functionCall = new { name = "capture_view" } } } } } } });
            Assert.Empty((await client.StreamAsync(Request(model.Id), Key("google"), null, default)).Content);
        }

        [Fact]
        public async Task RouterVerifiesKeyBeforePublicCatalog()
        {
            var h = new FakeHandler { ResponseBody = "{\"data\":[{\"id\":\"example/visual\",\"supported_parameters\":[\"tools\"],\"architecture\":{\"input_modalities\":[\"image\"]}}]}" };
            var client = new ProviderModelClient(new HttpClient(h));
            Assert.Single(await client.ListModelsAsync(Key("openrouter"), default));
            Assert.Equal("/api/v1/key", h.Requests[0].req.RequestUri.AbsolutePath);
            Assert.Equal("/api/v1/models", h.Requests[1].req.RequestUri.AbsolutePath);
        }
    }
}
