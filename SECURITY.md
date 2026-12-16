# Security policy

## Security model

AgentTerminal is a local arbitrary command runner. It does not sandbox commands or
reduce the current user's permissions. Its purpose is visibility and agent integration,
not isolation.

- The control channel is a Windows named pipe restricted to the current user.
- The MCP server uses local stdio and does not listen on a network port.
- No credentials are required, stored, or transmitted by AgentTerminal.
- Direct execution avoids a command shell; PowerShell, CMD, WSL, and Conda profile
  commands intentionally interpret shell code.
- MCP clients and function-tool hosts are responsible for user approval and policy.
- Commands typed at the visible human prompt execute with the same current-user
  permissions as agent-submitted commands; the prompt is not a sandbox.

Only connect trusted local clients. Do not place an unauthenticated HTTP, WebSocket,
RPC, or public network bridge in front of AgentTerminal.

## Chat boundary

The bridge uses a separate current-user pipe and keeps its transcript in memory.
Each role belongs to the first MCP connection to claim it. Role names are labels,
not provider authentication. Use trusted local clients. Any process with the same
Windows account is inside this trust boundary. A shared MCP process also shares
its role. The bridge never executes message text or grants approvals. Treat replies
as untrusted input. Host applications may log tool calls and transcripts.

The message and time limits govern a single room. They cannot limit independent
model activity or other processes started by a caller with shell access. Use
`mcp --chat-only` to keep shell commands off that MCP connection.

## Supported versions

Security fixes are applied to the latest commit on the `main` branch while the project
is in early development. Tagged release support will be documented when releases begin.

## Reporting a vulnerability

Please report vulnerabilities privately using
[GitHub Security Advisories](https://github.com/goyanx/agentterminal/security/advisories/new).
Do not open a public issue containing exploit details, credentials, private logs, or
personal data.

Include:

- A concise description of the issue and impact
- The affected commit or version
- Reproduction steps using non-sensitive sample data
- Any suggested mitigation

## Integration guidance

Integrators should:

- Require confirmation for consequential commands.
- Prefer direct execution with an argument array over shell strings.
- Treat model-generated commands as untrusted input.
- Keep the MCP server on stdio rather than exposing it over a network.
- Avoid placing secrets in commands, arguments, output, screenshots, or logs.
- Apply bounded timeouts at the agent-host layer.
- Start commands that may exceed a tool-call timeout as supervised background jobs;
  inspect and stop them with the job tool rather than abandoning a foreground call.
