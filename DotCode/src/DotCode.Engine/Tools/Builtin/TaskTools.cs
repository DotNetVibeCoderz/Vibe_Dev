using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>One entry of the structured task list used by the Task* tools.</summary>
public sealed class TaskEntry
{
    public required string Id { get; init; }
    public string Subject { get; set; } = "";
    public string Description { get; set; } = "";
    public string? ActiveForm { get; set; }
    /// <summary>pending | in_progress | completed.</summary>
    public string Status { get; set; } = "pending";
    public string? Owner { get; set; }
    public List<string> Blocks { get; } = [];
    public List<string> BlockedBy { get; } = [];
}

/// <summary>The session's task list (shared by the main session and its subagents). Ids are never reused, even after
/// deletes, so a stale id can't silently point at a different task.</summary>
public sealed class TaskBoard
{
    private readonly Lock _gate = new();
    private readonly List<TaskEntry> _tasks = [];
    private int _nextId = 1;

    public IReadOnlyList<TaskEntry> Snapshot() { lock (_gate) return [.. _tasks]; }

    /// <summary>Replaces the contents with another board's (resume / rewind replay).</summary>
    public void ReplaceWith(TaskBoard other)
    {
        lock (_gate)
        {
            _tasks.Clear();
            _tasks.AddRange(other.Snapshot());
            _nextId = other._nextId;
        }
    }

    public void Clear() { lock (_gate) { _tasks.Clear(); _nextId = 1; } }

    public TaskEntry Create(string subject, string description, string? activeForm)
    {
        lock (_gate)
        {
            var t = new TaskEntry { Id = (_nextId++).ToString(System.Globalization.CultureInfo.InvariantCulture), Subject = subject, Description = description, ActiveForm = activeForm };
            _tasks.Add(t);
            return t;
        }
    }

    public TaskEntry? Get(string id) { lock (_gate) return _tasks.FirstOrDefault(t => t.Id == id); }

    /// <summary>Applies an update; returns an error message or null.</summary>
    public string? Update(string id, JsonElement input)
    {
        lock (_gate)
        {
            var t = _tasks.FirstOrDefault(x => x.Id == id);
            if (t is null) return $"Task {id} not found";
            if (input.GetString("status") is { } status)
            {
                if (status == "deleted")
                {
                    _tasks.Remove(t);
                    foreach (var other in _tasks) { other.Blocks.Remove(id); other.BlockedBy.Remove(id); }
                    return null;
                }
                if (status is not ("pending" or "in_progress" or "completed")) return $"Invalid status '{status}'";
                t.Status = status;
            }
            if (input.GetString("subject") is { Length: > 0 } subject) t.Subject = subject;
            if (input.GetString("description") is { } description) t.Description = description;
            if (input.GetString("activeForm") is { } activeForm) t.ActiveForm = activeForm;
            if (input.GetString("owner") is { } owner) t.Owner = owner.Length == 0 ? null : owner;
            foreach (var other in Ids(input, "addBlocks"))
            {
                if (_tasks.FirstOrDefault(x => x.Id == other) is not { } o || other == id) return $"Task {other} not found";
                if (!t.Blocks.Contains(other)) t.Blocks.Add(other);
                if (!o.BlockedBy.Contains(id)) o.BlockedBy.Add(id);
            }
            foreach (var other in Ids(input, "addBlockedBy"))
            {
                if (_tasks.FirstOrDefault(x => x.Id == other) is not { } o || other == id) return $"Task {other} not found";
                if (!t.BlockedBy.Contains(other)) t.BlockedBy.Add(other);
                if (!o.Blocks.Contains(id)) o.Blocks.Add(id);
            }
            return null;
        }
    }

    /// <summary>Open blockers of a task (completed tasks no longer block).</summary>
    public List<string> OpenBlockers(TaskEntry t)
    {
        lock (_gate) return [.. t.BlockedBy.Where(b => _tasks.FirstOrDefault(x => x.Id == b) is { Status: not "completed" })];
    }

    public List<TodoItem> ToTodos() =>
        [.. Snapshot().Select(t => new TodoItem(t.Subject, t.Status switch { "in_progress" => TodoStatus.InProgress, "completed" => TodoStatus.Completed, _ => TodoStatus.Pending }, t.ActiveForm))];

    private static IEnumerable<string> Ids(JsonElement input, string name)
    {
        if (input.GetProp(name) is not { ValueKind: JsonValueKind.Array } arr) yield break;
        foreach (var v in arr.EnumerateArray())
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) yield return s;
            else if (v.ValueKind == JsonValueKind.Number) yield return v.GetRawText();
    }
}

/// <summary>Shared plumbing of the Task* tools: enabled by the <c>taskTools</c> setting (they replace TodoWrite).</summary>
public abstract class TaskToolBase : Tool
{
    public override bool IsEnabled(AgentSession session) => session.Runtime.TaskToolsEnabled;
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override bool IsReadOnly(JsonElement input) => true;
    public override bool IsConcurrencySafe(JsonElement input) => false;

    protected static void Publish(ToolContext ctx)
    {
        var root = ctx.Session.Root;
        root.SetTodos(root.Tasks.ToTodos());
    }

    protected static string TaskId(JsonElement input) =>
        input.GetProp("taskId") is { } v ? (v.ValueKind == JsonValueKind.Number ? v.GetRawText() : v.GetString() ?? "") : "";
}

public sealed class TaskCreateTool : TaskToolBase
{
    public override string Name => "TaskCreate";
    public override string Description => """
        Creates a task in the session's task list, shown to the user. Use it for work with 3+ steps or when the user gives several tasks; skip it for trivial single-step work.
        - subject: short imperative title ("Run tests"); description: what needs to be done and how to tell it's finished; activeForm: present continuous shown while it runs ("Running tests").
        - New tasks start as pending. Use TaskUpdate to mark a task in_progress before starting it and completed as soon as it's done, and to record dependencies (addBlockedBy).
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "subject":{"type":"string","description":"Brief imperative title"},
          "description":{"type":"string","description":"What needs to be done"},
          "activeForm":{"type":"string","description":"Present continuous form shown while in progress"}},
         "required":["subject","description"]}
        """);
    public override string DisplayName(JsonElement input, AgentSession s) => "Create Task";

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var hook = await ctx.Session.FireHookAsync(Hooks.HookEvents.TaskCreated, null, w =>
        {
            w.WriteString("task_subject", Str(input, "subject"));
            w.WriteString("task_description", Str(input, "description"));
        }, ct).ConfigureAwait(false);
        if (hook.Block) return ToolResult.Error($"TaskCreated hook refused the task: {hook.Reason}");
        var t = ctx.Session.Root.Tasks.Create(Str(input, "subject"), Str(input, "description"), input.GetString("activeForm"));
        Publish(ctx);
        return ToolResult.Ok($"Task #{t.Id} created successfully: {t.Subject}", $"Task #{t.Id}: {t.Subject}");
    }
}

public sealed class TaskUpdateTool : TaskToolBase
{
    public override string Name => "TaskUpdate";
    public override string Description => """
        Updates a task in the task list: status (pending | in_progress | completed | deleted), subject, description, activeForm, owner, and dependencies (addBlocks / addBlockedBy take task ids).
        - Mark a task in_progress before starting it and completed only when it is fully done (tests pass, no errors). Keep exactly one task in_progress at a time.
        - Check TaskList after completing a task to find the next unblocked one.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "taskId":{"type":"string","description":"Id of the task to update"},
          "status":{"type":"string","enum":["pending","in_progress","completed","deleted"]},
          "subject":{"type":"string"},
          "description":{"type":"string"},
          "activeForm":{"type":"string"},
          "owner":{"type":"string","description":"Agent or person working on it (empty string clears)"},
          "addBlocks":{"type":"array","items":{"type":"string"},"description":"Tasks that can't start until this one is done"},
          "addBlockedBy":{"type":"array","items":{"type":"string"},"description":"Tasks that must be done before this one"}},
         "required":["taskId"]}
        """);
    public override string DisplayName(JsonElement input, AgentSession s) => "Update Task";

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var board = ctx.Session.Root.Tasks;
        var id = TaskId(input);
        if (input.GetString("status") == "in_progress" && board.Get(id) is { } pending && board.OpenBlockers(pending) is { Count: > 0 } blockers)
            return ToolResult.Error($"Task #{id} is blocked by {string.Join(", ", blockers.Select(b => "#" + b))}; finish those first or remove the dependency.");
        if (input.GetString("status") == "completed" && board.Get(id) is { Status: not "completed" } done)
        {
            var hook = await ctx.Session.FireHookAsync(Hooks.HookEvents.TaskCompleted, null, w =>
            {
                w.WriteString("task_id", done.Id);
                w.WriteString("task_subject", done.Subject);
                w.WriteString("task_description", done.Description);
            }, ct).ConfigureAwait(false);
            if (hook.Block) return ToolResult.Error($"TaskCompleted hook refused to mark task #{id} completed: {hook.Reason}");
        }
        if (board.Update(id, input) is { } error) return ToolResult.Error(error);
        Publish(ctx);
        var status = input.GetString("status");
        return ToolResult.Ok(status == "deleted" ? $"Task #{id} deleted" : $"Updated task #{id}{(status is null ? "" : " status → " + status)}",
            status is null ? $"Task #{id} updated" : $"Task #{id} → {status}");
    }
}

public sealed class TaskListTool : TaskToolBase
{
    public override string Name => "TaskList";
    public override string Description => "Lists all tasks with id, subject, status, owner and open blockers. Use it to find the next task to work on (pending, no owner, not blocked).";
    public override JsonElement InputSchema { get; } = Schema("""{"type":"object","properties":{}}""");
    public override bool IsConcurrencySafe(JsonElement input) => true;
    public override string DisplayName(JsonElement input, AgentSession s) => "List Tasks";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var board = ctx.Session.Root.Tasks;
        var tasks = board.Snapshot();
        if (tasks.Count == 0) return Task.FromResult(ToolResult.Ok("No tasks found", "0 tasks"));
        var sb = new StringBuilder();
        foreach (var t in tasks)
        {
            sb.Append('#').Append(t.Id).Append(" [").Append(t.Status).Append("] ").Append(t.Subject);
            if (t.Owner is { } o) sb.Append(" (owner: ").Append(o).Append(')');
            if (board.OpenBlockers(t) is { Count: > 0 } b) sb.Append(" [blocked by ").Append(string.Join(", ", b.Select(x => "#" + x))).Append(']');
            sb.Append('\n');
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd(), $"{tasks.Count(t => t.Status == "completed")}/{tasks.Count} completed"));
    }
}

public sealed class TaskGetTool : TaskToolBase
{
    public override string Name => "TaskGet";
    public override string Description => "Gets one task by id with its full description and dependencies.";
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{"taskId":{"type":"string","description":"Id of the task"}},"required":["taskId"]}
        """);
    public override bool IsConcurrencySafe(JsonElement input) => true;
    public override string DisplayName(JsonElement input, AgentSession s) => $"Get Task #{TaskId(input)}";

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var board = ctx.Session.Root.Tasks;
        var id = TaskId(input);
        if (board.Get(id) is not { } t) return Task.FromResult(ToolResult.Error($"Task {id} not found"));
        var sb = new StringBuilder();
        sb.Append("Task #").Append(t.Id).Append(": ").Append(t.Subject).Append('\n');
        sb.Append("Status: ").Append(t.Status).Append('\n');
        if (t.Owner is { } o) sb.Append("Owner: ").Append(o).Append('\n');
        if (t.Description.Length > 0) sb.Append("Description: ").Append(t.Description).Append('\n');
        var open = board.OpenBlockers(t);
        if (open.Count > 0) sb.Append("Blocked by: ").Append(string.Join(", ", open.Select(x => "#" + x))).Append('\n');
        if (t.Blocks.Count > 0) sb.Append("Blocks: ").Append(string.Join(", ", t.Blocks.Select(x => "#" + x))).Append('\n');
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd(), $"Task #{t.Id}"));
    }
}
