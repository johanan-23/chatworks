# Architecture

```
SOLIDWORKS process (sldworks.exe)
├─ Default AppDomain
│  ├─ SwAddin (ISwAddin, COM)      → PaneSession: Task Pane tab, timers, dev pipe
│  ├─ TaskPaneHost (WinForms)      → WebView2 ── postMessage JSON ── React UI (embedded HTML)
│  ├─ AppController                → conversations, settings, auth, turns, confirmations
│  ├─ AgentLoop (thread pool)      → tool calls ──► SwToolExecutor ──BeginInvoke──► SW UI thread
│  └─ SwSession + Tools            → typed SOLIDWORKS API (embedded interop types)
│  └─ ToolPipeServer  ◄── \\.\pipe\ClaudeForSolidWorks.Tools (current user) ◄── ChatWorks.Mcp.exe ◄── MCP stdio ── Claude Code / Desktop
└─ "ClaudeForSolidWorks.Net" AppDomain (private)
   └─ RemoteModelHost → ProviderModelClient → OpenAI Responses, Anthropic Messages, Gemini or OpenRouter
```

## Decisions

- **C# / .NET Framework 4.8 add-in, embedded interop types.** One build loads in SOLIDWORKS 2022–2026;
  no dependency on a specific `SolidWorks.Interop.*.dll` version.
- **WebView2 UI** (React/TS/Tailwind, single-file Vite build, served from resources through
  `WebResourceRequested` on `https://claude-sw.local`). No network needed to render; navigation to
  other origins opens the system browser. The control follows the native Task Pane container's size
  by subclassing its parent window.
- **Provider client** runs in a private AppDomain with its own binding redirects to avoid
  dependency conflicts with other add-ins. The HTTP handler uses TLS 1.2 and disables redirects.
- **ChatGPT plan:** `ChatGptAuthProvider` signs in and renews tokens; requests go through the normal provider client.
  The plan route rejects `max_output_tokens` and ungrouped tools, so `BuildBody` omits the first and sends one tool namespace.
- **Claude Code:** Anthropic does not let other apps offer Claude.ai login or use its tokens, so `ClaudeCodeRunner` runs the
  user's unmodified `claude -p` instead. Claude Code owns the model loop. Its tool calls return through `ChatWorks.Mcp.exe` and a
  per-turn `ChatToolPipe` to `AgentLoop.RunToolAsync`, so validation, confirmations, tool cards and undo grouping are shared.
  Follow-ups resume its session; after an edit, retry, stop or lost session, a new one starts with a text transcript.
  Tools can start before the reply that requested them ends.
- **Threading:** all SOLIDWORKS calls run on its UI thread via `Control.BeginInvoke`. A call that is not
  picked up within 120 s (busy rebuild, modal loop) is abandoned and reported as "SOLIDWORKS is busy".
  Tools refuse to run while SOLIDWORKS's main window is disabled by a modal dialog.
- **Agent loop:** manual tool-use loop; tool inputs validated against their JSON schema before running;
  destructive tools need a confirmation card; all `tool_result`s of a turn go back in one message;
  stop/cancel keeps streamed text; max 40 steps per turn.
- **Requests** use provider-specific streaming. OpenAI uses `store: false`. ChatWorks replays
  local messages, encrypted reasoning items and tool outputs. Only completed calls can run.
  The system prompt stays fixed. Current SOLIDWORKS context travels with each user turn.
- **Entity references:** the user's selection becomes `S1…`, `find_faces` returns `F1…`, `find_edges`
  `E1…`, sketch geometry `K1…`. They are stored as SOLIDWORKS persistent references, so they survive
  rebuilds. This replaces coordinate picking (still available as a fallback).
- **Undo:** each assistant turn wraps its model changes in `StartRecordingUndoObject` /
  `FinishRecordingUndoObject2` per document; "Undo changes" calls `EditUndo2(1)`.
- **Storage:** `%APPDATA%\ClaudeForSolidWorks` (chats as JSON, settings, DPAPI-encrypted key, logs);
  WebView2 profile in `%LOCALAPPDATA%\ClaudeForSolidWorks`.

## Lessons carried over from the Python prototype

mm/degrees at the tool boundary; `SelectByID2` nudging + nearest-geometry fallback; feature method
argument counts checked against the installed type library (the compiler enforces them now);
template fallbacks under `C:\ProgramData\SOLIDWORKS\…\templates`; re-activate the target document after
`AddComponent5`/drawing views; hide housekeeping folders; modal dialogs block the API.
New ones: suppress the "modify dimension" popup (`swInputDimValOnCreate`) when adding dimensions,
`SetAddinCallbackInfo2` can't marshal an embedded-interop add-in object (not needed without CommandManager).
