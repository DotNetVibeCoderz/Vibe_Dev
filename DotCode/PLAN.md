# DotCode — Development Plan / Rencana Pengembangan

*Gravicode Studios, led by Kang Fadhil.* Status of each item is tracked in [Progress.md](Progress.md); the full design is in [solution-design.md](solution-design.md).

> 🇮🇩 Rencana ini mengikuti fase M0–M7 dari dokumen desain. Status tiap butir dilacak di [Progress.md](Progress.md). Paket kerja v0.5–v0.7 di bawah disusun dari perbandingan dengan changelog publik Claude Code (hingga 2.1.332); fitur yang hanya relevan untuk layanan Anthropic (claude.ai login, apps gateway, self-hosted runner, Cowork, Design) sengaja tidak diambil.

*Last updated: 2026-11-28 · current release: v0.4.0*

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
| **M7 — Optional** | Web/cloud runner, computer use, artifacts, voice, channels, agent teams | ⏳ Backlog |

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

- Workflows: saved multi-step automations (design first).

- MCP: elicitation (2025-11-25 URL prompts), MCP tasks run in the background, skills exposed by MCP servers (`server:skill`), `dotcode mcp add-json <name> -` (stdin), `/mcp reconnect all`.
- Plugins: `engines.dotcode` version range, `optionalDependencies`, `userConfig` + `dotcode plugin configure`, `dotcode plugin validate --strict`.
- OpenTelemetry: GenAI semantic-convention attributes everywhere, `safety_event` and `tool_decision` events, cache write split (5m/1h).
- `/status` and `doctor`: broken agent/skill/command files, hook matchers that never match, API connectivity check; startup warnings for incomplete rules.

## Ongoing backlog (from earlier plans)

1. **Release engineering** — ⏳ code signing (Authenticode, Apple notarization), winget/Homebrew/apt, musl builds, npm/PyPI packages bundling the binary.
2. **Sandboxing** — ⏳ per-domain network allowlist (proxy), Windows file-system isolation (AppContainer), seccomp filters.
3. **Providers** — ⏳ live-account verification of Bedrock / Vertex / Entra, Gemini context caching, capability auto-probing for compat servers, tokenizer-based counting.
4. **SDKs** — ⏳ schema-driven code generation; WebSocket "connect" mode in TypeScript/Python/Go.
5. **Desktop & IDE** — ⏳ Open VSX, Avalonia app, JetBrains plugin.
6. **TUI** — ⏳ clickable file links, fullscreen renderer, `maxProseWidth`, OSC 7501 program status.

## Principles (unchanged from the design)

Engine-first, protocol-first, rich normalization (no lowest common denominator), safe by default, deterministic tests via record/replay, AOT-friendly, observability built in.
