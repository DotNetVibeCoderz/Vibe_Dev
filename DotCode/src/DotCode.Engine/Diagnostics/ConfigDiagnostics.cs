using System.Text.RegularExpressions;
using DotCode.Engine.Agent;
using DotCode.Engine.Configuration;
using DotCode.Engine.Hooks;
using DotCode.Engine.Permissions;

namespace DotCode.Engine.Diagnostics;

public enum IssueLevel { Error, Warning }

/// <summary>A configuration problem that makes something silently not work (a rule, hook, agent or file).</summary>
public sealed record ConfigIssue(IssueLevel Level, string Area, string Message)
{
    public override string ToString() => $"{(Level == IssueLevel.Error ? "error" : "warning")} [{Area}] {Message}";
}

/// <summary>Static checks over the merged configuration, shown by <c>dotcode doctor</c>, <c>/doctor</c> and as a
/// start-up warning: unreadable files, rules and hooks that can never apply, agents naming unknown tools, models
/// that don't resolve. Nothing here touches the network.</summary>
public static class ConfigDiagnostics
{
    /// <summary>Events whose hooks receive a tool name as the match value.</summary>
    private static readonly HashSet<string> ToolEvents =
        [HookEvents.PreToolUse, HookEvents.PostToolUse, HookEvents.PostToolUseFailure, HookEvents.PermissionRequest, HookEvents.PermissionDenied];

    /// <summary>Events that ignore matchers (they always run).</summary>
    private static readonly HashSet<string> NoMatcherEvents =
        [HookEvents.UserPromptSubmit, HookEvents.Stop, HookEvents.CwdChanged, HookEvents.TaskCreated, HookEvents.TaskCompleted, HookEvents.WorktreeRemove];

    /// <summary>Fixed match values of events with a closed set (anything else never matches).</summary>
    private static readonly Dictionary<string, string[]> ClosedValues = new()
    {
        [HookEvents.SessionStart] = ["startup", "resume", "clear", "compact"],
        [HookEvents.PreCompact] = ["manual", "auto"],
        [HookEvents.PostCompact] = ["manual", "auto"],
        [HookEvents.Notification] = ["permission_prompt"],
        [HookEvents.InstructionsLoaded] = ["session_start", "compact"],
        [HookEvents.ConfigChange] = ["user_settings", "project_settings", "local_settings"],
    };

    public static List<ConfigIssue> Check(AgentRuntime runtime)
    {
        var issues = new List<ConfigIssue>();
        foreach (var e in runtime.Loader.Errors) issues.Add(new(IssueLevel.Error, "settings", e));
        foreach (var e in runtime.Extensions.Errors) issues.Add(new(IssueLevel.Error, "extensions", e));

        if (ModelProblem(runtime, runtime.MainModelReference) is { } mainProblem)
            issues.Add(new(IssueLevel.Error, "model", $"main model \"{runtime.MainModelReference}\" doesn't resolve: {mainProblem}"));

        var tools = KnownTools(runtime);
        CheckPermissions(runtime.Settings.Permissions, tools, issues);
        CheckHooks(runtime, tools, issues);
        CheckExtensions(runtime, tools, issues);
        return issues;
    }

    private static HashSet<string> KnownTools(AgentRuntime runtime)
    {
        var set = new HashSet<string>(runtime.BuiltinTools.Select(t => t.Name), StringComparer.Ordinal) { "Agent", "Task", "ListMcpResourcesTool", "ReadMcpResourceTool" };
        return set;
    }

    private static bool ToolNameKnown(string name, HashSet<string> tools) =>
        tools.Contains(name) || name.Contains('*') || name.StartsWith("mcp__", StringComparison.Ordinal);

    private static void CheckPermissions(PermissionSettings? p, HashSet<string> tools, List<ConfigIssue> issues)
    {
        if (p is null) return;
        var lists = new[] { ("allow", p.Allow), ("deny", p.Deny), ("ask", p.Ask) };
        foreach (var (list, rules) in lists)
            foreach (var text in rules ?? [])
            {
                if (PermissionRule.Parse(text) is not { } rule)
                {
                    issues.Add(new(IssueLevel.Error, "permissions", $"{list} rule \"{text}\" is not valid rule syntax (Tool or Tool(specifier)); it is ignored"));
                    continue;
                }
                if (!ToolNameKnown(rule.Tool, tools))
                    issues.Add(new(IssueLevel.Warning, "permissions", $"{list} rule \"{text}\" names no known tool ({Suggest(rule.Tool, tools)})"));
                if (rule.Specifier is { } spec)
                {
                    var colon = spec.IndexOf(":*", StringComparison.Ordinal);
                    if (colon >= 0 && colon != spec.Length - 2)
                        issues.Add(new(IssueLevel.Warning, "permissions", $"{list} rule \"{text}\": ':*' is a prefix wildcard only at the end of the specifier"));
                }
            }
        foreach (var both in (p.Allow ?? []).Intersect(p.Deny ?? [], StringComparer.Ordinal))
            issues.Add(new(IssueLevel.Warning, "permissions", $"\"{both}\" is in both allow and deny; deny wins, so the allow rule never applies"));
    }

    private static void CheckHooks(AgentRuntime runtime, HashSet<string> tools, List<ConfigIssue> issues)
    {
        var mcpServers = Mcp.McpManager.CollectConfigs(runtime.Settings, runtime.ProjectRoot, runtime.Extensions.PluginMcpServers).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (ev, matchers) in runtime.Hooks.Hooks)
        {
            if (!HookEvents.All.Contains(ev))
            {
                var near = HookEvents.All.FirstOrDefault(a => string.Equals(a, ev, StringComparison.OrdinalIgnoreCase));
                issues.Add(new(IssueLevel.Error, "hooks", $"unknown hook event \"{ev}\" — its hooks never run{(near is not null ? $" (did you mean \"{near}\"?)" : "")}"));
                continue;
            }
            foreach (var m in matchers)
            {
                var matcher = m.Matcher;
                if (!string.IsNullOrEmpty(matcher) && matcher != "*")
                {
                    if (NoMatcherEvents.Contains(ev))
                        issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: matcher \"{matcher}\" is ignored (this event has no matcher; the hook always runs)"));
                    else if (matcher.All(c => char.IsLetterOrDigit(c) || c is '_' or '|'))
                    {
                        foreach (var name in matcher.Split('|', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (ToolEvents.Contains(ev) && !ToolNameKnown(name, tools))
                                issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: matcher \"{name}\" matches no tool ({Suggest(name, tools)}); matchers are case-sensitive"));
                            else if (ClosedValues.TryGetValue(ev, out var values) && !values.Contains(name))
                                issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: matcher \"{name}\" never matches (values: {string.Join(", ", values)})"));
                            else if (ev is HookEvents.SubagentStart or HookEvents.SubagentStop or HookEvents.WorktreeCreate && !runtime.Extensions.Agents.ContainsKey(name))
                                issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: matcher \"{name}\" is not an agent type (agents: {string.Join(", ", runtime.Extensions.Agents.Keys.Take(8))})"));
                        }
                    }
                    else
                    {
                        try { _ = new Regex("^(?:" + matcher + ")$"); }
                        catch (ArgumentException ex) { issues.Add(new(IssueLevel.Error, "hooks", $"{ev}: matcher \"{matcher}\" is not a valid regex, so it never matches ({ex.Message})")); }
                    }
                }
                foreach (var h in m.Hooks)
                {
                    var problem = h.Type switch
                    {
                        "command" when h.Command.Length == 0 => "a command hook without \"command\"",
                        "http" when h.Url is not { Length: > 0 } => "an http hook without \"url\"",
                        "http" when !Uri.TryCreate(h.Url, UriKind.Absolute, out _) => $"an http hook with an invalid url \"{h.Url}\"",
                        "mcp_tool" when h.Server is not { Length: > 0 } || h.Tool is not { Length: > 0 } => "an mcp_tool hook without \"server\" and \"tool\"",
                        "command" or "http" or "mcp_tool" => null,
                        _ => $"a hook of unknown type \"{h.Type}\" (command | http | mcp_tool)",
                    };
                    if (problem is not null) issues.Add(new(IssueLevel.Error, "hooks", $"{ev}: {problem} — it never runs"));
                    else if (h.Type == "mcp_tool" && !mcpServers.Contains(h.Server!))
                        issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: mcp_tool hook uses server \"{h.Server}\", which isn't configured"));
                    if (h.OnFailure is { } of && of is not ("block" or "continue"))
                        issues.Add(new(IssueLevel.Warning, "hooks", $"{ev}: onFailure \"{of}\" is not block or continue (treated as continue)"));
                }
            }
        }
    }

    private static void CheckExtensions(AgentRuntime runtime, HashSet<string> tools, List<ConfigIssue> issues)
    {
        foreach (var a in runtime.Extensions.Agents.Values)
        {
            foreach (var t in (a.Tools ?? []).Concat(a.DisallowedTools ?? []))
            {
                var name = PermissionRule.Parse(t)?.Tool ?? t;
                if (!ToolNameKnown(name, tools)) issues.Add(new(IssueLevel.Warning, "agents", $"agent \"{a.QualifiedName}\" lists unknown tool \"{t}\" ({Suggest(name, tools)})"));
            }
            if (a.Description.Length == 0) issues.Add(new(IssueLevel.Warning, "agents", $"agent \"{a.QualifiedName}\" has no description, so the model can't tell when to use it"));
            if (a.Model is { } model && model is not ("inherit" or "sonnet" or "opus" or "haiku") && ModelProblem(runtime, model) is { } why)
                issues.Add(new(IssueLevel.Warning, "agents", $"agent \"{a.QualifiedName}\": model \"{model}\" doesn't resolve ({why})"));
        }
        foreach (var s in runtime.Extensions.Skills.Values)
        {
            if (s.Description.Length == 0) issues.Add(new(IssueLevel.Warning, "skills", $"skill \"{s.QualifiedName}\" has no description, so the model can't tell when to use it ({Path.Combine(s.BaseDir, "SKILL.md")})"));
            foreach (var r in s.AllowedTools ?? [])
                if (PermissionRule.Parse(r) is null) issues.Add(new(IssueLevel.Warning, "skills", $"skill \"{s.QualifiedName}\": allowed-tools entry \"{r}\" is not valid rule syntax"));
        }
        foreach (var wf in runtime.Extensions.Workflows.Values)
            foreach (var step in wf.Steps)
                if (step.Agent is { } agent && !runtime.Extensions.Agents.ContainsKey(agent))
                    issues.Add(new(IssueLevel.Error, "workflows", $"workflow \"{wf.QualifiedName}\" step \"{step.Title}\" uses unknown agent \"{agent}\""));
        foreach (var c in runtime.Extensions.Commands.Values)
            foreach (var r in c.AllowedTools ?? [])
                if (PermissionRule.Parse(r) is null) issues.Add(new(IssueLevel.Warning, "commands", $"command \"/{c.Name}\": allowed-tools entry \"{r}\" is not valid rule syntax"));

        if (runtime.Settings.Sandbox is { AllowedDomains: { Count: > 0 } domains } sandbox)
        {
            if (sandbox.Enabled != true)
                issues.Add(new(IssueLevel.Warning, "sandbox", "sandbox.allowedDomains has no effect while the sandbox is disabled (sandbox.enabled)"));
            else if (string.Equals(sandbox.Network, "deny", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(IssueLevel.Warning, "sandbox", "sandbox.allowedDomains is ignored because sandbox.network is \"deny\""));
            foreach (var d in domains)
                if (d.Contains("://", StringComparison.Ordinal) || d.Contains('/') || (d.Contains('*') && d != "*" && !d.StartsWith("*.", StringComparison.Ordinal)))
                    issues.Add(new(IssueLevel.Warning, "sandbox", $"sandbox.allowedDomains entry \"{d}\" never matches: use a host name (example.com) or *.example.com"));
        }
    }

    /// <summary>Why a model reference won't work, or null: a <c>provider:model</c> whose provider isn't configured
    /// would otherwise be sent to the default provider as a model id.</summary>
    private static string? ModelProblem(AgentRuntime runtime, string reference)
    {
        var colon = reference.IndexOf(':');
        if (colon > 0 && !runtime.Router.Providers.ContainsKey(reference[..colon]))
            return $"no provider \"{reference[..colon]}\" is configured; providers: {string.Join(", ", runtime.Router.Providers.Keys)}";
        try { runtime.Router.Resolve(reference, runtime.MainModelReference); return null; }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    private static string Suggest(string name, HashSet<string> tools)
    {
        var best = tools.Select(t => (t, d: Distance(name.ToLowerInvariant(), t.ToLowerInvariant()))).OrderBy(x => x.d).FirstOrDefault();
        return best.t is not null && best.d <= Math.Max(2, name.Length / 3) ? $"did you mean \"{best.t}\"?" : "built-in tools, mcp__server__tool or a wildcard";
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
