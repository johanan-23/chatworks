using System.Linq;

namespace ClaudeSW.Core.Auth
{
    /// <summary>IDs of the built-in chat providers.</summary>
    public static class Providers
    {
        /// <summary>The user's ChatGPT plan through Sign in with ChatGPT.</summary>
        public const string ChatGpt = "chatgpt";
        /// <summary>The Claude Code program installed on this PC, with its own sign-in.</summary>
        public const string ClaudeCode = "claude-code";

        private static readonly string[] ApiKey = { "openai", "anthropic", "google", "openrouter" };

        public static bool UsesApiKey(string id) => ApiKey.Contains(id);
        public static bool IsKnown(string id) => UsesApiKey(id) || id == ChatGpt || id == ClaudeCode;
    }
}
