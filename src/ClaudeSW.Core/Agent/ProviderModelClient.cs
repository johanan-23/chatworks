using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    public sealed partial class ProviderModelClient : IModelClient, ICredentialValidator
    {
        private static readonly HttpClient Shared = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12
        });
        private readonly HttpClient _http;
        public ProviderModelClient(HttpClient http = null) => _http = http ?? Shared;

        private static IEnumerable<(string role, List<Block> blocks)> History(ModelRequest request)
        {
            var current = request.Messages.LastOrDefault(m => m.IsHumanTurn);
            foreach (var message in request.Messages)
            {
                var blocks = message.Content.Where(b => !(message != current && b.UiHidden == true &&
                    b.Text?.StartsWith("<solidworks_context>", StringComparison.Ordinal) == true)).ToList();
                if (blocks.Count > 0) yield return (message.Role, blocks);
            }
        }

        private async Task<T> Send<T>(string path, string body, AuthCredentials credentials,
            Func<StreamReader, Task<T>> read, CancellationToken ct)
        {
            var provider = credentials?.Provider;
            if (provider == Providers.ChatGpt ? string.IsNullOrEmpty(credentials.ApiKey) : ApiKeyAuthProvider.ShapeError(credentials?.ApiKey, provider) != null)
                throw new ModelApiException(ModelErrorKind.Auth, "Check the provider and API key in Settings.");
            var endpoint = provider switch
            {
                "openai" => "https://api.openai.com/v1/",
                Providers.ChatGpt => "https://api.openai.com/v1/",
                "anthropic" => "https://api.anthropic.com/v1/",
                "google" => "https://generativelanguage.googleapis.com/v1beta/",
                "openrouter" => "https://openrouter.ai/api/v1/",
                _ => throw new ModelApiException(ModelErrorKind.Auth, "Unknown provider.")
            };
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, endpoint + path);
            if (provider == "anthropic") request.Headers.Add("x-api-key", credentials.ApiKey);
            else if (provider == "google") request.Headers.Add("x-goog-api-key", credentials.ApiKey);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.ApiKey);
            if (provider == "anthropic" || provider == "openrouter") request.Headers.Add("anthropic-version", "2023-06-01");
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(body == null ? 1 : 10));
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var registration = timeout.Token.Register(stream.Dispose);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                if (!response.IsSuccessStatusCode)
                    throw Error((int)response.StatusCode, await reader.ReadToEndAsync().ConfigureAwait(false), provider);
                return await read(reader).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (ModelApiException) { throw; }
            catch (Exception e) when (e is HttpRequestException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException)
            {
                throw new ModelApiException(ModelErrorKind.Network, "The provider connection timed out or was interrupted.", e);
            }
            catch (JsonException e) { throw new ModelApiException(ModelErrorKind.Server, "Invalid response from the provider.", e); }
        }

        private static ModelApiException Error(int status, string detail, string provider = null)
        {
            if (provider == Providers.ChatGpt)
            {
                if (detail.Contains("subscription_sharing_usage_limit_exceeded"))
                    return new ModelApiException(ModelErrorKind.Billing, "Usage limit reached. Review your ChatGPT plan or ChatWorks app limit in ChatGPT settings.");
                if (detail.Contains("subscription_sharing_user_not_eligible"))
                    return new ModelApiException(ModelErrorKind.BadRequest, "ChatGPT plan use isn't available for this account or workspace. Use an API key instead.");
                if (detail.Contains("subscription_sharing_") && status >= 500 || status == 503)
                    return new ModelApiException(ModelErrorKind.Overloaded, "ChatGPT plan use is temporarily unavailable. Try again shortly.");
                if (status == 401) return new ModelApiException(ModelErrorKind.Auth, "ChatGPT didn't accept the sign-in. Continue with ChatGPT again in Settings.");
                if (status == 403) return new ModelApiException(ModelErrorKind.BadRequest, "ChatGPT doesn't allow this request for your account, workspace or region.");
            }
            if (status == 401 || status == 403 || detail.Contains("API_KEY_INVALID"))
                return new ModelApiException(ModelErrorKind.Auth, "Check the API key and project permissions.");
            if (status == 402 || detail.Contains("insufficient_quota")) return new ModelApiException(ModelErrorKind.Billing, "Check provider credits and spending limits.");
            if (status == 429) return new ModelApiException(ModelErrorKind.RateLimit, "Rate limit reached. Try again shortly.");
            if (status == 413 || detail.Contains("context_length_exceeded")) return new ModelApiException(ModelErrorKind.TooLarge, "Start a shorter chat or remove large attachments.");
            if (status == 404) return new ModelApiException(ModelErrorKind.BadRequest, "Choose another model in Settings.");
            return new ModelApiException(status >= 500 ? ModelErrorKind.Server : ModelErrorKind.BadRequest, $"The provider rejected the request (HTTP {status}).");
        }

        public async Task<IReadOnlyList<ModelInfoLite>> ListModelsAsync(AuthCredentials credentials, CancellationToken ct)
        {
            var provider = credentials?.Provider;
            // OpenRouter's catalog is public. Validate the key separately.
            if (provider == "openrouter")
                await Send("key", null, credentials, async reader =>
                {
                    if (JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false))?["data"] == null) throw new JsonException();
                    return true;
                }, ct).ConfigureAwait(false);

            var path = provider == "google" ? "models?pageSize=1000" : provider == "anthropic" ? "models?limit=100" : "models";
            return await Send<IReadOnlyList<ModelInfoLite>>(path, null, credentials, async reader =>
            {
                var data = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false))?[provider == "google" || provider == Providers.ChatGpt ? "models" : "data"]?.AsArray();
                if (data == null) throw new JsonException();
                var models = new List<ModelInfoLite>();
                foreach (var item in data)
                {
                    var id = (string)item["id"];
                    var label = (string)item["display_name"];
                    IReadOnlyList<string> efforts = null;
                    if (provider == Providers.ChatGpt)
                    {
                        if ((string)item["visibility"] != "list") continue;
                        id = (string)item["slug"];
                        efforts = item["supported_reasoning_levels"] is JsonArray levels
                            ? EffortLevels.Known(levels.Select(l => l is JsonObject o ? (string)o["effort"] : l?.ToString())) : EffortLevels.Common;
                    }
                    if (provider == "google")
                    {
                        id = ((string)item["name"])?.Replace("models/", "");
                        label = (string)item["displayName"];
                        if (item["supportedGenerationMethods"]?.AsArray().Any(v => (string)v == "generateContent") != true ||
                            !System.Text.RegularExpressions.Regex.IsMatch(id ?? "", @"^gemini-(?:[0-9.]+-)?(?:pro|flash)(?:-lite)?(?:-latest|-preview(?:-[0-9-]+)?|-\d+)?$")) continue;
                    }
                    if (provider == "openrouter")
                    {
                        if (item["supported_parameters"]?.AsArray().Any(v => (string)v == "tools") != true ||
                            item["architecture"]?["input_modalities"]?.AsArray().Any(v => (string)v == "image") != true) continue;
                        label = (string)item["name"];
                    }
                    if (KnownModels.BelongsTo(provider, id)) models.Add(new ModelInfoLite { Id = id, DisplayName = label ?? id, Efforts = efforts });
                }
                if (models.Count == 0) throw new ModelApiException(ModelErrorKind.BadRequest, "No compatible chat models available for this account.");
                if (provider == Providers.ChatGpt) return models; // OpenAI's order
                if (provider == "openai") return KnownModels.Fallback.Where(m => models.Any(x => x.Id == m.Id)).ToList();
                var preferred = KnownModels.For(provider)[0].Id;
                return models.OrderByDescending(m => m.Id == preferred).ThenBy(m => m.DisplayName).ToList();
            }, ct).ConfigureAwait(false);
        }

        public async Task<AuthResult> ValidateAsync(AuthCredentials credentials, CancellationToken ct)
        {
            try { return AuthResult.Success(await ListModelsAsync(credentials, ct).ConfigureAwait(false)); }
            catch (ModelApiException e) { return AuthResult.Fail(e.Message); }
        }

        public Task<ModelResponse> StreamAsync(ModelRequest request, AuthCredentials credentials, IStreamSink sink, CancellationToken ct)
        {
            if (!KnownModels.BelongsTo(credentials?.Provider, request.Model))
                throw new ModelApiException(ModelErrorKind.BadRequest, "Select a model for the active provider.");
            if (credentials.Provider == "google") return GeminiAsync(request, credentials, sink, ct);
            var plan = credentials.Provider == Providers.ChatGpt;
            if (credentials.Provider != "openai" && !plan) return MessagesAsync(request, credentials, sink, ct);
            return Send("responses", BuildBody(request, plan), credentials, async reader =>
            {
                sink?.OnMessageStart(request.Model);
                string line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]") break;
                    var ev = JsonNode.Parse(data);
                    int i = (int?)ev["output_index"] ?? 0;
                    switch ((string)ev["type"])
                    {
                        case "response.output_item.added":
                            var item = ev["item"];
                            if ((string)item["type"] == "message") sink?.OnBlockStart(i, Block.OfText(""));
                            if ((string)item["type"] == "function_call")
                                sink?.OnBlockStart(i, Block.OfToolUse((string)item["call_id"], (string)item["name"], "{}"));
                            break;
                        case "response.output_text.delta":
                        case "response.refusal.delta": sink?.OnTextDelta(i, (string)ev["delta"]); break;
                        case "response.function_call_arguments.delta": sink?.OnToolInputDelta(i, (string)ev["delta"]); break;
                        case "response.output_item.done": sink?.OnBlockStop(i); break;
                        case "response.failed":
                        case "error": throw Error(500, data, credentials.Provider);
                        case "response.completed": return Finish(ev["response"], false);
                        case "response.incomplete": return Finish(ev["response"], true);
                    }
                }
                throw new ModelApiException(ModelErrorKind.Network, "OpenAI disconnected before the reply finished.");
            }, ct);
        }

    }
}
