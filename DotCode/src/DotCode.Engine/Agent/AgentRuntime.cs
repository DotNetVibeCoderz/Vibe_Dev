using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Engine.Context;
using DotCode.Engine.Extensibility;
using DotCode.Engine.Hooks;
using DotCode.Engine.Mcp;
using DotCode.Engine.Permissions;
using DotCode.Engine.Sessions;
using DotCode.Engine.Tools;
using DotCode.Engine.Tools.Builtin;
using DotCode.Engine.Util;
using DotCode.Providers.Testing;

namespace DotCode.Engine.Agent;

public sealed record GitInfo(bool IsRepo, string? Branch, string? MainBranch, string? Status, string? RecentCommits);

/// <summary>Process-wide services shared by all sessions in one working directory: settings, model router,
/// extensions (skills/commands/agents/plugins), MCP connections, hooks, memory files and built-in tools.</summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    public RuntimeOptions Options { get; }
    public string Cwd { get; }
    public string ProjectRoot { get; }
    public Settings Settings { get; private set; }
    public SettingsLoader Loader { get; private set; }
    public ModelRouter Router { get; private set; }
    public ExtensionRegistry Extensions { get; private set; }
    public List<MemoryFile> Memory { get; private set; }
    public HookRunner Hooks { get; private set; }
    /// <summary>Opt-in hash-chained audit log (settings "audit").</summary>
    public Observability.AuditLog? Audit { get; private set; }
    /// <summary>Language servers for the LSP tool (started lazily).</summary>
    public Lsp.LspManager Lsp { get; private set; } = null!;
    public McpManager Mcp { get; } = new();
    public Task McpReady { get; private set; } = Task.CompletedTask;
    public BackgroundShellManager BackgroundShells { get; } = new();
    /// <summary>Background shells, agents and monitors (with completion notifications).</summary>
    public Background.BackgroundRegistry Background { get; } = new();
    public GitInfo Git { get; }
    public List<Tool> BuiltinTools { get; }
    /// <summary>Task* tools replace TodoWrite (setting <c>taskTools</c> or DOTCODE_TASK_TOOLS=1).</summary>
    public bool TaskToolsEnabled => Settings.TaskTools ?? Environment.GetEnvironmentVariable("DOTCODE_TASK_TOOLS") is "1" or "true";
    public string MainModelReference { get; set; }

    private AgentRuntime(RuntimeOptions options)
    {
        Options = options;
        Cwd = Path.GetFullPath(options.Cwd);
        Loader = new SettingsLoader(Cwd);
        ProjectRoot = Loader.ProjectRoot;
        Settings = Loader.Load(options.SettingsPath, options.SettingsJson);
        ApplyEnv(Settings);
        Router = new ModelRouter(Settings);
        Extensions = ExtensionRegistry.Load(ProjectRoot, Settings);
        Memory = MemoryLoader.Load(Cwd, ProjectRoot);
        Hooks = HookRunner.Create(Settings, Extensions.PluginHooks, Cwd);
        Hooks.McpToolCaller = CallMcpToolForHookAsync;
        Mcp.ElicitationHandler = (request, ct) => ElicitationSession is { } s ? Elicitation.AskAsync(s, request, ct) : Task.FromResult(McpElicitationResult.Decline);
        Audit = Observability.AuditLog.Create(Settings);
        var previousLsp = Lsp;
        Lsp = new Lsp.LspManager(Settings, ProjectRoot);
        if (previousLsp is not null) _ = previousLsp.DisposeAsync().AsTask();
        Observability.OtlpExporter.Start(Observability.OtelConfig.Resolve(Settings));
        Git = LoadGitInfo(Cwd);
        BuiltinTools = BuiltinToolset.Create(this);
        MainModelReference = options.Model ?? Router.DefaultMainModel();
    }

    public static AgentRuntime Create(RuntimeOptions options, bool connectMcp = true)
    {
        var runtime = new AgentRuntime(options);
        if (connectMcp && !options.NoMcp) runtime.McpReady = runtime.ConnectMcpAsync(CancellationToken.None);
        return runtime;
    }

    private async Task ConnectMcpAsync(CancellationToken ct)
    {
        var configs = Options.StrictMcpConfig
            ? new Dictionary<string, (McpServerConfig, string)>(StringComparer.OrdinalIgnoreCase)
            : McpManager.CollectConfigs(Settings, ProjectRoot, Extensions.PluginMcpServers);
        foreach (var file in Options.McpConfigs)
        {
            try
            {
                var json = File.Exists(file) ? await File.ReadAllTextAsync(file, ct).ConfigureAwait(false) : file;
                var cfg = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.McpConfigFile);
                if (cfg?.McpServers is not null)
                    foreach (var (n, s) in cfg.McpServers) configs[n] = (s, "cli");
            }
            catch (JsonException) { }
        }
        if (configs.Count == 0) return;
        await Mcp.ConnectAllAsync(configs, Cwd, ct).ConfigureAwait(false);
        await RefreshMcpSkillsAsync(ct).ConfigureAwait(false);
    }

    private List<Extensibility.SkillDefinition> _mcpSkills = [];

    /// <summary>Reloads the skills MCP servers publish (after connecting or reconnecting).</summary>
    public async Task RefreshMcpSkillsAsync(CancellationToken ct)
    {
        _mcpSkills = await Mcp.LoadSkillsAsync(ct).ConfigureAwait(false);
        Extensions.SetMcpSkills(_mcpSkills);
    }

    private static void ApplyEnv(Settings settings)
    {
        if (settings.Env is null) return;
        foreach (var (k, v) in settings.Env)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))) Environment.SetEnvironmentVariable(k, Providers.ConfigValue.Expand(v));
    }

    /// <summary>Re-reads settings, extensions, memory and hooks (after /config changes, plugin installs, /memory edits).</summary>
    public void Reload()
    {
        Loader = new SettingsLoader(Cwd);
        Settings = Loader.Load(Options.SettingsPath, Options.SettingsJson);
        ApplyEnv(Settings);
        Router = new ModelRouter(Settings);
        Extensions = ExtensionRegistry.Load(ProjectRoot, Settings);
        Extensions.SetMcpSkills(_mcpSkills);
        Memory = MemoryLoader.Load(Cwd, ProjectRoot);
        Hooks = HookRunner.Create(Settings, Extensions.PluginHooks, Cwd);
        Hooks.McpToolCaller = CallMcpToolForHookAsync;
        Audit = Observability.AuditLog.Create(Settings);
        var previousLsp = Lsp;
        Lsp = new Lsp.LspManager(Settings, ProjectRoot);
        if (previousLsp is not null) _ = previousLsp.DisposeAsync().AsTask();
        Observability.OtlpExporter.Start(Observability.OtelConfig.Resolve(Settings));
        foreach (var tool in BuiltinTools)
        {
            if (tool is AgentTool at) at.Registry = Extensions;
            else if (tool is SkillTool st) st.Registry = Extensions;
        }
    }

    public PermissionMode InitialMode()
    {
        if (Options.DangerouslySkipPermissions) return PermissionMode.BypassPermissions;
        var mode = PermissionModes.Parse(Options.PermissionMode ?? Settings.Permissions?.DefaultMode);
        if (mode == PermissionMode.BypassPermissions && Settings.Permissions?.DisableBypassPermissionsMode == true) return PermissionMode.Default;
        return mode;
    }

    public ReasoningEffort InitialEffort() => ParseEffort(Options.Effort ?? Settings.Effort) ?? ReasoningEffort.Medium;

    /// <summary>Parses an effort name (off | low | medium | high | xhigh/max); null for unknown values.</summary>
    public static ReasoningEffort? ParseEffort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" or "none" => ReasoningEffort.Off,
        "low" => ReasoningEffort.Low,
        "high" => ReasoningEffort.High,
        "xhigh" or "max" => ReasoningEffort.XHigh,
        "medium" => ReasoningEffort.Medium,
        _ => null,
    };

    public AgentSession CreateSession(string? model = null, bool persist = true)
    {
        var resolved = Router.Resolve(model ?? MainModelReference);
        if (Options.RecordTo is { } record)
            resolved = resolved with { Provider = new RecordingProvider(resolved.Provider, record) };
        var auto = Router.IsAuto(model ?? MainModelReference);
        var session = new AgentSession(this, Guid.NewGuid().ToString(), resolved, parent: null) { AutoModel = auto };
        if (auto) Router.Auto.RefreshProfilesInBackground();
        if (persist && Options.PersistSession) session.Store = SessionStore.Create(Cwd, session.Id, auto ? AutoModelRouter.Reference : resolved.Qualified);
        return session;
    }

    public AgentSession ResumeSession(string path, bool fork = false)
    {
        var loaded = SessionStore.Load(path);
        ResolvedModel resolved;
        try { resolved = Router.Resolve(Options.Model ?? loaded.Model ?? MainModelReference); }
        catch (InvalidOperationException) { resolved = Router.Resolve(MainModelReference); }
        var session = new AgentSession(this, fork ? Guid.NewGuid().ToString() : loaded.Id, resolved, parent: null)
        {
            Title = loaded.Title,
            AutoModel = Router.IsAuto(Options.Model ?? loaded.Model ?? MainModelReference),
        };
        session.Messages.AddRange(loaded.Messages);
        session.RestoreTodosFromHistory();
        if (Options.PersistSession)
        {
            if (fork)
            {
                session.Store = SessionStore.Create(Cwd, session.Id, resolved.Qualified);
                foreach (var m in loaded.Messages) session.Store.AppendMessage(m);
            }
            else session.Store = SessionStore.OpenForAppend(path);
        }
        return session;
    }

    private static GitInfo LoadGitInfo(string cwd)
    {
        if (ProcessRunner.TryRun("git", "rev-parse --is-inside-work-tree", cwd, 2000) != "true") return new GitInfo(false, null, null, null, null);
        var branch = ProcessRunner.TryRun("git", "rev-parse --abbrev-ref HEAD", cwd);
        var main = ProcessRunner.TryRun("git", "symbolic-ref --short refs/remotes/origin/HEAD", cwd)?.Replace("origin/", "")
                   ?? (ProcessRunner.TryRun("git", "rev-parse --verify --quiet main", cwd) is not null ? "main" : "master");
        var status = ProcessRunner.TryRun("git", "status --short", cwd);
        if (status is not null)
        {
            var lines = status.Split('\n');
            if (lines.Length > 40) status = string.Join('\n', lines.Take(40)) + $"\n... ({lines.Length - 40} more)";
        }
        var log = ProcessRunner.TryRun("git", "log --oneline -n 5", cwd);
        return new GitInfo(true, branch, main, string.IsNullOrWhiteSpace(status) ? "(clean)" : status, log);
    }

    /// <summary>The latest main session: MCP elicitations ask its user.</summary>
    internal AgentSession? ElicitationSession { get; set; }

    private async Task<(string Text, bool IsError)> CallMcpToolForHookAsync(string server, string tool, JsonElement args, CancellationToken ct)
    {
        if (McpReady is { } ready) await ready.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var state = Mcp.Servers.FirstOrDefault(s => string.Equals(s.Name, server, StringComparison.OrdinalIgnoreCase));
        if (state?.Client is not { } client) return ($"MCP server '{server}' is not connected", true);
        var (content, isError) = await client.CallToolAsync(tool, args, ct).ConfigureAwait(false);
        return (string.Concat(content.OfType<TextPart>().Select(t => t.Text)), isError);
    }

    public async ValueTask DisposeAsync()
    {
        Background.StopAll();
        BackgroundShells.KillAll();
        await Mcp.DisposeAsync().ConfigureAwait(false);
        await Lsp.DisposeAsync().ConfigureAwait(false);
        await Observability.OtlpExporter.FlushAsync().ConfigureAwait(false);
    }
}
