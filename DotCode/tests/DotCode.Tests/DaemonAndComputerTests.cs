using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.ComputerUse;
using DotCode.Engine.Daemon;
using DotCode.Engine.Tools.Builtin;

namespace DotCode.Tests;

/// <summary>v0.9: the persistent scheduler daemon (jobs, scheduling, health, service files, Scheduler tool) and
/// computer use (PNG encoding, key parsing, the DevTools client, permission targets).</summary>
public sealed class DaemonAndComputerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-daemon-" + Guid.NewGuid().ToString("n")[..8]);

    public DaemonAndComputerTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private DaemonJobStore Store => new(Path.Combine(_dir, "daemon"));

    private sealed class FakeRunner : IDaemonJobRunner
    {
        public readonly List<string> Ran = [];
        public int Exit;
        public Task<int> RunAsync(DaemonJob job, string logPath, CancellationToken ct)
        {
            lock (Ran) Ran.Add(job.Id);
            File.WriteAllText(logPath, $"ran {job.Text}\nboom line\n");
            return Task.FromResult(Exit);
        }
    }

    // ------------------------------------------------------------------ jobs and scheduling

    [Theory]
    [InlineData("30m", 30 * 60)]
    [InlineData("2h", 2 * 3600)]
    [InlineData("1d", 86400)]
    [InlineData("1 week", 7 * 86400)]
    public void Intervals_parse(string text, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), DaemonJobStore.ParseInterval(text));

    [Fact]
    public void Jobs_are_validated_and_numbered()
    {
        var store = Store;
        Assert.Throws<ArgumentException>(() => store.Add(new DaemonJob { Text = "x" }));                    // no schedule
        Assert.Throws<ArgumentException>(() => store.Add(new DaemonJob { Text = "x", Cron = "bad" }));
        Assert.Throws<ArgumentException>(() => store.Add(new DaemonJob { Text = "x", Every = "10s" }));      // < 1m
        Assert.Throws<ArgumentException>(() => store.Add(new DaemonJob { Text = " ", Every = "5m" }));
        var a = store.Add(new DaemonJob { Text = "one", Every = "5m", Name = "first" });
        var b = store.Add(new DaemonJob { Text = "two", Cron = "0 9 * * 1-5" });
        Assert.Equal(("job1", "job2"), (a.Id, b.Id));
        Assert.Throws<ArgumentException>(() => store.Add(new DaemonJob { Text = "dup", Every = "5m", Name = "FIRST" }));
        Assert.Equal("job1", store.Find("first")!.Id);
        Assert.True(store.SetEnabled("job2", false));
        Assert.Null(store.Find("job2")!.NextRun(null));
        Assert.True(store.Remove("first"));
        Assert.Single(store.LoadJobs());
    }

    [Fact]
    public void Next_run_for_interval_cron_and_one_time_jobs()
    {
        var created = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(created.AddMinutes(30), new DaemonJob { Every = "30m", Created = created }.NextRun(null));
        Assert.Equal(created.AddHours(2), new DaemonJob { Every = "30m", Created = created }.NextRun(created.AddMinutes(90)));
        var at = created.AddDays(1);
        Assert.Equal(at, new DaemonJob { At = at, Created = created }.NextRun(null));
        Assert.Null(new DaemonJob { At = at, Created = created }.NextRun(at));
        Assert.NotNull(new DaemonJob { Cron = "*/5 * * * *", Created = created }.NextRun(null));
    }

    [Fact]
    public void Cli_job_options_parse()
    {
        var job = DaemonCli.ParseJob(["--daily", "7:05", "--name", "brief", "--model", "fast", "--allowed-tools", "Read, Bash(git *)", "summarize", "git", "log"], _dir);
        Assert.Equal("5 7 * * *", job.Cron);
        Assert.Equal(("brief", "fast", "prompt", "summarize git log"), (job.Name, job.Model, job.Kind, job.Text));
        Assert.Equal(["Read", "Bash(git *)"], job.AllowedTools);
        Assert.Equal(_dir, job.Cwd);
        var cmd = DaemonCli.ParseJob(["--every", "1h", "--command", "echo", "hi"], _dir);
        Assert.Equal(("command", "echo hi", "1h"), (cmd.Kind, cmd.Text, cmd.Every));
        Assert.True(DaemonCli.ParseAt("+30m") > DateTimeOffset.Now.AddMinutes(29));
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 24, 8, 0, 0))), DaemonCli.ParseAt("2026-12-24 08:00"));
        Assert.Throws<ArgumentException>(() => DaemonCli.ParseAt("someday"));
    }

    [Fact]
    public async Task Host_runs_due_jobs_and_records_state()
    {
        var store = Store;
        var runner = new FakeRunner();
        var host = new DaemonHost(store, runner);
        var past = DateTimeOffset.Now.AddHours(-1);
        store.Add(new DaemonJob { Text = "due", Every = "30m", Created = past });
        store.Add(new DaemonJob { Text = "later", Every = "2h", Created = DateTimeOffset.Now });
        store.Add(new DaemonJob { Text = "off", Every = "1m", Created = past, Enabled = false });

        host.Tick(DateTimeOffset.Now);
        await host.DrainAsync();
        Assert.Equal(["job1"], runner.Ran);
        var state = store.LoadState()!;
        Assert.Equal((1, 0), (state.Jobs["job1"].Runs, state.Jobs["job1"].LastExitCode ?? -9));
        Assert.True(state.Jobs["job1"].NextRun > DateTimeOffset.Now);
        Assert.True(File.Exists(state.Jobs["job1"].LastLog));

        // A run-now request runs a job that isn't due; a failing exit code is recorded with the log's tail.
        runner.Exit = 3;
        store.RequestRun("job2");
        host.Tick(DateTimeOffset.Now);
        await host.DrainAsync();
        Assert.Equal(["job1", "job2"], runner.Ran);
        state = store.LoadState()!;
        Assert.Equal((3, 1), (state.Jobs["job2"].LastExitCode ?? -9, state.Jobs["job2"].Failures));
        Assert.Contains("boom line", state.Jobs["job2"].LastError, StringComparison.Ordinal);

        var jobs = store.LoadJobs();
        state.Pid = Environment.ProcessId;
        Assert.Equal("degraded", DaemonCli.Health(true, true, state, jobs, out var detail));
        Assert.Contains("job2", detail, StringComparison.Ordinal);
        Assert.Equal("stopped", DaemonCli.Health(true, false, null, jobs, out _));
        Assert.Equal("not-installed", DaemonCli.Health(false, false, null, jobs, out _));
        Assert.Equal("stale", DaemonCli.Health(true, false, new DaemonState { Pid = 999999 }, jobs, out _));
    }

    [Fact]
    public async Task Host_is_single_instance_and_stops_on_request()
    {
        var store = Store;
        var host = new DaemonHost(store, new FakeRunner()) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var run = Task.Run(() => host.RunAsync(CancellationToken.None));
        for (var i = 0; i < 100 && !DaemonHost.IsRunning(store.LoadState(), out _); i++) await Task.Delay(50);
        Assert.True(DaemonHost.IsRunning(store.LoadState(), out _));
        Assert.Equal(1, await new DaemonHost(store, new FakeRunner()).RunAsync(CancellationToken.None));   // lock held
        File.WriteAllText(store.StopFile, "");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(DaemonHost.IsRunning(store.LoadState(), out _));
    }

    [Fact]
    public async Task Command_jobs_run_through_the_shell()
    {
        var store = Store;
        var log = store.NewRunLog("job9", DateTimeOffset.Now);
        var exit = await new ProcessJobRunner().RunAsync(new DaemonJob { Id = "job9", Kind = "command", Text = "echo daemon-ok", Cwd = _dir }, log, CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.Contains("daemon-ok", File.ReadAllText(log), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_and_schedule_commands_work_in_an_isolated_config_dir()
    {
        var output = new StringWriter();
        Assert.Equal(0, await DaemonCli.RunAsync("schedule", ["add", "--every", "15m", "--name", "ping", "--command", "echo hi"], output, _dir, interactive: false, CancellationToken.None));
        Assert.Contains("Added job1 (ping)", output.ToString(), StringComparison.Ordinal);
        output = new StringWriter();
        Assert.Equal(0, await DaemonCli.RunAsync("daemon", ["status", "--json"], output, _dir, false, CancellationToken.None));
        using var doc = JsonDocument.Parse(output.ToString());
        Assert.False(doc.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal("ping", doc.RootElement.GetProperty("jobs")[0].GetProperty("name").GetString());
        output = new StringWriter();
        Assert.Equal(1, await DaemonCli.RunAsync("schedule", ["add", "--cron", "nope", "x"], output, _dir, false, CancellationToken.None));
        Assert.Contains("Invalid cron", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Service_files_describe_the_daemon()
    {
        var unit = DaemonService.SystemdUnit("/home/u/.local/bin/dotcode daemon run", "/usr/bin:/bin");
        Assert.Contains("ExecStart=/home/u/.local/bin/dotcode daemon run", unit, StringComparison.Ordinal);
        Assert.Contains("Restart=on-failure", unit, StringComparison.Ordinal);
        Assert.Contains("WantedBy=default.target", unit, StringComparison.Ordinal);
        var plist = DaemonService.LaunchAgentPlist("/usr/local/bin/dotcode", ["daemon", "run"], "/usr/bin", "/tmp/d&c.out");
        Assert.Contains("<string>com.gravicode.dotcode.daemon</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>daemon</string>", plist, StringComparison.Ordinal);
        Assert.Contains("/tmp/d&amp;c.out", plist, StringComparison.Ordinal);
        Assert.Equal("'it'\"'\"'s'", DaemonService.ShQuote("it's"));
        Assert.Contains("--config-dir", DaemonService.RunArgs());
    }

    [Fact]
    public void Scheduler_tool_maps_actions_to_commands()
    {
        static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;
        var args = SchedulerTool.BuildArgs(J("""{"action":"add","name":"brief","daily":"07:30","prompt":"summarize","allowed_tools":["Read","Bash(git *)"],"host":"me@box","port":2222}"""), _dir, out var group);
        Assert.Equal("schedule", group);
        Assert.Equal(["add", "--name", "brief", "--daily", "07:30", "--allowed-tools", "Read,Bash(git *)", "summarize", "--host", "me@box", "--port", "2222"], args);
        Assert.Equal(["uninstall", "--purge"], SchedulerTool.BuildArgs(J("""{"action":"uninstall","purge":true}"""), _dir, out _));
        args = SchedulerTool.BuildArgs(J("""{"action":"status"}"""), _dir, out group);
        Assert.Equal(("daemon", "status"), (group, args.Single()));
        args = SchedulerTool.BuildArgs(J("""{"action":"add","every":"1h","command":"echo hi"}"""), _dir, out _);
        Assert.Equal(["add", "--every", "1h", "--cwd", _dir, "--command", "echo hi"], args);

        var tool = new SchedulerTool();
        Assert.True(tool.IsReadOnly(J("""{"action":"status"}""")));
        Assert.False(tool.IsReadOnly(J("""{"action":"status","host":"me@box"}""")));
        Assert.False(tool.IsReadOnly(J("""{"action":"install"}""")));
    }

    // ------------------------------------------------------------------ computer use

    [Fact]
    public void Png_encoder_writes_valid_rgb()
    {
        // 2x2 BGRA: red, green / blue, white
        byte[] bgra = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255];
        var png = Png.EncodeBgra(bgra, 2, 2, 8);
        Assert.Equal((2, 2), Png.Size(png));
        // Inflate IDAT and undo the Up filter.
        var idatAt = Encoding.ASCII.GetString(png).IndexOf("IDAT", StringComparison.Ordinal);
        var len = (png[idatAt - 4] << 24) | (png[idatAt - 3] << 16) | (png[idatAt - 2] << 8) | png[idatAt - 1];
        using var z = new ZLibStream(new MemoryStream(png, idatAt + 4, len), CompressionMode.Decompress);
        var raw = new MemoryStream();
        z.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal(2 * (1 + 6), rows.Length);
        Assert.Equal([255, 0, 0, 0, 255, 0], rows[1..7]);
        var second = rows[8..14].Select((b, i) => (byte)(b + rows[1 + i])).ToArray();
        Assert.Equal([0, 0, 255, 255, 255, 255], second);
    }

    [Theory]
    [InlineData("ctrl+s", "ctrl", "s")]
    [InlineData("Control+Shift+T", "ctrl,shift", "t")]
    [InlineData("cmd+space", "cmd", "space")]
    [InlineData("Return", "", "enter")]
    [InlineData("alt+F4", "alt", "f4")]
    public void Key_combos_parse(string combo, string mods, string key)
    {
        var (m, k) = Desktop.ParseCombo(combo);
        Assert.Equal(mods, string.Join(',', m));
        Assert.Equal(key, k);
    }

    [Fact]
    public void Browser_permissions_follow_the_site()
    {
        static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;
        var tool = new BrowserTool();
        var target = tool.GetPermissionTarget(J("""{"action":"navigate","url":"https://app.example.com/login"}"""), null!);
        Assert.Equal((DotCode.Engine.Tools.PermissionKind.Web, "https://app.example.com/login"), (target.Kind, target.Value));
        Assert.Equal(DotCode.Engine.Tools.PermissionKind.Web, tool.GetPermissionTarget(J("""{"action":"click","ref":"3"}"""), null!).Kind);
        Assert.NotNull(tool.Validate(J("""{"action":"navigate","url":"file:///etc/passwd"}"""), null!));
        Assert.NotNull(tool.Validate(J("""{"action":"navigate","url":"javascript:alert(1)"}"""), null!));
        Assert.Null(tool.Validate(J("""{"action":"navigate","url":"example.com"}"""), null!));
        Assert.True(tool.IsReadOnly(J("""{"action":"snapshot"}""")));
        Assert.Equal(DotCode.Engine.Tools.PermissionKind.Other, new ComputerTool().GetPermissionTarget(J("""{"action":"screenshot"}"""), null!).Kind);
        Assert.Equal(("Enter", 13), BrowserScripts.KeyInfo("enter", false) is var k ? (k.Key, k.Vk) : default);
        Assert.Equal("\"a\\\"b\"", BrowserScripts.Literal("a\"b"));
    }

    [Fact]
    public async Task Cdp_session_matches_responses_and_events()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[8192];
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, r.Count));
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var method = doc.RootElement.GetProperty("method").GetString();
                // An event first, then the answer (out of order relative to other ids is fine).
                await ws.SendAsync(Encoding.UTF8.GetBytes("""{"method":"Page.loadEventFired","params":{"timestamp":1}}"""), WebSocketMessageType.Text, true, CancellationToken.None);
                var reply = method == "Fail.me"
                    ? $$$"""{"id":{{{id}}},"error":{"code":-32000,"message":"nope"}}"""
                    : $$$"""{"id":{{{id}}},"result":{"echo":"{{{method}}}","expr":{{{doc.RootElement.GetProperty("params").GetRawText()}}}}}""";
                await ws.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        });

        await using var cdp = await CdpSession.ConnectAsync($"ws://127.0.0.1:{port}/devtools/page/1", "1", CancellationToken.None);
        var events = new List<string>();
        cdp.Event += (m, _) => { lock (events) events.Add(m); };
        var result = await cdp.SendAsync("Runtime.evaluate", w => w.WriteString("expression", "1+1"), CancellationToken.None);
        Assert.Equal("Runtime.evaluate", result.GetProperty("echo").GetString());
        Assert.Equal("1+1", result.GetProperty("expr").GetProperty("expression").GetString());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => cdp.SendAsync("Fail.me", null, CancellationToken.None));
        Assert.Equal("nope", error.Message);
        lock (events) Assert.Contains("Page.loadEventFired", events);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task Computer_use_tools_can_be_turned_off()
    {
        await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", SettingsJson = """{"computerUse":{"enabled":false}}""", NoMcp = true, PersistSession = false });
        var session = runtime.CreateSession();
        Assert.DoesNotContain(session.GetTools(), t => t.Name is "Browser" or "Computer");
        await using var on = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
        Assert.Contains(on.CreateSession().GetTools(), t => t.Name == "Computer");
        Assert.Contains(on.CreateSession().GetTools(), t => t.Name == "Scheduler");

        await using var noBrowser = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", SettingsJson = """{"computerUse":{"browser":{"enabled":false}}}""", NoMcp = true, PersistSession = false });
        var tools = noBrowser.CreateSession().GetTools().Select(t => t.Name).ToList();
        Assert.DoesNotContain("Browser", tools);
        Assert.Contains("Computer", tools);
        await using var noDesktop = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", SettingsJson = """{"computerUse":{"desktop":false}}""", NoMcp = true, PersistSession = false });
        tools = noDesktop.CreateSession().GetTools().Select(t => t.Name).ToList();
        Assert.Contains("Browser", tools);
        Assert.DoesNotContain("Computer", tools);
    }
}
