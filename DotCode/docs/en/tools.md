# Built-in tools

> 🇮🇩 [Bahasa Indonesia](../id/tools.md)

| Tool | Purpose | Read-only | Needs permission (default mode) |
|---|---|---|---|
| `Read` | Read files with line numbers (offset/limit), images, PDFs, notebooks; `allow_large` reads past the 512 KB limit when it fits in the context | ✔ | outside working dirs / secret-looking files |
| `Write` | Create or overwrite a file (must Read existing files first) | | ✔ |
| `Edit` | Exact string replacement; `replace_all`; preserves CRLF and BOM | | ✔ |
| `NotebookEdit` | Replace/insert/delete Jupyter cells | | ✔ |
| `Glob` | Find files by pattern (`**/*.cs`, `{a,b}`), newest first | ✔ | |
| `Grep` | Regex search via ripgrep (managed fallback); content/files/count modes, context lines | ✔ | |
| `LSP` | Code intelligence from language servers: definition, implementation, references, hover, document/workspace symbols, diagnostics | ✔ | outside working dirs |
| `Bash` | Run bash (Git Bash on Windows); persistent working directory; timeouts; background runs | read-only commands only | ✔ |
| `PowerShell` | Run PowerShell (Windows PowerShell or pwsh) | read-only commands only | ✔ |
| `BashOutput`, `KillShell` | Read output of / stop background shells | ✔ | |
| `Monitor` | Run a long-lived command whose new output lines arrive as notifications (watchers, log tails, deploys) | read-only commands only | ✔ (Bash rules apply) |
| `TaskOutput`, `TaskStop` | Status/output of a background shell, agent or monitor; stop one | ✔ | |
| `SendMessage`, `ListAgents` | Message a background agent (a finished one continues with its context) or another DotCode session on this machine; list who can be messaged | ✔ | |
| `CronCreate`, `CronList`, `CronDelete`, `ScheduleWakeup` | Schedule prompts in this session (cron, self-paced `/loop`); interactive mode only | ✔ | |
| `Scheduler` | Persistent scheduler daemon (also on remote machines over SSH): install/uninstall, status, jobs — see [Scheduler daemon](scheduler.md) | status/list/logs | ✔ |
| `WebFetch` | Fetch a URL, convert HTML to markdown, answer a prompt with the fast model | ✔ | ✔ (per domain) |
| `WebSearch` | Web search (Tavily with `TAVILY_API_KEY`, DuckDuckGo fallback) | ✔ | ✔ |
| `Browser` | Operate a Chromium browser with a persistent login profile — see [Computer use](computer-use.md) | snapshot/screenshot/tabs | ✔ (per domain) |
| `Computer` | Screenshots, mouse and keyboard for any desktop application — see [Computer use](computer-use.md) | | ✔ |
| `RegisterModel` | Register a provider/model from free-form text, a file or a URL (key goes to the secret store) | dry run | ✔ |
| `TodoWrite` | Maintain the visible task list (default) | ✔ | |
| `TaskCreate`, `TaskUpdate`, `TaskList`, `TaskGet` | Structured task list with ids, owners and dependencies (`addBlockedBy`); replaces TodoWrite with `"taskTools": true` | ✔ | |
| `ToolSearch` | Load the schemas of deferred MCP tools on demand (see below) | ✔ | |
| `Agent` | Launch a subagent (general-purpose, Explore, Plan, custom) with its own context; `run_in_background` for parallel work | ✔ | |
| `Skill` | Load a skill's instructions | ✔ | |
| `AskUserQuestion` | Ask 1–4 multiple-choice questions | ✔ | |
| `ExitPlanMode` | Present a plan for approval (plan mode only) | ✔ | |
| `ListMcpResourcesTool`, `ReadMcpResourceTool` | MCP resources | ✔ | ✔ |
| `mcp__<server>__<tool>` | Tools from MCP servers | per server hint | ✔ |

## Execution model

- All tool calls in one model response are validated (JSON schema `required`, tool-specific checks), then run: **consecutive read-only, concurrency-safe calls run in parallel** (up to 10), others serially, results kept in order.
- Every call passes through `PreToolUse` hooks → the permission engine (and a dialog if needed) → execution → `PostToolUse` hooks.
- Errors are returned to the model as error tool results; the loop continues so the model can recover.
- Results over the tool's limit (30k chars for shells) are truncated head+tail and the full output is saved to a temp file the model can Read or Grep.
- The shell working directory persists across calls (and is shared with subagents). Environment: `DOTCODE=1`, `GIT_TERMINAL_PROMPT=0`, pagers disabled. Timeout default 2 min, max 10 min; the whole process tree is killed on timeout or `Esc`.
- `run_in_background` starts servers/watchers; you are notified when they exit (see below). Read their output with `BashOutput`/`TaskOutput`, stop them with `KillShell`/`TaskStop` or `/tasks stop <id>`.

## LSP (language servers)

The `LSP` tool gives the model precise, semantic answers instead of text search:

| Operation | Input | Answer |
|---|---|---|
| `goToDefinition`, `goToImplementation` | `file_path`, `line`, `character` (1-based) | `path:line:col` plus the source line |
| `findReferences` | same | every usage across the workspace, grouped count by file |
| `hover` | same | type signature and documentation |
| `documentSymbol` | `file_path` | outline (classes, methods, fields…) with line numbers |
| `workspaceSymbol` | `file_path` (any file of the language), `query` | matching symbols in the project |
| `diagnostics` | `file_path` | compiler / type-checker errors and warnings |

**Servers.** DotCode picks the server by file extension and starts it on first use (one per server and workspace root; the root is the nearest folder with a marker such as `tsconfig.json`, `pyproject.toml`, `go.mod`, `Cargo.toml` or `*.csproj`). Built-in defaults are used when their executable is on `PATH` or in the project's `node_modules/.bin`:

| Name | Command | Files | Install |
|---|---|---|---|
| typescript | `typescript-language-server --stdio` | .ts .tsx .js .jsx .mjs .cjs | `npm i -g typescript typescript-language-server` (TypeScript 5.x: TypeScript 7's native compiler no longer ships `tsserver`) |
| python | `pyright-langserver --stdio` | .py .pyi | `npm i -g pyright` |
| go | `gopls` | .go | `go install golang.org/x/tools/gopls@latest` |
| rust | `rust-analyzer` | .rs | `rustup component add rust-analyzer` |
| csharp | `csharp-ls` | .cs | `dotnet tool install -g csharp-ls` |
| cpp | `clangd` | .c .h .cc .cpp .hpp | LLVM clangd |
| java | `jdtls` | .java | Eclipse JDT LS |

`dotcode doctor` lists which are found. Add or override servers in settings:

```jsonc
"lsp": {
  "enabled": true,                 // false removes the tool
  "diagnosticsAfterEdit": true,    // report new errors after Edit/Write
  "servers": {
    "python": { "command": "pylsp", "args": [] },                         // replace a built-in
    "cpp": { "disabled": true },
    "zig": { "command": "zls", "extensions": [".zig"], "rootMarkers": ["build.zig"] }
  }
}
```

**Errors after edits.** When a language server is already running for a file, `Edit` and `Write` send it the new content and append any errors it now reports (`<new-diagnostics>`), so the model fixes type errors immediately without running a build. A server is never started just for this.

Notes: the first request after start-up waits (up to 10 s) until the server has analyzed the file, because some servers answer with partial results while loading the project. A server that crashes is restarted on the next request. A command on `PATH` that cannot actually run (for example a rustup proxy without the component installed) shows as found in `doctor`, and the tool then reports the start-up error.

## Subagents

The `Agent` tool starts a child session with its own context window, system prompt, tool allowlist and model (role or explicit). It shares permissions, checkpoints and the UI; its progress is shown nested under the call, and only its final report returns to the main conversation. Built-in types: `general-purpose` (all tools), `Explore` (read-only, fast model), `Plan` (read-only, planner model). Define your own in `.dotcode/agents/*.md` — see [Extensions](extensions.md#subagents).

## Background work and notifications

Work that outlives the tool call reports back on its own, so the model doesn't have to poll:

| Started by | Id | Notifies when |
|---|---|---|
| `Bash`/`PowerShell` with `run_in_background` | `bash_N` | the command exits (status, exit code, last 20 output lines) |
| `Agent` with `run_in_background` | `agent_N` | the agent finishes (its full report) |
| MCP tools with task support | `mcp_N` | the server task finishes (its result) — see [MCP tasks](extensions.md#mcp-servers) |
| `Monitor` | `monitor_N` | each batch of new output lines (flushed every second, at most 60 lines per event and 30 events per minute), and when the command exits; `timeout_ms` stops it |

Notifications reach the model as `<task-notification>` blocks: with the next model call if a turn is running, otherwise the session starts a turn for them. In the TUI that happens when the prompt is idle and empty. `dotcode -p` waits for background shells and agents (not monitors) before it prints the result, with a `Waiting for N background tasks…` line on stderr. `dotcode serve` runs the turn right away and streams it as usual. Stopped tasks (`TaskStop`, `/tasks stop <id>`, `KillShell`) don't notify. Every state change is also a `background.task` event for the SDKs.

`Ctrl+B` while a shell command runs (or `session.background` / `background()` in the SDKs) moves it to the background: the turn continues and the command notifies when it ends.

**Other sessions.** Interactive sessions register in `~/.dotcode/live/` (`"localMessaging"`; off for `-p` and `serve` unless set). `ListAgents` shows the other live sessions by name (`/rename`) and id; `SendMessage(to="<name or id>")` drops a message in that session's inbox, and it arrives there as a `<message from="…">` marked as coming from a peer, not the user.

A background agent shares permissions with the main session but its stream is not shown. `SendMessage(to="agent_1")` queues a message for a running agent, or continues a finished one with its earlier context.

### Scheduled prompts

`/loop 5m <prompt>` runs a prompt now and then every 5 minutes (`s`, `m`, `h`, `d`; minimum 1 minute). `/loop <prompt>` without an interval is self-paced: the model calls `ScheduleWakeup` (60–3600 s) to decide when the next iteration runs, or `ScheduleWakeup(stop=true)` when it is done. `CronCreate` schedules a prompt on a 5-field cron expression in local time (`*/15 * * * *`, `0 9 * * 1-5`; `recurring: false` runs it once). Due prompts run only when the session is idle, are never queued twice, and live only while DotCode runs (up to 50 per session). Use `/loop` to list them, `/loop stop` to end a loop, and `/tasks` to see everything that is running.

## Deferred tools and ToolSearch

When more MCP tools are connected than `toolSearchThreshold` (default 40), their schemas are left out of the request: the system prompt lists only their names and the model calls `ToolSearch` (`"select:mcp__github__create_issue"` or keywords such as `"+slack send"`) to load the ones it needs. Loaded tools are sent from the next request on, stay loaded after a resume, and a deferred tool that is called directly is loaded as well. `0` always defers, `-1` turns it off (for models that handle large tool lists well, or that struggle with the extra step).

## Context management

DotCode tracks the tokens used by each request. When the conversation approaches the auto-compact threshold (85% of the usable window by default) it summarizes the history into a structured continuation message (requests, files, errors, pending tasks, next step, plus the todo list) and continues. `/compact [instructions]` does it on demand; `/context` shows the breakdown.

**Idle compaction.** With a one-hour prompt cache (`"promptCacheTtl": "1h"`, Anthropic / Bedrock / Vertex) a conversation of 100k+ tokens that sat idle for 55 minutes is compacted just before the cache expires, so the next message doesn't reprocess the whole history. Tune it with `idleCompactMinTokens` and `idleCompactAfterMinutes`, or turn it off with `"idleCompaction": false`. It runs in the TUI and in `dotcode serve` (checked every 30 s; never while a turn runs). With the default 5-minute cache it never runs (the cache is gone after any real pause, so it would only add a model call).
