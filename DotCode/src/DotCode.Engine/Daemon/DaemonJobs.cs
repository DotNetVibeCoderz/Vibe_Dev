using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DotCode.Engine.Background;

namespace DotCode.Engine.Daemon;

/// <summary>A job run by the scheduler daemon: a prompt (run headless as <c>dotcode -p</c>) or a shell command,
/// on a cron schedule, a fixed interval or once at a given time. Jobs live in <c>~/.dotcode/daemon/jobs.json</c>
/// and run whether or not any DotCode session is open.</summary>
public sealed class DaemonJob
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>prompt | command</summary>
    public string Kind { get; set; } = "prompt";
    /// <summary>The prompt or the shell command.</summary>
    public string Text { get; set; } = "";
    /// <summary>5-field cron expression (local time).</summary>
    public string? Cron { get; set; }
    /// <summary>Interval such as "30m", "2h", "1d".</summary>
    public string? Every { get; set; }
    /// <summary>One-time run.</summary>
    public DateTimeOffset? At { get; set; }
    public string? Cwd { get; set; }
    public string? Model { get; set; }
    public string? PermissionMode { get; set; }
    public List<string>? AllowedTools { get; set; }
    public int? TimeoutMinutes { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset Created { get; set; }

    [JsonIgnore] public string Label => Name is { Length: > 0 } n ? $"{Id} ({n})" : Id;

    public string ScheduleText => Cron is { } c ? $"cron {c}" : Every is { } e ? $"every {e}" : At is { } at ? $"at {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "manual";

    /// <summary>Next run after the last one (or after creation), or null when it won't run again.</summary>
    public DateTimeOffset? NextRun(DateTimeOffset? lastRun)
    {
        if (!Enabled) return null;
        if (Cron is { } c && CronExpression.TryParse(c, out var cron, out _))
            return cron!.Next(lastRun ?? Created);   // a run missed while the daemon was down is due at once (one catch-up run)
        if (Every is { } e && DaemonJobStore.ParseInterval(e) is { } every) return (lastRun ?? Created) + every;
        if (At is { } at) return lastRun is null ? at : null;
        return null;
    }
}

public sealed class DaemonJobFile
{
    public List<DaemonJob> Jobs { get; set; } = [];
}

public sealed class DaemonJobState
{
    public DateTimeOffset? LastRun { get; set; }
    public int? LastExitCode { get; set; }
    public long LastDurationMs { get; set; }
    public string? LastLog { get; set; }
    public string? LastError { get; set; }
    public int Runs { get; set; }
    public int Failures { get; set; }
    public DateTimeOffset? NextRun { get; set; }
    public bool Running { get; set; }
}

/// <summary>Written by the running daemon every few seconds (heartbeat) and read by <c>daemon status</c>.</summary>
public sealed class DaemonState
{
    public int Pid { get; set; }
    public string Version { get; set; } = "";
    public string Host { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset Heartbeat { get; set; }
    public Dictionary<string, DaemonJobState> Jobs { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(DaemonJobFile))]
[JsonSerializable(typeof(DaemonState))]
public sealed partial class DaemonJsonContext : JsonSerializerContext;

/// <summary>Reads and writes the daemon's files under <see cref="Dir"/>.</summary>
public sealed partial class DaemonJobStore(string dir)
{
    public string Dir { get; } = dir;
    public string JobsFile => Path.Combine(Dir, "jobs.json");
    public string StateFile => Path.Combine(Dir, "state.json");
    public string LockFile => Path.Combine(Dir, "daemon.lock");
    public string StopFile => Path.Combine(Dir, "stop");
    public string LogFile => Path.Combine(Dir, "daemon.log");
    public string RunsDir => Path.Combine(Dir, "runs");
    /// <summary>"run now" requests: one empty file per job id.</summary>
    public string RequestsDir => Path.Combine(Dir, "requests");

    public static DaemonJobStore Default => new(DotCodePaths.DaemonDir);

    public List<DaemonJob> LoadJobs()
    {
        try
        {
            if (!File.Exists(JobsFile)) return [];
            return JsonSerializer.Deserialize(File.ReadAllText(JobsFile), DaemonJsonContext.Default.DaemonJobFile)?.Jobs ?? [];
        }
        catch (JsonException ex) { throw new InvalidOperationException($"{JobsFile} is not valid JSON: {ex.Message}"); }
    }

    public void SaveJobs(List<DaemonJob> jobs)
    {
        Directory.CreateDirectory(Dir);
        var tmp = JobsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new DaemonJobFile { Jobs = jobs }, DaemonJsonContext.Default.DaemonJobFile));
        File.Move(tmp, JobsFile, overwrite: true);
    }

    public DaemonState? LoadState()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize(File.ReadAllText(StateFile), DaemonJsonContext.Default.DaemonState) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    public void SaveState(DaemonState state)
    {
        Directory.CreateDirectory(Dir);
        var tmp = StateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, DaemonJsonContext.Default.DaemonState));
        File.Move(tmp, StateFile, overwrite: true);
    }

    public DaemonJob Add(DaemonJob job)
    {
        var jobs = LoadJobs();
        if (job.Cron is { } c && !CronExpression.TryParse(c, out _, out var error)) throw new ArgumentException($"Invalid cron expression: {error}");
        if (job.Every is { } e && ParseInterval(e) is not { } every) throw new ArgumentException($"Invalid interval '{e}' (use e.g. 15m, 2h, 1d)");
        if (job.Every is { } e2 && ParseInterval(e2) < TimeSpan.FromMinutes(1)) throw new ArgumentException("The shortest interval is 1m");
        if (job.Cron is null && job.Every is null && job.At is null) throw new ArgumentException("Give a schedule: --cron, --every, --daily or --at");
        if (job.Text.Trim().Length == 0) throw new ArgumentException(job.Kind == "command" ? "The command is empty" : "The prompt is empty");
        if (job.Name is { } n && jobs.Any(j => string.Equals(j.Name, n, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"A job named '{n}' already exists");
        var next = 1;
        while (jobs.Any(j => j.Id == $"job{next}")) next++;
        job.Id = $"job{next}";
        if (job.Created == default) job.Created = DateTimeOffset.Now;
        jobs.Add(job);
        SaveJobs(jobs);
        return job;
    }

    public DaemonJob? Find(string idOrName) =>
        LoadJobs().FirstOrDefault(j => j.Id.Equals(idOrName, StringComparison.OrdinalIgnoreCase) || string.Equals(j.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    public bool Remove(string idOrName)
    {
        var jobs = LoadJobs();
        var removed = jobs.RemoveAll(j => j.Id.Equals(idOrName, StringComparison.OrdinalIgnoreCase) || string.Equals(j.Name, idOrName, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) SaveJobs(jobs);
        return removed;
    }

    public bool SetEnabled(string idOrName, bool enabled)
    {
        var jobs = LoadJobs();
        var job = jobs.FirstOrDefault(j => j.Id.Equals(idOrName, StringComparison.OrdinalIgnoreCase) || string.Equals(j.Name, idOrName, StringComparison.OrdinalIgnoreCase));
        if (job is null) return false;
        job.Enabled = enabled;
        SaveJobs(jobs);
        return true;
    }

    public void RequestRun(string jobId)
    {
        Directory.CreateDirectory(RequestsDir);
        File.WriteAllText(Path.Combine(RequestsDir, jobId), "");
    }

    /// <summary>Run-now requests, consumed (deleted) when read.</summary>
    public List<string> TakeRequests()
    {
        if (!Directory.Exists(RequestsDir)) return [];
        var ids = new List<string>();
        foreach (var f in Directory.GetFiles(RequestsDir))
        {
            ids.Add(Path.GetFileName(f));
            try { File.Delete(f); } catch (IOException) { }
        }
        return ids;
    }

    public string NewRunLog(string jobId, DateTimeOffset at)
    {
        var dir = Path.Combine(RunsDir, jobId);
        Directory.CreateDirectory(dir);
        // Keep the 20 most recent logs per job.
        foreach (var old in Directory.GetFiles(dir, "*.log").OrderByDescending(f => f, StringComparer.Ordinal).Skip(19))
            try { File.Delete(old); } catch (IOException) { }
        return Path.Combine(dir, at.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
    }

    public string? LatestLog(string jobId)
    {
        var dir = Path.Combine(RunsDir, jobId);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.log").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault() : null;
    }

    [GeneratedRegex(@"^\s*(\d+)\s*(s|sec|m|min|h|hr|hour|hours|d|day|days|w|week|weeks)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex IntervalRx();

    public static TimeSpan? ParseInterval(string text)
    {
        var m = IntervalRx().Match(text);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
        return m.Groups[2].Value.ToLowerInvariant()[0] switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => TimeSpan.FromDays(7 * n),
        };
    }
}
