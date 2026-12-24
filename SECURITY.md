# Security policy

## Reporting
Please report vulnerabilities privately via GitHub's "Report a vulnerability" (Security tab) rather than a public issue.

## Threat model
- The add-in and its MCP server can **modify, overwrite and delete CAD files** in the user's running SOLIDWORKS. Anything that can talk to the MCP server (Claude Code, Claude Desktop, any local process running as the same user) gets that power.
- The bridge is a per-user named pipe (`\\.\pipe\ClaudeForSolidWorks.Tools`) restricted to the current user. It can be turned off in Settings ("Allow local MCP clients").
- The generic `invoke_api` tool (late-bound SOLIDWORKS API call) is **off by default**, and every call needs explicit user confirmation.
- Destructive tools ask for confirmation in the pane; saving or overwriting happens only on request.
- Built-in chat stores separate keys with Windows DPAPI (current user). The selected provider receives its own key at api.openai.com, api.anthropic.com, generativelanguage.googleapis.com or openrouter.ai. Redirects are disabled.
- **ChatGPT plan** uses OAuth with PKCE, `state` and `nonce`, a loopback callback on 127.0.0.1, and a verified ID token. Tokens are stored with DPAPI, sent only to OpenAI, and redacted from logs.
- **Claude Code** runs as a child process with no built-in tools, no other MCP servers and no user or project settings. Its SOLIDWORKS calls use a randomly named, per-turn pipe restricted to the current user, and pass the same validation and confirmation as other providers. ChatWorks never handles Claude credentials.
- Prompt injection: text inside opened documents (notes, properties, file names) is untrusted data and could try to steer the model. Review tool actions on files you did not author.
- The installer is **unsigned** for now; Windows SmartScreen will warn. Verify the SHA-256 published with each release.
