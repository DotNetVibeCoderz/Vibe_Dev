using System.Diagnostics;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Engine.Hooks;
using DotCode.Engine.Observability;
using DotCode.Engine.Permissions;
using DotCode.Engine.Tools;
using DotCode.Engine.Util;

namespace DotCode.Engine.Agent;

/// <summary>Executes the tool calls of one assistant message. Consecutive concurrency-safe calls run in parallel
/// (bounded), others serially; results keep the original order. Each call goes through validation → PreToolUse hooks
/// → permission engine (+ user prompt) → execution → PostToolUse hooks → truncation.</summary>
public static class ToolExecutor
{
    private const int MaxParallel = 10;

    public const string RejectMessage =
        "The user doesn't want to proceed with this tool use. The tool use was rejected (eg. if it was a file edit, the new_string was NOT written to the file). STOP what you are doing and wait for the user to tell you how to proceed.";

    public static async Task<List<ContentPart>> RunAsync(AgentSession session, IReadOnlyList<ToolUsePart> calls, CancellationToken ct)
    {
        var results = new ContentPart[calls.Count];
        var i = 0;
        while (i < calls.Count)
        {
            if (IsSafe(session, calls[i]))
            {
                var j = i;
                while (j < calls.Count && IsSafe(session, calls[j])) j++;
                using var throttle = new SemaphoreSlim(MaxParallel);
                var batch = Enumerable.Range(i, j - i).Select(async k =>
                {
                    await throttle.WaitAsync(ct).ConfigureAwait(false);
                    try { results[k] = await RunOneAsync(session, calls[k], ct).ConfigureAwait(false); }
                    finally { throttle.Release(); }
                });
                await Task.WhenAll(batch).ConfigureAwait(false);
                i = j;
            }
            else
            {
                results[i] = await RunOneAsync(session, calls[i], ct).ConfigureAwait(false);
                i++;
            }
        }
        return [.. results];
    }

    private static bool IsSafe(AgentSession session, ToolUsePart call)
    {
        var tool = session.FindTool(call.Name);
        try { return tool is not null && tool.IsConcurrencySafe(call.Input); }
        catch (Exception) { return false; }
    }

    /// <summary>Per-call record for telemetry and the audit log: the input actually executed and who decided.</summary>
    private sealed class CallTrace
    {
        public JsonElement Input;
        public string Decision = "none";
        public string? Reason;
    }

    private static async Task<ContentPart> RunOneAsync(AgentSession session, ToolUsePart call, CancellationToken ct)
    {
        using var activity = Telemetry.Source.StartActivity($"execute_tool {call.Name}");
        activity?.SetTag("gen_ai.operation.name", "execute_tool");
        activity?.SetTag("gen_ai.tool.name", call.Name);
        activity?.SetTag("gen_ai.tool.call.id", call.Id);
        activity?.SetTag("gen_ai.tool.type", call.Name.StartsWith("mcp__", StringComparison.Ordinal) ? "extension" : "function");
        activity?.SetTag("session.id", session.Id);
        var trace = new CallTrace { Input = call.Input };
        var sw = Stopwatch.StartNew();
        ContentPart result;
        try
        {
            result = await RunOneCoreAsync(session, call, trace, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            trace.Decision = trace.Decision == "none" ? "interrupted" : trace.Decision;
            Record(session, call, trace, "interrupted", sw, activity);
            throw;
        }
        var outcome = result is ToolResultPart { IsError: true } ? (trace.Decision is "denied" or "rejected" or "blocked" ? trace.Decision : "error") : "ok";
        Record(session, call, trace, outcome, sw, activity);
        return result;
    }

    private static void Record(AgentSession session, ToolUsePart call, CallTrace trace, string outcome, Stopwatch sw, Activity? activity)
    {
        var ms = sw.Elapsed.TotalMilliseconds;
        var toolTag = new KeyValuePair<string, object?>("tool", call.Name);
        Telemetry.ToolCalls.Add(1, toolTag, new("outcome", outcome), new("decision", trace.Decision));
        Telemetry.ToolDuration.Record(ms, toolTag);
        Telemetry.ToolDecision(session.Parent?.Id ?? session.Id, call.Name, call.Id, outcome is "blocked" && trace.Decision is not "denied" ? "blocked" : trace.Decision, trace.Reason);
        if (activity is not null)
        {
            activity.SetTag("dotcode.permission.decision", trace.Decision);
            activity.SetTag("dotcode.tool.outcome", outcome);
            if (outcome != "ok") activity.SetStatus(ActivityStatusCode.Error, outcome);
        }
        if (session.Runtime.Audit is not { } audit) return;
        try
        {
            var input = AuditLog.Redact(TextUtil.Truncate(trace.Input.GetRawText(), 8000));
            audit.Write("tool_call", session.Parent?.Id ?? session.Id, session.Runtime.Cwd, w =>
            {
                w.WriteString("tool", call.Name);
                w.WriteString("tool_use_id", call.Id);
                w.WriteString("input", input);
                w.WriteString("mode", session.Mode.ToSetting());
                w.WriteString("decision", trace.Decision);
                if (trace.Reason is { } r) w.WriteString("reason", AuditLog.Redact(r));
                w.WriteString("outcome", outcome);
                w.WriteNumber("duration_ms", (long)ms);
                w.WriteString("model", session.Model.Qualified);
                if (session.IsSubagent) w.WriteString("subagent", session.Id);
            });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<ContentPart> RunOneCoreAsync(AgentSession session, ToolUsePart call, CallTrace trace, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var tool = session.FindTool(call.Name);
        var input = call.Input;
        if (tool is null)
        {
            session.Emit(new ToolStartedEvent(call.Id, call.Name, call.Name, input));
            return Complete(session, call, call.Name, ToolResult.Error($"Error: No such tool available: {call.Name}"), sw);
        }

        if (tool.Name.StartsWith("mcp__", StringComparison.Ordinal)) session.LoadDeferredTools([tool.Name]);

        string displayName;
        try { displayName = tool.DisplayName(input, session); }
        catch (Exception) { displayName = tool.Name; }
        session.Emit(new ToolStartedEvent(call.Id, tool.Name, displayName, input));

        if (input.GetString("_invalid_json") is { } raw)
            return Complete(session, call, tool.Name, ToolResult.Error($"InputValidationError: the tool input was not valid JSON: {TextUtil.FirstLine(raw, 200)}"), sw);

        var validation = tool.CheckRequired(input) ?? SafeValidate(tool, input, session);
        if (validation is not null) return Complete(session, call, tool.Name, ToolResult.Error(validation), sw);

        // PreToolUse hooks
        string? forced = null;
        var hooks = session.Runtime.Hooks;
        if (hooks.Has(HookEvents.PreToolUse))
        {
            var captured = input;
            var hook = await hooks.RunAsync(HookEvents.PreToolUse, tool.Name, w =>
            {
                w.WriteString("tool_name", tool.Name);
                w.WritePropertyName("tool_input");
                captured.WriteTo(w);
            }, session.Id, session.Store?.FilePath ?? "", ct).ConfigureAwait(false);
            foreach (var m in hook.SystemMessages) session.Emit(new NoticeEvent(NoticeLevel.Warning, m));
            if (hook.StopAgent) session.StopRequested = hook.StopReason ?? "Stopped by hook";
            if (hook.Block)
            {
                (trace.Decision, trace.Reason) = ("blocked", hook.Reason);
                return Complete(session, call, tool.Name, ToolResult.Error($"PreToolUse hook blocked this tool call: {hook.Reason}"), sw);
            }
            if (hook.UpdatedInput is { } updated) trace.Input = input = updated;
            forced = hook.PermissionDecision;
        }

        // Hard limit independent of mode (bypass included): edits stay inside the working directories.
        if (session.Runtime.Settings.Permissions?.BlockWritesOutsideWorkingDirectories == true
            && tool.GetPermissionTarget(input, session) is { Kind: PermissionKind.EditFile, Value: { } writePath }
            && !session.Permissions.IsInWorkingDirs(writePath))
        {
            (trace.Decision, trace.Reason) = ("denied", "blockWritesOutsideWorkingDirectories");
            return await DeniedAsync(session, call, tool, input, $"Permission to write {writePath} was denied: permissions.blockWritesOutsideWorkingDirectories only allows writes inside the working directories ({string.Join(", ", session.Permissions.WorkingDirectories)}).", sw, ct).ConfigureAwait(false);
        }

        // Permissions
        var check = forced == "allow" ? PermissionCheck.Allowed : session.Permissions.Evaluate(tool, input, session.Mode, session);
        if (forced == "ask" && check.Behavior == PermissionBehavior.Allow) check = check with { Behavior = PermissionBehavior.Ask };
        trace.Decision = forced == "allow" ? "hook" : check.MatchedRule is { } matched ? $"rule:{matched}" : check.Reason == PermissionEngine.SandboxedReason ? "sandbox" : "mode";
        if (check.Behavior == PermissionBehavior.Deny)
        {
            (trace.Decision, trace.Reason) = ("denied", check.MatchedRule?.ToString() ?? check.Reason);
            return await DeniedAsync(session, call, tool, input, check.Reason ?? $"Permission to use {tool.Name} was denied.", sw, ct).ConfigureAwait(false);
        }

        // Auto mode: a classifier replaces the prompt for actions it judges low-risk (explicit "ask" rules still ask).
        if (check.Behavior == PermissionBehavior.Ask && session.Mode == PermissionMode.Auto && check.MatchedRule is null && forced != "ask")
        {
            var verdict = await AutoModeClassifier.ClassifyAsync(session, tool, input, displayName, ct).ConfigureAwait(false);
            switch (verdict.Decision)
            {
                case AutoDecision.Allow:
                    check = PermissionCheck.Allowed;
                    (trace.Decision, trace.Reason) = ("auto", verdict.Reason);
                    session.Emit(new ToolProgressEvent(call.Id, $"Auto mode: allowed — {verdict.Reason}"));
                    break;
                case AutoDecision.Deny:
                    (trace.Decision, trace.Reason) = ("denied", "auto mode: " + verdict.Reason);
                    return await DeniedAsync(session, call, tool, input,
                        $"Auto mode blocked this action: {verdict.Reason}\nChoose a safer approach that stays within the user's request, or ask the user to approve it explicitly.", sw, ct).ConfigureAwait(false);
            }
        }

        // PermissionRequest hooks answer the prompt on the user's behalf (allow / deny), or let it through.
        if (check.Behavior == PermissionBehavior.Ask && hooks.Has(HookEvents.PermissionRequest))
        {
            var captured = input;
            var reasonForAsk = check.Reason;
            var hook = await hooks.RunAsync(HookEvents.PermissionRequest, tool.Name, w =>
            {
                w.WriteString("tool_name", tool.Name);
                w.WritePropertyName("tool_input");
                captured.WriteTo(w);
                w.WriteString("permission_mode", session.Mode.ToSetting());
                if (reasonForAsk is not null) w.WriteString("reason", reasonForAsk);
            }, session.Id, session.Store?.FilePath ?? "", ct).ConfigureAwait(false);
            foreach (var m in hook.SystemMessages) session.Emit(new NoticeEvent(NoticeLevel.Warning, m));
            if (hook.StopAgent) session.StopRequested = hook.StopReason ?? "Stopped by hook";
            if (hook.Block)
            {
                (trace.Decision, trace.Reason) = ("denied", "PermissionRequest hook: " + hook.Reason);
                return await DeniedAsync(session, call, tool, input, $"Permission to use {tool.Name} was denied by a PermissionRequest hook: {hook.Reason}", sw, ct).ConfigureAwait(false);
            }
            if (hook.PermissionDecision == "allow")
            {
                check = PermissionCheck.Allowed;
                trace.Decision = "hook";
                if (hook.UpdatedInput is { } updated) trace.Input = input = updated;
            }
        }

        if (check.Behavior == PermissionBehavior.Ask && session.Runtime.Settings.Permissions?.DenyInsteadOfPrompting == true)
        {
            (trace.Decision, trace.Reason) = ("denied", "denyInsteadOfPrompting");
            return await DeniedAsync(session, call, tool, input,
                $"Permission to use {tool.Name} was denied: this session does not prompt for permission (permissions.denyInsteadOfPrompting). Continue with tools and actions that are already allowed, or explain what needs approval.", sw, ct).ConfigureAwait(false);
        }

        if (check.Behavior == PermissionBehavior.Ask)
        {
            var (title, detail, diff) = SafeDescribe(tool, input, session);
            var request = new PermissionRequest(call.Id, tool.Name, displayName, input, title, detail ?? check.Reason, check.SuggestedRule, diff, session.ParentToolUseId);
            var decision = await session.RequestPermissionAsync(request, ct).ConfigureAwait(false);
            if (!decision.Allowed)
            {
                var message = decision.Feedback is { Length: > 0 } fb && !fb.StartsWith("Permission to use", StringComparison.Ordinal)
                    ? $"{RejectMessage}\nThe user provided the following reason for the rejection: {fb}"
                    : decision.Feedback ?? RejectMessage;
                if (decision.Feedback is null || decision.Feedback.Length == 0) session.RejectedThisTurn = true;
                (trace.Decision, trace.Reason) = ("rejected", decision.Feedback);
                return Complete(session, call, tool.Name, ToolResult.Error(message), sw, rejected: true);
            }
            trace.Decision = "user:" + decision.Kind.ToString().ToLowerInvariant();
            ApplyDecision(session, tool, input, decision);
            if (decision.UpdatedInput is { } ui) trace.Input = input = ui;
        }

        ToolResult result;
        try
        {
            result = await tool.ExecuteAsync(input, new ToolContext { Session = session, ToolUseId = call.Id }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = ToolResult.Error($"Error: {ex.Message}");
        }

        // A running language server gets the new content and reports errors the edit introduced.
        if (!result.IsError && tool.Name is "Edit" or "Write" && tool.GetPermissionTarget(input, session).Value is { } editedPath)
        {
            var note = await Tools.Builtin.LspTool.DiagnosticsAfterEditAsync(session, editedPath, ct).ConfigureAwait(false);
            if (note is not null)
                result = new ToolResult
                {
                    Content = [.. result.Content, new TextPart(note)],
                    IsError = false,
                    Summary = result.Summary,
                    Diff = result.Diff,
                    DisplayOutput = result.DisplayOutput,
                };
        }

        if (tool.Name is "WebFetch" or "WebSearch" || tool.Name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var root = session;
            while (root.Parent is not null) root = root.Parent;
            root.UntrustedContentThisTurn = true;
            session.UntrustedContentThisTurn = true;
        }

        // PostToolUse hooks (successful calls) / PostToolUseFailure hooks (tool errors)
        var postEvent = result.IsError ? HookEvents.PostToolUseFailure : HookEvents.PostToolUse;
        if (hooks.Has(postEvent))
        {
            var text = result.Text;
            var captured = input;
            var failed = result.IsError;
            var hook = await hooks.RunAsync(postEvent, tool.Name, w =>
            {
                w.WriteString("tool_name", tool.Name);
                w.WritePropertyName("tool_input");
                captured.WriteTo(w);
                w.WriteString("tool_use_id", call.Id);
                if (failed)
                {
                    w.WriteString("error", text.Length > 20_000 ? text[..20_000] : text);
                    w.WriteBoolean("is_interrupt", false);
                }
                else
                {
                    w.WriteStartObject("tool_response");
                    w.WriteString("output", text.Length > 20_000 ? text[..20_000] : text);
                    w.WriteBoolean("is_error", false);
                    w.WriteEndObject();
                }
            }, session.Id, session.Store?.FilePath ?? "", ct).ConfigureAwait(false);
            foreach (var m in hook.SystemMessages) session.Emit(new NoticeEvent(NoticeLevel.Warning, m));
            if (hook.StopAgent) session.StopRequested = hook.StopReason ?? "Stopped by hook";
            var extra = new List<string>();
            if (hook.Block && hook.Reason is { } reason) extra.Add($"{postEvent} hook feedback:\n{reason}");
            extra.AddRange(hook.AdditionalContext);
            if (extra.Count > 0)
                result = new ToolResult
                {
                    Content = [.. result.Content, new TextPart("\n<system-reminder>\n" + string.Join("\n", extra) + "\n</system-reminder>")],
                    IsError = result.IsError,
                    Summary = result.Summary,
                    Diff = result.Diff,
                    DisplayOutput = result.DisplayOutput,
                };
        }

        return Complete(session, call, tool.Name, Truncate(tool, input, result), sw);
    }

    /// <summary>Completes a denied call and runs PermissionDenied hooks; <c>retry: true</c> from a hook tells the model
    /// the call may be retried (e.g. after the hook fixed whatever caused the denial).</summary>
    private static async Task<ContentPart> DeniedAsync(AgentSession session, ToolUsePart call, Tool tool, JsonElement input, string message, Stopwatch sw, CancellationToken ct)
    {
        var hooks = session.Runtime.Hooks;
        if (hooks.Has(HookEvents.PermissionDenied))
        {
            var hook = await hooks.RunAsync(HookEvents.PermissionDenied, tool.Name, w =>
            {
                w.WriteString("tool_name", tool.Name);
                w.WritePropertyName("tool_input");
                input.WriteTo(w);
                w.WriteString("tool_use_id", call.Id);
                w.WriteString("reason", message);
            }, session.Id, session.Store?.FilePath ?? "", ct).ConfigureAwait(false);
            foreach (var m in hook.SystemMessages) session.Emit(new NoticeEvent(NoticeLevel.Warning, m));
            if (hook.Retry) message += "\nA PermissionDenied hook reports that this call may now be retried.";
            foreach (var extra in hook.AdditionalContext) message += "\n" + extra;
        }
        return Complete(session, call, tool.Name, ToolResult.Error(message), sw);
    }

    private static string? SafeValidate(Tool tool, JsonElement input, AgentSession session)
    {
        try { return tool.Validate(input, session); }
        catch (Exception ex) { return $"InputValidationError: {ex.Message}"; }
    }

    private static (string, string?, string?) SafeDescribe(Tool tool, JsonElement input, AgentSession session)
    {
        try { return tool.DescribeForPermission(input, session); }
        catch (Exception) { return (tool.Name, null, null); }
    }

    private static void ApplyDecision(AgentSession session, Tool tool, JsonElement input, PermissionDecision decision)
    {
        switch (decision.Kind)
        {
            case PermissionDecisionKind.AllowAlways when decision.Rule is { } rule:
                session.Permissions.AddSessionRule(rule);
                try { SettingsLoader.AddPermissionRule(DotCodePaths.ProjectLocalSettings(session.Runtime.ProjectRoot), "allow", rule); }
                catch (IOException) { }
                break;
            case PermissionDecisionKind.AllowSession:
                if (tool.GetPermissionTarget(input, session).Kind == PermissionKind.EditFile)
                {
                    var root = session.Parent ?? session;
                    while (root.Parent is not null) root = root.Parent;
                    root.SetMode(PermissionMode.AcceptEdits);
                }
                else if (decision.Rule is { } r) session.Permissions.AddSessionRule(r);
                break;
        }
    }

    private static ToolResult Truncate(Tool tool, JsonElement input, ToolResult result)
    {
        var text = result.Text;
        int max;
        try { max = tool.MaxResultCharsFor(input); }
        catch (Exception) { max = tool.MaxResultChars; }
        if (text.Length <= max) return result;
        string? saved = null;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "dotcode-tool-results");
            Directory.CreateDirectory(dir);
            saved = Path.Combine(dir, $"{tool.Name}-{Guid.NewGuid().ToString("n")[..8]}.txt");
            File.WriteAllText(saved, text);
        }
        catch (IOException) { }
        var truncated = TextUtil.Truncate(text, max) + (saved is null ? "" : $"\n\n[Full output ({text.Length:N0} chars) saved to {saved} — use Read with offset/limit or Grep to inspect it.]");
        return new ToolResult
        {
            Content = [new TextPart(truncated), .. result.Content.Where(c => c is not TextPart)],
            IsError = result.IsError,
            Summary = result.Summary,
            Diff = result.Diff,
            DisplayOutput = result.DisplayOutput,
        };
    }

    private static ContentPart Complete(AgentSession session, ToolUsePart call, string name, ToolResult result, Stopwatch sw, bool rejected = false)
    {
        var display = result.DisplayOutput ?? result.Text;
        session.Emit(new ToolCompletedEvent(call.Id, name, result.IsError, result.Summary, display.Length > 20_000 ? TextUtil.Truncate(display, 20_000) : display)
        {
            Diff = result.Diff,
            DurationMs = sw.ElapsedMilliseconds,
            Rejected = rejected,
        });
        return new ToolResultPart(call.Id, result.Content.Count > 0 ? result.Content : [new TextPart("(no output)")], result.IsError);
    }
}
