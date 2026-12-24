# ChatWorks

ChatWorks adds an AI chat to the SOLIDWORKS Task Pane. Describe a part or ask for a change, and it
inspects models, edits parts and assemblies, and creates drawings. AI clients that support local MCP
servers over stdio, such as Claude Code, can use the same tools.

> **Unofficial project.** See [NOTICE.md](NOTICE.md).

## Install

1. Close SOLIDWORKS and run `ChatWorks-Setup.exe` from the build output.
2. Start SOLIDWORKS and open the ChatWorks tab.
3. Connect an account or paste an API key, then start chatting.

To use another AI client instead, add a local stdio server named `solidworks-addin` with the command
`C:\Program Files\ChatWorks\ChatWorks.Mcp.exe` and no arguments. No sign-in in the pane is needed.
The pane does not show what other clients do.

## Build

```powershell
.\build.ps1                 # web UI -> add-in (Release) -> unit tests -> installer
.\build.ps1 -SkipInstaller  # build + test only
```

Output: `installer\output\ChatWorks-Setup.exe`. Requirements are in [docs/INSTALL.md](docs/INSTALL.md).

## Layout

| Path | What |
|---|---|
| `src/ClaudeSW.Core` | net48 library: chat model, agent loop, streaming provider clients (+ isolated AppDomain host), auth, storage |
| `src/ClaudeSW.AddIn` | `ISwAddin`, Task Pane + WebView2 host, UI-thread dispatcher, SOLIDWORKS tools, dev pipe |
| `src/ClaudeSW.Mcp` | MCP stdio server (JSON-RPC) bridging local MCP clients to the add-in's tool pipe |
| `src/ClaudeSW.Web` | React + TypeScript + Tailwind UI, built to one HTML file embedded in the DLL |
| `tests/ClaudeSW.Core.Tests` | xUnit tests (agent loop, tool arguments/schema, auth with fakes, SDK client with a fake HTTP stream, storage) |
| `installer` | Inno Setup script; WebView2 bootstrapper is downloaded into `redist` by the build |
| `scripts` | dev registration/reload, dev-pipe client, screenshots, tool smoke test, offline acceptance demo |
| `docs` | [ARCHITECTURE](docs/ARCHITECTURE.md), [INSTALL](docs/INSTALL.md), [MANUAL_TEST](docs/MANUAL_TEST.md) |

## Editable CAD

The pane and MCP share short design rules. The embedded `design_guide` loads one
[topic](skills/solidworks-design-intent/SKILL.md) on demand. Use `sketch_status`
in an open sketch and `feature_dependencies` for direct parent/child links before edits.
Dimension edits target the active configuration. Check shared equations separately.

## Authentication

The pane asks for an account the first time. Change it later under **Settings > Account**.
MCP clients manage their own accounts. Two options use an account you already have:

- **ChatGPT plan:** choose **Continue with ChatGPT** and sign in with your browser. This is OpenAI's
  [Sign in with ChatGPT](https://developers.openai.com/siwc/token-sharing-open-source) for open-source apps.
  Requests count toward your plan or credits. Set limits in [ChatGPT settings](https://chatgpt.com/settings/usage).
- **Claude Code:** choose **Connect Claude Code**. ChatWorks runs the unmodified
  [Claude Code](https://claude.com/product/claude-code) program installed on your PC, with your own sign-in.
  ChatWorks never reads or stores Claude credentials. Claude Code gets only the SOLIDWORKS tools in this chat,
  not files or a shell. Disconnecting does not sign you out of Claude Code.

Or save an API key for OpenAI, Anthropic Claude, Google Gemini or OpenRouter. The model list comes
from the provider and is filtered for chat. Availability and costs depend on the account.
Switching starts a new chat. To resume an earlier chat, select its original provider.
Windows DPAPI protects each key and the ChatGPT sign-in separately. Removing one leaves the others intact.

## Skills and Claude Code plugin

`skills/` holds Agent Skills (overview, sketching, part modeling, assemblies, drawings, troubleshooting, export/standards) that teach an agent to use the tools well. Install in Claude Code with
`/plugin marketplace add johanan-23/claudeworks` then `/plugin install claudeworks@claudeworks`, or zip the folder for claude.ai upload. `scripts/validate-skills.ps1` fails if a skill names a tool that does not exist. The skills have not yet been benchmarked against real SOLIDWORKS sessions.

## Naming note

The product is **ChatWorks**. Internal identifiers (`ClaudeSW.*` namespaces, the `ClaudeForSolidWorks` pipe, ProgId and AppData folder) keep their original names so upgrades do not break.

## Docs

[PRIVACY](PRIVACY.md) · [SECURITY](SECURITY.md) · [CONTRIBUTING](CONTRIBUTING.md) · [CHANGELOG](CHANGELOG.md) · installer is unsigned, so Windows SmartScreen will warn; verify the published SHA-256.

## Licence

MIT, see [LICENSE](LICENSE). SOLIDWORKS interop DLLs are not included; building the add-in needs a licensed SOLIDWORKS.
