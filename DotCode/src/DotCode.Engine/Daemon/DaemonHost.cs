using System.Diagnostics;
using System.Globalization;

namespace DotCode.Engine.Daemon;

/// <summary>How to start this DotCode build again (the daemon service and prompt jobs run it).</summary>
public static class SelfLaunch
{
    /// <summary>Executable plus leading arguments: the native binary, or <c>dotnet dotcode.dll</c>. Override with
    /// <c>DOTCODE_EXE</c> (a path to dotcode or dotcode.dll).</summary>
    public static (string FileName, List<string> Prefix) Command()
    {
        if (Environment.GetEnvironmentVariable("DOTCODE_EXE") is { Length: > 0 } exe)
            return exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? (DotnetHost(), [exe]) : (exe, []);
        var path = Environment.ProcessPath ?? "dotcode";
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase))
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "dotcode.dll");
            return (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? path : DotnetHost(), [dll]);
        }
        return (path, []);
    }

    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h ? h : OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>The full command as one string (for unit files and registry values).</summary>
    public static string CommandLine(params string[] args)
    {
        var (file, prefix) = Command();
        return string.Join(' ', new[] { file }.Concat(prefix).Concat(args).Select(Quote));
    }

    public static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '\\' or ':' or '=' or '@' or '+' or ',') ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";
}

/// <summary>Runs one job to completion, writing its output to a log file; returns the exit code.</summary>
public interface IDaemonJobRunner
{
    Task<int> RunAsync(DaemonJob job, string logPath, CancellationToken ct);
}

/// <summary>Prompt jobs run as a headless <c>dotcode -p</c> child; command jobs through the system shell.</summary>
public sealed class ProcessJobRunner : IDaemonJobRunner
{
    public async Task<int> RunAsync(DaemonJob job, string logPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = job.Cwd is { Length: > 0 } cwd && Directory.Exists(cwd) ? cwd : DotCodePaths.Home,
        };
        if (job.Kind == "command")
        {
            if (OperatingSystem.IsWindows())
            {
                psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                psi.Arguments = "/d /s /c \"" + job.Text + "\"";
            }
            else
            {
                psi.FileName = "/bin/sh";
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(job.Text);
            }
        }
        else
        {
            var (file, prefix) = SelfLaunch.Command();
            psi.FileName = file;
            foreach (var a in prefix) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(job.Text);
            if (job.Model is { Length: > 0 } model) { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model); }
            if (job.PermissionMode is { Length: > 0 } mode) { psi.ArgumentList.Add("--permission-mode"); psi.ArgumentList.Add(mode); }
            if (job.AllowedTools is { Count: > 0 } tools) { psi.ArgumentList.Add("--allowedTools"); psi.ArgumentList.Add(string.Join(',', tools)); }
        }
        psi.Environment["DOTCODE_DAEMON_JOB"] = job.Id;

        await using var log = new StreamWriter(logPath, append: false) { AutoFlush = true };
        await log.WriteLineAsync($"# {job.Label} · {job.Kind} · started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}").ConfigureAwait(false);
        await log.WriteLineAsync($"# {(job.Kind == "command" ? "$ " : "> ")}{job.Text}").ConfigureAwait(false);
        using var process = new Process { StartInfo = psi };
        var gate = new Lock();
        void Write(string? line) { if (line is not null) lock (gate) log.WriteLine(line); }
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(job.TimeoutMinutes is > 0 ? job.TimeoutMinutes.Value : 60));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            Write(ct.IsCancellationRequested ? "# stopped (daemon shutting down)" : $"# timed out after {job.TimeoutMinutes ?? 60} min");
            return 124;
        }
        process.WaitForExit();   // drain output
        Write($"# exit {process.ExitCode} at {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        return process.ExitCode;
    }
}

/// <summary>The scheduler daemon: a single instance (lock file) that checks jobs every few seconds, runs due ones
/// (at most <see cref="MaxConcurrent"/> at a time) and writes a heartbeat to state.json.</summary>
public sealed class DaemonHost(DaemonJobStore store, IDaemonJobRunner runner)
{
    public const int MaxConcurrent = 3;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, Task> _running = [];
    private DaemonState _state = new();

    public static bool IsRunning(DaemonState? state, out string reason)
    {
        reason = "";
        if (state is null || state.Pid == 0) { reason = "no state"; return false; }
        if (!ProcessAlive(state.Pid)) { reason = $"process {state.Pid} is gone"; return false; }
        if (DateTimeOffset.UtcNow - state.Heartbeat > TimeSpan.FromMinutes(2)) { reason = $"no heartbeat since {state.Heartbeat.ToLocalTime():HH:mm:ss}"; return false; }
        return true;
    }

    public static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(store.Dir);
            var info = new FileInfo(store.LogFile);
            if (info.Exists && info.Length > 1_000_000) File.Move(store.LogFile, store.LogFile + ".1", overwrite: true);
            File.AppendAllText(store.LogFile, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    /// <summary>Runs until <paramref name="ct"/> is cancelled or a stop is requested. Returns 1 when another
    /// instance holds the lock.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(store.Dir);
        FileStream lockStream;
        try { lockStream = new FileStream(store.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Log("another daemon instance is running; exiting");
            return 1;
        }
        await using var _ = lockStream;
        try { File.Delete(store.StopFile); } catch (IOException) { }

        _state = store.LoadState() ?? new DaemonState();
        _state.Pid = Environment.ProcessId;
        _state.Version = AppInfo.Version;
        _state.Host = Environment.MachineName;
        _state.StartedAt = DateTimeOffset.UtcNow;
        foreach (var js in _state.Jobs.Values) js.Running = false;
        Log($"daemon started (pid {_state.Pid}, DotCode {_state.Version})");

        try
        {
            while (!ct.IsCancellationRequested && !File.Exists(store.StopFile))
            {
                Tick(DateTimeOffset.UtcNow, ct);
                try { await Task.Delay(PollInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            Log(File.Exists(store.StopFile) ? "stop requested" : "shutting down");
            Task[] pending;
            lock (_running) pending = [.. _running.Values];
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            _state.Pid = 0;
            _state.Heartbeat = DateTimeOffset.UtcNow;
            lock (_state) store.SaveState(_state);
            try { File.Delete(store.StopFile); } catch (IOException) { }
        }
        return 0;
    }

    /// <summary>One scheduling pass: starts due jobs and requested runs, refreshes next-run times, writes the heartbeat.</summary>
    public void Tick(DateTimeOffset now, CancellationToken ct = default)
    {
        List<DaemonJob> jobs;
        try { jobs = store.LoadJobs(); }
        catch (InvalidOperationException ex) { Log(ex.Message); jobs = []; }
        var requested = store.TakeRequests();

        lock (_state)
        {
            foreach (var id in _state.Jobs.Keys.Where(id => jobs.All(j => j.Id != id)).ToList()) _state.Jobs.Remove(id);
            foreach (var job in jobs)
            {
                var js = _state.Jobs.TryGetValue(job.Id, out var existing) ? existing : _state.Jobs[job.Id] = new DaemonJobState();
                js.NextRun = job.NextRun(js.LastRun);
                var due = requested.Contains(job.Id) || js.NextRun is { } next && next <= now;
                if (!due) continue;
                lock (_running)
                {
                    if (_running.ContainsKey(job.Id) || _running.Count >= MaxConcurrent) continue;
                    js.Running = true;
                    js.LastRun = now;
                    _running[job.Id] = RunJobAsync(job, js, now, ct);
                }
            }
            _state.Heartbeat = now;
            store.SaveState(_state);
        }
    }

    private async Task RunJobAsync(DaemonJob job, DaemonJobState js, DateTimeOffset started, CancellationToken ct)
    {
        await Task.Yield();
        var log = store.NewRunLog(job.Id, started);
        Log($"run {job.Label}: {job.Kind} → {log}");
        var sw = Stopwatch.StartNew();
        int exit;
        string? error = null;
        try { exit = await runner.RunAsync(job, log, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            exit = -1;
            error = ex.Message;
        }
        lock (_state)
        {
            js.Running = false;
            js.LastExitCode = exit;
            js.LastDurationMs = sw.ElapsedMilliseconds;
            js.LastLog = log;
            js.LastError = error ?? (exit == 0 ? null : LastLines(log, 3));
            js.Runs++;
            if (exit != 0) js.Failures++;
            js.NextRun = job.NextRun(js.LastRun);
            try { store.SaveState(_state); } catch (IOException) { }
        }
        lock (_running) _running.Remove(job.Id);
        Log($"done {job.Label}: exit {exit} in {sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s{(error is null ? "" : " — " + error)}");
    }

    /// <summary>Waits for running jobs (tests).</summary>
    public async Task DrainAsync()
    {
        Task[] pending;
        lock (_running) pending = [.. _running.Values];
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private static string? LastLines(string path, int n)
    {
        try
        {
            var lines = File.ReadAllLines(path).Where(l => l.Length > 0 && !l.StartsWith("# exit", StringComparison.Ordinal)).TakeLast(n);
            return Util.TextUtil.FirstLine(string.Join(" | ", lines), 300);
        }
        catch (IOException) { return null; }
    }
}
