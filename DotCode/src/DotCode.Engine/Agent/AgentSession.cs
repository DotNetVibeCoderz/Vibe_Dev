using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Extensibility;
using DotCode.Engine.Hooks;
using DotCode.Engine.Observability;
using DotCode.Engine.Permissions;
using DotCode.Engine.Sessions;
using DotCode.Engine.Tools;
using DotCode.Engine.Tools.Builtin;
using DotCode.Engine.Util;

namespace DotCode.Engine.Agent;

/// <summary>Tracks which files the model has read (and when) so edits can require a prior read and detect
/// external modifications.</summary>
public sealed class FileStateCache
{
    private readonly Dictionary<string, (DateTime Mtime, bool Partial)> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public void MarkRead(string path, bool partial = false)
    {
        var full = Path.GetFullPath(path);
        lock (_gate) _state[full] = (File.Exists(full) ? File.GetLastWriteTimeUtc(full) : DateTime.MinValue, partial);
    }

    public bool WasRead(string path)
    {
        lock (_gate) return _state.ContainsKey(Path.GetFullPath(path));
    }

    /// <summary>True when the file changed on disk after it was last read or written by the agent.</summary>
    public bool ChangedSinceRead(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_gate)
        {
            if (!_state.TryGetValue(full, out var s)) return false;
            return File.Exists(full) && File.GetLastWriteTimeUtc(full) > s.Mtime.AddMilliseconds(5);
        }
    }

    public IReadOnlyList<string> Paths { get { lock (_gate) return [.. _state.Keys]; } }
}

/// <summary>One conversation with the agent (main session or subagent). Owns history, todos, mode, model, usage and
/// runs the agentic loop: model → tools → model … until the model stops calling tools.</summary>
public sealed partial class AgentSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _permissionGate;
    /// <summary>One turn (or idle compaction) at a time per session.</summary>
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly Lock _messageGate = new();
    private int _stopHookRetries;

    public AgentRuntime Runtime { get; }
    public string Id { get; }
    public string Cwd => Worktree?.Path ?? Runtime.Cwd;
    /// <summary>Set for subagents isolated in their own git worktree (<c>isolation: worktree</c>); tools resolve paths
    /// and run commands there instead of the main checkout.</summary>
    public Util.WorktreeInfo? Worktree { get; init; }
    public List<Message> Messages { get; } = [];
    public List<TodoItem> Todos { get; private set; } = [];
    /// <summary>Structured task list of the Task* tools; shared with subagents.</summary>
    public TaskBoard Tasks { get; }
    /// <summary>Session-scoped scheduled prompts (CronCreate, ScheduleWakeup, /loop); shared with subagents.</summary>
    public Background.Scheduler Scheduler { get; }
    /// <summary>Set while a self-paced /loop runs: the prompt the model passes back to ScheduleWakeup.</summary>
    public string? LoopPrompt { get; set; }

    // ---------------- inbox (background notifications, messages from other agents) ----------------

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _inbox = new();
    private readonly SemaphoreSlim _inboxSignal = new(0);

    /// <summary>Raised (on the delivering thread) when something lands in the inbox.</summary>
    public event Action? InboxDelivered;

    /// <summary>Queues text for the model: delivered with the next model call of a running turn, or by a new turn the
    /// surface starts when the session is idle (<see cref="RunInboxTurnAsync"/>).</summary>
    public void Deliver(string text)
    {
        _inbox.Enqueue(text);
        _inboxSignal.Release();
        InboxDelivered?.Invoke();
    }

    public bool HasInbox => !_inbox.IsEmpty;

    internal List<ContentPart> DrainInbox()
    {
        var parts = new List<ContentPart>();
        while (_inbox.TryDequeue(out var text)) parts.Add(new TextPart(text));
        return parts;
    }

    /// <summary>Waits until the inbox has something (true) or the timeout passes (false).</summary>
    public async Task<bool> WaitForInboxAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (HasInbox) return true;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!await _inboxSignal.WaitAsync(deadline - DateTime.UtcNow, ct).ConfigureAwait(false)) return HasInbox;
            if (HasInbox) return true;
        }
        return HasInbox;
    }

    /// <summary>Background work that will still deliver to this session (running shells with notifications, agents, monitors).</summary>
    public int PendingBackgroundWork => Runtime.Background.RunningFor(this);

    /// <summary>Non-interactive hosts (<c>dotcode -p</c>): after the last turn, waits for background shells and agents
    /// (not monitors, which may never end) and runs a turn for their notifications, until nothing is pending.
    /// <paramref name="waiting"/> is told how many tasks are still running each time the wait starts.</summary>
    public async Task<TurnResult> ContinueWithBackgroundAsync(TurnResult last, Action<int>? waiting, CancellationToken ct, Action<TurnResult>? onTurn = null)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!HasInbox)
            {
                var pending = Runtime.Background.RunningFor(this, includeMonitors: false);
                if (pending == 0) break;
                waiting?.Invoke(pending);
                while (!HasInbox && Runtime.Background.RunningFor(this, includeMonitors: false) > 0)
                    await WaitForInboxAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                if (!HasInbox) break;
            }
            last = await RunInboxTurnAsync(ct).ConfigureAwait(false);
            onTurn?.Invoke(last);
        }
        return last;
    }

    /// <summary>Runs a turn whose only input is the inbox (background notifications), when the session is idle.</summary>
    public Task<TurnResult> RunInboxTurnAsync(CancellationToken ct) => RunTurnAsync("", null, ct, isMeta: true);

    /// <summary>The main session at the top of the subagent chain.</summary>
    public AgentSession Root { get { var s = this; while (s.Parent is not null) s = s.Parent; return s; } }
    public PermissionMode Mode { get; private set; }
    public bool BypassAvailable { get; }
    /// <summary>Auto mode is part of the Shift+Tab cycle (enabled in settings or started in auto mode).</summary>
    public bool AutoModeAvailable { get; }
    /// <summary>Set when web/MCP content was read during the current turn (auto mode treats later actions with suspicion).</summary>
    public bool UntrustedContentThisTurn { get; internal set; }
    public ResolvedModel Model { get; private set; }
    public ReasoningEffort Effort { get; set; }
    public PermissionEngine Permissions { get; }
    public FileStateCache FileState { get; } = new();
    public CheckpointManager Checkpoints { get; }
    public SessionStore? Store { get; internal set; }
    public IAgentEventSink Sink { get; set; } = NullEventSink.Instance;
    public IInteractionHandler Interaction { get; set; } = NonInteractiveHandler.Instance;
    public AgentSession? Parent { get; }
    public string? ParentToolUseId { get; init; }
    public AgentDefinition? AgentDefinition { get; init; }
    /// <summary>Tools registered by an SDK host (executed via callback).</summary>
    public List<Tool> ExtraTools { get; } = [];
    public string? Title { get; set; }
    public string? OutputStyle { get; set; }
    public string? CustomSystemPrompt { get; set; }
    public string? AppendSystemPrompt { get; set; }
    public int? MaxTurns { get; set; }

    public Usage TotalUsage { get; private set; } = Usage.Zero;
    public decimal TotalCostUsd { get; private set; }
    public Dictionary<string, (Usage Usage, decimal Cost)> UsageByModel { get; } = [];
    public long LastContextTokens { get; private set; }
    public TimeSpan ApiDuration { get; private set; }
    public int ModelCalls { get; private set; }
    public bool IsBusy { get; private set; }
    public bool IsSubagent => Parent is not null;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    /// <summary>When the last turn finished (idle compaction measures from here).</summary>
    public DateTimeOffset? LastTurnEndedAt { get; private set; }
    private bool _idleCompacted;
    internal bool RejectedThisTurn { get; set; }
    internal int MessagesAtLastCall { get; set; }

    internal AgentSession(AgentRuntime runtime, string id, ResolvedModel model, AgentSession? parent)
    {
        Runtime = runtime;
        Id = id;
        Model = model;
        Parent = parent;
        _permissionGate = parent?._permissionGate ?? new SemaphoreSlim(1, 1);
        Permissions = parent?.Permissions ?? new PermissionEngine(runtime.Settings, runtime.Cwd, runtime.ProjectRoot,
            runtime.Options.AllowedTools, runtime.Options.DisallowedTools, runtime.Options.AddDirs);
        Mode = parent?.Mode ?? runtime.InitialMode();
        BypassAvailable = parent?.BypassAvailable ?? (Mode == PermissionMode.BypassPermissions || runtime.Options.AllowDangerouslySkipPermissions) && !Permissions.BypassDisabled;
        AutoModeAvailable = parent?.AutoModeAvailable ?? (Mode == PermissionMode.Auto || runtime.Settings.Permissions?.AutoMode?.Enabled == true);
        Effort = parent?.Effort ?? runtime.InitialEffort();
        Tasks = parent?.Tasks ?? new TaskBoard();
        Scheduler = parent?.Scheduler ?? new Background.Scheduler(this);
        if (parent is null) runtime.ElicitationSession = this;
        Checkpoints = parent?.Checkpoints ?? new CheckpointManager(Path.Combine(DotCodePaths.ProjectDataDir(runtime.Cwd), "checkpoints", id));
        OutputStyle = runtime.Options.OutputStyle ?? runtime.Settings.OutputStyle;
        CustomSystemPrompt = runtime.Options.SystemPrompt;
        AppendSystemPrompt = runtime.Options.AppendSystemPrompt;
        MaxTurns = runtime.Options.MaxTurns ?? runtime.Settings.MaxTurns;
        if (parent is not null)
        {
            Sink = parent.Sink;
            Interaction = parent.Interaction;
        }
    }

    public void Emit(AgentEvent e) => Sink.Emit(e with { SessionId = Parent?.Id ?? Id, ParentToolUseId = e.ParentToolUseId ?? ParentToolUseId });

    public void AppendMessage(Message m)
    {
        lock (_messageGate) Messages.Add(m);
        Store?.AppendMessage(m);
    }

    public void SetMode(PermissionMode mode)
    {
        if (mode == PermissionMode.BypassPermissions && !BypassAvailable) return;
        if (Mode == mode) return;
        Mode = mode;
        Emit(new ModeChangedEvent(mode.ToSetting()));
    }

    /// <summary>The session runs on the "auto" model: each user prompt picks the model (see <see cref="AutoModelRouter"/>).</summary>
    public bool AutoModel { get; internal set; }

    public void SetModel(string reference)
    {
        Model = Runtime.Router.Resolve(reference, Runtime.MainModelReference);
        AutoModel = Runtime.Router.IsAuto(reference, Runtime.MainModelReference);
        Store?.AppendModel(AutoModel ? AutoModelRouter.Reference : Model.Qualified);
        Emit(new ModelChangedEvent(Model.Qualified));
        if (AutoModel) Runtime.Router.Auto.RefreshProfilesInBackground();
    }

    /// <summary>"auto": picks the model for this prompt and switches to it (between turns only).</summary>
    private void ApplyAutoModel(string prompt, IReadOnlyList<ContentPart>? attachments)
    {
        AutoChoice? choice;
        try
        {
            choice = Runtime.Router.Auto.ChooseFor(prompt, attachments?.Any(a => a is ImagePart) == true, LastContextTokens, Mode == PermissionMode.Plan, Model.Qualified);
        }
        catch (InvalidOperationException) { return; }
        if (choice is null) return;
        if (!choice.Reference.Equals(Model.Qualified, StringComparison.OrdinalIgnoreCase))
        {
            try { Model = Runtime.Router.Resolve(choice.Reference, Runtime.MainModelReference); }
            catch (InvalidOperationException ex)
            {
                Emit(new NoticeEvent(NoticeLevel.Warning, $"auto: could not use {choice.Reference}: {ex.Message}"));
                return;
            }
            Emit(new ModelChangedEvent(Model.Qualified));
        }
        Emit(new NoticeEvent(NoticeLevel.Info, "auto: " + choice.Reason));
    }

    public void SetTodos(List<TodoItem> todos)
    {
        Todos = todos;
        Emit(new TodoUpdatedEvent(todos));
    }

    internal void RestoreTodosFromHistory()
    {
        // Deferred tools the conversation already used stay loaded after a resume.
        LoadDeferredTools(Messages.SelectMany(m => m.ToolUses).Select(t => t.Name).Where(n => n.StartsWith("mcp__", StringComparison.Ordinal)));
        if (Runtime.TaskToolsEnabled || Messages.Any(m => m.ToolUses.Any(t => t.Name is "TaskCreate" or "TaskUpdate")))
        {
            // Replay task operations in order: ids are assigned sequentially, so the board comes back identical.
            var board = new TaskBoard();
            foreach (var call in Messages.SelectMany(m => m.ToolUses))
            {
                if (call.Name == "TaskCreate") board.Create(call.Input.GetString("subject") ?? "", call.Input.GetString("description") ?? "", call.Input.GetString("activeForm"));
                else if (call.Name == "TaskUpdate" && call.Input.GetProp("taskId") is { } id)
                    board.Update(id.ValueKind == JsonValueKind.Number ? id.GetRawText() : id.GetString() ?? "", call.Input);
            }
            Tasks.ReplaceWith(board);
            Todos = Tasks.ToTodos();
            return;
        }
        for (var i = Messages.Count - 1; i >= 0; i--)
        {
            var call = Messages[i].ToolUses.LastOrDefault(t => t.Name == "TodoWrite");
            if (call is null) continue;
            Todos = TodoWriteTool.Parse(call.Input);
            return;
        }
    }

    // ---------------- tools ----------------

    public IReadOnlyList<Tool> GetTools()
    {
        IEnumerable<Tool> tools = Runtime.BuiltinTools.Where(t => t.IsEnabled(this));
        if (Runtime.Options.Tools is { Count: > 0 } whitelist)
            tools = tools.Where(t => whitelist.Contains(t.Name, StringComparer.OrdinalIgnoreCase));
        tools = tools.Concat(Runtime.Mcp.CreateTools()).Concat(ExtraTools);

        var deniedWholeTools = Permissions.DenyRules.Where(r => r.Specifier is null).ToList();
        tools = tools.Where(t => !deniedWholeTools.Any(r => r.MatchesTool(t.Name)));

        if (IsSubagent)
        {
            tools = tools.Where(t => t.Name is not ("Agent" or "ExitPlanMode" or "AskUserQuestion"));
            if (AgentDefinition?.Tools is { } allowed)
                tools = tools.Where(t => allowed.Contains(t.Name, StringComparer.OrdinalIgnoreCase) || allowed.Any(a => a.StartsWith("mcp__", StringComparison.Ordinal) && t.Name.StartsWith(a, StringComparison.Ordinal)));
            if (AgentDefinition?.DisallowedTools is { } disallowed)
                tools = tools.Where(t => !disallowed.Contains(t.Name, StringComparer.OrdinalIgnoreCase));
        }
        // De-duplicate by name (host tools can shadow built-ins).
        return tools.GroupBy(t => t.Name).Select(g => g.Last()).ToList();
    }

    // ---------------- deferred tools (ToolSearch) ----------------

    private readonly HashSet<string> _loadedDeferred = new(StringComparer.Ordinal);
    private readonly Lock _deferredGate = new();

    /// <summary>MCP tool schemas are deferred when more MCP tools are connected than <c>toolSearchThreshold</c>
    /// (default 40; 0 = always, -1 = never). Models that can't handle it can turn it off.</summary>
    public bool ToolSearchActive
    {
        get
        {
            var threshold = Runtime.Settings.ToolSearchThreshold ?? 40;
            if (threshold < 0) return false;
            if (Runtime.Options.Tools is { Count: > 0 } whitelist && !whitelist.Contains("ToolSearch", StringComparer.OrdinalIgnoreCase)) return false;
            var count = Runtime.Mcp.CreateTools().Count(t => t.Name.StartsWith("mcp__", StringComparison.Ordinal));
            return count > 0 && count > threshold;
        }
    }

    /// <summary>Tools whose schemas are not sent until ToolSearch loads them.</summary>
    public IReadOnlyList<Tool> DeferredTools() =>
        ToolSearchActive ? [.. GetTools().Where(t => t.Name.StartsWith("mcp__", StringComparison.Ordinal))] : [];

    public void LoadDeferredTools(IEnumerable<string> names)
    {
        lock (_deferredGate) foreach (var n in names) _loadedDeferred.Add(n);
    }

    public bool IsDeferredLoaded(string name) { lock (_deferredGate) return _loadedDeferred.Contains(name); }

    /// <summary>Tools sent with a model request: everything except deferred tools that haven't been loaded.</summary>
    public IReadOnlyList<Tool> GetRequestTools()
    {
        var tools = GetTools();
        if (!ToolSearchActive) return tools;
        lock (_deferredGate)
            return [.. tools.Where(t => !t.Name.StartsWith("mcp__", StringComparison.Ordinal) || _loadedDeferred.Contains(t.Name))];
    }

    /// <summary>Names of deferred tools not loaded yet (listed in the system prompt).</summary>
    public IReadOnlyList<string> UnloadedDeferredToolNames()
    {
        var deferred = DeferredTools();
        lock (_deferredGate) return [.. deferred.Where(t => !_loadedDeferred.Contains(t.Name)).Select(t => t.Name)];
    }

    public Tool? FindTool(string name) => GetTools().FirstOrDefault(t => t.Name == name)
        ?? GetTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    internal async ValueTask<PermissionDecision> RequestPermissionAsync(PermissionRequest request, CancellationToken ct)
    {
        await _permissionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Runtime.Hooks.Has(HookEvents.Notification))
                _ = Runtime.Hooks.RunAsync(HookEvents.Notification, "permission_prompt", w =>
                {
                    w.WriteString("message", $"DotCode needs your permission to use {request.ToolName}");
                    w.WriteString("notification_type", "permission_prompt");
                }, Id, Store?.FilePath ?? "", ct);
            return await Interaction.RequestPermissionAsync(request, ct).ConfigureAwait(false);
        }
        finally { _permissionGate.Release(); }
    }

    // ---------------- the agent loop ----------------

    /// <summary>Runs one user turn to completion (possibly many model calls and tool executions).</summary>
    /// <summary>Runs what <see cref="CommandExpander.ExpandAsync"/> produced: a workflow, an error for a command that
    /// can't run, or a single turn.</summary>
    public async Task<TurnResult> RunExpandedAsync(ExpandedPrompt expanded, IReadOnlyList<ContentPart>? attachments = null, CancellationToken ct = default)
    {
        if (expanded.Error is { } error)
        {
            Emit(new ErrorEvent("invalid_command", error, false));
            return new TurnResult(StopReason.Error, "", Usage.Zero, 0, TimeSpan.Zero, true, error);
        }
        if (expanded.Workflow is { } wf) return await WorkflowRunner.RunAsync(this, wf, expanded.WorkflowArgs, ct).ConfigureAwait(false);
        return await RunTurnAsync(expanded.Prompt, attachments, ct).ConfigureAwait(false);
    }

    public async Task<TurnResult> RunTurnAsync(string prompt, IReadOnlyList<ContentPart>? attachments = null, CancellationToken ct = default, bool isMeta = false)
    {
        var sw = Stopwatch.StartNew();
        var turnUsage = Usage.Zero;
        var turnCost = 0m;
        var calls = 0;
        var lastText = "";
        var stop = StopReason.EndTurn;
        IsBusy = true;
        if (AutoModel && !isMeta && prompt.Length > 0) ApplyAutoModel(prompt, attachments);
        RejectedThisTurn = false;
        if (!IsSubagent) UntrustedContentThisTurn = false;
        _stopHookRetries = 0;
        var turnId = Guid.NewGuid().ToString("n");
        if (!IsSubagent) Checkpoints.CurrentTurnId = turnId;
        using var activity = Telemetry.Source.StartActivity(IsSubagent ? $"invoke_agent {AgentDefinition?.QualifiedName ?? "general-purpose"}" : "dotcode.turn");
        activity?.SetTag("session.id", Parent?.Id ?? Id);
        activity?.SetTag("gen_ai.conversation.id", Parent?.Id ?? Id);
        if (IsSubagent)
        {
            activity?.SetTag("gen_ai.operation.name", "invoke_agent");
            activity?.SetTag("gen_ai.agent.name", AgentDefinition?.QualifiedName ?? "general-purpose");
            activity?.SetTag("gen_ai.agent.id", Id);
        }
        activity?.SetTag("dotcode.turn.id", turnId);
        activity?.SetTag("gen_ai.request.model", Model.Qualified);
        activity?.SetTag("dotcode.permission.mode", Mode.ToSetting());
        if (activity is not null && OtelConfig.Resolve(Runtime.Settings)?.LogPrompts == true) activity.SetTag("dotcode.prompt", AuditLog.Redact(prompt));
        if (!IsSubagent && !isMeta && Runtime.Settings.Audit?.IncludePrompts == true)
            try { Runtime.Audit?.Write("user_prompt", Id, Runtime.Cwd, w => w.WriteString("prompt", AuditLog.Redact(TextUtil.Truncate(prompt, 8000)))); }
            catch (IOException) { }

        try
        {
            await Runtime.McpReady.WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { }

        await _turnGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // UserPromptSubmit hooks can block the prompt or add context.
            var parts = new List<ContentPart>();
            if (!IsSubagent && prompt.Length > 0 && Runtime.Hooks.Has(HookEvents.UserPromptSubmit))
            {
                var hook = await Runtime.Hooks.RunAsync(HookEvents.UserPromptSubmit, null, w => w.WriteString("prompt", prompt), Id, Store?.FilePath ?? "", ct).ConfigureAwait(false);
                foreach (var m in hook.SystemMessages) Emit(new NoticeEvent(NoticeLevel.Warning, m));
                if (hook.Block || hook.StopAgent)
                {
                    var reason = hook.Reason ?? hook.StopReason ?? "blocked";
                    Emit(new NoticeEvent(NoticeLevel.Error, $"Prompt blocked by UserPromptSubmit hook: {reason}"));
                    return Finish(StopReason.EndTurn, "", true, $"Prompt blocked by hook: {reason}");
                }
                foreach (var ctx in hook.AdditionalContext) parts.Add(new TextPart($"<system-reminder>\n{ctx}\n</system-reminder>"));
            }

            var userParts = new List<ContentPart>();
            if (prompt.Length > 0 || !isMeta) userParts.Add(new TextPart(prompt));
            userParts.AddRange(DrainInbox());
            if (userParts.Count == 0 && attachments is not { Count: > 0 }) return Finish(StopReason.EndTurn, "", false, null);
            userParts.AddRange(MentionResolver.Resolve(prompt, this));
            if (attachments is not null) userParts.AddRange(attachments);
            userParts.AddRange(parts);
            var userMessage = new Message { Role = Role.User, Content = userParts, Id = turnId, IsMeta = isMeta };
            AppendMessage(userMessage);
            if (!isMeta) Emit(new UserMessageEvent(prompt));

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (MaxTurns is { } max && calls >= max)
                {
                    Emit(new NoticeEvent(NoticeLevel.Warning, $"Reached max turns ({max})"));
                    stop = StopReason.MaxTokens;
                    break;
                }

                await EnsureContextBudgetAsync(ct).ConfigureAwait(false);
                var (assistant, reason, usage) = await CallModelAsync(ct).ConfigureAwait(false);
                calls++;
                stop = reason;
                var cost = Model.Capabilities.EstimateCost(usage);
                turnUsage += usage;
                turnCost += cost;
                RecordUsage(usage, cost);
                if (assistant.Content.Count > 0) AppendMessage(assistant);
                MessagesAtLastCall = Messages.Count;

                var toolUses = assistant.ToolUses.ToList();
                var text = assistant.Text;
                if (text.Length > 0) lastText = text;
                Emit(new AssistantMessageEvent(assistant.Id, text, assistant.Content.OfType<ThinkingPart>().FirstOrDefault()?.Text,
                    [.. toolUses.Select(t => new ToolCallInfo(t.Id, t.Name, t.Input))], Model.Qualified));

                if (toolUses.Count == 0)
                {
                    if (reason == StopReason.MaxTokens) Emit(new NoticeEvent(NoticeLevel.Warning, "Response was cut off (max output tokens reached)."));
                    if (reason == StopReason.Refusal) Emit(new NoticeEvent(NoticeLevel.Warning, "The model declined to respond."));
                    var hookEvent = IsSubagent ? HookEvents.SubagentStop : HookEvents.Stop;
                    if (Runtime.Hooks.Has(hookEvent) && _stopHookRetries < 3)
                    {
                        var agentType = AgentDefinition?.QualifiedName;
                        var hook = await Runtime.Hooks.RunAsync(hookEvent, agentType, w =>
                        {
                            w.WriteBoolean("stop_hook_active", _stopHookRetries > 0);
                            if (agentType is not null) { w.WriteString("agent_id", Id); w.WriteString("agent_type", agentType); }
                            w.WriteString("last_assistant_message", text.Length > 20_000 ? text[..20_000] : text);
                        }, Id, Store?.FilePath ?? "", ct).ConfigureAwait(false);
                        if (hook.Block && hook.Reason is { } feedback)
                        {
                            _stopHookRetries++;
                            AppendMessage(Message.User($"<system-reminder>Stop hook feedback:\n{feedback}\n</system-reminder>", isMeta: true));
                            continue;
                        }
                    }
                    break;
                }

                var results = await ToolExecutor.RunAsync(this, toolUses, ct).ConfigureAwait(false);
                // Notifications that arrived while tools ran ride along with the results.
                AppendMessage(Message.User([.. results, .. DrainInbox()]));
                if (StopRequested is { } stopReason)
                {
                    Emit(new NoticeEvent(NoticeLevel.Info, stopReason));
                    StopRequested = null;
                    break;
                }
                // A plain rejection (no feedback) ends the turn and waits for the user, like Claude Code.
                if (RejectedThisTurn) { stop = StopReason.EndTurn; break; }
            }
            return Finish(stop, lastText, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RepairAfterInterrupt();
            return Finish(StopReason.Aborted, lastText, false, "Interrupted by user");
        }
        catch (ModelProviderException ex)
        {
            Emit(new ErrorEvent(ex.Code, ex.Message, ex.Retryable));
            RepairAfterInterrupt(addMarker: false);
            if (Runtime.Hooks.Has(HookEvents.StopFailure))
                try
                {
                    await Runtime.Hooks.RunAsync(HookEvents.StopFailure, ex.Code, w =>
                    {
                        w.WriteString("error", ex.Code);
                        w.WriteString("error_details", ex.Message);
                        w.WriteBoolean("retryable", ex.Retryable);
                        if (AgentDefinition is { } ad) w.WriteString("agent_type", ad.QualifiedName);
                    }, Id, Store?.FilePath ?? "", CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception) { /* output is ignored; never mask the original error */ }
            return Finish(StopReason.Error, lastText, true, ex.Message);
        }
        finally
        {
            IsBusy = false;
            if (!IsSubagent) Checkpoints.CurrentTurnId = null;
            _turnGate.Release();
        }

        TurnResult Finish(StopReason reason, string text, bool isError, string? error)
        {
            var result = new TurnResult(reason, text, turnUsage, turnCost, sw.Elapsed, isError, error, calls);
            if (activity is not null)
            {
                activity.SetTag("dotcode.stop_reason", reason.ToString());
                activity.SetTag("dotcode.model_calls", calls);
                activity.SetTag("gen_ai.usage.input_tokens", turnUsage.InputTokens);
                activity.SetTag("gen_ai.usage.output_tokens", turnUsage.OutputTokens);
                activity.SetTag("dotcode.cost_usd", (double)turnCost);
                if (isError) activity.SetStatus(ActivityStatusCode.Error, error);
            }
            if (!IsSubagent) Telemetry.Turns.Add(1, new KeyValuePair<string, object?>("stop_reason", reason.ToString()));
            if (!IsSubagent && Runtime.Audit is { } audit)
                try
                {
                    audit.Write("turn_end", Id, Runtime.Cwd, w =>
                    {
                        w.WriteString("turn_id", turnId);
                        w.WriteString("stop_reason", reason.ToString());
                        w.WriteNumber("model_calls", calls);
                        w.WriteNumber("input_tokens", turnUsage.InputTokens);
                        w.WriteNumber("output_tokens", turnUsage.OutputTokens);
                        w.WriteNumber("cost_usd", turnCost);
                        if (error is not null) w.WriteString("error", error);
                    });
                }
                catch (IOException) { }
            LastTurnEndedAt = DateTimeOffset.UtcNow;
            _idleCompacted = false;
            Emit(new TurnCompletedEvent(reason, text, turnUsage, turnCost, (long)sw.Elapsed.TotalMilliseconds, calls, isError));
            if (!IsSubagent && Title is null && !isError && calls > 0) _ = GenerateTitleAsync();
            CheckBudget();
            return result;
        }
    }

    /// <summary>Set by tools/hooks to end the turn after the current tool batch.</summary>
    internal string? StopRequested { get; set; }

    private void RecordUsage(Usage usage, decimal cost)
    {
        Telemetry.RecordUsage(Model.Qualified, Model.ProviderName, usage, cost);
        TotalUsage += usage;
        TotalCostUsd += cost;
        var key = Model.Qualified;
        UsageByModel[key] = UsageByModel.TryGetValue(key, out var prev) ? (prev.Usage + usage, prev.Cost + cost) : (usage, cost);
        if (usage.ContextTokens > 0) LastContextTokens = usage.ContextTokens;
        Parent?.RecordChildUsage(usage, cost, key);
        Emit(new UsageUpdatedEvent(usage, TotalUsage, TotalCostUsd, LastContextTokens, Model.Capabilities.ContextWindow));
    }

    /// <summary>Usage of helper model calls (auto-mode classifier, titles) counted toward session cost.</summary>
    internal void RecordAuxiliaryUsage(Usage usage, ResolvedModel model)
    {
        var cost = model.Capabilities.EstimateCost(usage);
        Telemetry.RecordUsage(model.Qualified, model.ProviderName, usage, cost);
        var root = this;
        while (root.Parent is not null) root = root.Parent;
        root.RecordChildUsage(usage, cost, model.Qualified);
    }

    private void RecordChildUsage(Usage usage, decimal cost, string key)
    {
        TotalUsage += usage;
        TotalCostUsd += cost;
        UsageByModel[key] = UsageByModel.TryGetValue(key, out var prev) ? (prev.Usage + usage, prev.Cost + cost) : (usage, cost);
        Parent?.RecordChildUsage(usage, cost, key);
    }

    private void CheckBudget()
    {
        if (Runtime.Settings.Budget?.MaxUsdPerSession is not { } max || TotalCostUsd < max || IsSubagent) return;
        Emit(new NoticeEvent(NoticeLevel.Warning, $"Session cost ${TotalCostUsd:0.00} exceeded budget ${max:0.00}."));
    }

    /// <summary>Keeps history valid after an interruption: every tool_use gets a tool_result.</summary>
    private void RepairAfterInterrupt(bool addMarker = true)
    {
        lock (_messageGate)
        {
            if (Messages.Count > 0 && Messages[^1] is { Role: Role.Assistant } last && last.ToolUses.Any())
            {
                var results = last.ToolUses.Select(t => (ContentPart)ToolResultPart.FromText(t.Id, "Interrupted by user", true)).ToList();
                var m = Message.User(results);
                Messages.Add(m);
                Store?.AppendMessage(m);
            }
        }
        if (addMarker) AppendMessage(Message.User("[Request interrupted by user]", isMeta: true));
    }

    // ---------------- moving a running foreground shell to the background (Ctrl+B) ----------------

    private TaskCompletionSource _backgroundSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _foregroundShells;

    /// <summary>Foreground shell commands currently running in this session tree.</summary>
    public int ForegroundShellCount => Volatile.Read(ref Root._foregroundShells);

    internal Task EnterForegroundShell()
    {
        Interlocked.Increment(ref _foregroundShells);
        return Volatile.Read(ref _backgroundSignal).Task;
    }

    internal void ExitForegroundShell() => Interlocked.Decrement(ref _foregroundShells);

    /// <summary>Moves the running foreground shell commands to the background (they notify when they finish);
    /// returns false when none was running.</summary>
    public bool RequestBackground()
    {
        var root = Root;
        if (root.ForegroundShellCount == 0) return false;
        Interlocked.Exchange(ref root._backgroundSignal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return true;
    }

    /// <summary>Scales retry waits (tests only).</summary>
    internal static double RetryDelayScale { get; set; } = 1;

    /// <summary>Unattended retry applies: explicit setting, <c>DOTCODE_UNATTENDED_RETRY</c>, else non-interactive hosts.</summary>
    public bool UnattendedRetryEnabled =>
        Runtime.Settings.UnattendedRetry ?? (Environment.GetEnvironmentVariable("DOTCODE_UNATTENDED_RETRY") is { Length: > 0 } env ? env is "1" or "true" : !Runtime.Options.Interactive);

    /// <summary>Streams one model call with retry/backoff for transient errors and model fallback chains.</summary>
    private async Task<(Message Assistant, StopReason Reason, Usage Usage)> CallModelAsync(CancellationToken ct)
    {
        const int maxRetries = 8;
        var attempt = 0;
        var unattendedWaited = TimeSpan.Zero;
        var fallbackIndex = 0;
        IReadOnlyList<string>? chain = null;
        var compactedForLength = false;
        while (true)
        {
            var request = PromptBuilder.Build(this);
            var parts = new List<ContentPart>();
            var usage = Usage.Zero;
            StopReason? reason = null;
            var callWatch = Stopwatch.StartNew();
            using var activity = Telemetry.Source.StartActivity($"chat {Model.Model}", ActivityKind.Client);
            activity?.SetTag("gen_ai.operation.name", "chat");
            activity?.SetTag("gen_ai.provider.name", Model.ProviderName);
            activity?.SetTag("gen_ai.system", Model.ProviderName);   // pre-1.37 name, kept for existing dashboards
            activity?.SetTag("gen_ai.request.model", Model.Model);
            activity?.SetTag("gen_ai.conversation.id", Parent?.Id ?? Id);
            activity?.SetTag("gen_ai.request.max_tokens", request.MaxOutputTokens);
            if (request.Temperature is { } temperature) activity?.SetTag("gen_ai.request.temperature", temperature);
            string? responseId = null, responseModel = null;
            try
            {
                await foreach (var ev in Model.Provider.StreamAsync(request, ct).ConfigureAwait(false))
                {
                    switch (ev)
                    {
                        case TextDelta td: Emit(new AssistantTextDeltaEvent(td.Text)); break;
                        case ThinkingDelta th: Emit(new AssistantThinkingDeltaEvent(th.Text)); break;
                        case ContentBlockCompleted cb: parts.Add(cb.Part); break;
                        case UsageUpdated uu: usage = uu.Usage; break;
                        case MessageStarted st: (responseId, responseModel) = (st.Id, st.Model); break;
                        case MessageStopped ms:
                            reason = ms.Reason;
                            if (ms.Usage is not null) usage = ms.Usage;
                            break;
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (reason is null) throw new ModelProviderException(Model.ProviderName, "network", "Stream ended unexpectedly", true);
                ModelCalls++;
                ApiDuration += callWatch.Elapsed;
                Telemetry.LlmDuration.Record(callWatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("gen_ai.request.model", Model.Qualified), new("outcome", "ok"));
                if (activity is not null)
                {
                    activity.SetTag("gen_ai.response.finish_reasons", reason.Value.ToString());
                    activity.SetTag("gen_ai.usage.input_tokens", usage.InputTokens + usage.CacheReadTokens + usage.CacheWriteTokens);
                    activity.SetTag("gen_ai.usage.output_tokens", usage.OutputTokens);
                    activity.SetTag("gen_ai.usage.cache_read.input_tokens", usage.CacheReadTokens);
                    activity.SetTag("gen_ai.usage.cache_creation.input_tokens", usage.CacheWriteTokens);
                    if (usage.CacheWrite1hTokens > 0) activity.SetTag("dotcode.usage.cache_creation_1h.input_tokens", usage.CacheWrite1hTokens);
                    if (responseId is not null) activity.SetTag("gen_ai.response.id", responseId);
                    activity.SetTag("gen_ai.response.model", responseModel ?? Model.Model);
                }
                Telemetry.RecordCall(Model.Model, Model.ProviderName, usage, callWatch.Elapsed, null);
                if (reason == StopReason.Refusal)
                    Telemetry.Event("safety_event", new("session.id", Parent?.Id ?? Id), new("kind", "model_refusal"), new("gen_ai.request.model", Model.Qualified));
                // Order: thinking, text, tool calls (stable for all providers).
                var ordered = parts.OfType<ThinkingPart>().Cast<ContentPart>()
                    .Concat(parts.Where(p => p is not ThinkingPart and not ToolUsePart))
                    .Concat(parts.OfType<ToolUsePart>()).ToList();
                var message = new Message { Role = Role.Assistant, Content = ordered, ProviderId = Model.ProviderName, ModelId = Model.Model, Usage = usage };
                return (message, reason.Value, usage);
            }
            catch (ModelProviderException ex) when (!ct.IsCancellationRequested)
            {
                activity?.SetStatus(ActivityStatusCode.Error, ex.Code);
                activity?.SetTag("error.type", ex.Code);
                Telemetry.RecordCall(Model.Model, Model.ProviderName, Usage.Zero, callWatch.Elapsed, ex.Code);
                Telemetry.LlmDuration.Record(callWatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("gen_ai.request.model", Model.Qualified), new("outcome", ex.Code));
                if (ex.Code == "context_length" && !compactedForLength)
                {
                    compactedForLength = true;
                    Emit(new NoticeEvent(NoticeLevel.Warning, "Context too long for the model; compacting conversation…"));
                    await Compactor.CompactAsync(this, null, automatic: true, ct).ConfigureAwait(false);
                    continue;
                }
                if (ex.Retryable && attempt < maxRetries)
                {
                    attempt++;
                    var delay = (ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(60, 0.5 * Math.Pow(2, attempt)) + Random.Shared.NextDouble())) * RetryDelayScale;
                    Emit(new RetryEvent(attempt, maxRetries, delay.TotalSeconds, ex.Message));
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }
                chain ??= Runtime.Options.FallbackModel is { } fb ? [fb] : Runtime.Router.FallbackChain(ex.Code);
                if (fallbackIndex < chain.Count)
                {
                    var from = Model.Qualified;
                    try
                    {
                        Model = Runtime.Router.Resolve(chain[fallbackIndex++], Runtime.MainModelReference);
                        Emit(new ModelFallbackEvent(from, Model.Qualified, ex.Code));
                        attempt = 0;
                        continue;
                    }
                    catch (InvalidOperationException) { }
                }
                // Unattended: rate limits and overload are temporary, so a run nobody watches keeps waiting (bounded).
                if (ex.Code is "rate_limit" or "overloaded" && UnattendedRetryEnabled)
                {
                    var budget = TimeSpan.FromMinutes(Math.Max(1, Runtime.Settings.UnattendedRetryMaxMinutes ?? 60));
                    if (unattendedWaited < budget)
                    {
                        attempt++;
                        var wait = ex.RetryAfter ?? TimeSpan.FromSeconds(60);
                        wait = TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 5, 300));
                        if (wait > budget - unattendedWaited) wait = budget - unattendedWaited;
                        unattendedWaited += wait;
                        var scaled = wait * RetryDelayScale;
                        Emit(new RetryEvent(attempt, maxRetries, scaled.TotalSeconds, $"{ex.Message} (unattended retry: waited {TextUtil.FormatDuration(unattendedWaited)} of {TextUtil.FormatDuration(budget)})"));
                        await Task.Delay(scaled, ct).ConfigureAwait(false);
                        continue;
                    }
                }
                throw;
            }
        }
    }

    private async Task EnsureContextBudgetAsync(CancellationToken ct)
    {
        if (Runtime.Settings.AutoCompact == false) return;
        var window = Model.Capabilities.ContextWindow;
        if (AgentDefinition?.AutoCompactWindow is { } agentWindow && agentWindow < window) window = agentWindow;
        var reserve = Math.Min(Model.Capabilities.MaxOutputTokens, 20_000);
        var threshold = Runtime.Settings.AutoCompactThreshold ?? 0.85;
        var estimate = EstimateContextTokens();
        if (estimate < (window - reserve) * threshold) return;
        if (PromptBuilder.WindowMessages(this).Count < 3) return;
        await Compactor.CompactAsync(this, null, automatic: true, ct).ConfigureAwait(false);
    }

    /// <summary>Tokens the next request will occupy: last reported usage plus an estimate for newer messages.</summary>
    public long EstimateContextTokens()
    {
        var window = PromptBuilder.WindowMessages(this);
        if (LastContextTokens == 0 || MessagesAtLastCall == 0 || MessagesAtLastCall > Messages.Count)
            return window.Sum(TextUtil.EstimateTokens) + PromptBuilder.EstimateSystemTokens(this);
        long extra = 0;
        for (var i = MessagesAtLastCall; i < Messages.Count; i++) extra += TextUtil.EstimateTokens(Messages[i]);
        return LastContextTokens + extra;
    }

    internal void ResetContextTracking(long tokens)
    {
        LastContextTokens = tokens;
        MessagesAtLastCall = Messages.Count;
    }

    // ---------------- session operations ----------------

    public void Clear()
    {
        lock (_messageGate) Messages.Clear();
        Todos = [];
        Tasks.Clear();
        LastContextTokens = 0;
        MessagesAtLastCall = 0;
        Store?.AppendClear();
    }

    /// <summary>User turns that can be rewound to (newest last).</summary>
    public IReadOnlyList<Message> UserTurns() =>
        Messages.Where(m => m.Role == Role.User && !m.IsMeta && !m.HasToolResults && m.Content.OfType<TextPart>().Any()).ToList();

    /// <summary>Rewinds conversation (and optionally files) to just before the given user message.</summary>
    public (int RemovedMessages, List<string> RestoredFiles) Rewind(string userMessageId, bool conversation, bool code)
    {
        var index = Messages.FindIndex(m => m.Id == userMessageId);
        if (index < 0) return (0, []);
        var turnIds = Messages.Skip(index).Where(m => m.Role == Role.User && !m.HasToolResults).Select(m => m.Id).ToList();
        var restored = code ? Checkpoints.Restore(turnIds) : [];
        var removed = 0;
        if (conversation)
        {
            lock (_messageGate)
            {
                removed = Messages.Count - index;
                Messages.RemoveRange(index, removed);
            }
            Store?.AppendRewind(index > 0 ? Messages[index - 1].Id : "");
            RestoreTodosFromHistory();
            LastContextTokens = 0;
            MessagesAtLastCall = 0;
        }
        return (removed, restored);
    }

    /// <summary>True when a large conversation has been idle long enough that its prompt cache is about to expire:
    /// compacting now reads the still-cached prefix cheaply, so the next message doesn't reprocess everything.
    /// Requires explicit caching with a 1h TTL (<c>promptCacheTtl: "1h"</c>); with the 5-minute default the cache is
    /// long gone after a real pause, so idle compaction would only add a model call.</summary>
    public bool IdleCompactionDue(DateTimeOffset now)
    {
        var s = Runtime.Settings;
        if (IsBusy || IsSubagent || _idleCompacted || LastTurnEndedAt is not { } ended) return false;
        if (s.IdleCompaction == false || s.AutoCompact == false || s.PromptCaching == false || s.PromptCacheTtl != "1h") return false;
        if (Model.Capabilities.Caching != CachingSupport.ExplicitBreakpoints) return false;
        if (now - ended < TimeSpan.FromMinutes(Math.Max(1, s.IdleCompactAfterMinutes ?? 55))) return false;
        return EstimateContextTokens() >= Math.Max(10_000, s.IdleCompactMinTokens ?? 100_000);
    }

    /// <summary>Runs idle compaction when <see cref="IdleCompactionDue"/>; returns whether it compacted.</summary>
    public async Task<bool> CompactIfIdleAsync(CancellationToken ct)
    {
        if (!IdleCompactionDue(DateTimeOffset.UtcNow) || !_turnGate.Wait(0)) return false;
        try
        {
            if (!IdleCompactionDue(DateTimeOffset.UtcNow)) return false;
            _idleCompacted = true;
            IsBusy = true;
            await Compactor.CompactAsync(this, null, automatic: true, ct,
                notice: "Conversation was idle — compacting it before the prompt cache expires (set \"idleCompaction\": false to turn this off)…").ConfigureAwait(false);
            return true;
        }
        finally
        {
            IsBusy = false;
            _turnGate.Release();
        }
    }

    /// <summary>Checks for idle compaction every 30 seconds until <paramref name="ct"/> is cancelled (hosts without a
    /// UI tick, such as <c>dotcode serve</c>). Failures are reported as notices and never end the loop.</summary>
    public async Task RunIdleCompactionWatcherAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await CompactIfIdleAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { Emit(new NoticeEvent(NoticeLevel.Warning, $"Idle compaction failed: {ex.Message}")); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Names the session (shown in /resume and session lists).</summary>
    public void Rename(string title)
    {
        title = title.Trim();
        if (title.Length == 0) return;
        Title = title;
        Store?.AppendTitle(title);
    }

    /// <summary>Answers a quick side question ("/btw") from the conversation so far without tools and without adding
    /// anything to the history, so it can run while a turn is in progress. Usage counts toward the session.</summary>
    public async Task<string> AskSideQuestionAsync(string question, CancellationToken ct)
    {
        List<Message> snapshot;
        lock (_messageGate) snapshot = [.. Messages];
        var request = PromptBuilder.Build(this, snapshot);
        var messages = request.Messages.ToList();
        var ask = "<system-reminder>This is a side question from the user. Answer it briefly from what you already know about the conversation and the codebase; you cannot use tools for this answer, and it does not interrupt the current task.</system-reminder>\n" + question;
        if (messages.Count > 0 && messages[^1].Role == Role.User)
            messages[^1] = new Message { Role = Role.User, Content = [.. messages[^1].Content, new TextPart(ask)], Id = messages[^1].Id };
        else
            messages.Add(Message.User(ask));
        request = request with { Messages = messages, ToolChoice = ToolChoice.None, Reasoning = null };
        var text = new StringBuilder();
        var usage = Usage.Zero;
        await foreach (var ev in Model.Provider.StreamAsync(request, ct).ConfigureAwait(false))
            switch (ev)
            {
                case ContentBlockCompleted { Part: TextPart t }: text.Append(t.Text); break;
                case MessageStopped { Usage: { } u }: usage = u; break;
            }
        RecordAuxiliaryUsage(usage, Model);
        return text.ToString().Trim();
    }

    public Task CompactAsync(string? instructions, CancellationToken ct) => Compactor.CompactAsync(this, instructions, automatic: false, ct);

    /// <summary>Runs a shell command typed by the user ("!" bash mode) and records it as context for the model.</summary>
    public async Task<string> RunUserShellAsync(string command, CancellationToken ct)
    {
        var toolUseId = "bash_" + Guid.NewGuid().ToString("n")[..12];
        var input = DotCodeJson.Build(w => { w.WriteStartObject(); w.WriteString("command", command); w.WriteEndObject(); });
        var tool = FindTool("Bash") ?? FindTool("PowerShell");
        if (tool is null) return "No shell available";
        Emit(new ToolStartedEvent(toolUseId, tool.Name, $"{tool.Name}({command})", input));
        var sw = Stopwatch.StartNew();
        var result = await tool.ExecuteAsync(input, new ToolContext { Session = this, ToolUseId = toolUseId }, ct).ConfigureAwait(false);
        Emit(new ToolCompletedEvent(toolUseId, tool.Name, result.IsError, result.Summary, result.Text) { DurationMs = sw.ElapsedMilliseconds });
        AppendMessage(Message.User($"<bash-input>{command}</bash-input>", isMeta: true));
        AppendMessage(Message.User($"<bash-stdout>{TextUtil.Truncate(result.Text, 30_000)}</bash-stdout>", isMeta: true));
        return result.Text;
    }

    private async Task GenerateTitleAsync()
    {
        try
        {
            var first = UserTurns().FirstOrDefault()?.Text;
            if (string.IsNullOrWhiteSpace(first)) return;
            var fast = Runtime.Router.Resolve("fast", Runtime.MainModelReference);
            var request = new ModelRequest
            {
                Model = fast.Model,
                System = [new SystemBlock("Write a concise title (max 6 words, no quotes, no trailing punctuation) for a coding session that starts with the user's message below. Reply with the title only.")],
                Messages = [Message.User(first.Length > 2000 ? first[..2000] : first)],
                MaxOutputTokens = 2000,
                Reasoning = new ReasoningOptions(ReasoningEffort.Off),
            };
            var sb = new StringBuilder();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (var ev in fast.Provider.StreamAsync(request, cts.Token).ConfigureAwait(false))
                if (ev is ContentBlockCompleted { Part: TextPart t }) sb.Append(t.Text);
            var title = sb.ToString().Trim().Trim('"', '\'', '.').Split('\n')[0];
            if (title.Length is > 0 and < 100)
            {
                Title = title;
                Store?.AppendTitle(title);
            }
        }
        catch (Exception) { /* titles are best-effort */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (!IsSubagent) Scheduler.Dispose();
        _hookWatchers?.Dispose();
        _localSessions?.Dispose();
        if (!IsSubagent && Runtime.Hooks.Has(HookEvents.SessionEnd))
            await Runtime.Hooks.RunAsync(HookEvents.SessionEnd, "exit", w => w.WriteString("reason", "exit"), Id, Store?.FilePath ?? "", CancellationToken.None).ConfigureAwait(false);
        Store?.Dispose();
    }

    /// <summary>Creates a child session for a subagent (shares permissions, checkpoints, sink and interaction).</summary>
    public AgentSession CreateSubagent(AgentDefinition definition, string toolUseId, ResolvedModel model, Util.WorktreeInfo? worktree = null) =>
        new(Runtime, Guid.NewGuid().ToString(), model, this) { AgentDefinition = definition, ParentToolUseId = toolUseId, Worktree = worktree ?? Worktree };

    private Hooks.HookWatchers? _hookWatchers;
    private Background.LocalSessions? _localSessions;

    /// <summary>Runs an informational hook event (output only surfaces system messages). Safe to discard.</summary>
    public async Task<HookOutcome> FireHookAsync(string eventName, string? matchValue, Action<System.Text.Json.Utf8JsonWriter> payload, CancellationToken ct = default)
    {
        if (!Runtime.Hooks.Has(eventName)) return HookOutcome.None;
        try
        {
            var outcome = await Runtime.Hooks.RunAsync(eventName, matchValue, payload, Id, Store?.FilePath ?? "", ct).ConfigureAwait(false);
            foreach (var m in outcome.SystemMessages) Emit(new NoticeEvent(NoticeLevel.Warning, m));
            return outcome;
        }
        catch (OperationCanceledException) { return HookOutcome.None; }
    }

    /// <summary>InstructionsLoaded for every memory file in the prompt (session start, after compaction).</summary>
    internal async Task FireInstructionsLoadedAsync(string reason, CancellationToken ct)
    {
        if (!Runtime.Hooks.Has(HookEvents.InstructionsLoaded)) return;
        foreach (var file in Runtime.Memory)
            await FireHookAsync(HookEvents.InstructionsLoaded, reason, w =>
            {
                w.WriteString("file_path", file.Path);
                w.WriteString("memory_type", file.Scope.ToString());
                w.WriteString("load_reason", reason);
            }, ct).ConfigureAwait(false);
    }

    public async Task FireSessionStartAsync(string source, CancellationToken ct)
    {
        if (!IsSubagent)
        {
            _hookWatchers ??= Hooks.HookWatchers.Start(this);
            _localSessions ??= Background.LocalSessions.Register(this);
            await FireInstructionsLoadedAsync("session_start", ct).ConfigureAwait(false);
        }
        if (!Runtime.Hooks.Has(HookEvents.SessionStart)) return;
        var hook = await Runtime.Hooks.RunAsync(HookEvents.SessionStart, source, w => w.WriteString("source", source), Id, Store?.FilePath ?? "", ct).ConfigureAwait(false);
        foreach (var ctx in hook.AdditionalContext)
            AppendMessage(Message.User($"<system-reminder>\nSessionStart hook context:\n{ctx}\n</system-reminder>", isMeta: true));
    }
}
