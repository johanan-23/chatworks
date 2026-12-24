# Manual test script (SOLIDWORKS 2026)

## Automated parts (no API key)

| Script | Covers |
|---|---|
| `dotnet test tests\ClaudeSW.Core.Tests` | unit tests |
| `scripts\smoke-tools.ps1` | Real tools in a running SOLIDWORKS via the dev pipe: plate (volume checked against the analytic value), save, 3-view drawing |
| `scripts\mcp-smoke.ps1` | MCP over stdio exactly like Claude Code: initialize, tools/list, the plate via tools/call, image result, undo |
| `scripts\acceptance-demo.ps1` | Whole add-in with the scripted offline model: plate, "what is selected?", drawing; screenshots of SOLIDWORKS and the pane |

## Install / upgrade / uninstall results (2026-11-24, SOLIDWORKS 2026 SP3.2, Windows 11)

| Check | Result |
|---|---|
| `/VERYSILENT` fresh install | exit 0; add-in, CLSID, startup key, client registration off unless selected |
| SOLIDWORKS normal start | add-in loads by itself from Program Files; MCP bridge connects (70 tools) |
| Upgrade in place with SOLIDWORKS open (`/VERYSILENT /CLOSESOLIDWORKS`) | SOLIDWORKS closed politely, exit 0, one Apps entry, loads after restart |
| Silent uninstall | no Program Files folder, no HKLM/HKCU keys, no CLSID/ProgId, no user data, no Apps entry, MCP registrations removed |
| Silent uninstall with SOLIDWORKS running | failed before the fix (`WizardSilent` called during uninstall); fixed, not re-run |
| `/S` | falls back to the normal wizard (re-launch refused); open |

## Live acceptance (needs an API key with credits)

1. Run the installer on a clean machine/user. Check `install-diagnostics.txt` lists the SOLIDWORKS versions.
2. Start SOLIDWORKS: the ChatWorks tab shows the sign-in screen.
3. Choose an API provider and paste the key. Wrong key → "That key was rejected". Good key → the empty chat with suggestions.
4. Send: "make a 100x60x20 plate with a 10 mm centre hole and 3 mm corner fillets".
   Expect: one live line naming the current step (click it for all steps), a capture shown inline, a summary; model has Boss-Extrude, Cut-Extrude, Fillet;
   get_model_info volume ≈ 118 274.7 mm³.
5. Click "Undo changes" → the turn's features disappear in one step; Ctrl+Y in SOLIDWORKS restores.
6. Select the top face, check the "Selected face" chip appears by itself, ask "what is selected?" → it describes a planar face, normal +Z, 6000 mm².
7. "create a 3-view drawing" → asks where to save if the part is unsaved, then an A3 drawing with aligned views.
8. Ask ChatWorks to delete a feature → confirmation card; "Don't allow" leaves the model unchanged.
9. Press Stop mid-reply → streaming stops, partial text kept. Pull the network cable → offline error with Retry.
10. Chats panel (Ctrl+K): search, rename, delete; model menu: model, Effort; Settings: Dark SOLIDWORKS on and off (the viewport background goes dark, then back to what it was; sketch lines are light in a part and unchanged in a drawing; the Task Pane title bar goes dark; New Document, Modify - also while typing - Options with every control visible in Document Properties, and the save prompt go dark), theme follows SOLIDWORKS light/dark.
11. Resize the Task Pane to ~320 px: no horizontal scrolling.
12. MCP (no API key): open a new Claude Code session, `/mcp` shows `solidworks-addin` connected; ask it to build the
    plate. The pane stays on your chat and shows none of it.
13. ChatGPT plan (no API key): ChatGPT plan > Continue with ChatGPT. After the browser step the pane shows the
    account and a one-time notice. Build the plate, then delete a feature and check the confirmation card. Sign out.
14. Claude Code (no API key): Claude Code > Connect. Build the plate, press Stop during a tool, then undo the turn.
    With two SOLIDWORKS windows open, edits must land in the window that has the chat. Disconnect; `claude auth status` is unchanged.
15. Uninstall → no files under Program Files, no `HKLM\SOFTWARE\SolidWorks\AddIns\{ABA6C017-…}`,
    no CLSID, no `%APPDATA%\ClaudeForSolidWorks` (if you chose to delete data).
