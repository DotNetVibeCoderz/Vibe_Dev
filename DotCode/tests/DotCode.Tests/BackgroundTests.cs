using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Background;

namespace DotCode.Tests;

/// <summary>v0.6 background work: notifications from background shells, agents and monitors, TaskStop, the
/// scheduler (cron, intervals, ScheduleWakeup).</summary>
public sealed class BackgroundTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-bg-" + Guid.NewGuid().ToString("n")[..8]);

    public BackgroundTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string J(string s) => JsonSerializer.Serialize(s, TestJson.Default.String);

    private AgentRuntime Runtime(string script, bool interactive = false)
    {
        var path = Path.Combine(_dir, "script.json");
        File.WriteAllText(path, script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{J(path)}}}}},"autoCompact":false}""";
        return AgentRuntime.Create(new RuntimeOptions
        {
            Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false,
            DangerouslySkipPermissions = true, Interactive = interactive,
        });
    }

    private static bool Posix => DotCode.Engine.Util.ProcessRunner.BashPath is not null;
    private static string Shell => Posix ? "Bash" : "PowerShell";
    private static string SleepThen(string text, int seconds) =>
        !Posix ? $"Start-Sleep -Seconds {seconds}; Write-Output '{text}'" : $"sleep {seconds}; echo {text}";

    [Fact]
    public async Task A_finished_background_shell_notifies_the_session_and_headless_continues()
    {
        var cmd = J(SleepThen("bg-finished", 1));
        await using var runtime = Runtime($$$"""
            {"responses":[
              {"toolCalls":[{"name":"{{{Shell}}}","input":{"command":{{{cmd}}},"run_in_background":true}}]},
              {"text":"started"},
              {"match":"bg-finished","text":"saw the result"}]}
            """);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        var events = new List<AgentEvent>();
        session.Sink = new DelegateEventSink(e => { lock (events) events.Add(e); });

        var first = await session.RunTurnAsync("run it in the background");
        Assert.Equal("started", first.Text);
        var waits = 0;
        var final = await session.ContinueWithBackgroundAsync(first, _ => waits++, CancellationToken.None);

        Assert.Equal("saw the result", final.Text);
        Assert.Equal(1, waits);
        Assert.Contains(session.Messages, m => m.Text.Contains("<task-notification>", StringComparison.Ordinal) && m.Text.Contains("completed", StringComparison.Ordinal));
        lock (events) Assert.Contains(events, e => e is BackgroundTaskEvent { Kind: "shell", Status: "completed" });
    }

    [Fact]
    public async Task A_background_agent_reports_back_with_a_notification()
    {
        await using var runtime = Runtime("""
            {"responses":[
              {"toolCalls":[{"name":"Agent","input":{"description":"side job","prompt":"do the sub-task","run_in_background":true}}]},
              {"match":"started in the background","text":"waiting for it"},
              {"match":"do the sub-task","text":"child report: 42"},
              {"match":"child report: 42","text":"got the report"}]}
            """);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        var first = await session.RunTurnAsync("delegate");
        var final = await session.ContinueWithBackgroundAsync(first, null, CancellationToken.None);

        Assert.Equal("got the report", final.Text);
        var task = Assert.Single(runtime.Background.List());
        Assert.Equal(("agent_1", "completed"), (task.Id, task.Status));
        Assert.Contains("child report: 42", task.Result);
    }

    [Fact]
    public async Task Monitor_output_lines_arrive_as_notifications()
    {
        var cmd = J(!Posix ? "Write-Output 'tick-one'; Start-Sleep -Seconds 2; Write-Output 'tick-two'" : "echo tick-one; sleep 2; echo tick-two");
        await using var runtime = Runtime($$$"""
            {"responses":[
              {"toolCalls":[{"name":"Monitor","input":{"command":{{{cmd}}},"description":"ticks"}}]},
              {"text":"monitoring"},
              {"match":"tick-one","text":"first tick seen"}]}
            """);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        await session.RunTurnAsync("watch it");
        Assert.True(await session.WaitForInboxAsync(TimeSpan.FromSeconds(20), CancellationToken.None));
        var turn = await session.RunInboxTurnAsync(CancellationToken.None);
        Assert.Equal("first tick seen", turn.Text);
        Assert.Equal(BackgroundKind.Monitor, runtime.Background.Get("monitor_1")!.Kind);
        Assert.True(runtime.Background.Stop("monitor_1") || runtime.Background.Get("monitor_1")!.Status != "running");
    }

    [Fact]
    public async Task A_stopped_background_shell_does_not_notify()
    {
        var cmd = J(SleepThen("never", 30));
        await using var runtime = Runtime($$$"""
            {"responses":[{"toolCalls":[{"name":"{{{Shell}}}","input":{"command":{{{cmd}}},"run_in_background":true}}]},{"text":"started"},
              {"toolCalls":[{"name":"TaskStop","input":{"task_id":"bash_1"}}]},{"text":"stopped it"}]}
            """);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        await session.RunTurnAsync("start");
        Assert.Equal(1, session.PendingBackgroundWork);
        var stop = await session.RunTurnAsync("stop");
        Assert.Equal("stopped it", stop.Text);
        Assert.Equal("stopped", runtime.Background.Get("bash_1")!.Status);
        Assert.Equal(0, session.PendingBackgroundWork);
        Assert.False(await session.WaitForInboxAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Theory]
    [InlineData("*/15 * * * *", "2026-11-28 10:07", "2026-11-28 10:15")]
    [InlineData("0 9 * * 1-5", "2026-11-28 10:00", "2026-11-30 09:00")] // Saturday → Monday
    [InlineData("30 23 31 12 *", "2026-11-28 10:00", "2026-12-31 23:30")]
    [InlineData("0 0 * * 7", "2026-11-28 10:00", "2026-11-29 00:00")] // 7 = Sunday
    [InlineData("5,10 8-9 * * *", "2026-11-28 09:07", "2026-11-28 09:10")]
    public void Cron_expressions_find_the_next_run(string expr, string after, string expected)
    {
        Assert.True(CronExpression.TryParse(expr, out var cron, out var error), error);
        var start = new DateTimeOffset(DateTime.Parse(after, System.Globalization.CultureInfo.InvariantCulture), TimeZoneInfo.Local.GetUtcOffset(DateTime.Parse(after, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(expected, cron!.Next(start)!.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("* * * *")]
    [InlineData("60 * * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("a * * * *")]
    public void Invalid_cron_expressions_are_rejected(string expr) => Assert.False(CronExpression.TryParse(expr, out _, out _));

    [Fact]
    public async Task Scheduler_queues_due_jobs_once_and_reschedules_intervals()
    {
        await using var runtime = Runtime("""{"responses":[]}""");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        var now = DateTimeOffset.UtcNow;
        session.Scheduler.Add("loop", "check the build", now.AddSeconds(-1), interval: TimeSpan.FromMinutes(5), recurring: true);
        session.Scheduler.Add("cron", "once", now.AddSeconds(-1));
        Assert.Equal(2, session.Scheduler.Tick(now));
        Assert.Equal(0, session.Scheduler.Tick(now)); // not due again yet, and not queued twice
        Assert.Single(session.Scheduler.Jobs); // the one-time job is gone
        Assert.Equal(now + TimeSpan.FromMinutes(5), session.Scheduler.Jobs[0].NextRun);
        Assert.True(session.Scheduler.TryDequeue(out var f1));
        Assert.Equal("check the build", f1!.Prompt);
        Assert.True(session.Scheduler.TryDequeue(out _));
        Assert.False(session.Scheduler.HasDue);
        Assert.Equal(1, session.Scheduler.RemoveKind("loop"));
    }

    [Fact]
    public async Task ScheduleWakeup_is_offered_only_in_a_loop_and_schedules_the_next_iteration()
    {
        await using var runtime = Runtime("""
            {"responses":[{"toolCalls":[{"name":"ScheduleWakeup","input":{"delaySeconds":5,"prompt":"poll ci","reason":"ci takes a while"}}]},{"text":"scheduled"},
              {"toolCalls":[{"name":"CronCreate","input":{"cron":"0 9 * * *","prompt":"morning check"}}]},{"text":"cron set"}]}
            """, interactive: true);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        Assert.DoesNotContain(session.GetRequestTools(), t => t.Name == "ScheduleWakeup");
        session.LoopPrompt = "poll ci";
        Assert.Contains(session.GetRequestTools(), t => t.Name == "ScheduleWakeup");

        await session.RunTurnAsync("poll ci");
        var wakeup = Assert.Single(session.Scheduler.Jobs);
        Assert.Equal("wakeup", wakeup.Kind);
        var delay = wakeup.NextRun - DateTimeOffset.UtcNow;
        Assert.InRange(delay.TotalSeconds, 50, 61); // clamped to at least 60 s

        await session.RunTurnAsync("also every morning");
        Assert.Contains(session.Scheduler.Jobs, j => j.Kind == "cron" && j.Cron!.Text == "0 9 * * *" && j.Recurring);
    }

    [Fact]
    public async Task Scheduling_tools_are_hidden_without_an_interactive_host()
    {
        await using var runtime = Runtime("""{"responses":[]}""");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming scripted responses
        session.LoopPrompt = "x";
        var names = session.GetRequestTools().Select(t => t.Name).ToList();
        Assert.DoesNotContain("CronCreate", names);
        Assert.DoesNotContain("ScheduleWakeup", names);
        Assert.Contains("Monitor", names);
        Assert.Contains("TaskStop", names);
    }

    [Fact]
    public async Task A_running_foreground_command_can_be_moved_to_the_background()
    {
        var cmd = J(SleepThen("moved-done", 3));
        await using var runtime = Runtime($$$"""
            {"responses":[
              {"toolCalls":[{"name":"{{{Shell}}}","input":{"command":{{{cmd}}}}}]},
              {"match":"moved this command to the background","text":"carrying on"},
              {"match":"moved-done","text":"it finished"}]}
            """);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var turn = session.RunTurnAsync("run it");
        for (var i = 0; i < 100 && session.ForegroundShellCount == 0; i++) await Task.Delay(50);
        Assert.True(session.RequestBackground());
        var first = await turn;
        Assert.Equal("carrying on", first.Text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"turn waited {sw.Elapsed}");
        Assert.Equal(0, session.ForegroundShellCount);
        Assert.Single(runtime.BackgroundShells.Shells);
        var final = await session.ContinueWithBackgroundAsync(first, null, CancellationToken.None);
        Assert.Equal("it finished", final.Text);
        Assert.False(session.RequestBackground());
    }

    [Fact]
    public async Task Local_sessions_list_and_message_each_other()
    {
        LocalSessions.LiveDirOverride = Path.Combine(_dir, "live");
        try
        {
            var settings = ""","localMessaging":true""";
            await using var ra = RuntimeWith("""
                {"responses":[{"toolCalls":[{"name":"ListAgents","input":{}}]},{"match":"beta-session","toolCalls":[{"name":"SendMessage","input":{"to":"beta-session","message":"please rebase on main"}}]},{"text":"sent"}]}
                """, settings, "a.json");
            await using var rb = RuntimeWith("""{"responses":[]}""", settings, "b.json");
            var a = ra.CreateSession(persist: false);
            a.Title = "alpha-session";
            var b = rb.CreateSession(persist: false);
            b.Title = "beta-session";
            await a.FireSessionStartAsync("startup", CancellationToken.None);
            await b.FireSessionStartAsync("startup", CancellationToken.None);

            var turn = await a.RunTurnAsync("tell beta");
            Assert.Equal("sent", turn.Text);
            Assert.True(await b.WaitForInboxAsync(TimeSpan.FromSeconds(10), CancellationToken.None));
            var parts = b.DrainInbox();
            var text = Assert.IsType<TextPart>(Assert.Single(parts)).Text;
            Assert.Contains("please rebase on main", text);
            Assert.Contains("from=\"alpha-session\"", text);
            Assert.Contains("not the user", text);

            await b.DisposeAsync();
            Assert.DoesNotContain(LocalSessions.List(a.Id), s => s.Name == "beta-session");
        }
        finally { LocalSessions.LiveDirOverride = null; }
    }

    private AgentRuntime RuntimeWith(string script, string extra, string file)
    {
        var path = Path.Combine(_dir, file);
        File.WriteAllText(path, script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{J(path)}}}}},"autoCompact":false{{{extra}}}}""";
        return AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false, DangerouslySkipPermissions = true });
    }
}
