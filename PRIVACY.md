# Privacy

- **No telemetry.** ChatWorks sends no analytics or crash reports anywhere.
- **Built-in chat** sends messages, shared CAD context, tool results, screenshots and attachments to the selected provider. The choices are OpenAI (API key or ChatGPT plan), Anthropic (API key or Claude Code), Google Gemini and OpenRouter. OpenRouter routes requests to downstream providers. Switching starts a new chat. Standing instructions are shared across providers.
- **ChatGPT plan:** signing in gives ChatWorks your ChatGPT email and account ID, and tokens limited to plan usage. It cannot read your ChatGPT conversations. OpenAI also receives a random ID for this PC. Signing out revokes the session; the email and registration stay on this PC for the next sign-in.
- **Claude Code:** ChatWorks starts your installed Claude Code, which talks to Anthropic with its own sign-in and settings. ChatWorks reads the account email and plan name to show them, never the credentials. Claude Code keeps its own copy of these chats under `~/.claude/projects`, which deleting a chat in ChatWorks does not remove.
- **Local MCP clients** can access model data and screenshots through ChatWorks. Your client may send tool results to its model provider. You can disable local MCP access in Settings.
- **Stored locally** under `%APPDATA%\ClaudeForSolidWorks`: chats (JSON), settings, logs (keys redacted), and provider keys and ChatGPT tokens encrypted with Windows DPAPI for your user account. WebView2 cache lives in `%LOCALAPPDATA%\ClaudeForSolidWorks`. The uninstaller asks whether to delete these.
