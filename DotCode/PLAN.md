# DotCode — Development Plan / Rencana Pengembangan

*Gravicode Studios, led by Kang Fadhil.* Status of each item is tracked in [Progress.md](Progress.md); the full design is in [solution-design.md](solution-design.md).

> 🇮🇩 Rencana ini mengikuti fase M0–M7 dari dokumen desain. Status tiap butir dilacak di [Progress.md](Progress.md). Paket kerja v0.5–v0.7 di bawah disusun dari perbandingan dengan changelog publik Claude Code (hingga 2.1.332); fitur yang hanya relevan untuk layanan Anthropic (claude.ai login, apps gateway, self-hosted runner, Cowork, Design) sengaja tidak diambil.

*Last updated: 2026-12-09 · current release: v0.9.0*

## Milestones

| Phase | Scope | Status |
|---|---|---|
| **M0 — Foundations** | Solution skeleton, abstractions, NativeAOT pipeline, streaming HTTP, record/replay provider | ✅ Done |
| **M1 — Core MVP** | Agent loop, core tools, permissions & modes, JSONL sessions, compaction, `DOTCODE.md`, Anthropic + OpenAI + Ollama, headless `-p`, slash commands, hooks, MCP stdio | ✅ Done |
| **M2 — UX parity** | Full TUI (diffs, dialogs, todos, status line, `@`/`!`/`#`, themes, pickers), `/resume`, `/rewind`, checkpoints, plan mode, Gemini + DeepSeek + compat, `/context`, `/model`, vim mode, transcript viewer, Ctrl+R, EN/ID UI | ✅ Done |
| **M3 — Protocol & SDK** | `dotcode serve` (stdio + WebSocket), OpenRPC schema, SDKs for .NET, TypeScript, Python, Go, Java, Rust; host tools, permission callbacks, conformance tests | ✅ Done |
| **M4 — Extensibility** | Skills, subagents, plugins + marketplaces, output styles, MCP HTTP + legacy SSE, WebFetch/WebSearch, auto mode, git worktrees, OS sandbox, LSP tool | ✅ Done |
| **M5 — Automation & enterprise** | Managed settings, budgets, fallback chains, OpenTelemetry, audit log ✅ · background agents, `/loop`, scheduled tasks, workflows | 🟡 Partial (v0.6) |
| **M6 — Desktop & IDE** | VS Code extension (Marketplace) ✅ · Avalonia desktop app, JetBrains plugin, Open VSX | 🟡 Partial |
| **M7 — Optional** | Computer use (browser + desktop) ✅ (v0.9) · web/cloud runner, artifacts, voice, channels, agent teams | 🟡 Partial |

## v0.5 — Core parity (engine; every surface gets it for free)

| # | Item | Status |
|---|---|---|
| 1 | **Hooks**: new events `PostToolUseFailure`, `PermissionRequest`, `PermissionDenied`, `PostCompact`, `StopFailure`, `SubagentStart`; matcher values for `SessionStart`/`PreCompact`/`Notification`; `http` hook type (env-var allowlist for headers); `onFailure: "block"`; output capped at 50,000 chars | ✅ |
| 2 | **Permissions**: `permissions.denyInsteadOfPrompting`, `permissions.blockWritesOutsideWorkingDirectories` | ✅ |
| 3 | **Read** `allow_large` | ✅ |
| 4 | **Task tools** `TaskCreate` / `TaskUpdate` / `TaskList` / `TaskGet` (ids, owners, `blockedBy`), opt-in; TodoWrite stays the default | ✅ |
| 5 | **ToolSearch / deferred tools**: MCP tool schemas loaded on demand when many tools are connected | ✅ |
| 6 | **Idle compaction**: compact a large conversation before the provider's prompt cache expires (`idleCompaction`, needs `promptCacheTtl: "1h"`) | ✅ |
| 7 | **Subagents**: `effort` on the Agent tool, `autoCompactWindow` in agent frontmatter | ✅ |
| 8 | **TUI**: `/rename`, `/copy`, `/btw`, `/diff`, `/release-notes`, image paste | ✅ |

## v0.6 — Background work & automation (closes M5)

| # | Item | Status |
|---|---|---|
| 1 | Background agents and bash with completion notifications, `/tasks`, `SendMessage`, `TaskOutput`/`TaskStop` | ✅ |
| 2 | `Monitor` tool (stream events from a background process) | ✅ |
| 3 | `/loop` (fixed interval and self-paced) and session-scoped scheduled prompts (`CronCreate`/`CronList`/`CronDelete`, `ScheduleWakeup`) | ✅ |
| 4 | Move a running shell command to the background (`Ctrl+B`, `session.background`); `ListAgents` / messages between local sessions | ✅ |
| 5 | Unattended retry (bounded waits on 429/529), built-in `/code-review` | ✅ · workflows → v0.7 |
| 6 | More hook events (below) and the `mcp_tool` hook type | ✅ |

More hook events: `ConfigChange`, `CwdChanged`, `FileChanged`, `InstructionsLoaded`, `WorktreeCreate`/`WorktreeRemove`, `TaskCreated`/`TaskCompleted`, `PreSkillShellCommand`; `mcp_tool` hook type.

## v0.7 — MCP, plugins, observability

| # | Item | Status |
|---|---|---|
| 1 | MCP: elicitation (forms + 2025-11-25 URL mode), MCP tasks run in the background, skills exposed by MCP servers (`server:skill`), `dotcode mcp add-json <name> -` (stdin), `/mcp reconnect all` | ✅ |
| 2 | Plugins: `engines.dotcode` version range, `dependencies`/`optionalDependencies`, `userConfig` + `dotcode plugin configure`, `dotcode plugin validate --strict` | ✅ |
| 3 | OpenTelemetry: GenAI semantic-convention attributes and metrics, `safety_event` and `tool_decision` events (OTLP logs), cache write split (5m/1h) | ✅ |
| 4 | `/status`, `/doctor` and `dotcode doctor`: configuration diagnostics (unreadable files, rules and hook matchers that never apply, unknown tools, unresolved models), API check, start-up warning | ✅ |
| 5 | Workflows: saved multi-step automations | ✅ (design below) |

### Workflows — design

A workflow is a saved, ordered list of steps run by the engine, so it behaves the same in the TUI, `-p`, `serve` and the SDKs.

- **Files.** `.dotcode/workflows/<name>.md` (project) and `~/.dotcode/workflows/` (user); plugins may ship `workflows/`. Frontmatter: `description`, `arguments` (names for `$1…`/`$ARGUMENTS`), `model`, `permission-mode`, `allowed-tools`. The body has one `## <step title>` section per step, and each section is a prompt.
- **Step options.** These go in a fenced `yaml` block at the top of a section: `agent` (run as that subagent instead of the main session), `model`, `when`/`unless` (regex on the previous step's output, or on `when-step`), `retry` (0–5), `continue-on-error`, `save-as` (name the output; later steps use `{{steps.<name>}}`; `{{previous}}` is the last output), `isolation: worktree` (agent steps).
- **Run.** `WorkflowRunner` runs the steps in order in one session, one turn per step. `-p` and `serve` are non-interactive, so a step that needs permission there fails as it does in `-p`. Each step emits `workflow.step` events (`started`/`completed`/`failed`/`skipped`) on the event stream that all six SDKs consume. The final result summarizes each step.
- **Surfaces.** `/workflow <name> [args]` is expanded by `CommandExpander` and run by `AgentSession.RunExpandedAsync`, the entry point that the TUI, `-p`, `serve` and the in-process SDK all use. The SDKs therefore send it as a normal prompt; no separate RPC was needed. Also: `/workflows`, `dotcode workflow run|list|validate`, and scheduling via `/loop`/`CronCreate`.
- **Not in scope.** Parallel branches, loops over data, and human approval gates beyond the normal permission prompts. These may come later, once real workflows show they're needed.

## v0.8 — SDK connect mode, network allowlist, TUI links

| # | Item | Status |
|---|---|---|
| 1 | SDKs: connect to a running `dotcode serve --port <n>` (WebSocket) from TypeScript, Python, Go, Rust and Java, the way .NET already could; no new dependencies; `--port 0` picks a free port | ✅ |
| 2 | Sandbox: `sandbox.allowedDomains` (loopback HTTP/CONNECT proxy; enforced on macOS, proxy-aware programs elsewhere), 403 hint to the model, `/doctor` checks | ✅ |
| 3 | TUI: clickable file paths (OSC 8) in tool headers and inline code (`tui.fileLinks`), `tui.maxProseWidth` | ✅ |

## v0.9 — Persistent scheduler, computer use, auto model, model registration

| # | Item | Status |
|---|---|---|
| 1 | Scheduler daemon: `dotcode daemon install|uninstall [--purge]|start|stop|status|logs` + `dotcode schedule add|list|remove|enable|disable|run|logs`, user service per OS (HKCU Run, systemd user unit + linger / crontab, LaunchAgent), health check, remote machines over SSH (`--host`, `--install-cli`), `Scheduler` tool | ✅ |
| 2 | Computer use (M7): `Browser` tool (CDP, persistent login profile, refs/snapshots, real input events, tabs, dialogs) and `Computer` tool (screenshots, mouse, keyboard, windows, apps on Windows/macOS/Linux X11); permission rules `Browser(domain:…)`, `Computer`; `computerUse.enabled` / `desktop` / `browser.enabled` toggles | ✅ |
| 3 | `auto` model: prompt analysis + capability profiles (intelligence/coding/speed, caps, prices) from settings, catalog or the internet (models.dev / OpenRouter, cached), per-prompt selection with stickiness; `models auto`, `models profiles` | ✅ |
| 4 | Register models from free-form text/file/URL (`dotcode models add`, `RegisterModel` tool): heuristic extraction, keys in `~/.dotcode/secrets.json` (`${secret:NAME}`), verification, internet profile fill | ✅ |

## Ongoing backlog (from earlier plans)

1. **Release engineering** — ✅ native installers per platform (.msi, .pkg, .deb, .rpm) · ⏳ code signing (Authenticode, Apple notarization), winget/Homebrew/apt, musl builds, npm/PyPI packages bundling the binary.
2. **Sandboxing** — ✅ per-domain network allowlist (v0.8) · ⏳ enforcing it on Linux (network namespace + socket bridge to the proxy), Windows file-system isolation (AppContainer), seccomp filters.
3. **Providers** — ⏳ live-account verification of Bedrock / Vertex / Entra, Gemini context caching, capability auto-probing for compat servers, tokenizer-based counting.
4. **SDKs** — ✅ WebSocket connect mode in every SDK (v0.8) · ⏳ schema-driven code generation, `wss://` in Rust.
5. **Desktop & IDE** — ⏳ Open VSX, Avalonia app, JetBrains plugin.
6. **TUI** — ✅ clickable file links, `maxProseWidth` (v0.8) · ⏳ fullscreen renderer, OSC 7501 program status.
7. **Computer use** — ⏳ Wayland input (ydotool/portal), accessibility-tree reading for desktop apps, Firefox (WebDriver BiDi).
8. **Scheduler** — ⏳ Windows Task Scheduler/service option for machines without an interactive logon, job notifications (webhook/email).

## Principles (unchanged from the design)

Engine-first, protocol-first, rich normalization (no lowest common denominator), safe by default, deterministic tests via record/replay, AOT-friendly, observability built in.
