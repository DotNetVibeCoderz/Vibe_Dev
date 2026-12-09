using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DotCode.Engine.Daemon;

/// <summary><c>dotcode daemon …</c> and <c>dotcode schedule …</c>, shared by the CLI and the Scheduler tool.
/// With <c>--host user@host</c> the same command runs on that machine over SSH.</summary>
public static class DaemonCli
{
    public const string DaemonUsage = """
        dotcode daemon status [--json]          installed? running? healthy? jobs and last runs
        dotcode daemon install | uninstall      register/unregister the background service (starts at login)
        dotcode daemon start | stop | restart
        dotcode daemon logs [--tail N]          the daemon's own log
        dotcode daemon run                      run in the foreground (what the service runs)
          --host user@host [--port N] [-i key] [--install-cli]   do it on another machine over SSH
        """;

    public const string ScheduleUsage = """
        dotcode schedule add (--cron "0 9 * * 1-5" | --every 30m | --daily 07:30 | --at "2026-12-24 08:00")
                             [--name n] [--cwd dir] [--model m] [--permission-mode m] [--allowed-tools "Read,Bash(git *)"]
                             [--timeout minutes] [--command] "<prompt or shell command>"
        dotcode schedule list [--json] | remove <id> | enable <id> | disable <id> | run <id> | logs <id> [--tail N]
          --host user@host [--port N] [-i key]   manage jobs on another machine over SSH
        """;

    public static async Task<int> RunAsync(string group, List<string> args, TextWriter output, string cwd, bool interactive, CancellationToken ct)
    {
        // Remote: strip the SSH options and forward the rest.
        string? host = null, identity = null;
        int? port = null;
        var installCli = false;
        var rest = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--host" when i + 1 < args.Count: host = args[++i]; break;
                case "--port" when i + 1 < args.Count: port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "-i" or "--identity" when i + 1 < args.Count: identity = args[++i]; break;
                case "--install-cli": installCli = true; break;
                default: rest.Add(args[i]); break;
            }
        }
        if (host is not null) return Remote(group, rest, host, port, identity, installCli, interactive, output);

        try
        {
            return group == "schedule" ? Schedule(rest, output, cwd) : await Daemon(rest, output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or FormatException)
        {
            await output.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static int Remote(string group, List<string> rest, string host, int? port, string? identity, bool installCli, bool interactive, TextWriter output)
    {
        var remote = new DaemonRemote(host, port, identity, interactive);
        try
        {
            if (!remote.HasDotcode(out var version))
            {
                if (!installCli)
                {
                    output.WriteLine($"DotCode is not installed on {host} (or not on its PATH). Add --install-cli to install it there, or install it manually:");
                    output.WriteLine($"  curl -fsSL {DaemonRemote.InstallSh} | sh");
                    return 1;
                }
                output.WriteLine($"Installing DotCode on {host}…");
                var install = remote.InstallCli();
                output.WriteLine(install.Output.TrimEnd());
                if (install.Exit != 0 || !remote.HasDotcode(out version)) { output.WriteLine($"Install on {host} failed."); return 1; }
            }
            output.WriteLine($"[{host}] {version}");
            var r = remote.Dotcode(new[] { group }.Concat(rest));
            output.Write(r.Output);
            if (!r.Output.EndsWith('\n')) output.WriteLine();
            return r.Exit;
        }
        catch (InvalidOperationException ex)
        {
            output.WriteLine(ex.Message);
            return 255;
        }
    }

    private static async Task<int> Daemon(List<string> a, TextWriter output, CancellationToken ct)
    {
        var sub = a.FirstOrDefault() ?? "status";
        switch (sub)
        {
            case "run":
            {
                var at = a.IndexOf("--config-dir");
                if (at >= 0 && at + 1 < a.Count) Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", a[at + 1]);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
                return await new DaemonHost(DaemonJobStore.Default, new ProcessJobRunner()).RunAsync(cts.Token).ConfigureAwait(false);
            }
            case "install":
                foreach (var line in DaemonService.Install()) output.WriteLine(line);
                output.WriteLine();
                WriteStatus(output, json: false);
                return 0;
            case "uninstall":
                foreach (var line in DaemonService.Uninstall(purge: a.Contains("--purge"))) output.WriteLine(line);
                return 0;
            case "start":
                foreach (var line in DaemonService.Start()) output.WriteLine(line);
                return DaemonHost.IsRunning(DaemonJobStore.Default.LoadState(), out _) ? 0 : 1;
            case "stop":
                foreach (var line in DaemonService.Stop()) output.WriteLine(line);
                return 0;
            case "restart":
                foreach (var line in DaemonService.Stop().Concat(DaemonService.Start())) output.WriteLine(line);
                return DaemonHost.IsRunning(DaemonJobStore.Default.LoadState(), out _) ? 0 : 1;
            case "status":
                return WriteStatus(output, a.Contains("--json"));
            case "logs":
            {
                var store = DaemonJobStore.Default;
                if (!File.Exists(store.LogFile)) { output.WriteLine("No daemon log yet."); return 0; }
                foreach (var line in Tail(store.LogFile, TailCount(a, 40))) output.WriteLine(line);
                return 0;
            }
            case "help" or "--help" or "-h":
                output.WriteLine(DaemonUsage);
                return 0;
            default:
                output.WriteLine($"Unknown daemon command '{sub}'.\n{DaemonUsage}");
                return 2;
        }
    }

    private static int Schedule(List<string> a, TextWriter output, string cwd)
    {
        var store = DaemonJobStore.Default;
        var sub = a.FirstOrDefault() ?? "list";
        string Arg(string what) => a.Count > 1 ? a[1] : throw new ArgumentException($"usage: dotcode schedule {sub} <{what}>");
        switch (sub)
        {
            case "add" or "create":
            {
                var job = ParseJob(a.Skip(1).ToList(), cwd);
                job = store.Add(job);
                var next = job.NextRun(null);
                output.WriteLine($"Added {job.Label}: {job.ScheduleText}{(next is { } n ? $", next run {n.ToLocalTime():yyyy-MM-dd HH:mm}" : "")}");
                if (!DaemonHost.IsRunning(store.LoadState(), out _))
                    output.WriteLine(DaemonService.Query().Installed
                        ? "Note: the daemon is installed but not running — start it with: dotcode daemon start"
                        : "Note: the daemon is not installed yet — jobs run only while it runs. Install it with: dotcode daemon install");
                return 0;
            }
            case "list" or "ls":
                return a.Contains("--json") ? WriteStatus(output, json: true) : WriteJobs(output, store, store.LoadState());
            case "remove" or "rm" or "delete":
                output.WriteLine(store.Remove(Arg("id")) ? $"Removed {a[1]}" : $"No job {a[1]}");
                return 0;
            case "enable" or "disable":
                output.WriteLine(store.SetEnabled(Arg("id"), sub == "enable") ? $"{(sub == "enable" ? "Enabled" : "Disabled")} {a[1]}" : $"No job {a[1]}");
                return 0;
            case "run":
            {
                var job = store.Find(Arg("id")) ?? throw new ArgumentException($"No job {a[1]}");
                if (DaemonHost.IsRunning(store.LoadState(), out _))
                {
                    store.RequestRun(job.Id);
                    output.WriteLine($"Asked the daemon to run {job.Label} now. See: dotcode schedule logs {job.Id}");
                    return 0;
                }
                output.WriteLine($"The daemon is not running; running {job.Label} here…");
                var log = store.NewRunLog(job.Id, DateTimeOffset.Now);
                var exit = new ProcessJobRunner().RunAsync(job, log, CancellationToken.None).GetAwaiter().GetResult();
                foreach (var line in Tail(log, 40)) output.WriteLine(line);
                return exit;
            }
            case "logs" or "log":
            {
                var job = store.Find(Arg("id")) ?? throw new ArgumentException($"No job {a[1]}");
                if (store.LatestLog(job.Id) is not { } log) { output.WriteLine($"{job.Label} has not run yet."); return 0; }
                output.WriteLine($"== {log}");
                foreach (var line in Tail(log, TailCount(a, 60))) output.WriteLine(line);
                return 0;
            }
            case "help" or "--help" or "-h":
                output.WriteLine(ScheduleUsage);
                return 0;
            default:
                output.WriteLine($"Unknown schedule command '{sub}'.\n{ScheduleUsage}");
                return 2;
        }
    }

    public static DaemonJob ParseJob(List<string> a, string cwd)
    {
        var job = new DaemonJob { Cwd = cwd };
        var text = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            string Next() => i + 1 < a.Count ? a[++i] : throw new ArgumentException($"{a[i]} needs a value");
            switch (a[i])
            {
                case "--cron": job.Cron = Next(); break;
                case "--every": job.Every = Next(); break;
                case "--daily":
                {
                    var t = Next();
                    if (!TimeOnly.TryParseExact(t, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) throw new ArgumentException($"--daily expects HH:MM, got '{t}'");
                    job.Cron = $"{time.Minute} {time.Hour} * * *";
                    break;
                }
                case "--at": job.At = ParseAt(Next()); break;
                case "--name": job.Name = Next(); break;
                case "--cwd": job.Cwd = Path.GetFullPath(DotCodePaths.ExpandHome(Next()), cwd); break;
                case "--model" or "-m": job.Model = Next(); break;
                case "--permission-mode": job.PermissionMode = Next(); break;
                case "--allowed-tools" or "--allowedTools": job.AllowedTools = [.. Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]; break;
                case "--timeout": job.TimeoutMinutes = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--command": job.Kind = "command"; break;
                case "--prompt": job.Kind = "prompt"; break;
                case "--disabled": job.Enabled = false; break;
                default: text.Add(a[i]); break;
            }
        }
        job.Text = string.Join(' ', text).Trim();
        return job;
    }

    /// <summary>"2026-12-24 08:00", "08:00" (next occurrence), "+30m".</summary>
    public static DateTimeOffset ParseAt(string text)
    {
        text = text.Trim();
        if (text.StartsWith('+') && DaemonJobStore.ParseInterval(text[1..]) is { } delta) return DateTimeOffset.Now + delta;
        if (TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var today = DateTime.Today.Add(time.ToTimeSpan());
            return new DateTimeOffset(today > DateTime.Now ? today : today.AddDays(1));
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)) return at;
        throw new ArgumentException($"--at expects \"yyyy-MM-dd HH:mm\", \"HH:mm\" or \"+30m\", got '{text}'");
    }

    // ---------------------------------------------------------------- status

    public static string Health(bool installed, bool running, DaemonState? state, List<DaemonJob> jobs, out string detail)
    {
        detail = "";
        if (!running)
        {
            if (state is { Pid: > 0 }) { detail = "the daemon stopped unexpectedly (state says running but the process is gone or silent)"; return "stale"; }
            detail = installed ? "installed but not running" : "not installed";
            return installed ? "stopped" : "not-installed";
        }
        var failing = jobs.Where(j => j.Enabled && state!.Jobs.TryGetValue(j.Id, out var s) && s.LastExitCode is { } e && e != 0).ToList();
        if (failing.Count > 0) { detail = $"{failing.Count} job(s) failed on their last run: {string.Join(", ", failing.Select(j => j.Label))}"; return "degraded"; }
        if (!installed) { detail = "running, but not registered to start at login (dotcode daemon install)"; return "healthy"; }
        return "healthy";
    }

    public static int WriteStatus(TextWriter output, bool json)
    {
        var store = DaemonJobStore.Default;
        var query = DaemonService.Query();
        var state = store.LoadState();
        var running = DaemonHost.IsRunning(state, out var reason);
        List<DaemonJob> jobs;
        try { jobs = store.LoadJobs(); }
        catch (InvalidOperationException) { jobs = []; }
        var health = Health(query.Installed, running, state, jobs, out var detail);

        if (json)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("host", Environment.MachineName);
                w.WriteBoolean("installed", query.Installed);
                w.WriteString("manager", query.Manager);
                if (query.ManagerState is { } ms2) w.WriteString("managerState", ms2);
                if (query.Location is { } loc) w.WriteString("location", loc);
                w.WriteBoolean("running", running);
                if (!running && reason.Length > 0) w.WriteString("reason", reason);
                if (running) { w.WriteNumber("pid", state!.Pid); w.WriteString("version", state.Version); w.WriteString("startedAt", state.StartedAt); w.WriteString("heartbeat", state.Heartbeat); }
                w.WriteString("health", health);
                if (detail.Length > 0) w.WriteString("detail", detail);
                w.WriteString("dir", store.Dir);
                w.WriteStartArray("jobs");
                foreach (var j in jobs)
                {
                    var s = state?.Jobs.GetValueOrDefault(j.Id);
                    w.WriteStartObject();
                    w.WriteString("id", j.Id);
                    if (j.Name is { } n) w.WriteString("name", n);
                    w.WriteString("kind", j.Kind);
                    w.WriteString("schedule", j.ScheduleText);
                    w.WriteString("text", j.Text);
                    w.WriteBoolean("enabled", j.Enabled);
                    if (j.NextRun(s?.LastRun) is { } next) w.WriteString("nextRun", next);
                    if (s?.LastRun is { } last) w.WriteString("lastRun", last);
                    if (s?.LastExitCode is { } exit) w.WriteNumber("lastExitCode", exit);
                    if (s?.LastError is { } err) w.WriteString("lastError", err);
                    if (s?.LastLog is { } lg) w.WriteString("lastLog", lg);
                    w.WriteNumber("runs", s?.Runs ?? 0);
                    w.WriteNumber("failures", s?.Failures ?? 0);
                    w.WriteBoolean("running", s?.Running == true && running);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            output.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
            return 0;
        }

        output.WriteLine($"DotCode daemon on {Environment.MachineName}");
        output.WriteLine($"  Installed: {(query.Installed ? $"yes — {query.Manager}{(query.ManagerState is { } st ? $", {st}" : "")}" : "no (dotcode daemon install)")}");
        if (running)
        {
            var up = DateTimeOffset.UtcNow - state!.StartedAt;
            output.WriteLine($"  Running:   yes — pid {state.Pid}, up {Duration(up)}, heartbeat {Duration(DateTimeOffset.UtcNow - state.Heartbeat)} ago, DotCode {state.Version}");
        }
        else output.WriteLine($"  Running:   no{(reason is "no state" ? "" : $" ({reason})")}");
        output.WriteLine($"  Health:    {health}{(detail.Length > 0 ? $" — {detail}" : "")}");
        WriteJobs(output, store, state, indent: "  ");
        output.WriteLine($"  Files:     {store.Dir}");
        return 0;
    }

    private static int WriteJobs(TextWriter output, DaemonJobStore store, DaemonState? state, string indent = "")
    {
        var jobs = store.LoadJobs();
        output.WriteLine($"{indent}Jobs:      {(jobs.Count == 0 ? "none (dotcode schedule add …)" : $"{jobs.Count} ({jobs.Count(j => j.Enabled)} enabled)")}");
        foreach (var j in jobs)
        {
            var s = state?.Jobs.GetValueOrDefault(j.Id);
            var sb = new StringBuilder($"{indent}  {j.Label,-18} {j.ScheduleText}");
            if (!j.Enabled) sb.Append(" · disabled");
            else if (j.NextRun(s?.LastRun) is { } next) sb.Append(" · next ").Append(next.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
            if (s?.Running == true) sb.Append(" · running now");
            else if (s?.LastRun is { } last)
                sb.Append(" · last ").Append(last.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
                  .Append(s.LastExitCode == 0 ? " ok" : $" exit {s.LastExitCode}").Append($" ({s.LastDurationMs / 1000.0:0.0}s)");
            if (s is { Failures: > 0 }) sb.Append($" · {s.Failures}/{s.Runs} failed");
            output.WriteLine(sb.ToString());
            output.WriteLine($"{indent}    {(j.Kind == "command" ? "$ " : "> ")}{Util.TextUtil.FirstLine(j.Text, 100)}");
            if (s?.LastExitCode is { } e && e != 0 && s.LastError is { } err) output.WriteLine($"{indent}    error: {err}");
        }
        return 0;
    }

    private static string Duration(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m" : $"{Math.Max(0, (int)t.TotalSeconds)}s";

    private static int TailCount(List<string> a, int fallback)
    {
        var i = a.IndexOf("--tail");
        return i >= 0 && i + 1 < a.Count && int.TryParse(a[i + 1], CultureInfo.InvariantCulture, out var n) ? n : fallback;
    }

    private static IEnumerable<string> Tail(string path, int n)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        var lines = new Queue<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Enqueue(line);
            if (lines.Count > n) lines.Dequeue();
        }
        return lines;
    }
}
