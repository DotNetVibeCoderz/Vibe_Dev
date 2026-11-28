using System.Text;
using System.Text.RegularExpressions;

namespace DotCode.Engine.Extensibility;

/// <summary>One step of a workflow: a prompt run as its own turn (or by a subagent), with options from a fenced
/// <c>yaml</c> block at the top of its section.</summary>
public sealed record WorkflowStep(string Title, string Prompt)
{
    /// <summary>Run by this subagent type instead of the main session.</summary>
    public string? Agent { get; init; }
    public string? Model { get; init; }
    /// <summary>Agent steps: <c>worktree</c> runs the subagent in its own git worktree.</summary>
    public string? Isolation { get; init; }
    /// <summary>Run only when the output of <see cref="WhenStep"/> (default: the previous step) matches this regex.</summary>
    public string? When { get; init; }
    /// <summary>Skip when that output matches this regex.</summary>
    public string? Unless { get; init; }
    public string? WhenStep { get; init; }
    public int Retry { get; init; }
    public bool ContinueOnError { get; init; }
    /// <summary>Name for <c>{{steps.NAME}}</c>; defaults to the title in kebab-case.</summary>
    public string? SaveAs { get; init; }

    public string Key => SaveAs ?? Workflows.Slug(Title);
}

/// <summary>A saved multi-step automation (<c>workflows/&lt;name&gt;.md</c>), run with <c>/workflow &lt;name&gt; [args]</c>.</summary>
public sealed record WorkflowDefinition(string Name, string Description, IReadOnlyList<WorkflowStep> Steps, string FilePath, ExtensionScope Scope, string? PluginName = null)
{
    public List<string>? Arguments { get; init; }
    public string? ArgumentHint { get; init; }
    public string? Model { get; init; }
    public string? PermissionMode { get; init; }
    public List<string>? AllowedTools { get; init; }

    public string QualifiedName => PluginName is null ? Name : $"{PluginName}:{Name}";
}

public static partial class Workflows
{
    private static readonly HashSet<string> StepKeys = new(StringComparer.OrdinalIgnoreCase)
    { "agent", "model", "isolation", "when", "unless", "when-step", "retry", "continue-on-error", "save-as" };

    /// <summary>Parses a workflow file. Problems that make it unusable are returned; the definition is null then.</summary>
    public static (WorkflowDefinition? Workflow, List<string> Errors) Parse(string text, string name, string path, ExtensionScope scope, string? plugin)
    {
        var errors = new List<string>();
        var fm = Frontmatter.Parse(text);
        var steps = new List<WorkflowStep>();
        string? title = null;
        var body = new StringBuilder();

        void Flush()
        {
            if (title is null) return;
            var (step, problems) = ParseStep(title, body.ToString());
            errors.AddRange(problems.Select(p => $"step \"{title}\": {p}"));
            if (step is not null) steps.Add(step);
        }

        var inFence = false;
        foreach (var raw in fm.Body.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
            if (!inFence && raw.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                title = raw[3..].Trim();
                body.Clear();
                continue;
            }
            if (title is not null) body.Append(raw).Append('\n');
        }
        Flush();

        if (steps.Count == 0 && errors.Count == 0) errors.Add("no steps (add a \"## Step title\" section per step)");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in steps)
            if (!keys.Add(s.Key)) errors.Add($"two steps are named \"{s.Key}\" (use save-as to tell them apart)");
        foreach (var s in steps)
            if (s.WhenStep is { } ws && !steps.TakeWhile(x => x != s).Any(x => x.Key == ws)) errors.Add($"step \"{s.Title}\": when-step \"{ws}\" is not an earlier step");
        foreach (Match m in StepRef().Matches(fm.Body))
            if (!keys.Contains(m.Groups[1].Value)) errors.Add($"{{{{steps.{m.Groups[1].Value}}}}} refers to no step");
        // A shared workflow file may narrow or relax prompting for edits, never switch on bypass/auto.
        if (fm.Get("permission-mode") is { } mode && mode is not ("default" or "acceptEdits" or "plan"))
            errors.Add($"permission-mode \"{mode}\" is not allowed in a workflow (default | acceptEdits | plan)");
        if (errors.Count > 0) return (null, errors);

        var description = fm.Get("description") ?? $"{steps.Count}-step workflow";
        return (new WorkflowDefinition(fm.Get("name") ?? name, description, steps, path, scope, plugin)
        {
            Arguments = fm.GetList("arguments"),
            ArgumentHint = fm.Get("argument-hint"),
            Model = fm.Get("model"),
            PermissionMode = fm.Get("permission-mode"),
            AllowedTools = fm.GetList("allowed-tools"),
        }, errors);
    }

    private static (WorkflowStep? Step, List<string> Errors) ParseStep(string title, string section)
    {
        var errors = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = section.TrimStart('\n', ' ', '\t');
        if (text.StartsWith("```yaml", StringComparison.OrdinalIgnoreCase) || text.StartsWith("```yml", StringComparison.OrdinalIgnoreCase))
        {
            var end = text.IndexOf("\n```", StringComparison.Ordinal);
            if (end < 0) return (null, ["the yaml options block is not closed"]);
            foreach (var line in text[(text.IndexOf('\n') + 1)..end].Split('\n'))
            {
                var l = line.Trim();
                if (l.Length == 0 || l.StartsWith('#')) continue;
                var colon = l.IndexOf(':');
                if (colon <= 0) { errors.Add($"option line \"{l}\" is not key: value"); continue; }
                var key = l[..colon].Trim();
                if (!StepKeys.Contains(key)) { errors.Add($"unknown option \"{key}\" ({string.Join(", ", StepKeys)})"); continue; }
                options[key] = l[(colon + 1)..].Trim().Trim('"', '\'');
            }
            var after = text.IndexOf('\n', end + 1);
            text = after < 0 ? "" : text[(after + 1)..];
        }
        var prompt = text.Trim();
        if (prompt.Length == 0) errors.Add("the step has no prompt");
        var retry = 0;
        if (options.TryGetValue("retry", out var r) && (!int.TryParse(r, out retry) || retry is < 0 or > 5)) errors.Add("retry must be 0–5");
        foreach (var key in new[] { "when", "unless" })
            if (options.TryGetValue(key, out var rx))
                try { _ = new Regex(rx); }
                catch (ArgumentException ex) { errors.Add($"{key}: invalid regex ({ex.Message})"); }
        if (options.TryGetValue("isolation", out var iso) && iso != "worktree") errors.Add("isolation can only be worktree");
        if (options.ContainsKey("isolation") && !options.ContainsKey("agent")) errors.Add("isolation needs an agent step");
        if (errors.Count > 0) return (null, errors);
        return (new WorkflowStep(title, prompt)
        {
            Agent = options.GetValueOrDefault("agent"),
            Model = options.GetValueOrDefault("model"),
            Isolation = options.GetValueOrDefault("isolation"),
            When = options.GetValueOrDefault("when"),
            Unless = options.GetValueOrDefault("unless"),
            WhenStep = options.GetValueOrDefault("when-step"),
            Retry = retry,
            ContinueOnError = options.GetValueOrDefault("continue-on-error") is "true" or "yes",
            SaveAs = options.GetValueOrDefault("save-as"),
        }, errors);
    }

    public static string Slug(string title)
    {
        var s = SlugChars().Replace(title.ToLowerInvariant(), "-").Trim('-');
        return s.Length == 0 ? "step" : s;
    }

    /// <summary>Fills <c>$ARGUMENTS</c>, <c>$1…</c>, named arguments (<c>$name</c>), <c>{{steps.KEY}}</c> and <c>{{previous}}</c>.</summary>
    public static string Substitute(string prompt, WorkflowDefinition wf, string args, IReadOnlyDictionary<string, string> outputs, string previous)
    {
        var positional = ExtensionRegistry.SplitArgs(args);
        var text = prompt;
        if (wf.Arguments is { } names)
            foreach (var (n, i) in names.Select((n, i) => (n, i)).OrderByDescending(x => x.n.Length))
                text = text.Replace("$" + n, i < positional.Count ? positional[i] : "", StringComparison.Ordinal);
        text = text.Replace("$ARGUMENTS", args, StringComparison.Ordinal);
        for (var i = 9; i >= 1; i--) text = text.Replace("$" + i, i <= positional.Count ? positional[i - 1] : "", StringComparison.Ordinal);
        text = StepRef().Replace(text, m => outputs.TryGetValue(m.Groups[1].Value, out var o) ? o : "");
        return text.Replace("{{previous}}", previous, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\{\{steps\.([A-Za-z0-9_\-]+)\}\}")] private static partial Regex StepRef();
    [GeneratedRegex(@"[^a-z0-9]+")] private static partial Regex SlugChars();
}
