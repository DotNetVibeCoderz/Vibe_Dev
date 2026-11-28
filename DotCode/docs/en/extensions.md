# Extensions: skills, commands, subagents, hooks, plugins, MCP

> 🇮🇩 [Bahasa Indonesia](../id/ekstensi.md)

DotCode reads both its own layout (`.dotcode/`, `~/.dotcode/`) and Claude Code's (`.claude/`, `~/.claude/`), so existing skills, commands and agents keep working. Project definitions override user ones.

## Skills

A skill is a folder with a `SKILL.md`. The model sees each skill's name and description in the `Skill` tool and loads the full instructions only when a task matches. Users can invoke a skill directly with `/skill-name [args]`.

```
.dotcode/skills/csv-insights/
├── SKILL.md
└── analyze.py
```

```markdown
---
name: csv-insights
description: Analyze a CSV file and produce a Markdown insights report. Use whenever the user asks to analyze CSV data.
---
1. Run `python "{baseDir}/analyze.py" <file.csv>` …
2. Write `<name>-report.md` with Overview, Key numbers, Insights, Recommendations.
```

`{baseDir}` (or `${DOTCODE_PLUGIN_ROOT}` / `${CLAUDE_PLUGIN_ROOT}`) expands to the skill folder. Optional frontmatter: `allowed-tools`, `model`.

![Skill in action](../images/skill-csv-report.png)

## Custom slash commands

Markdown files in `.dotcode/commands/` (project) or `~/.dotcode/commands/` (user). Subfolders namespace them (`commands/frontend/lint.md` → `/frontend:lint`).

```markdown
---
description: Draft a CHANGELOG entry
argument-hint: [since-ref]
allowed-tools: Bash(git log:*)
model: fast
---
Recent commits:
!`git log --oneline -n 20`

Draft a CHANGELOG entry for changes since $ARGUMENTS.
```

`$ARGUMENTS` and `$1…$9` are substituted. `` !`cmd` `` runs a shell command (only when allowed by `allowed-tools`) and inlines its output. `allowed-tools` rules are granted for the session when the command runs.

## Subagents

`.dotcode/agents/<name>.md`:

```markdown
---
name: code-reviewer
description: Expert code reviewer. Use after writing or modifying code.
tools: Read, Grep, Glob, Bash
model: inherit          # inherit | fast | planner | subagent | provider:model
isolation: worktree     # optional: work in its own git worktree
effort: low             # optional: reasoning effort (low | medium | high | xhigh)
autoCompactWindow: 60000  # optional: compact this subagent's context earlier than the model window
---
You are a senior code reviewer. …
```

The model delegates through the `Agent` tool (`subagent_type`). Subagents have their own context window; only their final report returns. `/agents` lists them. With `isolation: worktree` (or the tool input `"isolation": "worktree"`) the subagent gets a fresh git worktree on its own branch — see [Git worktrees](worktrees.md). The Agent tool also takes `effort`; without it the definition's `effort`, then the `subagentEffort` setting, then the caller's effort apply.

## Hooks

Shell commands that run on agent events, configured in settings (or in a plugin's `hooks/hooks.json`) using Claude Code's format:

```json
{
  "hooks": {
    "PostToolUse": [ { "matcher": "Edit|Write", "hooks": [ { "type": "command", "command": "dotnet format --include \"$DOTCODE_PROJECT_DIR\"", "timeout": 60 } ] } ],
    "PreToolUse":  [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "python .dotcode/hooks/guard.py" } ] } ],
    "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "echo \"Current branch: $(git branch --show-current)\"" } ] } ]
  }
}
```

| Event | When | Can |
|---|---|---|
| Event | Matcher | When | Can |
|---|---|---|---|
| `PreToolUse` | tool name | Before a tool runs | block, allow/deny/ask, rewrite input |
| `PermissionRequest` | tool name | A permission prompt is about to be shown | answer it: `"decision":{"behavior":"allow"\|"deny","message":…,"updatedInput":{…}}` |
| `PermissionDenied` | tool name | A call was denied (rule, auto mode, `denyInsteadOfPrompting`, PermissionRequest hook) | `"retry": true` tells the model it may try again; add context |
| `PostToolUse` | tool name | After a tool call succeeded | add feedback/context for the model |
| `PostToolUseFailure` | tool name | After a tool call failed (`error` in the payload) | add feedback/context |
| `UserPromptSubmit` | — | Before a prompt is sent | block, add context (stdout) |
| `Stop` / `SubagentStop` | — / agent type | When the agent wants to stop (`last_assistant_message`) | block with a reason → the agent continues |
| `StopFailure` | error code | A turn ended with a model/API error | — (output ignored) |
| `SubagentStart` | agent type | A subagent is starting | block, add context given to the subagent |
| `SessionStart` / `SessionEnd` | `startup`/`resume`… / reason | Start/resume, exit | add context |
| `Notification` | `permission_prompt` | A permission prompt is shown | notify (desktop toast, sound…) |
| `PreCompact` / `PostCompact` | `manual` / `auto` | Before / after compaction (`compact_summary`) | add context after compaction |
| `InstructionsLoaded` | `session_start` / `compact` | Each memory file (DOTCODE.md, CLAUDE.md, AGENTS.md…) put in the prompt (`file_path`, `memory_type`) | observe |
| `CwdChanged` | — | The shell's working directory changed (`old_cwd`, `new_cwd`) | observe |
| `FileChanged` | file name (`.env\|package.json`) | A project file changed on disk (`file_path`, `change_type`); `.git`, `node_modules`, `bin`, `obj`… are ignored | observe |
| `ConfigChange` | `user_settings` / `project_settings` / `local_settings` | A settings file changed (`file_path`) | observe |
| `WorktreeCreate` / `WorktreeRemove` | agent type / — | Before a subagent worktree is created / after an unchanged one is removed | block creation |
| `TaskCreated` / `TaskCompleted` | — | Before a task is created / marked completed (`task_subject`, `task_id`) | refuse (reason goes to the model) |
| `PreSkillShellCommand` | the command | Before a `` !`command` `` in a custom command or skill runs | skip it |

Hooks are `"type": "command"` (payload on stdin), `"type": "http"` (payload POSTed as JSON; a 2xx response body is read like stdout, anything else is a failure) or `"type": "mcp_tool"` (calls a tool of a connected MCP server: `{"type":"mcp_tool","server":"policy","tool":"check","input":{…}}`; the arguments default to the hook payload, the tool's text is read like stdout and a tool error is a failure):

```json
{ "type": "http", "url": "https://policy.example.com/hook", "timeout": 10,
  "headers": { "Authorization": "Bearer $POLICY_TOKEN" }, "allowedEnvVars": ["POLICY_TOKEN"], "onFailure": "block" }
```

Header values expand `$VAR` / `${VAR}` only for names listed in `allowedEnvVars` (others become empty). `"onFailure": "block"` (command or http) turns a hook that can't start, times out, exits with a code other than 0/2, or returns a non-2xx status into a block instead of letting the action through. Hook output is capped at 50,000 characters per stream.

**Contract:** the hook receives JSON on stdin (`session_id`, `transcript_path`, `cwd`, `hook_event_name`, `tool_name`, `tool_input`, `tool_response`, `prompt` …). Exit `0` = success (stdout may be JSON: `{"decision":"block","reason":…}`, `{"continue":false,"stopReason":…}`, `{"systemMessage":…}`, `{"hookSpecificOutput":{"permissionDecision":"allow|deny|ask","updatedInput":{…},"additionalContext":"…"}}`); exit `2` = block with stderr as the reason; other codes = non-blocking error. Hooks run with Git Bash on Windows (cmd as fallback); `DOTCODE_PROJECT_DIR` / `CLAUDE_PROJECT_DIR` are set. Disable all hooks with `"disableAllHooks": true`.

## Workflows

A workflow is a saved, ordered list of steps. Each step runs as its own turn, or as a subagent call, so you can rerun the same multi-step job without retyping it. Put one Markdown file per workflow in `.dotcode/workflows/<name>.md` (project), `~/.dotcode/workflows/` (user) or a plugin's `workflows/` folder (`plugin:name`):

````markdown
---
description: Prepare a release
arguments: [version]            # named arguments: $version (also $1…, $ARGUMENTS)
model: sonnet                   # optional, for the whole workflow
permission-mode: acceptEdits    # optional: default | acceptEdits | plan
allowed-tools: Bash(git:*)      # optional session rules while it runs
---

## Changelog
Summarize the commits since the last tag for $version.

## Notes
```yaml
save-as: notes                  # later steps can use {{steps.notes}}
```
Write release notes from: {{steps.changelog}}

## Review
```yaml
agent: code-reviewer            # run by a subagent instead of the main session
isolation: worktree             # optional: in its own git worktree
retry: 1                        # retry once on failure
continue-on-error: true
```
Check these notes for accuracy: {{previous}}

## Fix
```yaml
when: "(?i)inaccurate|wrong"    # run only if the previous output matches (regex)
```
Fix the problems the review found.
````

Each `## Title` section is one step, and text before the first section is ignored. The options block must come first in its section. Other step options are `model`, `unless` (skip when the regex matches) and `when-step` (test a named step's output instead of the previous one). A step's key is its `save-as` value, or else its title in kebab-case (`## Check tests` → `{{steps.check-tests}}`).

Run a workflow with `/workflow <name> [args]` in the TUI. In `-p`, run `dotcode -p "/workflow release 1.2.0"` or `dotcode workflow run release 1.2.0`, and put flags such as `--model` before `workflow`. Through `serve` or an SDK, send `/workflow …` as the prompt. `/workflows` and `dotcode workflow list` show what's available, and `dotcode workflow validate [name]` checks the files.

- Steps run in order, in one session, so later steps also see the earlier conversation.
- When a step fails, the workflow stops and the result is an error, unless the step has `continue-on-error`.
- The final result is the output of the last step that completed.
- Every state change is a `workflow.step` event (`started`, `retrying`, `completed`, `failed`, `skipped`) for the TUI and the SDKs.
- Workflows can run on a schedule: `/loop 1h /workflow nightly-check`.
- Broken files don't load. `/doctor` lists them, along with steps that name an unknown agent.

## Output styles

`default`, `explanatory` (adds "★ Insight" notes), `learning` (asks you to write small pieces, `TODO(human)`), or custom `.dotcode/output-styles/<name>.md` (frontmatter `name`, `description`, `keep-coding-instructions`).

## Plugins

A plugin bundles commands, agents, skills, hooks and MCP servers. Layout (compatible with Claude Code plugins):

```
my-plugin/
├── .dotcode-plugin/plugin.json     # or .claude-plugin/plugin.json
├── commands/*.md                   # → /my-plugin:command
├── agents/*.md
├── skills/<name>/SKILL.md
├── hooks/hooks.json
└── .mcp.json
```

```bash
dotcode plugin install ./my-plugin                 # local folder
dotcode plugin install https://github.com/org/plugin.git
dotcode plugin marketplace add ./samples/marketplace
dotcode plugin install gravicode-toolkit@gravicode # from a marketplace
dotcode plugin list | enable <name> | disable <name> | remove <name>
dotcode plugin validate ./my-plugin [--strict]     # check before publishing
dotcode plugin configure <name> [KEY=VALUE…]       # set the plugin's userConfig options
```

**Manifest extras** (all optional):

```jsonc
{
  "name": "weather-tools",
  "version": "1.2.0",
  "engines": { "dotcode": ">=0.7.0 <1.0" },          // npm-style range: ^ ~ x-ranges, ||
  "dependencies": ["base-tools"],                     // installed first (from the same marketplace)
  "optionalDependencies": ["map-tools"],              // a note when missing
  "userConfig": {
    "API_KEY": { "type": "string", "required": true, "sensitive": true, "description": "Weather API key" },
    "UNITS":   { "type": "string", "default": "metric", "description": "metric or imperial" }
  }
}
```

- `engines.dotcode`: install refuses a plugin that excludes this DotCode version (`--force` overrides); an installed one that no longer matches is not loaded, with a start-up warning.
- `userConfig` (types `string`, `number`, `boolean`, `directory`, `file`): values are stored per plugin in `~/.dotcode/plugins/config/<name>.json` (owner-only on macOS/Linux) and substituted as `${user_config.KEY}` in hooks, MCP server configs and skills. A plugin with a required option that isn't set is not loaded until you run `dotcode plugin configure <name>` (it prompts, hiding sensitive values; or pass `KEY=VALUE`).
- `validate` reports what would break loading or silently do nothing: invalid JSON, missing `name`, bad version ranges and dependency names, unknown hook events, paths in the manifest or `${CLAUDE_PLUGIN_ROOT}/…` that don't exist, MCP servers without `command`/`url`, `${user_config.X}` that isn't declared, agents and skills without a description. `--strict` also reports unknown manifest fields and fails on warnings (exit 1), for CI.

A marketplace is a folder or git repo with `.dotcode-plugin/marketplace.json` (or `.claude-plugin/marketplace.json`):

```json
{ "name": "gravicode", "owner": { "name": "Gravicode Studios" },
  "plugins": [ { "name": "gravicode-toolkit", "source": "../plugins/gravicode-toolkit", "description": "…" } ] }
```

The sample plugin in [`samples/plugins/gravicode-toolkit`](../../samples/plugins/gravicode-toolkit) has `/gravicode-toolkit:changelog`, `/gravicode-toolkit:explain`, a `code-reviewer` subagent, a `readme-writer` skill and an edit-log hook.

![Plugin command](../images/plugin-command.png)

## MCP servers

DotCode is a Model Context Protocol client over stdio, Streamable HTTP and the legacy HTTP+SSE transport. Tools appear as `mcp__<server>__<tool>`, prompts as `/mcp__<server>__<prompt>`, and resources through `ListMcpResourcesTool` / `ReadMcpResourceTool`.

```bash
dotcode mcp add notes node samples/mcp-server-notes/server.mjs            # user scope (~/.dotcode/mcp.json)
dotcode mcp add --scope project github --transport http https://api.githubcopilot.com/mcp/ -H "Authorization: Bearer $GH_TOKEN"
dotcode mcp add --transport sse legacy http://localhost:3001/sse                 # older HTTP+SSE servers
dotcode mcp add-json fs '{"command":"npx","args":["-y","@modelcontextprotocol/server-filesystem","."]}'
dotcode mcp list        # health check
dotcode mcp get notes   # tools
dotcode mcp remove notes
dotcode --mcp-config servers.json --strict-mcp-config
```

Sources, lowest to highest: `~/.dotcode/mcp.json`, enabled plugins, settings `mcpServers`, project `.mcp.json`, `--mcp-config`. Values support `${env:VAR}`. On Windows, `.cmd` shims such as `npx` are handled automatically. Servers connect in parallel at startup (timeout `MCP_TIMEOUT` ms); `/mcp` shows status and `/mcp reconnect <name>` retries.

**Transports.** `"type": "stdio"` (default when `command` is set), `"http"` (Streamable HTTP, the current spec; default when `url` is set) and `"sse"` (the 2024-11-05 HTTP+SSE transport: a GET stream announces an `endpoint` to POST to). An `http` server that rejects the Streamable HTTP request with 400/404/405 is retried automatically as `sse`, so older servers work either way; `/mcp` and `dotcode mcp list` show which transport was used. If a server process exits or its SSE stream drops, pending calls fail immediately with "disconnected" instead of hanging; use `/mcp reconnect <name>` (or `/mcp reconnect all`).


**Adding from JSON.** `dotcode mcp add-json <name> -` reads the server JSON from stdin (`cat server.json | dotcode mcp add-json fs -`); the JSON must have `command` or `url`.

**Elicitation.** Servers can ask the user for input mid-call (`elicitation/create`). A form (a flat JSON schema of strings, numbers, booleans and enums) is asked field by field in the same dialog as `AskUserQuestion` (SDKs: the question handler), and the typed answers are sent back; optional fields can be left empty. URL mode (protocol 2025-11-25) shows the link to open — it is never opened automatically, and only `http(s)` links are offered — and continues when you choose *Done*. Without a user (`dotcode -p`) every elicitation is declined.

**Tasks.** A tool that declares `execution.taskSupport` on a server with the `tasks` capability (2025-11-25) runs as a server-side task: `required` tools always run in the background, `optional` tools when the model passes `run_in_background: true` (DotCode adds that flag to their schema and strips it before calling). The call returns at once with a `mcp_N` task id; the result arrives as a `<task-notification>` like background shells and agents, and `TaskStop` cancels the server task (`tasks/cancel`).

**Skills from servers.** Resources named `skill://<name>/SKILL.md` (or `skill://<name>`) are loaded as skills `<server>:<name>` — available to the `Skill` tool and as `/<server>:<name>` — and refreshed on `/mcp reconnect`. A file skill with the same name wins.

![MCP notes server](../images/mcp-notes.png)
