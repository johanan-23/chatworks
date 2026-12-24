# Changelog

Semantic versioning. The version is set in `Directory.Build.props` and stamped into the add-in, MCP server and installer.

## 1.6.0 - 2026-12-25
- What you select in SOLIDWORKS is attached to your message automatically; remove it with the x.
- "Dark SOLIDWORKS" setting switches the SOLIDWORKS interface itself to its dark theme and back, with a dark background behind the model. Your files are not modified. The Task Pane title bar, which SOLIDWORKS leaves light grey, goes dark too, as do dialogs such as New Document, Modify and Options, and sketches and dimensions get lighter colors in parts and assemblies. Drawings keep yours.
- The account picker in Settings is now a popup menu like the model picker.
- Effort slider in the model menu for ChatGPT plan, Claude Code and OpenAI GPT-5 models, with the levels each model supports.
- The installer upgrades even while an MCP client keeps `ChatWorks.Mcp.exe` running.

## 1.5.0 - unreleased
- The Task Pane is now chat only. The MCP setup screen and the activity from other apps are gone; the MCP server itself is unchanged.
- New chat interface: sign-in screen, chat list grouped by date, model picker in the composer, steps folded into one line, new light and dark themes.

## 1.0.0 - unreleased
- Task Pane chat (Anthropic API key), 72 SOLIDWORKS tools, MCP server for Claude Code and Claude Desktop, installer with auto-connect.
- Renamed to ClaudeWorks. Internal identifiers (`ClaudeSW.*` namespaces, `ClaudeForSolidWorks` pipe/AppData/ProgId) are unchanged on purpose so existing installs upgrade cleanly.
- Skills pack and Claude Code plugin.
- Built-in chat with a ChatGPT plan (Sign in with ChatGPT) or the installed Claude Code, besides API keys.
