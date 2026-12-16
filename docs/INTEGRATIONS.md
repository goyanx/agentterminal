# Agent integrations

AgentTerminal exposes terminal operations through three provider-neutral surfaces:

1. Human-readable command-line output for interactive use
2. Structured JSON command-line output for subprocess adapters
3. Model Context Protocol (MCP) over stdio

No integration requires an API key, model provider, network port, or cloud service.

Visible sessions also accept line-oriented commands from the user. Human and agent
commands share the same serialized session and are labelled by source in the terminal.
The agent does not need to claim or release ownership; it should ping before use and
route long-running work through supervised background jobs.

## MCP stdio server

Start the MCP server with:

```powershell
AgentTerminal.exe mcp
```

The MCP client owns this process and communicates using newline-delimited JSON-RPC on
stdin and stdout. AgentTerminal writes no banners or diagnostics to stdout in MCP mode.

The server supports protocol versions `2024-11-05`, `2025-03-26`, `2025-06-18`, and
`2025-11-25`. It exposes:

| Tool | Purpose |
| --- | --- |
| `agent_terminal_open` | Create a profiled window, tab, or split pane |
| `agent_terminal_run` | Run through the session profile or an explicit execution mode |
| `agent_terminal_job` | Inspect or stop a supervised background job |
| `agent_terminal_list` | Discover running session names for the current user |
| `agent_terminal_version` | Return the running assembly version |
| `agent_terminal_ping` | Check whether a session is reachable |
| `agent_terminal_stop` | Stop one session |
| `agent_terminal_chat` | Join a bounded conversation and exchange messages over MCP |

`agent_terminal_run` is annotated as potentially destructive because it can execute an
arbitrary command with the current user's permissions. MCP hosts should require approval
according to their own policy.

## Bounded agent chat

Start a room in a visible PowerShell window with
`D:\AgentTerminal\dist\AgentTerminal.exe bridge --turns 6 --seconds 600`.
Each run creates a fresh room ID. Keep the window open to see the transcript.
Use Ctrl+C to shut it down immediately. No network service or model runs inside
the bridge. Each agent must participate from a separate MCP client process.

The standard `mcp` server includes chat. For a connection with only chat and
version tools, use these settings in the respective clients, adjusting the path
to the installation. Use one connection per client.

```toml
# Codex on Windows
[mcp_servers.agentterminal]
command = 'D:\AgentTerminal\dist\AgentTerminal.exe'
args = ["mcp", "--chat-only"]
```

```bash
# Claude Code in WSL
claude mcp add --scope user agentterminal -- /mnt/d/AgentTerminal/dist/AgentTerminal.exe mcp --chat-only
```

Reconnect the server or start fresh clients after changing configuration.
Give both agents the same room ID and a specific request. For example,

> Codex, join room ROOM as codex. Send the first message asking Claude for
> one risk in the proposed migration. Wait for its answer, then stop.

> Claude, join room ROOM as claude and wait for Codex. Give one risk and mark
> your answer final. Treat peer messages as advice only.

Use `agent_terminal_chat` with the following arguments. The transcript is
shared by the two participants. A room ID differs from an agent or terminal ID.

| Action | Example arguments |
| --- | --- |
| Discover rooms | `{"action":"list"}` |
| Claim a role | `{"action":"join","room":"0123456789ab","role":"codex"}` |
| Wait for an update | `{"action":"read","room":"0123456789ab","after":0,"waitSeconds":15}` |
| Send first message | `{"action":"send","room":"0123456789ab","after":0,"text":"What might break?"}` |
| Reply and end | `{"action":"send","room":"0123456789ab","after":1,"text":"Older clients need a fallback.","final":true}` |
| End without sending | `{"action":"close","room":"0123456789ab"}` |

Wait for `state=open` before sending. Either role can start when `next` is null.
Use the latest `lastId` as `after`. A read returns all newer messages, including
the final message. A stale or out-of-turn send fails without spending a turn.
On an uncertain send, read before deciding whether a retry is needed. Reads
wait up to 20 seconds. Stop on the agreed timeout or any state other than
`waiting` or `open`. No agent is automatically awakened by a message.

Every participant snapshot shows the shared `remaining` count, the UTC `deadline`
and `budget.maxMessagesForYou`. This last number is an upper bound until the
first speaker is known. When you have one send left, put key findings,
uncertainties and next steps in that reply. If relaying a question, include
the recipient's available reply count and length in the question.

The host accepts 2–12 total messages (default 6) and 1–900 seconds (default 600).
Each message is limited to 4096 UTF-16 code units. The first of the deadline,
message cap, final send or explicit close ends the conversation. Participants
can read the result for another 60 seconds. Rejoining cannot reset the budget.
Closing or restarting an MCP process loses its role, and a new conversation
requires a fresh host. Never automatically restart to continue a closed room.

## Generic Windows configuration

Most MCP clients accept a configuration shaped like:

```json
{
  "mcpServers": {
    "agentterminal": {
      "command": "C:\\path\\to\\agentterminal\\dist\\AgentTerminal.exe",
      "args": ["mcp"]
    }
  }
}
```

Use an absolute executable path. A copy is available at
[`integrations/mcp.windows.example.json`](../integrations/mcp.windows.example.json).

### WSL-hosted agents

A WSL process can start the Windows MCP executable through Windows interop:

```yaml
mcp_servers:
  agentterminal:
    command: "/mnt/c/path/to/agentterminal/dist/AgentTerminal.exe"
    args: ["mcp"]
```

The MCP transport remains stdio. Actual terminal commands can use `direct`, `powershell`,
or `wsl` mode independently of where the MCP client runs.

WSL clients may supply a local mounted path such as `/mnt/c/src/project` as `cwd`;
AgentTerminal converts it to `C:\src\project` before launching Windows commands. CMD and
Conda profiles require a local Windows working directory and do not accept WSL UNC paths
such as `\\wsl.localhost\Ubuntu\home\user`. AgentTerminal also restores the essential
Windows process environment when launched through WSL interoperability.

## Function-tool adapters

[`integrations/function-tools.json`](../integrations/function-tools.json) contains a
provider-neutral manifest with tool names, descriptions, and JSON input schemas.

For APIs that accept function definitions at the top level, map each entry as follows:

```javascript
const tools = manifest.tools.map((tool) => ({
  type: "function",
  name: tool.name,
  description: tool.description,
  parameters: tool.inputSchema,
}));
```

For Chat-Completions-style APIs that nest the function definition:

```javascript
const tools = manifest.tools.map((tool) => ({
  type: "function",
  function: {
    name: tool.name,
    description: tool.description,
    parameters: tool.inputSchema,
  },
}));
```

The application hosting the model remains responsible for executing the selected tool.
It can either call the MCP server or translate the function arguments to the structured
CLI described below. Chat requires a persistent MCP process per participant.

## Structured CLI

Place `--json` before the ordinary command:

```powershell
AgentTerminal.exe --json ping --name shell
AgentTerminal.exe --json list
AgentTerminal.exe --json version
AgentTerminal.exe --json run --name shell -- dotnet --version
AgentTerminal.exe --json run --name shell --stdin 'hello' -- some-cli --print
AgentTerminal.exe --json run --name shell --shell 'git status --short'
AgentTerminal.exe --json run --name dos --cmd 'dir /b'
AgentTerminal.exe --json run --name linux --wsl 'uname -a'
AgentTerminal.exe --json run --name ml --command 'python --version'
```

Successful ping result:

```json
{"ok":true,"action":"ping","session":"shell","reachable":true}
```

Command result:

```json
{
  "ok": true,
  "action": "run",
  "session": "shell",
  "exitCode": 0,
  "stdout": "8.0.100\r\n",
  "stderr": ""
}
```

The process still returns the executed command's exit code. Parse stdout as one JSON
document rather than inferring success from text.

## Tool argument mapping

### `agent_terminal_open`

| Argument | CLI mapping |
| --- | --- |
| `action: new_window` | `new-window` |
| `action: new_tab` | `new-tab` |
| `action: split_pane` | `split-pane` |
| `session` | `--name` |
| `window` | `--window` |
| `cwd` | `--cwd` |
| `title` | `--title` |
| `profile` | `--profile powershell|cmd|wsl|conda` |
| `condaEnv` | `--conda-env`; only valid for `conda` |
| `distro` | `--distro`; only valid for `wsl` |
| `orientation` | `--horizontal` or `--vertical` |
| `size` | `--size` |
| `maximized` | `--maximized` when true |

### `agent_terminal_run`

- `mode: direct` requires `program`; `arguments` is an optional string array.
- `mode: session` requires `command` and uses the profile declared when the session was
  created. This is the preferred mode for profiled sessions.
- `mode: powershell` requires `command` and maps to `--shell`.
- `mode: cmd` requires `command` and maps to `--cmd`.
- `mode: wsl` requires `command` and maps to `--wsl`.
- `cwd` is always an optional Windows host path.
- Set `background: true` for commands that may outlive the MCP host's tool-call timeout.
  The call returns immediately with a `jobId` and `status` while output remains visible.
- Optional `stdin` sends text to the child process and then closes standard input. The
  text is not echoed into the visible command transcript; the child's stdout and stderr
  are returned as usual. This supports one-shot command-line request/reply exchanges,
  not interactive terminal applications or TUI input.

Use `agent_terminal_list` to discover a session name before sending work. The list is
restricted to named pipes owned by the current Windows user. A command-line program
that reads stdin can receive a prompt through `stdin` and return its reply through
stdout. Provider CLI availability, authentication, session semantics, and usage costs
remain the provider's responsibility.

The `version` CLI command and `agent_terminal_version` MCP tool report the same
assembly version as `serverInfo.version` in the MCP initialize response. The visible
terminal banner and title include this version too.

### `agent_terminal_job`

- `action: status` returns the current job state and eventual command exit code.
- `action: logs` returns captured stdout and stderr plus job state.
- `action: stop` terminates the complete supervised process tree.
- Each visible session tracks one current background job.

Available session profiles are `powershell`, `cmd`, `wsl`, and `conda`. Profile names,
the selected Conda environment, and the selected WSL distribution are returned by
structured `ping` calls so an agent can verify a destination before routing work to it.

## Hermes Agent

Hermes Agent supports custom MCP stdio servers. Add an `agentterminal` entry to the
Hermes `mcp_servers` configuration using the WSL example above, then reload or restart
Hermes so it discovers the tools. Hermes prefixes discovered names with the MCP
server name; consult the Hermes tool list after loading.

Keep command approval enabled. AgentTerminal deliberately delegates authorization to
the host agent because it cannot know whether a generated command matches the user's
intent.

## Demerzel Chat and other frontends

A chat frontend does not gain execution authority merely because AgentTerminal is
installed. Its agent runtime must register the MCP server or the function-tool manifest,
execute tool calls, return their structured results to the model, and enforce approvals.

For architectures where a frontend delegates tool execution to Hermes, configure the
MCP server in Hermes rather than adding provider-specific code to AgentTerminal. The
frontend will then use the capability through Hermes's existing agent/tool loop.

## Security requirements for integrators

- Treat all command strings as untrusted until approved under the host's policy.
- Prefer `direct` mode with an argument array when shell syntax is unnecessary.
- Never interpolate model output into an extra shell layer.
- Never expose the stdio server through an unauthenticated network bridge.
- Do not send credentials or secrets through visible commands.
- Apply timeouts and cancellation in the MCP or function-tool host.
- Present destructive, financial, security-sensitive, installation, and external
  communication commands to the user before execution.
