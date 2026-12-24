export const USAGE_URL = "https://chatgpt.com/settings/usage";

// The first two use an account the user already pays for; the rest take an API key.
export const providers = [
  { id: "chatgpt", label: "ChatGPT plan", hint: "", url: USAGE_URL },
  { id: "claude-code", label: "Claude Code", hint: "", url: "https://claude.com/product/claude-code" },
  { id: "openai", label: "OpenAI API", hint: "sk-...", url: "https://platform.openai.com/api-keys" },
  { id: "anthropic", label: "Anthropic Claude", hint: "sk-ant-...", url: "https://platform.claude.com/settings/keys" },
  { id: "google", label: "Google Gemini", hint: "AIza... or AQ...", url: "https://aistudio.google.com/apikey" },
  { id: "openrouter", label: "OpenRouter", hint: "sk-or-v1-...", url: "https://openrouter.ai/settings/keys" },
];

export const providerInfo = (id?: string) => providers.find(p => p.id === id) ?? providers.find(p => p.id === "openai")!;

export const usesApiKey = (id?: string) => id !== "chatgpt" && id !== "claude-code";

/** Who receives chat content, for the privacy line next to the provider choice. */
export const dataDestination = (id: string) =>
  id === "chatgpt" ? "OpenAI" : id === "claude-code" ? "Anthropic through Claude Code"
    : id === "openrouter" ? "OpenRouter and its downstream model provider" : providerInfo(id).label;
