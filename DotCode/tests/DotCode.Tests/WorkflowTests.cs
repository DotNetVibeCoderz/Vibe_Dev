using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Diagnostics;
using DotCode.Engine.Extensibility;

namespace DotCode.Tests;

public sealed class WorkflowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-wf-" + Guid.NewGuid().ToString("n")[..8]);

    public WorkflowTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".dotcode", "workflows"));
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_dir, ".dotcode", "workflows", name + ".md"), text);

    private const string Release = """
        ---
        description: Prepare a release
        arguments: [version]
        ---
        Intro text before the first step is ignored.

        ## Check the changelog
        Summarize the changes for $version.

        ## Draft notes
        ```yaml
        save-as: notes
        when: Echo
        ```
        Write notes from: {{steps.check-the-changelog}}

        ## Publish
        ```yaml
        when: NEVER-MATCHES
        ```
        Publish {{steps.notes}}

        ## Review
        ```yaml
        agent: general-purpose
        ```
        Review {{previous}}
        """;

    [Fact]
    public void Steps_and_options_are_parsed()
    {
        var (wf, errors) = Workflows.Parse(Release, "release", "release.md", ExtensionScope.Project, null);
        Assert.Empty(errors);
        Assert.Equal("Prepare a release", wf!.Description);
        Assert.Equal(["Check the changelog", "Draft notes", "Publish", "Review"], wf.Steps.Select(s => s.Title));
        Assert.Equal("notes", wf.Steps[1].Key);
        Assert.Equal("check-the-changelog", wf.Steps[0].Key);
        Assert.Equal("Echo", wf.Steps[1].When);
        Assert.Equal("general-purpose", wf.Steps[3].Agent);
        Assert.Equal("Write notes from: {{steps.check-the-changelog}}", wf.Steps[1].Prompt);
    }

    [Theory]
    [InlineData("## A\n```yaml\nretries: 2\n```\nDo it", "unknown option \"retries\"")]
    [InlineData("## A\n```yaml\nwhen: ([\n```\nDo it", "invalid regex")]
    [InlineData("## A\nUse {{steps.nothing}}", "refers to no step")]
    [InlineData("## A\n```yaml\nisolation: worktree\n```\nDo it", "isolation needs an agent step")]
    [InlineData("## A\n```yaml\nagent: x\n```\n", "no prompt")]
    [InlineData("---\npermission-mode: bypassPermissions\n---\n## A\nDo it", "not allowed in a workflow")]
    [InlineData("Just text, no steps", "no steps")]
    [InlineData("## Same\nOne\n## Same\nTwo", "two steps are named \"same\"")]
    public void Broken_workflows_are_rejected_with_a_reason(string text, string expected)
    {
        var (wf, errors) = Workflows.Parse(text, "x", "x.md", ExtensionScope.Project, null);
        Assert.Null(wf);
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_workflow_runs_its_steps_in_order_with_conditions_and_outputs()
    {
        Write("release", Release);
        await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", NoMcp = true, PersistSession = false, PermissionMode = "bypassPermissions" });
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        var events = new List<AgentEvent>();
        session.Sink = new DelegateEventSink(e => { lock (events) events.Add(e); });

        var expanded = await CommandExpander.ExpandAsync(session, "/workflow release 1.2.0", CancellationToken.None);
        Assert.NotNull(expanded.Workflow);
        Assert.Equal("1.2.0", expanded.WorkflowArgs);
        var result = await session.RunExpandedAsync(expanded);

        Assert.False(result.IsError, result.Error);
        var steps = events.OfType<WorkflowStepEvent>().ToList();
        Assert.Equal(["1:started", "1:completed", "2:started", "2:completed", "3:skipped", "4:started", "4:completed"], steps.Select(s => $"{s.Step}:{s.Status}"));
        Assert.All(steps, s => Assert.Equal(4, s.Steps));
        var prompts = session.Messages.Where(m => m.Role == Role.User).Select(m => m.Text).ToList();
        Assert.Contains(prompts, p => p.Contains("Summarize the changes for 1.2.0", StringComparison.Ordinal));
        Assert.Contains(prompts, p => p.Contains("Write notes from: Echo: ", StringComparison.Ordinal) && p.Contains("1.2.0", StringComparison.Ordinal));
        Assert.DoesNotContain(prompts, p => p.Contains("Publish", StringComparison.Ordinal));
        Assert.Contains(events.OfType<SubagentStartedEvent>(), e => e.AgentType == "general-purpose");
        Assert.Contains("Review Echo: Write notes from", result.Text, StringComparison.Ordinal);
        Assert.Contains(events.OfType<NoticeEvent>(), n => n.Text.Contains("3/4 steps completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failing_step_stops_the_workflow_unless_it_may_fail()
    {
        Write("flaky", """
            ## Optional
            ```yaml
            agent: missing-agent
            continue-on-error: true
            ```
            Try it
            ## Required
            ```yaml
            agent: missing-agent
            ```
            Must work
            ## Never
            Not reached
            """);
        await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        var events = new List<AgentEvent>();
        session.Sink = new DelegateEventSink(e => { lock (events) events.Add(e); });

        var result = await session.RunExpandedAsync(await CommandExpander.ExpandAsync(session, "/workflow flaky", CancellationToken.None));
        Assert.True(result.IsError);
        Assert.Contains("stopped at step 2 \"Required\"", result.Error, StringComparison.Ordinal);
        Assert.Equal(["1:failed", "2:failed"], events.OfType<WorkflowStepEvent>().Where(e => e.Status != "started").Select(s => $"{s.Step}:{s.Status}"));
        Assert.Contains(ConfigDiagnostics.Check(runtime), i => i.Area == "workflows" && i.Message.Contains("missing-agent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unknown_workflows_are_an_error_not_a_prompt()
    {
        await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
        var session = runtime.CreateSession(persist: false);
        var expanded = await CommandExpander.ExpandAsync(session, "/workflow nope", CancellationToken.None);
        Assert.Contains("Unknown workflow: nope", expanded.Error, StringComparison.Ordinal);
        var result = await session.RunExpandedAsync(expanded);
        Assert.True(result.IsError);
        Assert.Empty(session.Messages);
    }

    [Fact]
    public void Broken_workflow_files_are_load_errors()
    {
        Write("bad", "## A\n```yaml\nretry: 9\n```\nDo it");
        var reg = ExtensionRegistry.Load(_dir, new Engine.Configuration.Settings());
        Assert.False(reg.Workflows.ContainsKey("bad"));
        Assert.Contains(reg.Errors, e => e.Contains("bad.md", StringComparison.Ordinal) && e.Contains("retry must be 0–5", StringComparison.Ordinal));
    }
}
