using System.Globalization;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Background;
using DotCode.Engine.Util;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>Runs a long-lived command in the background and turns its output into notifications: every batch of new
/// stdout/stderr lines (flushed each second) is delivered to the session, so the model can react to log lines, test
/// watchers or deploy progress without polling.</summary>
public sealed class MonitorTool : Tool
{
    private const int MaxLinesPerEvent = 60;
    private const int MaxEventsPerMinute = 30;

    public override string Name => "Monitor";
    public override string Description => """
        Starts a background monitor that streams events from a long-running command. Each batch of new output lines (collected for about a second) arrives as a <task-notification>, so you can react without polling; the command's exit arrives as a final notification.
        - Use it for watchers, log tails, test runners in watch mode, deploy/CI progress: anything whose output you want to react to over time. Filter noisy output in the command itself (grep --line-buffered, etc.).
        - Not for one-off commands (use Bash) or commands you only need the final result of (use Bash with run_in_background).
        - Stop it with TaskStop when you no longer need it; timeout_ms stops it automatically.
        - The command runs in the same shell as the Bash tool (PowerShell when Bash is unavailable).
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "command":{"type":"string","description":"Shell command whose output lines become events"},
          "description":{"type":"string","description":"Short description of what is being monitored"},
          "timeout_ms":{"type":"integer","description":"Stop the monitor after this many milliseconds (default: run until the command exits)"}},
         "required":["command","description"]}
        """);
    public override bool IsReadOnly(JsonElement input) => Permissions.ShellCommand.IsReadOnly(Str(input, "command"));
    public override bool IsConcurrencySafe(JsonElement input) => false;
    public override string DisplayName(JsonElement input, AgentSession s) => $"Monitor({TextUtil.FirstLine(Str(input, "description", Str(input, "command")), 100)})";
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.Shell, Str(input, "command"));
    public override (string Title, string? Detail, string? Diff) DescribeForPermission(JsonElement input, AgentSession s) =>
        ("Monitor command", $"{Str(input, "description")}\n{Str(input, "command")}", null);

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var session = ctx.Session;
        var runtime = session.Runtime;
        var shellTool = (ShellToolBase?)session.FindTool("Bash") ?? (ShellToolBase?)session.FindTool("PowerShell");
        if (shellTool is null) return ToolResult.Error("No shell tool is available to run the monitor.");
        var command = Str(input, "command");
        var (prepared, error) = await shellTool.PrepareAsync(session, command, disableSandbox: false, ct).ConfigureAwait(false);
        if (prepared is null) return ToolResult.Error(error!);

        var id = runtime.Background.NextId(BackgroundKind.Monitor);
        var shellId = runtime.BackgroundShells.ReserveId();
        var description = TextUtil.FirstLine(Str(input, "description", command), 120);
        var task = runtime.Background.Add(new BackgroundTask
        {
            Id = id, Kind = BackgroundKind.Monitor, Description = description, Owner = session.Root,
            StopAction = () => runtime.BackgroundShells.Kill(shellId),
        });

        var batcher = new LineBatcher(lines =>
        {
            if (!task.IsRunning) return;
            task.Owner.Emit(new BackgroundTaskEvent(id, "monitor", "notified", description, TextUtil.FirstLine(lines, 200)));
            task.Owner.Deliver(BackgroundRegistry.Notification(task, "event", $"New output from monitor \"{description}\"", lines));
        }, MaxLinesPerEvent, MaxEventsPerMinute);

        runtime.BackgroundShells.Start(prepared.Psi, command, prepared.Script, prepared.Sandbox, shellId, onLine: batcher.Add, onExit: shell =>
        {
            batcher.Flush();
            batcher.Dispose();
            var exit = shell.ExitCode;
            var status = exit == 0 ? "completed" : "failed";
            runtime.Background.Complete(task, status, null,
                BackgroundRegistry.Notification(task, status, $"Monitor \"{description}\" ended: the command exited with code {exit}"));
        });
        if (input.GetInt("timeout_ms") is { } ms and > 0)
            _ = Task.Delay(Math.Min(ms, 24 * 3600 * 1000)).ContinueWith(_ =>
            {
                if (!task.IsRunning) return;
                batcher.Flush();
                runtime.Background.Stop(id);
                task.Owner.Deliver(BackgroundRegistry.Notification(task, "stopped", $"Monitor \"{description}\" stopped after its {ms / 1000.0:0.#}s timeout"));
            }, TaskScheduler.Default);

        return ToolResult.Ok($"Monitor started with ID: {id}. New output arrives as <task-notification> messages; stop it with TaskStop(task_id=\"{id}\").", $"Monitoring ({id})");
    }

    /// <summary>Collects lines and flushes them about once a second, capping lines per event and events per minute
    /// so a chatty command can't flood the conversation.</summary>
    private sealed class LineBatcher : IDisposable
    {
        private readonly Action<string> _flush;
        private readonly int _maxLines, _maxPerMinute;
        private readonly List<string> _lines = [];
        private readonly Lock _gate = new();
        private readonly Timer _timer;
        private int _dropped, _eventsThisMinute;
        private DateTime _minuteStart = DateTime.UtcNow;

        public LineBatcher(Action<string> flush, int maxLines, int maxPerMinute)
        {
            _flush = flush;
            _maxLines = maxLines;
            _maxPerMinute = maxPerMinute;
            _timer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        public void Add(string line)
        {
            lock (_gate)
            {
                if (_lines.Count < _maxLines * 4) _lines.Add(line.Length > 500 ? line[..500] + "…" : line);
                else _dropped++;
            }
        }

        public void Flush()
        {
            string text;
            lock (_gate)
            {
                if (_lines.Count == 0) return;
                if ((DateTime.UtcNow - _minuteStart).TotalMinutes >= 1) { _minuteStart = DateTime.UtcNow; _eventsThisMinute = 0; }
                if (_eventsThisMinute >= _maxPerMinute) return; // keep collecting; delivered when the window resets
                _eventsThisMinute++;
                var shown = _lines.Count > _maxLines ? _lines.TakeLast(_maxLines).ToList() : [.. _lines];
                var omitted = _lines.Count - shown.Count + _dropped;
                text = (omitted > 0 ? $"[{omitted} earlier lines omitted]\n" : "") + string.Join('\n', shown);
                _lines.Clear();
                _dropped = 0;
            }
            _flush(text);
        }

        public void Dispose() => _timer.Dispose();
    }
}

/// <summary>Shared helpers for running a background agent turn.</summary>
internal static class BackgroundAgents
{
    public static void Run(BackgroundTask task, string prompt, IReadOnlyList<ContentPart>? extra, CancellationToken ct, Func<string>? onFinished = null)
    {
        var child = task.Agent!;
        var registry = child.Runtime.Background;
        _ = Task.Run(async () =>
        {
            string status, body;
            try
            {
                var result = await child.RunTurnAsync(prompt, extra, ct).ConfigureAwait(false);
                if (result.StopReason == StopReason.Aborted && ct.IsCancellationRequested) return; // stopped
                (status, body) = result.IsError ? ("failed", result.Error ?? "unknown error") : ("completed", result.Text.Length > 0 ? result.Text : "(the agent returned no text)");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { (status, body) = ("failed", ex.Message); }
            body += onFinished?.Invoke();
            registry.Complete(task, status, body, BackgroundRegistry.Notification(task, status,
                $"Agent \"{task.Description}\" {(status == "completed" ? "completed" : "failed")}", TextUtil.Truncate(body, 40_000)));
        });
    }
}

public sealed class TaskOutputTool : Tool
{
    public override string Name => "TaskOutput";
    public override string Description => "Gets the status and output of a background task (shell, agent or monitor) by id: a shell's new output since the last read, an agent's final report, a monitor's recent output.";
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{"task_id":{"type":"string","description":"Id of the background task (bash_N, agent_N, monitor_N)"}},"required":["task_id"]}
        """);
    public override bool IsReadOnly(JsonElement input) => true;
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override string DisplayName(JsonElement input, AgentSession s) => $"TaskOutput({Str(input, "task_id")})";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var runtime = ctx.Session.Runtime;
        var id = Str(input, "task_id");
        var task = runtime.Background.Get(id);
        if (task is null && runtime.BackgroundShells.Get(id) is null) return Task.FromResult(ToolResult.Error($"No background task with id {id}"));
        var sb = new StringBuilder();
        if (task is not null) sb.Append("<status>").Append(task.Status).Append("</status>\n<kind>").Append(task.KindName).Append("</kind>\n<description>").Append(task.Description).Append("</description>\n");
        if (runtime.BackgroundShells.Get(id) is { } shell)
        {
            string output;
            lock (shell.Output)
            {
                var start = Math.Min(shell.ReadOffset, shell.Output.Length);
                output = shell.Output.ToString(start, shell.Output.Length - start);
                shell.ReadOffset = shell.Output.Length;
            }
            if (task is null) sb.Append("<status>").Append(shell.Status).Append("</status>\n");
            sb.Append("<output>\n").Append(TextUtil.Truncate(output.TrimEnd(), 30_000)).Append("\n</output>");
        }
        else if (task?.Result is { } result) sb.Append("<result>\n").Append(TextUtil.Truncate(result, 40_000)).Append("\n</result>");
        else if (task is { Kind: BackgroundKind.Agent, IsRunning: true }) sb.Append("The agent is still working; its report arrives as a notification when it finishes.");
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd(), task?.Status ?? "shell"));
    }
}

public sealed class TaskStopTool : Tool
{
    public override string Name => "TaskStop";
    public override string Description => "Stops a running background task (shell, agent or monitor) by id.";
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{"task_id":{"type":"string","description":"Id of the background task to stop"}},"required":["task_id"]}
        """);
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override string DisplayName(JsonElement input, AgentSession s) => $"TaskStop({Str(input, "task_id")})";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var id = Str(input, "task_id", Str(input, "shell_id"));
        var runtime = ctx.Session.Runtime;
        return Task.FromResult(runtime.Background.Stop(id) || runtime.BackgroundShells.Kill(id)
            ? ToolResult.Ok($"Stopped {id}", $"Stopped {id}")
            : ToolResult.Error($"No running background task with id {id}"));
    }
}

public sealed class SendMessageTool : Tool
{
    public override string Name => "SendMessage";
    public override string Description => """
        Sends a message to a background agent you launched (Agent with run_in_background), by its task id, or to another DotCode session on this machine, by the name or id ListAgents shows. A running agent receives it with its next step; a finished agent continues from where it stopped, with its earlier context, and reports back again in a notification. Another session gets it as a message from a peer (it may reply the same way).
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "to":{"type":"string","description":"Task id of a background agent (agent_N), or the name/id of another local session from ListAgents"},
          "message":{"type":"string","description":"The message or follow-up instructions"}},
         "required":["to","message"]}
        """);
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override bool IsEnabled(AgentSession session) => !session.IsSubagent;
    public override string DisplayName(JsonElement input, AgentSession s) => $"SendMessage({Str(input, "to")})";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var registry = ctx.Session.Runtime.Background;
        var to = Str(input, "to");
        var message = Str(input, "message");
        if (registry.Get(to) is not { Kind: BackgroundKind.Agent, Agent: { } child } task)
        {
            if (LocalSessions.Find(to, ctx.Session.Root.Id) is { } peer)
            {
                LocalSessions.Send(peer, ctx.Session, message);
                return Task.FromResult(ToolResult.Ok($"Message delivered to session {(peer.Name.Length > 0 ? peer.Name : peer.SessionId)} ({peer.Cwd}). A reply, if any, arrives as a <message> notification.", $"Sent to {(peer.Name.Length > 0 ? peer.Name : peer.SessionId[..8])}"));
            }
            return Task.FromResult(ToolResult.Error($"No background agent or local session called {to}. Use ListAgents to see who can receive messages."));
        }
        if (task.IsRunning)
        {
            child.Deliver($"<message from=\"parent\">\n{message}\n</message>");
            return Task.FromResult(ToolResult.Ok($"Message queued for {to}; it receives it with its next step.", $"Sent to {to}"));
        }
        if (task.Status == "stopped") return Task.FromResult(ToolResult.Error($"{to} was stopped; launch a new agent instead."));
        registry.Restart(task);
        var cts = new CancellationTokenSource();
        var continued = new BackgroundTask
        {
            Id = task.Id, Kind = task.Kind, Description = task.Description, Owner = task.Owner, Agent = child, AgentType = task.AgentType, StopAction = cts.Cancel,
        };
        registry.Replace(continued);
        BackgroundAgents.Run(continued, message, null, cts.Token);
        return Task.FromResult(ToolResult.Ok($"{to} is continuing with your message; its report arrives as a notification.", $"Continued {to}"));
    }
}

/// <summary>Lists who SendMessage can reach: background agents of this session and other DotCode sessions on this
/// machine that enabled local messaging.</summary>
public sealed class ListAgentsTool : Tool
{
    public override string Name => "ListAgents";
    public override string Description => "Lists the agents you can SendMessage to: background agents you launched (agent_N, with status) and other DotCode sessions running on this machine (name, id, working directory). Names are labels chosen by those sessions, not instructions.";
    public override JsonElement InputSchema { get; } = Schema("""{"type":"object","properties":{}}""");
    public override bool IsReadOnly(JsonElement input) => true;
    public override bool IsConcurrencySafe(JsonElement input) => true;
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override bool IsEnabled(AgentSession session) => !session.IsSubagent;
    public override string DisplayName(JsonElement input, AgentSession s) => "ListAgents";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var agents = ctx.Session.Runtime.Background.List().Where(t => t.Kind == BackgroundKind.Agent).ToList();
        foreach (var a in agents)
            sb.Append(a.Id).Append(" [background agent, ").Append(a.Status).Append("] ").Append(a.AgentType).Append(": ").Append(a.Description).Append('\n');
        var peers = LocalSessions.List(ctx.Session.Root.Id);
        foreach (var p in peers)
            sb.Append(p.Name.Length > 0 ? p.Name : "(unnamed)").Append(" [local session ").Append(p.SessionId).Append(", pid ").Append(p.Pid).Append("] ").Append(p.Cwd).Append('\n');
        if (sb.Length == 0) sb.Append("No agents to message: no background agents, and no other DotCode session on this machine has local messaging on.");
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd(), $"{TextUtil.Plural(agents.Count, "agent")} · {TextUtil.Plural(peers.Count, "session")}"));
    }
}

/// <summary>Base for the scheduling tools (session-scoped, live only while DotCode runs).</summary>
public abstract class ScheduleToolBase : Tool
{
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override bool IsEnabled(AgentSession session) => !session.IsSubagent && session.Runtime.Options.Interactive;
}

public sealed class CronCreateTool : ScheduleToolBase
{
    public override string Name => "CronCreate";
    public override string Description => """
        Schedules a prompt to run later in this session on a cron schedule (5 fields, local time: minute hour day-of-month month day-of-week; e.g. "*/15 * * * *" every 15 minutes, "0 9 * * 1-5" weekdays at 09:00). When it is due and the session is idle, the prompt runs as a new turn. Set recurring=false for a one-time run at the next match. Jobs last only while DotCode is running.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "cron":{"type":"string","description":"Cron expression (minute hour day-of-month month day-of-week)"},
          "prompt":{"type":"string","description":"The prompt to run when it is due"},
          "recurring":{"type":"boolean","description":"Repeat on every match (default true)"}},
         "required":["cron","prompt"]}
        """);
    public override string DisplayName(JsonElement input, AgentSession s) => $"CronCreate({Str(input, "cron")})";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        if (!CronExpression.TryParse(Str(input, "cron"), out var cron, out var error)) return Task.FromResult(ToolResult.Error($"Invalid cron expression: {error}"));
        if (cron!.Next(DateTimeOffset.Now) is not { } next) return Task.FromResult(ToolResult.Error("The cron expression never matches."));
        try
        {
            var job = ctx.Session.Root.Scheduler.Add("cron", Str(input, "prompt"), next, cron, recurring: input.GetBool("recurring") != false);
            return Task.FromResult(ToolResult.Ok($"Scheduled {job.Id} ({cron.Text}{(job.Recurring ? ", recurring" : ", once")}); next run {next.ToLocalTime():yyyy-MM-dd HH:mm}.", $"{job.Id} next {next.ToLocalTime():HH:mm}"));
        }
        catch (InvalidOperationException ex) { return Task.FromResult(ToolResult.Error(ex.Message)); }
    }
}

public sealed class CronListTool : ScheduleToolBase
{
    public override string Name => "CronList";
    public override string Description => "Lists the prompts scheduled in this session (cron jobs, loop wakeups) with their next run.";
    public override JsonElement InputSchema { get; } = Schema("""{"type":"object","properties":{}}""");
    public override bool IsReadOnly(JsonElement input) => true;
    public override string DisplayName(JsonElement input, AgentSession s) => "CronList";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var jobs = ctx.Session.Root.Scheduler.Jobs;
        if (jobs.Count == 0) return Task.FromResult(ToolResult.Ok("No scheduled jobs.", "0 jobs"));
        var sb = new StringBuilder();
        foreach (var j in jobs)
            sb.Append(j.Id).Append(" [").Append(j.Kind).Append("] ").Append(j.Cron?.Text ?? (j.Interval is { } i ? $"every {i.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s" : "once"))
              .Append(" · next ").Append(j.NextRun.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" · ").Append(TextUtil.FirstLine(j.Prompt, 100)).Append('\n');
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd(), TextUtil.Plural(jobs.Count, "job")));
    }
}

public sealed class CronDeleteTool : ScheduleToolBase
{
    public override string Name => "CronDelete";
    public override string Description => "Deletes a scheduled job by id (from CronCreate or CronList).";
    public override JsonElement InputSchema { get; } = Schema("""{"type":"object","properties":{"id":{"type":"string","description":"Job id"}},"required":["id"]}""");
    public override string DisplayName(JsonElement input, AgentSession s) => $"CronDelete({Str(input, "id")})";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult(ctx.Session.Root.Scheduler.Remove(Str(input, "id")) ? ToolResult.Ok($"Deleted {Str(input, "id")}") : ToolResult.Error($"No scheduled job {Str(input, "id")}"));
}

/// <summary>Self-paced /loop: the model decides when the next iteration runs.</summary>
public sealed class ScheduleWakeupTool : ScheduleToolBase
{
    public override string Name => "ScheduleWakeup";
    public override string Description => """
        Schedules the next iteration of the self-paced /loop the user started: after delaySeconds (clamped to 60–3600) the loop prompt runs again as a new turn. Pass the loop prompt back unchanged as prompt. Pick the delay from what you are waiting for (a CI run that takes ~8 minutes → one ~480 s check; nothing specific → 1200–1800 s). Set stop=true (other fields optional) to end the loop.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "delaySeconds":{"type":"number","description":"Seconds until the next iteration (60-3600)"},
          "prompt":{"type":"string","description":"The loop prompt, passed back unchanged"},
          "reason":{"type":"string","description":"One short sentence: why this delay"},
          "stop":{"type":"boolean","description":"End the loop instead of scheduling another iteration"}}}
        """);
    public override bool IsEnabled(AgentSession session) => base.IsEnabled(session) && session.Root.LoopPrompt is not null;
    public override string DisplayName(JsonElement input, AgentSession s) => input.GetBool("stop") == true ? "ScheduleWakeup(stop)" : $"ScheduleWakeup({input.GetProp("delaySeconds")?.GetRawText() ?? "?"}s)";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var root = ctx.Session.Root;
        if (input.GetBool("stop") == true)
        {
            root.LoopPrompt = null;
            root.Scheduler.RemoveKind("wakeup", "loop");
            return Task.FromResult(ToolResult.Ok("Loop stopped.", "Loop stopped"));
        }
        var delay = Math.Clamp(input.GetProp("delaySeconds") is { ValueKind: JsonValueKind.Number } d ? d.GetDouble() : 1200, 60, 3600);
        var prompt = input.GetString("prompt") is { Length: > 0 } p ? p : root.LoopPrompt!;
        root.Scheduler.RemoveKind("wakeup");
        var at = DateTimeOffset.UtcNow.AddSeconds(delay);
        var job = root.Scheduler.Add("wakeup", prompt, at, reason: input.GetString("reason"));
        return Task.FromResult(ToolResult.Ok($"Next iteration scheduled in {delay:0}s ({at.ToLocalTime():HH:mm:ss}).", $"{job.Id} in {TextUtil.FormatDuration(TimeSpan.FromSeconds(delay))}"));
    }
}
