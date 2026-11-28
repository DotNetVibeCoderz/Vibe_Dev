using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Tests;

/// <summary>Unattended retry: non-interactive runs keep waiting through rate limits after the normal retries.</summary>
[Collection("RetryDelayScale")]
public sealed class UnattendedRetryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-retry-" + Guid.NewGuid().ToString("n")[..8]);
    private readonly double _scale = AgentSession.RetryDelayScale;

    public UnattendedRetryTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
        AgentSession.RetryDelayScale = 0.0005;
    }

    public void Dispose()
    {
        AgentSession.RetryDelayScale = _scale;
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private AgentRuntime Runtime(int errors, string extra = "", bool interactive = false)
    {
        var err = """{"error":{"code":"rate_limit","message":"429 slow down","retryable":true,"retryAfterSeconds":120}}""";
        var script = "{\"responses\":[" + string.Join(",", Enumerable.Repeat(err, errors)) + ",{\"text\":\"finally through\"}]}";
        var path = Path.Combine(_dir, "script.json");
        File.WriteAllText(path, script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{JsonSerializer.Serialize(path, TestJson.Default.String)}}}}},"autoCompact":false{{{extra}}}}""";
        return AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false, Interactive = interactive });
    }

    [Fact]
    public async Task Non_interactive_runs_wait_through_rate_limits_beyond_the_normal_retries()
    {
        await using var runtime = Runtime(errors: 12);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        var retries = new List<RetryEvent>();
        session.Sink = new DelegateEventSink(e => { if (e is RetryEvent r) lock (retries) retries.Add(r); });
        var result = await session.RunTurnAsync("go");
        Assert.False(result.IsError, result.Error);
        Assert.Equal("finally through", result.Text);
        Assert.Equal(12, retries.Count);
        Assert.Contains(retries, r => r.Reason.Contains("unattended retry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_wait_budget_is_bounded()
    {
        // 120 s Retry-After is clamped to 300 s max per wait; a 5-minute budget allows ~2-3 unattended waits.
        await using var runtime = Runtime(errors: 20, extra: ""","unattendedRetryMaxMinutes":5""");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        var result = await session.RunTurnAsync("go");
        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Interactive_sessions_and_the_setting_turn_it_off()
    {
        await using var tui = Runtime(errors: 12, interactive: true);
        var s1 = tui.CreateSession(persist: false);
        s1.Title = "fixed";
        Assert.False(s1.UnattendedRetryEnabled);
        Assert.True((await s1.RunTurnAsync("go")).IsError);

        await using var off = Runtime(errors: 12, extra: ""","unattendedRetry":false""");
        var s2 = off.CreateSession(persist: false);
        Assert.False(s2.UnattendedRetryEnabled);
    }
}
