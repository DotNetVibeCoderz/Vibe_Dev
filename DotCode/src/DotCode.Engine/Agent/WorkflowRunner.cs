using System.Diagnostics;
using System.Text.RegularExpressions;
using DotCode.Abstractions;
using DotCode.Engine.Extensibility;
using DotCode.Engine.Permissions;
using DotCode.Engine.Tools;
using DotCode.Engine.Tools.Builtin;
using DotCode.Engine.Util;

namespace DotCode.Engine.Agent;

/// <summary>Runs a workflow in a session: one turn per step (or one subagent call for <c>agent</c> steps), in order,
/// with <c>workflow.step</c> events. Used by every surface through <see cref="AgentSession.RunExpandedAsync"/>.</summary>
public static class WorkflowRunner
{
    public static async Task<TurnResult> RunAsync(AgentSession session, WorkflowDefinition wf, string args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var usage = Usage.Zero;
        var cost = 0m;
        var calls = 0;
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var previous = "";
        var lastOutput = "";
        string? failure = null;
        var completed = 0;
        var aborted = false;

        var previousModel = session.Model.Qualified;
        var previousMode = session.Mode;
        if (wf.Model is { } wm) { try { session.SetModel(wm); } catch (InvalidOperationException) { } }
        if (wf.PermissionMode is { } pm) session.SetMode(PermissionModes.Parse(pm));
        foreach (var rule in wf.AllowedTools ?? []) session.Permissions.AddSessionRule(rule);
        try
        {
            for (var i = 0; i < wf.Steps.Count; i++)
            {
                var step = wf.Steps[i];
                void Emit(string status, string? summary) =>
                    session.Emit(new WorkflowStepEvent(wf.QualifiedName, i + 1, wf.Steps.Count, step.Title, status, summary));

                var gate = step.WhenStep is { } ws ? outputs.GetValueOrDefault(ws, "") : previous;
                if ((step.When is { } when && !Regex.IsMatch(gate, when)) || (step.Unless is { } unless && Regex.IsMatch(gate, unless)))
                {
                    Emit("skipped", step.When is not null ? $"condition /{step.When}/ not met" : $"/{step.Unless}/ matched");
                    continue;
                }

                var prompt = Workflows.Substitute(step.Prompt, wf, args, outputs, previous);
                Emit("started", step.Agent is { } a ? $"agent {a}" : null);
                (bool Ok, string Text, string? Error) outcome = (false, "", null);
                for (var attempt = 0; attempt <= step.Retry; attempt++)
                {
                    if (attempt > 0) Emit("retrying", $"attempt {attempt + 1} of {step.Retry + 1}");
                    if (step.Agent is { } agent)
                    {
                        var r = await RunAgentStepAsync(session, wf, step, agent, prompt, i, ct).ConfigureAwait(false);
                        outcome = (!r.IsError, string.Concat(r.Content.OfType<TextPart>().Select(t => t.Text)), r.IsError ? string.Concat(r.Content.OfType<TextPart>().Select(t => t.Text)) : null);
                    }
                    else
                    {
                        var stepModel = session.Model.Qualified;
                        if (step.Model is { } m) { try { session.SetModel(m); } catch (InvalidOperationException) { } }
                        TurnResult r;
                        try { r = await session.RunTurnAsync(prompt, null, ct).ConfigureAwait(false); }
                        finally { if (step.Model is not null) session.SetModel(stepModel); }
                        usage += r.Usage;
                        cost += r.CostUsd;
                        calls += r.ModelCalls;
                        if (r.StopReason == StopReason.Aborted) { aborted = true; outcome = (false, r.Text, "aborted"); break; }
                        outcome = (!r.IsError, r.Text, r.IsError ? r.Error ?? "the turn failed" : null);
                    }
                    if (outcome.Ok || ct.IsCancellationRequested) break;
                }
                if (aborted || ct.IsCancellationRequested)
                {
                    aborted = true;
                    Emit("failed", "aborted");
                    break;
                }

                outputs[step.Key] = outcome.Text;
                previous = outcome.Text;
                if (outcome.Ok)
                {
                    completed++;
                    lastOutput = outcome.Text;
                    Emit("completed", TextUtil.FirstLine(outcome.Text, 200));
                    continue;
                }
                Emit("failed", TextUtil.FirstLine(outcome.Error ?? "", 200));
                if (!step.ContinueOnError)
                {
                    failure = $"Workflow {wf.QualifiedName} stopped at step {i + 1} \"{step.Title}\": {outcome.Error}";
                    break;
                }
            }
        }
        finally
        {
            if (wf.Model is not null) { try { session.SetModel(previousModel); } catch (InvalidOperationException) { } }
            if (wf.PermissionMode is not null && session.Mode != previousMode) session.SetMode(previousMode);
        }

        var stop = aborted ? StopReason.Aborted : failure is not null ? StopReason.Error : StopReason.EndTurn;
        session.Emit(new NoticeEvent(failure is null && !aborted ? NoticeLevel.Info : NoticeLevel.Warning,
            $"Workflow {wf.QualifiedName}: {completed}/{wf.Steps.Count} steps completed{(aborted ? " (interrupted)" : failure is not null ? " (failed)" : "")}"));
        return new TurnResult(stop, lastOutput, usage, cost, sw.Elapsed, failure is not null || aborted, failure ?? (aborted ? "interrupted" : null), calls);
    }

    private static async Task<ToolResult> RunAgentStepAsync(AgentSession session, WorkflowDefinition wf, WorkflowStep step, string agent, string prompt, int index, CancellationToken ct)
    {
        if (!session.Runtime.Extensions.Agents.ContainsKey(agent))
            return ToolResult.Error($"unknown agent \"{agent}\" (agents: {string.Join(", ", session.Runtime.Extensions.Agents.Keys)})");
        var input = DotCodeJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("subagent_type", agent);
            w.WriteString("description", $"{wf.Name}: {step.Title}");
            w.WriteString("prompt", prompt);
            if (step.Model is { } m) w.WriteString("model", m);
            if (step.Isolation is { } iso) w.WriteString("isolation", iso);
            w.WriteEndObject();
        });
        var tool = new AgentTool { Registry = session.Runtime.Extensions };
        var id = $"workflow_{Guid.NewGuid().ToString("n")[..8]}_{index + 1}";
        return await tool.ExecuteAsync(input, new ToolContext { Session = session, ToolUseId = id }, ct).ConfigureAwait(false);
    }
}
