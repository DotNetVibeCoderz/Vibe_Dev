using System.Collections.Concurrent;
using System.Globalization;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Background;

/// <summary>Kinds of work that keep running after the tool call that started them returned.</summary>
public enum BackgroundKind { Shell, Agent, Monitor, McpTask }

/// <summary>One background task: a shell started with <c>run_in_background</c>, a background subagent, or a Monitor.</summary>
public sealed class BackgroundTask
{
    public required string Id { get; init; }
    public required BackgroundKind Kind { get; init; }
    public required string Description { get; init; }
    /// <summary>running | completed | failed | stopped</summary>
    public string Status { get; internal set; } = "running";
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; internal set; }
    /// <summary>Final report of a background agent, or the last output summary of a shell/monitor.</summary>
    public string? Result { get; internal set; }
    /// <summary>The session that receives this task's notifications.</summary>
    public required AgentSession Owner { get; init; }
    /// <summary>Background agents: the child session (kept after completion so SendMessage can continue it).</summary>
    public AgentSession? Agent { get; init; }
    public string? AgentType { get; init; }
    internal Action? StopAction { get; init; }
    public bool IsRunning => Status == "running";

    public string KindName => Kind switch { BackgroundKind.Shell => "shell", BackgroundKind.Agent => "agent", BackgroundKind.McpTask => "mcp", _ => "monitor" };
}

/// <summary>All background tasks of a runtime. Tasks notify their owner session's inbox when they finish (and
/// monitors on every batch of output); the surfaces wake the session up when it is idle.</summary>
public sealed class BackgroundRegistry
{
    private readonly ConcurrentDictionary<string, BackgroundTask> _tasks = new();
    private int _agents, _monitors, _mcp;

    public IReadOnlyList<BackgroundTask> List() => [.. _tasks.Values.OrderBy(t => t.StartedAt)];
    public BackgroundTask? Get(string id) => _tasks.TryGetValue(id, out var t) ? t : null;
    public int RunningCount => _tasks.Values.Count(t => t.IsRunning);

    /// <summary>Running tasks that will notify <paramref name="owner"/> (or its root) later.</summary>
    public int RunningFor(AgentSession owner, bool includeMonitors = true) =>
        _tasks.Values.Count(t => t.IsRunning && t.Owner.Root == owner.Root && (includeMonitors || t.Kind != BackgroundKind.Monitor));

    public string NextId(BackgroundKind kind) => kind switch
    {
        BackgroundKind.Agent => "agent_" + Interlocked.Increment(ref _agents).ToString(CultureInfo.InvariantCulture),
        BackgroundKind.Monitor => "monitor_" + Interlocked.Increment(ref _monitors).ToString(CultureInfo.InvariantCulture),
        BackgroundKind.McpTask => "mcp_" + Interlocked.Increment(ref _mcp).ToString(CultureInfo.InvariantCulture),
        _ => throw new ArgumentException("shell ids come from the shell manager", nameof(kind)),
    };

    public BackgroundTask Add(BackgroundTask task)
    {
        _tasks[task.Id] = task;
        task.Owner.Emit(new BackgroundTaskEvent(task.Id, task.KindName, "running", task.Description, null));
        return task;
    }

    /// <summary>Stops a running task; returns false when it doesn't exist or already finished.</summary>
    public bool Stop(string id)
    {
        if (!_tasks.TryGetValue(id, out var t) || !t.IsRunning) return false;
        t.Status = "stopped";
        t.EndedAt = DateTimeOffset.UtcNow;
        try { t.StopAction?.Invoke(); } catch (Exception) { /* best effort */ }
        t.Owner.Emit(new BackgroundTaskEvent(t.Id, t.KindName, "stopped", t.Description, null));
        return true;
    }

    /// <summary>Marks a task finished and delivers <paramref name="notification"/> to its owner.</summary>
    public void Complete(BackgroundTask t, string status, string? result, string notification)
    {
        if (!t.IsRunning) return; // stopped by the user/model: no completion notice
        t.Status = status;
        t.Result = result;
        t.EndedAt = DateTimeOffset.UtcNow;
        t.Owner.Emit(new BackgroundTaskEvent(t.Id, t.KindName, status, t.Description, result is null ? null : Util.TextUtil.FirstLine(result, 200)));
        t.Owner.Deliver(notification);
    }

    /// <summary>Marks a finished agent as running again (continued with SendMessage).</summary>
    internal void Restart(BackgroundTask t)
    {
        t.Status = "running";
        t.EndedAt = null;
        t.Owner.Emit(new BackgroundTaskEvent(t.Id, t.KindName, "running", t.Description, null));
    }

    /// <summary>Replaces a task entry with the same id (an agent continued by SendMessage gets a new stop action).</summary>
    internal void Replace(BackgroundTask t) => _tasks[t.Id] = t;

    public void StopAll()
    {
        foreach (var t in _tasks.Values) if (t.IsRunning) Stop(t.Id);
    }

    /// <summary>Formats a task notification the way the model receives it.</summary>
    public static string Notification(BackgroundTask t, string status, string summary, string? body = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("<task-notification>\n<task-id>").Append(t.Id).Append("</task-id>\n<kind>").Append(t.KindName).Append("</kind>\n<status>")
          .Append(status).Append("</status>\n<summary>").Append(summary).Append("</summary>\n");
        if (body is { Length: > 0 }) sb.Append("<result>\n").Append(body).Append("\n</result>\n");
        sb.Append("</task-notification>");
        return sb.ToString();
    }
}
