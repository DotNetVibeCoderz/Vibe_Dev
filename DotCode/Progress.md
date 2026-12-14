# DotCode — Progress / Progres

*Last updated: 2026-12-14 · v0.9.1 released (includes v0.5–v0.9.1)* — Legend: ✅ done · 🟡 partial · ⏳ planned

> 🇮🇩 Dokumen ini melacak progres implementasi terhadap requirement ([requirements.md](requirements.md)) dan desain ([solution-design.md](solution-design.md)). Rencana ke depan ada di [PLAN.md](PLAN.md).

## Requirements checklist (requirements.md)

| Requirement | Status | Evidence |
|---|---|---|
| Built with .NET 10 | ✅ | `global.json` (SDK 10.0.401), C# 14, all projects `net10.0` |
| Best practice, performance, memory efficiency | ✅ | NativeAOT single binary (~14 MB), source-generated JSON, `Utf8JsonWriter` request building, pooled `HttpClient`, streaming parsers, bounded diff memory, parallel read-only tools, zero AOT/trim warnings |
| Complete bilingual documentation (EN + ID) | ✅ | `README.md` / `README.id.md`, `docs/en/*` and `docs/id/*` (11 pages each) |
| Screenshots in README and docs | ✅ | `docs/images/*.png`, captured from real sessions with `tools/DotCode.TermCapture` |
| Credit "Gravicode Studios, led by Kang Fadhil" in docs and app | ✅ | Welcome banner, `--version`, `/about`, `/help`, `doctor`, server `initialize`, package metadata, READMEs |
| PLAN.md and Progress.md | ✅ | This file and [PLAN.md](PLAN.md) |
| Tested by building apps, documents, scripts, with MCP, skills, plugins | ✅ | .NET console app, landing page (HTML/CSS/JS), Python & PowerShell scripts, CSV insights Markdown report (skill), notes MCP server, marketplace plugin command — see screenshots |
| Tested with real LLMs | ✅ | Azure OpenAI gpt-5-mini (Responses API), DeepSeek V4 Flash (Chat), DeepSeek via Anthropic Messages endpoint; all four SDK samples |
| UI/UX closely matching Claude Code incl. animations/loading, with selectable themes (colors, font) | ✅ | Spinner with shimmer + blinking tool dots, same layout/dialogs/shortcuts; 15 themes, custom JSON themes, glyph sets for fonts (unicode/ascii/nerd), accent, spinner & input styles, reduced motion |
| Publish to NuGet, PyPI, npm | ✅ | NuGet: `DotCode.Cli` (dotnet tool), `DotCode.Sdk`, `DotCode.Engine`, `DotCode.Providers`, `DotCode.Protocol`, `DotCode.Tui`, `DotCode.Abstractions` 0.1.0–0.4.0 via GitHub Actions (tags `dotcode-v0.1.0` … `dotcode-v0.4.0`; secret `NUGET_API_KEY`) · npm `dotcode-sdk@0.2.0` · PyPI `dotcode-sdk 0.2.0` · crates.io `dotcode-sdk 0.2.0` · Go `sdk/go/v0.2.0` · JitPack `dotcode-java-v0.2.0` · GitHub Releases v0.2.0–v0.4.0 (adds the VS Code `.vsix`) with 6 NativeAOT platforms, SHA256SUMS, SBOM, attestations, installers (live install + `dotcode update` verified) |
| `--dangerously-skip-permissions` | ✅ | Plus `--allow-dangerously-skip-permissions`, managed `disableBypassPermissionsMode` |
| Go SDK (added request) | ✅ | `sdk/go` + conformance tests + `samples/sdk/go` |
| Java SDK (added request) | ✅ | `sdk/java` (zero-dependency, JDK 17+) + conformance tests + `samples/sdk/java` |
| Go & Java package publishing | ✅ / 🟡 | Go: tag `DotCode/sdk/go/v0.1.0` on proxy.golang.org · Java: JitPack `com.github.DotNetVibeCoderz:Vibe_Dev:dotcode-java-v0.1.2`; Maven Central (`com.gravicode:dotcode-sdk`) ready (signed bundle validated, CI job + secrets) but waiting for namespace verification in the Central Portal |
| Cool NuGet icon (added request) | ✅ | `assets/icon.svg` / `icon.png`, packed into every NuGet package |
| Rotating spinner verb, elapsed time, live tokens (added request) | ✅ | Verb changes every ~15 s and per model call; `(16m 50s · ↓ 66.4k tokens · esc to interrupt)`; `docs/images/spinner.png` |

## Components

| Area | Status | Notes |
|---|---|---|
| Abstractions (messages, events, capabilities) | ✅ | Polymorphic, source-generated |
| Anthropic adapter | ✅ | Cache breakpoints, thinking signatures, count_tokens; verified live via DeepSeek's Anthropic endpoint |
| OpenAI Responses / Chat, Azure | ✅ | Verified live on Azure |
| DeepSeek | ✅ | `reasoning_content` round-trip within tool loops; verified live |
| Gemini | ✅ | Contract-tested (no live key available) |
| Amazon Bedrock (Claude) | ✅ | SigV4 (checked against the official AWS test vector) or Bedrock API key; env / `~/.aws` profiles / credential_process / AWS CLI SSO; AWS event-stream decoding with CRC checks; `CLAUDE_CODE_USE_BEDROCK`. Contract-tested + AOT smoke against a local fake endpoint; no live AWS account available |
| Google Vertex AI (Claude, Gemini) | ✅ | ADC: access token, service-account RS256 JWT, authorized-user refresh, metadata server, gcloud; `CLAUDE_CODE_USE_VERTEX`. Contract-tested + AOT smoke; no live GCP account available |
| Azure OpenAI with Entra ID | ✅ | `auth: entra`: client secret, workload identity, managed identity, Azure CLI; token cache. Contract-tested; no live Entra tenant available |
| Ollama | ✅ | Contract-tested (no local Ollama during testing) |
| OpenAI-compatible quirk profiles | ✅ | 10 built-in profiles |
| Text tool protocol fallback | ✅ | Contract-tested |
| Retry/backoff, fallback chains, cost tracking | ✅ | |
| Agent loop, parallel tools, interrupts | ✅ | |
| Built-in tools (32) | ✅ | Read, Write, Edit, NotebookEdit, Glob, Grep, LSP, Bash, PowerShell, BashOutput, KillShell, Monitor, TaskOutput, TaskStop, SendMessage, ListAgents, CronCreate/CronList/CronDelete, ScheduleWakeup, WebFetch, WebSearch, TodoWrite or TaskCreate/TaskUpdate/TaskList/TaskGet, ToolSearch, Agent, Skill, AskUserQuestion, ExitPlanMode (+ MCP resource tools) |
| Permission engine & modes | ✅ | Claude Code rule syntax, compound command analysis |
| Auto mode (classifier) | ✅ | `--permission-mode auto`, fail-safe (unclear → ask), prompt-injection hint, cached verdicts, cost tracked; verified live: curl\|bash → deny, force push → ask, python one-liner → allow |
| Audit log (hash chain, redaction, `dotcode audit verify`) | ✅ | Opt-in `audit` setting; records tool calls with permission decision source, turn ends, optional prompts |
| OpenTelemetry (OTLP/HTTP JSON) | ✅ | Built-in AOT-safe exporter; `dotcode.turn` → `chat` → `execute_tool` spans, token/cost/tool/latency metrics; `OTEL_*` env vars |
| Settings hierarchy (user/project/local/CLI/managed) | ✅ | `.claude/` compat |
| Memory files & `@` imports | ✅ | |
| Sessions, resume, fork, export | ✅ | |
| Checkpoints & rewind | ✅ | |
| Auto/manual compaction | ✅ | |
| Hooks | ✅ | Claude Code JSON contract; event list in the v0.5 section below |
| Skills, commands, subagents, output styles | ✅ | |
| Plugins & marketplaces | ✅ | |
| MCP client (stdio, Streamable HTTP, legacy HTTP+SSE, tools/prompts/resources) | ✅ | `http` auto-falls back to SSE for 2024-11-05 servers; disconnects fail pending calls; verified against `@modelcontextprotocol/server-everything` in `sse` and `streamableHttp` modes |
| TUI | ✅ | Vim mode (`/vim`), Ctrl+R history search, Ctrl+O transcript viewer with search, bell/OSC 9/OSC 777 notifications, EN/ID UI strings (`tui.language`), `/btw`, `/copy`, `/diff`, `/rename`, `/release-notes`, clipboard image paste |
| Headless (text/json/stream-json, stream-json input) | ✅ | |
| JSON-RPC server (stdio, Content-Length, WebSocket + token) | ✅ | |
| SDKs: .NET, TypeScript, Python, Go, Java, Rust | ✅ | 0.2 API redesign after the GitHub Copilot SDK conventions: `createSession` / `send` (dispatch) / `sendAndWait` / typed `on(...)` events / `defineTool` / `approveAll`. Typed tool parameters instead of hand-written JSON schemas (TS schema builder or Zod 4, Python dataclass/TypedDict/pydantic, Go struct tags, Java records + `@ToolParam`, Rust `serde` + `schemars`, C# records + source-generated `JsonTypeInfo` — NativeAOT-safe), arguments validated before handlers run; typed events, permission decisions, built-in tool names, providers (BYOK) and MCP servers. Compile-time typo checks in tests (tsc `@ts-expect-error`, mypy). Published as 0.2.0 on npm, PyPI, crates.io, the Go proxy and JitPack; .NET in 0.4.0 |
| OpenRPC schema | ✅ | Code generation from schema ⏳ |
| Tests | ✅ | 161 xUnit + 3 TS (+ type test) + 3 Python (+ mypy typo test) + 4 Go + 4 Java + 4 Rust (+ 4 doc-tests) SDK tests, all passing |
| NativeAOT binaries & release pipeline | ✅ | win-x64, win-arm64, linux-x64, linux-arm64 (glibc 2.35+), osx-x64, osx-arm64 built on native runners (osx-x64 cross + Rosetta smoke test) and smoke-tested with a mock-model prompt; `.zip`/`.tar.gz`, SHA256SUMS, SPDX SBOM, provenance attestations; `build_binaries` dry run verified |
| Installers & updates | ✅ | `install.sh` (Linux/macOS/Git Bash), `install.ps1` (Windows): checksum-verified, per-user; tested against the real v0.1.0 release and a tampered fake release; `dotcode update` (verified self-update); Scoop manifest |
| Git worktrees | ✅ | `--worktree [name]` (auto-removed when unchanged), `dotcode worktree list\|remove\|prune`, subagent `isolation: worktree`, SDK/protocol `worktree` option in all 6 SDKs |
| Shell sandbox | ✅ | `sandbox` settings, `/sandbox`: bubblewrap (Linux) and Seatbelt (macOS) confine writes, hide credentials, optional network deny, auto-allow sandboxed commands; Windows Job Object containment + limits; tested for real on Linux, macOS (CI) and Windows |
| LSP tool | ✅ | 7 operations, built-in server defaults + `lsp.servers`, lazy start per workspace root, `<new-diagnostics>` after Edit/Write; verified with typescript-language-server and pyright (CI runs the TypeScript server) |
| VS Code extension | ✅ | `ide/vscode`: chat webview (streaming, tools, diffs, todos, cost), permission cards + diff editor preview, ask-about-selection, model/mode pickers, questions, plan review, terminal launcher; 4 integration tests in real VS Code (CI under xvfb); VSIX attached to releases; published on the VS Code Marketplace as `GravicodeStudios.dotcode-vscode` |
| Desktop app, JetBrains | ⏳ | See PLAN.md |

## v0.5 — Core parity (2026-11-28, unreleased)

Gap analysis against the public Claude Code changelog (up to 2.1.332); plan in [PLAN.md](PLAN.md#v05--core-parity-engine-every-surface-gets-it-for-free).

| Item | Status | Notes |
|---|---|---|
| Hook events | ✅ | 15 events in v0.5 (24 with v0.6): `PreToolUse`, `PermissionRequest`, `PermissionDenied`, `PostToolUse` (success only), `PostToolUseFailure`, `UserPromptSubmit`, `Stop`, `StopFailure`, `SubagentStart`, `SubagentStop`, `SessionStart`, `SessionEnd`, `Notification`, `PreCompact`, `PostCompact`; matchers for session source, compaction trigger, agent type, error code |
| `http` hooks | ✅ | JSON POST, 2xx body parsed like stdout; header `$VAR` expansion only for `allowedEnvVars` |
| `onFailure: "block"` | ✅ | Command and http hooks; start failure, timeout, exit ≠ 0/2, non-2xx |
| Hook output cap | ✅ | 50,000 chars per stream, rest drained (runaway hooks can't flood memory or context) |
| `permissions.denyInsteadOfPrompting` | ✅ | Deny + continue; runs `PermissionDenied` hooks |
| `permissions.blockWritesOutsideWorkingDirectories` | ✅ | Applies in every mode incl. bypass |
| Read `allow_large` | ✅ | Up to 16 MB, only when it fits in half the free context |
| Task tools | ✅ | `TaskCreate`/`TaskUpdate`/`TaskList`/`TaskGet`, ids never reused, `blockedBy` enforced, replayed on resume/rewind; opt-in `"taskTools": true` (TodoWrite stays the default: simpler for smaller models) |
| ToolSearch / deferred MCP tools | ✅ | Above `toolSearchThreshold` (40) MCP schemas are deferred; `select:` / keyword / `+required` queries; loaded set survives resume |
| Idle compaction | ✅ | TUI; needs `promptCacheTtl: "1h"` (new Anthropic `ttl` support) — with the 5-minute default it would only add a call |
| Subagent `effort`, `autoCompactWindow`, `subagentEffort` | ✅ | Agent tool input, agent frontmatter, setting |
| TUI `/btw`, `/copy`, `/diff`, `/rename` | ✅ | `/btw` runs alongside a turn, no tools, not saved; `/copy` = OS clipboard tool + OSC 52 |
| SDK built-in tool names | ✅ | Task* and ToolSearch added in all six SDKs |
| Image paste | ✅ | `Ctrl+V` / `Alt+V` → `[Image #n]` attachments (PowerShell on Windows, pngpaste/osascript on macOS, wl-paste/xclip on Linux) |
| `/release-notes` | ✅ | GitHub release bodies of the latest 3 versions |
| Idle compaction in `dotcode serve` | ✅ | 30 s watcher per session; a per-session turn gate keeps it from overlapping a turn |
| Permission prompt counter ("2 of 5") | — | Not applicable: DotCode serializes permission prompts, so they never stack |

Verified: 127 xUnit tests (20 new in `ParityTests` + 1 Anthropic TTL contract test), Go/TS/Python SDK tests, Rust/Java compile, NativeAOT win-x64 publish with zero AOT/trim warnings and a mock-model smoke run.

## v0.6 — Background work & automation (2026-11-28, in progress)

Plan in [PLAN.md](PLAN.md#v06--background-work--automation-closes-m5).

| Item | Status | Notes |
|---|---|---|
| Background notifications | ✅ | Per-session inbox; `<task-notification>` delivered with the next model call of a running turn (alongside tool results) or by a turn of its own when idle; `background.task` event on every surface and in all six SDKs |
| Background shells notify on exit | ✅ | Status, exit code, last 20 lines; killed/stopped shells stay silent |
| Background agents | ✅ | `Agent` `run_in_background` → `agent_N`; silent stream, report as notification; worktree isolation still applies |
| `SendMessage` | ✅ | To a running agent (its inbox) or a finished one (continues with its context) |
| `Monitor` tool | ✅ | Output lines batched each second (60 lines / 30 events per minute caps), exit notification, `timeout_ms`; Bash permission rules apply to it |
| `TaskOutput`, `TaskStop`, `/tasks` | ✅ | One id space for shells, agents, monitors; `/tasks stop <id>` also deletes scheduled prompts |
| `/loop`, `CronCreate`/`CronList`/`CronDelete`, `ScheduleWakeup` | ✅ | Fixed interval (≥ 1 min) or self-paced; 5-field cron in local time (Vixie day-of-month/day-of-week rule); fires only when idle, never queued twice, ≤ 50 jobs; TUI only |
| Headless and `serve` | ✅ | `-p` waits for background shells/agents (not monitors) and continues; `serve` runs notification turns for idle sessions |
| Move a running command to the background | ✅ | `Ctrl+B` in the TUI, `session.background` / `background()` in all six SDKs; foreground shells now run on the shell manager so they can be handed over |
| `ListAgents`, `SendMessage` between local sessions | ✅ | Live-session directory `~/.dotcode/live/` (`localMessaging`, default TUI only), file inbox polled every second, dead processes pruned; messages marked as coming from a peer, not the user |
| Unattended retry | ✅ | 429/529 after normal retries and fallbacks: keep waiting (Retry-After, 5 s–5 min per wait) up to `unattendedRetryMaxMinutes` (60); default on in `-p`/`serve`, off in the TUI |
| `/code-review` | ✅ | Engine built-in prompt (TUI, `-p`, SDKs): levels low/medium/high (0/2/4 parallel read-only subagents), PR#/branch/path targets, verification pass, `--fix`, `--comment`; `/init`, `/review`, `/security-review` moved to the engine too, so they now expand in `-p` as well |
| More hook events, `mcp_tool` hooks | ✅ | 24 events: + `InstructionsLoaded`, `CwdChanged`, `FileChanged`, `ConfigChange` (file watchers, debounced), `WorktreeCreate`/`WorktreeRemove`, `TaskCreated`/`TaskCompleted` (can refuse), `PreSkillShellCommand` (can skip); `mcp_tool` hook type calls a connected MCP server's tool |
| Workflows | ✅ | Moved to v0.7 and built there |

Verified: 161 xUnit tests (+18 in `BackgroundTests`, 7 in `HookEventTests`, 6 in `BuiltinPromptTests`, 3 in `UnattendedRetryTests`), all six SDKs' tests, NativeAOT win-x64 publish with zero warnings and a `-p` smoke run that waits for a background shell.

## v0.7 — MCP, plugins, observability (2026-11-28)

Plan in [PLAN.md](PLAN.md#v07--mcp-plugins-observability).

| Item | Status | Notes |
|---|---|---|
| Configuration diagnostics | ✅ | `ConfigDiagnostics` (engine): settings/extension load errors, unresolved main/agent models, permission rules that don't parse, name no tool (with "did you mean"), misplace `:*` or are in both allow and deny, hooks on unknown events, matchers that are invalid regex / name no tool / never match a closed value set / are ignored by the event, hooks missing command/url/server, mcp_tool hooks on unconfigured servers, agents listing unknown tools, agents and skills without a description, invalid `allowed-tools`. Shown by `dotcode doctor` (exit 1 on errors, plus the existing API round trip), `/doctor`, a count in `/status`, and a start-up warning in the TUI |
| `mcp add-json -`, `/mcp reconnect all` | ✅ | JSON from stdin, validated (needs `command` or `url`); reconnect disposes and reconnects every enabled server in parallel |
| MCP elicitation | ✅ | Client advertises `elicitation` (form + url). Forms become questions (enums as options, booleans Yes/No, optional fields can be left empty, typed values); URL mode shows only http(s) links and never opens them; declined without a user |
| MCP tasks | ✅ | `execution.taskSupport` + server `tasks` capability: `required` → always background, `optional` → `run_in_background` added to the schema (stripped before the call); `mcp_N` in the background registry, result as `<task-notification>` via `tasks/result`, `TaskStop` → `tasks/cancel`, TTL from the server timeout (default 1 h) |
| MCP skills | ✅ | `skill://<name>/SKILL.md` resources → skills `server:name` (Skill tool, slash commands, `/skills`); refreshed after (re)connect; file skills win |
| Plugin `engines`, dependencies, `userConfig` | ✅ | npm-style ranges (`^ ~ x || >= <`); install refuses an incompatible plugin (`--force`), installs missing `dependencies` from the same marketplace, notes missing `optionalDependencies`; `userConfig` stored per plugin (0600 on Unix), substituted as `${user_config.KEY}` in hooks, MCP configs and skills; a plugin missing required options isn't loaded |
| `plugin configure`, `plugin validate --strict` | ✅ | Configure prompts (sensitive input hidden) or takes `KEY=VALUE`; validate checks the manifest, ranges, dependency names, userConfig types, referenced paths and `${CLAUDE_PLUGIN_ROOT}` files, hook events, MCP entries, undeclared `${user_config.X}`, frontmatter; `--strict` adds unknown fields and fails on warnings |
| OpenTelemetry GenAI conventions | ✅ | `gen_ai.provider.name`, conversation id, request max tokens/temperature, response id/model, cache read/creation tokens; `invoke_agent` spans for subagents; `gen_ai.tool.type`; `gen_ai.client.token.usage` and `gen_ai.client.operation.duration` metrics |
| `tool_decision`, `safety_event` | ✅ | OTLP logs (`/v1/logs`) linked to the active span; decision source (config, mode, sandbox, hook, classifier, user…); safety kinds blocked_by_rule/hook/classifier and model_refusal |
| Cache write split | ✅ | `Usage.CacheWrite1hTokens` from Anthropic `cache_creation.ephemeral_1h_input_tokens`; `cache.ttl` attribute on `dotcode.tokens`; 1-hour writes priced at 1.6× the 5-minute price |
| Workflows | ✅ | `.dotcode/workflows/<name>.md` (user, project, plugin): one `## step` per section with a yaml options block (`agent`, `model`, `isolation`, `when`/`unless`/`when-step`, `retry`, `continue-on-error`, `save-as`), `$name`/`$1`/`$ARGUMENTS`, `{{steps.x}}`/`{{previous}}`; workflow-level `model`, `permission-mode` (never bypass/auto), `allowed-tools`. `WorkflowRunner` runs one turn per step (agent steps through the Agent tool), stops on failure, emits `workflow.step` (all six SDKs). `/workflow`, `/workflows`, `dotcode workflow list|validate|run`, `-p "/workflow …"`, serve/SDK prompts; load errors and unknown agents in `/doctor`. `-p` no longer prints the same error twice |

Verified (workflows): 211 xUnit tests (+13 `WorkflowTests`), all six SDKs' tests (Python also mypy --strict), NativeAOT win-x64 publish with zero warnings, AOT smoke runs of `workflow list|validate|run`, an unknown workflow (exit 1), and `stream-json` `workflow.step` events.

Verified: 198 xUnit tests (+4 `DiagnosticsTests`, 3 `ElicitationTests`, 17 `PluginSupportTests`, 4 new MCP SSE tests for elicitation/tasks/skills, telemetry tests for events, GenAI metrics and cache pricing, an Anthropic cache-split contract test), TypeScript SDK tests, NativeAOT win-x64 publish with zero warnings, and AOT smoke runs of `doctor` (reports a misspelled hook event and rule, exits 1), `plugin validate --strict` on the sample plugin, and `-p`.

## Real-LLM test log (2026-09-28)

| Scenario | Model | Result |
|---|---|---|
| Arithmetic (headless json) | azure:gpt-5-mini, deepseek:deepseek-v4-flash | ✅ |
| Write + run `fib.py` (tool loop) | Azure, DeepSeek, DeepSeek-via-Anthropic | ✅ |
| PowerShell script via AOT binary | DeepSeek | ✅ |
| .NET console app TodoCli (new/build/run, todo list) | Azure | ✅ `console-app-*.png` |
| Landing page from Indonesian prompt | DeepSeek | ✅ `web-app-*.png` (page renders) |
| CSV insights report via skill | DeepSeek | ✅ `skill-csv-report.png` |
| Notes MCP server (add/search) | Azure | ✅ `mcp-notes.png` |
| Plugin command from marketplace | Azure | ✅ `plugin-command.png` |
| Permission dialogs, plan mode | Azure | ✅ `permission-bash.png`, `plan-mode.png` |
| SDK samples (.NET in-proc, TS, Python, Go, Java) | Azure, DeepSeek | ✅ |

## Issues found and fixed during testing

- `-p` blocked forever on an idle stdin pipe → stdin is ignored after 1.5 s when a prompt argument exists.
- ConPTY child inherited redirected stdio → `STARTF_USESTDHANDLES` in the capture harness.
- Relative path rules stripped the dot of `.env`.
- Subcommand flags (`mcp add --scope`) were parsed as global options.
- Home directory's `~/.dotcode` was mistaken for a project root.
- Hooks that don't read stdin raised "pipe is being closed".
- Session list compared role case-sensitively ("(no prompt)" in Recent activity).
- ANSI themes leaked 16-color mode into other themes' previews.
- Long plans overflowed the plan dialog → height-capped, scrollable.

## v0.8 — SDK connect mode, network allowlist, TUI links (2026-11-28)

Plan in [PLAN.md](PLAN.md#v08--sdk-connect-mode-network-allowlist-tui-links).

| Item | Status | Notes |
|---|---|---|
| SDK connect mode | ✅ | `url` + `token` (TypeScript, Python, Rust), `URL`/`Token` (Go), `setUrl`/`setToken` (Java); .NET already had `ClientMode.Connect`. Stopping only closes the connection. Hand-written RFC 6455 clients in Python (asyncio), Go and Rust (incl. SHA-1/base64 for the handshake), the WHATWG `WebSocket` in Node 22+, `java.net.http.WebSocket` in Java, so no new dependencies. Each SDK's conformance suite starts `serve --port 0 --token`, checks that a wrong token is refused, and runs a turn |
| `serve --port 0` | ✅ | Picks a free port and prints the real one (it used to fall back to stdio) |
| `sandbox.allowedDomains` | ✅ | `NetworkProxy`: loopback proxy for `CONNECT` and absolute `http://`, refused before any connection is made; `example.com` / `*.example.com` / `*`; sandboxed shells get `HTTP(S)_PROXY`/`ALL_PROXY`/`NO_PROXY`; the Seatbelt profile blocks direct connections; a blocked host is named in the tool result; `/doctor` warns about lists that do nothing. Linux/Windows filter proxy-aware programs only |
| TUI file links | ✅ | OSC 8 links for existing files in tool headers (`Read(src/app.cs)`) and inline code (`src/app.cs:12`), cached lookups; truncation and wrapping close and reopen links; `tui.fileLinks` (default on, off for NO_COLOR/TERM=dumb) |
| `tui.maxProseWidth` | ✅ | Caps the wrap width of assistant prose |

Verified: 225 xUnit tests (+14: `SandboxTests` domain patterns/proxy/env, `DiagnosticsTests` allowlist checks, `TuiTests` links/wrapping/prose width, .NET connect mode), all six SDKs' tests including a new connect-mode test each (Python also mypy --strict; Rust also an RFC 6455 handshake vector), NativeAOT win-x64 publish with zero warnings, and AOT smoke runs of `serve --port 0` and a sandboxed `curl` (allowed host 200, blocked host 403 with the hint).

## v0.9 — Scheduler daemon, computer use, auto model, model registration (2026-12-09)

Plan in [PLAN.md](PLAN.md#v09--persistent-scheduler-computer-use-auto-model-model-registration).

| Item | Status | Notes |
|---|---|---|
| Scheduler daemon | ✅ | `DaemonHost` (lock, heartbeat, max 3 concurrent jobs, run-now requests, stop file, per-job logs kept 20), `ProcessJobRunner` (prompt jobs = `dotcode -p` children with model/permission mode/allowed tools; command jobs via the shell; timeout → exit 124), cron / every / daily / one-time schedules. `DaemonService`: Windows HKCU Run + `conhost --headless`, systemd user unit + `loginctl enable-linger` (crontab `@reboot` fallback), macOS LaunchAgent; `uninstall --purge` deletes jobs/state/logs. Health: healthy / degraded / stale / stopped / not-installed (`status --json`). `DaemonRemote` runs the same commands over `ssh` (BatchMode for the tool, OS detection, `--install-cli`). `Scheduler` tool for prompt-driven use |
| Computer use | ✅ | `BrowserController` over the DevTools protocol (own WebSocket client, persistent profile, reuse of a running DotCode browser, `cdpUrl` attach, launched detached so pipes don't hang), snapshot refs, `Input.dispatchMouseEvent`/`insertText`, JPEG screenshots in CSS px, dialogs, tabs. `Desktop`: Windows (Win32 via `LibraryImport`, per-monitor DPI, own PNG encoder, `SendInput` unicode, cloaked/owned windows filtered), macOS (CoreGraphics + `screencapture`), Linux X11 (`xdotool`, `import`/`grim`/`scrot`). Screenshot-space coordinates. Toggles `computerUse.enabled`, `computerUse.desktop`, `computerUse.browser.enabled` |
| `auto` model | ✅ | `TaskAnalyzer` (EN/ID cues, coding, vision, context, plan mode), `ModelProfiles` (settings → catalog → models.dev/OpenRouter cache → estimate), `AutoModelRouter` (cheapest qualifying, strategy, stickiness, vision/context filters); per-turn switch with `ModelChangedEvent` + notice; works for roles/subagents, TUI picker, `models.list` RPC, scheduler jobs |
| Model registration | ✅ | `ModelSpecExtractor` (JSON, label lines, `.env`, curl, SDK snippets, key prefixes, host table, local ports, headings → several providers, skips realtime/search sections), `ModelRegistration` (secret store, merge, headers, verification), `dotcode models add`, `RegisterModel` tool |

Verified: 269 xUnit tests (+44: `ModelAutoTests`, `DaemonAndComputerTests` incl. a fake CDP WebSocket server and PNG round-trip), NativeAOT win-x64 publish with zero IL warnings, AOT smoke run (desktop screenshot + window list, headless browser navigate/snapshot/click). Live checks with real providers: three providers extracted from one notes file and verified, `auto` picking a cheap model for simple prompts and a strong one for a hard refactor, a browser task and a Calculator desktop task end to end, daemon install/start/run-now/status/stop/uninstall on Windows. Not yet verified live: SSH remote, macOS/Linux desktop backends.

### v0.9.1 — Native installers (2026-12-14)

| Item | Status | Notes |
|---|---|---|
| Release installers | ✅ | `install/packaging/`: WiX v5 per-user `.msi` (win-x64/arm64; `%LOCALAPPDATA%\Programs\DotCode`, user PATH, Apps & Features, clean uninstall), `.pkg` (osx-arm64/x64, `/usr/local/bin`, restricted to the matching CPU), `.deb` + `.rpm` (linux-x64/arm64, `/usr/bin`). Built and install-tested in the `binaries` job, checksummed, attested and attached to the release. `dotcode update` points package-manager installs to the new package. Verified locally: MSI build, silent install, `dotcode --version`, uninstall cleanup. Not yet code-signed |
