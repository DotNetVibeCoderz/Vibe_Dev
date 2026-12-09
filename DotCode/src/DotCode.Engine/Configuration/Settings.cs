using System.Text.Json;
using System.Text.Json.Serialization;
using DotCode.Providers;

namespace DotCode.Engine.Configuration;

/// <summary>Merged settings (managed &gt; CLI &gt; local &gt; project &gt; user). Key names follow Claude Code's
/// settings.json where a concept exists in both, so existing project files keep working.</summary>
public sealed class Settings
{
    /// <summary>Main model, "provider:model" or alias.</summary>
    public string? Model { get; set; }
    /// <summary>Models per role: main, fast, planner, subagent, advisor.</summary>
    public Dictionary<string, string>? Models { get; set; }
    public Dictionary<string, ProviderConfig>? Providers { get; set; }
    public List<FallbackRule>? Fallback { get; set; }
    public PermissionSettings? Permissions { get; set; }
    public Dictionary<string, List<HookMatcher>>? Hooks { get; set; }
    public bool? DisableAllHooks { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public Dictionary<string, McpServerConfig>? McpServers { get; set; }
    public Dictionary<string, bool>? EnabledPlugins { get; set; }
    public string? Theme { get; set; }
    public TuiSettings? Tui { get; set; }
    public string? OutputStyle { get; set; }
    /// <summary>off | low | medium | high | xhigh</summary>
    public string? Effort { get; set; }
    public int? MaxOutputTokens { get; set; }
    public bool? AutoCompact { get; set; }
    public double? AutoCompactThreshold { get; set; }
    public int? CleanupPeriodDays { get; set; }
    public bool? IncludeCoAuthoredBy { get; set; }
    public StatusLineSettings? StatusLine { get; set; }
    public BudgetSettings? Budget { get; set; }
    /// <summary>Organization policy: only these provider names may be used.</summary>
    public List<string>? AllowedProviders { get; set; }
    public WebSearchSettings? WebSearch { get; set; }
    public int? MaxTurns { get; set; }
    /// <summary>Default reasoning effort for subagents when neither the Agent call nor the agent definition names one.</summary>
    public string? SubagentEffort { get; set; }
    /// <summary>Use the structured TaskCreate/TaskUpdate/TaskList/TaskGet tools (ids, owners, dependencies) instead of TodoWrite.</summary>
    public bool? TaskTools { get; set; }
    /// <summary>Compact a large conversation that sat idle before the provider's prompt cache expires (default on).</summary>
    public bool? IdleCompaction { get; set; }
    /// <summary>Keep waiting through rate limits (429) and overload (529) after the normal retries and fallbacks are
    /// exhausted, honouring Retry-After, for up to <see cref="UnattendedRetryMaxMinutes"/>. Default: on in
    /// non-interactive runs (<c>-p</c>, <c>dotcode serve</c>), off in the TUI.</summary>
    public bool? UnattendedRetry { get; set; }
    /// <summary>Let other DotCode sessions of this user on this machine find this one (ListAgents) and message it
    /// (SendMessage). Default: on for interactive sessions, off for <c>-p</c> and <c>dotcode serve</c>.</summary>
    public bool? LocalMessaging { get; set; }
    /// <summary>Total minutes unattended retry may wait in one model call (default 60).</summary>
    public int? UnattendedRetryMaxMinutes { get; set; }
    /// <summary>Minimum context tokens for idle compaction (default 100,000).</summary>
    public int? IdleCompactMinTokens { get; set; }
    /// <summary>Minutes a conversation must be idle before idle compaction (default 55, just before a 1h cache expires).</summary>
    public int? IdleCompactAfterMinutes { get; set; }
    /// <summary>MCP tool schemas are deferred behind ToolSearch when there are more than this many MCP tools
    /// (default 40; 0 always defers, -1 never).</summary>
    public int? ToolSearchThreshold { get; set; }
    public bool? RespectGitignore { get; set; }
    public List<string>? SpinnerVerbs { get; set; }
    public bool? PromptCaching { get; set; }
    /// <summary>Prompt cache lifetime for providers with explicit breakpoints (Anthropic, Bedrock, Vertex): "5m" (default) or "1h".</summary>
    public string? PromptCacheTtl { get; set; }
    public string? DefaultShell { get; set; }
    public bool? Telemetry { get; set; }
    /// <summary>OpenTelemetry OTLP/HTTP export (opt-in).</summary>
    public OtelSettings? Otel { get; set; }
    /// <summary>Hash-chained audit log of tool actions (opt-in, usually set in managed settings).</summary>
    public AuditSettings? Audit { get; set; }
    /// <summary>OS-level sandbox for Bash/PowerShell commands (opt-in).</summary>
    public SandboxSettings? Sandbox { get; set; }
    /// <summary>Language servers for the LSP tool.</summary>
    public LspSettings? Lsp { get; set; }
    /// <summary>The "auto" model: candidates and selection strategy.</summary>
    public AutoModelSettings? AutoModel { get; set; }
    /// <summary>Browser automation (Browser tool) and desktop control (Computer tool).</summary>
    public ComputerUseSettings? ComputerUse { get; set; }
}

public sealed class AutoModelSettings
{
    /// <summary>Models to choose from (<c>provider:model</c>); default: every configured provider's models.</summary>
    public List<string>? Candidates { get; set; }
    /// <summary>"balanced" (default), "quality" (one tier up) or "economy" (one tier down).</summary>
    public string? Strategy { get; set; }
    /// <summary>Download public model metadata (models.dev, OpenRouter) for models DotCode doesn't know (default true).</summary>
    public bool? FetchProfiles { get; set; }
    /// <summary>Keep the current model while it is good enough, so prompt caches stay warm (default true).</summary>
    public bool? Sticky { get; set; }
}

public sealed class ComputerUseSettings
{
    /// <summary>Set false to remove both the Browser and Computer tools.</summary>
    public bool? Enabled { get; set; }
    /// <summary>Set false to remove only the Computer tool (desktop screenshots, mouse and keyboard).</summary>
    public bool? Desktop { get; set; }
    /// <summary>Screenshots are scaled down to this width (default 1280) to save tokens.</summary>
    public int? MaxScreenshotWidth { get; set; }
    public BrowserSettings? Browser { get; set; }
}

public sealed class BrowserSettings
{
    /// <summary>Set false to remove only the Browser tool.</summary>
    public bool? Enabled { get; set; }
    /// <summary>Chrome/Edge/Chromium/Brave executable (default: first one found).</summary>
    public string? Executable { get; set; }
    /// <summary>Profile directory; logins made in the DotCode browser persist here (default ~/.dotcode/browser-profile).</summary>
    public string? UserDataDir { get; set; }
    /// <summary>Attach to an already running browser started with --remote-debugging-port (e.g. http://127.0.0.1:9222).</summary>
    public string? CdpUrl { get; set; }
    public bool? Headless { get; set; }
}

public sealed class LspSettings
{
    /// <summary>false disables the LSP tool entirely. Default true (active when a language server is found).</summary>
    public bool? Enabled { get; set; }
    /// <summary>Report new errors from a running language server after Edit/Write. Default true.</summary>
    public bool? DiagnosticsAfterEdit { get; set; }
    /// <summary>Additional or overriding servers by name (built-in names: typescript, python, go, rust, csharp, cpp, java).</summary>
    public Dictionary<string, LspServerConfig>? Servers { get; set; }
}

public sealed class LspServerConfig
{
    public string? Command { get; set; }
    public List<string>? Args { get; set; }
    /// <summary>File extensions handled by this server, e.g. [".ts", ".tsx"].</summary>
    public List<string>? Extensions { get; set; }
    /// <summary>LSP languageId (defaults from the extension).</summary>
    public string? LanguageId { get; set; }
    /// <summary>Files that mark the workspace root (nearest ancestor wins), e.g. ["tsconfig.json", "*.csproj"].</summary>
    public List<string>? RootMarkers { get; set; }
    public JsonElement? InitializationOptions { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public bool? Disabled { get; set; }
}

public sealed class SandboxSettings
{
    public bool? Enabled { get; set; }
    /// <summary>Run sandboxed shell commands without asking (only where the sandbox isolates the file system). Default true.</summary>
    public bool? AutoAllowBashIfSandboxed { get; set; }
    /// <summary>Allow the dangerously_disable_sandbox escape hatch (always asks). Default true.</summary>
    public bool? AllowUnsandboxedCommands { get; set; }
    /// <summary>Refuse to run shell commands when no sandbox is available on this machine. Default false (warn).</summary>
    public bool? FailIfUnavailable { get; set; }
    /// <summary>Extra writable paths (the working directories, temp and package caches are always writable).</summary>
    public List<string>? AllowWrite { get; set; }
    /// <summary>Extra paths hidden from sandboxed commands (credentials folders are hidden by default).</summary>
    public List<string>? DenyRead { get; set; }
    /// <summary>allow (default) | deny — outbound network from sandboxed commands.</summary>
    public string? Network { get; set; }
    /// <summary>Only these hosts are reachable from sandboxed commands (through a local proxy): <c>example.com</c>,
    /// <c>*.example.com</c> (subdomains). Unset = no domain filtering; ignored when <see cref="Network"/> is deny.</summary>
    public List<string>? AllowedDomains { get; set; }
    /// <summary>Command prefixes that always run outside the sandbox (and therefore follow normal permission rules).</summary>
    public List<string>? ExcludedCommands { get; set; }
    /// <summary>Windows Job Object limits.</summary>
    public int? MemoryLimitMb { get; set; }
    public int? MaxProcesses { get; set; }
}

public sealed class OtelSettings
{
    public bool? Enabled { get; set; }
    /// <summary>OTLP/HTTP base endpoint (default OTEL_EXPORTER_OTLP_ENDPOINT or http://localhost:4318).</summary>
    public string? Endpoint { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? ServiceName { get; set; }
    /// <summary>Include user prompt text in span attributes (off by default).</summary>
    public bool? LogPrompts { get; set; }
}

public sealed class AuditSettings
{
    public bool? Enabled { get; set; }
    /// <summary>Log file (default ~/.dotcode/audit/audit-YYYY-MM.jsonl).</summary>
    public string? Path { get; set; }
    /// <summary>Also record user prompts (redacted). Default false.</summary>
    public bool? IncludePrompts { get; set; }
}

public sealed class FallbackRule
{
    /// <summary>Error codes: rate_limit, overloaded, server_error, network, timeout, 5xx.</summary>
    public List<string> On { get; set; } = [];
    public List<string> Chain { get; set; } = [];
}

public sealed class PermissionSettings
{
    public List<string>? Allow { get; set; }
    public List<string>? Deny { get; set; }
    public List<string>? Ask { get; set; }
    public string? DefaultMode { get; set; }
    public List<string>? AdditionalDirectories { get; set; }
    public bool? DisableBypassPermissionsMode { get; set; }
    /// <summary>A tool call that would wait on a permission prompt is denied instead and the turn continues
    /// (unattended runs, CI, subagents).</summary>
    public bool? DenyInsteadOfPrompting { get; set; }
    /// <summary>Write, Edit and NotebookEdit refuse paths outside the working directories in every permission mode,
    /// including bypass.</summary>
    public bool? BlockWritesOutsideWorkingDirectories { get; set; }
    /// <summary>Auto mode: a classifier model approves low-risk actions instead of prompting.</summary>
    public AutoModeSettings? AutoMode { get; set; }
}

public sealed class AutoModeSettings
{
    /// <summary>Include auto mode in the Shift+Tab cycle.</summary>
    public bool? Enabled { get; set; }
    /// <summary>Classifier model (defaults to models.classifier, then models.fast, then the main model).</summary>
    public string? Model { get; set; }
    /// <summary>Extra organization guidance appended to the classifier prompt (e.g. "never allow deploys").</summary>
    public string? Guidance { get; set; }
}

public sealed class HookMatcher
{
    /// <summary>Tool name regex/pipe list ("Edit|Write", "mcp__.*"); empty or "*" matches everything.</summary>
    public string? Matcher { get; set; }
    public List<HookCommand> Hooks { get; set; } = [];
}

public sealed class HookCommand
{
    /// <summary><c>command</c> (shell command, payload on stdin), <c>http</c> (payload POSTed to <see cref="Url"/>) or
    /// <c>mcp_tool</c> (a tool of a connected MCP server).</summary>
    public string Type { get; set; } = "command";
    public string Command { get; set; } = "";
    /// <summary>Seconds (default 60).</summary>
    public int? Timeout { get; set; }
    /// <summary>http hooks: endpoint receiving the JSON payload; the response body is read like a command's stdout.</summary>
    public string? Url { get; set; }
    /// <summary>http hooks: request headers; <c>$VAR</c> / <c>${VAR}</c> expand only for names in <see cref="AllowedEnvVars"/>.</summary>
    public Dictionary<string, string>? Headers { get; set; }
    public List<string>? AllowedEnvVars { get; set; }
    /// <summary><c>"block"</c>: a hook that can't start, times out or fails (exit code other than 0/2, non-2xx HTTP)
    /// blocks the action instead of letting it through. Default <c>"continue"</c>.</summary>
    public string? OnFailure { get; set; }
    /// <summary>mcp_tool hooks: MCP server name and tool to call; <see cref="Input"/> is passed as the tool's
    /// arguments (default: the hook payload).</summary>
    public string? Server { get; set; }
    public string? Tool { get; set; }
    public System.Text.Json.JsonElement? Input { get; set; }
}

public sealed class McpServerConfig
{
    /// <summary>stdio | http | sse</summary>
    public string? Type { get; set; }
    public string? Command { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public string? Url { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? Cwd { get; set; }
    public bool? Disabled { get; set; }
    public int? Timeout { get; set; }

    [JsonIgnore] public string EffectiveType => Type ?? (Url is not null ? "http" : "stdio");
}

public sealed class TuiSettings
{
    /// <summary>unicode | ascii (for fonts without box/symbol glyphs)</summary>
    public string? Glyphs { get; set; }
    /// <summary>rounded | single | double | heavy | ascii</summary>
    public string? Border { get; set; }
    /// <summary>dots | claude | line | star | bounce</summary>
    public string? Spinner { get; set; }
    public bool? ReducedMotion { get; set; }
    public bool? ShowTips { get; set; }
    public bool? Vim { get; set; }
    public bool? ShowThinking { get; set; }
    public bool? Compact { get; set; }
    /// <summary>Custom accent color (hex), overriding the theme's brand color.</summary>
    public string? Accent { get; set; }
    /// <summary>UI language: en | id | auto (DOTCODE_LANG / OS culture). Default en.</summary>
    public string? Language { get; set; }
    /// <summary>bell | osc9 | osc777 | off — when DotCode needs input or finishes a long turn. Default bell.</summary>
    public string? Notifications { get; set; }
    /// <summary>Make file paths in tool headers and inline code clickable (OSC 8 hyperlinks). Default true.</summary>
    public bool? FileLinks { get; set; }
    /// <summary>Wrap assistant prose at this many columns on wide terminals (code blocks and tables too). Unset = full width.</summary>
    public int? MaxProseWidth { get; set; }
}

public sealed class StatusLineSettings
{
    public string Type { get; set; } = "command";
    public string? Command { get; set; }
    public int? Padding { get; set; }
}

public sealed class BudgetSettings
{
    public decimal? MaxUsdPerSession { get; set; }
    /// <summary>warn | stop</summary>
    public string? Action { get; set; }
}

public sealed class WebSearchSettings
{
    /// <summary>tavily | duckduckgo</summary>
    public string? Provider { get; set; }
    public string? ApiKey { get; set; }
}

public sealed class McpConfigFile
{
    public Dictionary<string, McpServerConfig>? McpServers { get; set; }
}

public sealed class PluginManifest
{
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Description { get; set; }
    public JsonElement? Author { get; set; }
    public JsonElement? Commands { get; set; }
    public JsonElement? Agents { get; set; }
    public JsonElement? Skills { get; set; }
    public JsonElement? Hooks { get; set; }
    public JsonElement? McpServers { get; set; }
    /// <summary>Host version ranges, e.g. <c>{"dotcode": "&gt;=0.7.0"}</c>.</summary>
    public Dictionary<string, string>? Engines { get; set; }
    /// <summary>Plugins (name or name@marketplace) that must be installed.</summary>
    public List<string>? Dependencies { get; set; }
    /// <summary>Plugins used when present; their absence is only a note.</summary>
    public List<string>? OptionalDependencies { get; set; }
    /// <summary>Options asked of the user: <c>{"KEY": {"type","title","description","required","sensitive","default"}}</c>.</summary>
    public JsonElement? UserConfig { get; set; }
}

public sealed class HooksFile
{
    public Dictionary<string, List<HookMatcher>>? Hooks { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(McpConfigFile))]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(HooksFile))]
[JsonSerializable(typeof(Dictionary<string, McpServerConfig>))]
[JsonSerializable(typeof(Dictionary<string, List<HookMatcher>>))]
public sealed partial class SettingsJsonContext : JsonSerializerContext;
