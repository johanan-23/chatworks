using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;

namespace ClaudeSW.Core.Agent
{
    public sealed class ModelRequest
    {
        public string Model { get; set; }
        public string SystemPrompt { get; set; }
        public IReadOnlyList<ToolSpec> Tools { get; set; } = new List<ToolSpec>();
        public IReadOnlyList<ChatMessage> Messages { get; set; } = new List<ChatMessage>();
        /// <summary>Reasoning effort to ask for, or null for the model's default.</summary>
        public string Effort { get; set; }
        public int MaxTokens { get; set; } = 32000;
    }

    public sealed class ModelResponse
    {
        public List<Block> Content { get; set; } = new List<Block>();
        public string StopReason { get; set; }
        public Usage Usage { get; set; } = new Usage();
        public string Model { get; set; }
        public string RefusalExplanation { get; set; }
    }

    /// <summary>Receives streaming deltas. Indices are the API's content block indices.</summary>
    public interface IStreamSink
    {
        void OnMessageStart(string model);
        void OnBlockStart(int index, Block block);
        void OnTextDelta(int index, string text);
        void OnThinkingDelta(int index, string text);
        void OnToolInputDelta(int index, string partialJson);
        void OnBlockStop(int index);
    }

    public sealed class ModelInfoLite
    {
        [System.Text.Json.Serialization.JsonPropertyName("id")] public string Id { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("display_name")] public string DisplayName { get; set; }
        /// <summary>Effort levels this model accepts, lowest first. Null or empty: effort can't be set.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("efforts")] public IReadOnlyList<string> Efforts { get; set; }
    }

    public interface IModelClient
    {
        Task<ModelResponse> StreamAsync(ModelRequest request, AuthCredentials credentials, IStreamSink sink, CancellationToken ct);
        Task<IReadOnlyList<ModelInfoLite>> ListModelsAsync(AuthCredentials credentials, CancellationToken ct);
    }

    public enum ModelErrorKind { Auth, RateLimit, Overloaded, BadRequest, Network, Server, TooLarge, Billing, Unknown }

    /// <summary>Normalised API failure with a message that is safe to show the user.</summary>
    public sealed class ModelApiException : Exception
    {
        public ModelErrorKind Kind { get; }
        public TimeSpan? RetryAfter { get; }
        public ModelApiException(ModelErrorKind kind, string message, Exception inner = null, TimeSpan? retryAfter = null)
            : base(message, inner)
        {
            Kind = kind;
            RetryAfter = retryAfter;
        }
    }

    /// <summary>Reasoning effort levels. Only these names ever reach a provider or a command line.</summary>
    public static class EffortLevels
    {
        private static readonly string[] Ranked = { "low", "medium", "high", "xhigh", "max" };
        /// <summary>What every reasoning model accepts, for when the provider doesn't list levels.</summary>
        public static readonly IReadOnlyList<string> Common = new[] { "low", "medium", "high" };

        public static bool IsKnown(string level) => Array.IndexOf(Ranked, level) >= 0;
        public static IReadOnlyList<string> Known(IEnumerable<string> levels) => Ranked.Where(r => levels.Contains(r)).ToList();

        /// <summary>The saved level if the model has it, else the nearest one below (or its lowest). Null: use the default.</summary>
        public static string For(ModelInfoLite model, string saved)
        {
            if (!IsKnown(saved) || model?.Efforts == null || model.Efforts.Count == 0) return null;
            return model.Efforts.LastOrDefault(l => Array.IndexOf(Ranked, l) <= Array.IndexOf(Ranked, saved)) ?? model.Efforts[0];
        }
    }

    public static class KnownModels
    {
        // Listed per account by the provider. Also keeps the value safe as a command-line argument.
        private static readonly System.Text.RegularExpressions.Regex AccountModel =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9][A-Za-z0-9._\[\]-]*$");

        public static bool BelongsTo(string provider, string model) =>
            !string.IsNullOrEmpty(model) && (provider == Providers.ChatGpt || provider == Providers.ClaudeCode ? AccountModel.IsMatch(model) :
            provider == "openrouter" ? model.Contains("/") :
            provider == "google" ? model.StartsWith("gemini-", StringComparison.Ordinal) :
            provider == "anthropic" ? model.StartsWith("claude-", StringComparison.Ordinal) :
            provider == "openai" && Fallback.Any(m => m.Id == model));

        public static IReadOnlyList<ModelInfoLite> For(string provider, string saved = null)
        {
            if (provider == "openai") return Fallback;
            var id = BelongsTo(provider, saved) ? saved : provider == Providers.ChatGpt ? "gpt-6.1-sol"
                : provider == Providers.ClaudeCode ? "default" : provider == "anthropic" ? "claude-sonnet-4-6"
                : provider == "google" ? "gemini-2.5-flash" : "openai/gpt-5-mini";
            var account = provider == Providers.ChatGpt || provider == Providers.ClaudeCode;
            return new[] { new ModelInfoLite { Id = id, DisplayName = id, Efforts = account ? EffortLevels.Common : null } };
        }

        public const string Default = "gpt-5-mini";
        public static readonly IReadOnlyList<ModelInfoLite> Fallback = new List<ModelInfoLite>
        {
            new ModelInfoLite { Id = Default, DisplayName = "GPT-5 mini", Efforts = EffortLevels.Common },
            new ModelInfoLite { Id = "gpt-5", DisplayName = "GPT-5", Efforts = EffortLevels.Common },
            new ModelInfoLite { Id = "gpt-4.1", DisplayName = "GPT-4.1" },
            new ModelInfoLite { Id = "gpt-4.1-mini", DisplayName = "GPT-4.1 mini" }
        };
    }
}
