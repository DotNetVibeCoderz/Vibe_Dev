using System.Globalization;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Background;

/// <summary>A prompt scheduled for later: a cron job (CronCreate), a self-paced wakeup (ScheduleWakeup) or a fixed
/// interval loop (/loop 5m …). Jobs are session-scoped and live only while DotCode runs.</summary>
public sealed class ScheduledJob
{
    public required string Id { get; init; }
    /// <summary>cron | wakeup | loop</summary>
    public required string Kind { get; init; }
    public required string Prompt { get; init; }
    public CronExpression? Cron { get; init; }
    public TimeSpan? Interval { get; init; }
    public bool Recurring { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset NextRun { get; internal set; }
    public int Runs { get; internal set; }
}

/// <summary>A due job's prompt, run as a user turn by the surface when the session is idle.</summary>
public sealed record ScheduledFire(ScheduledJob Job, string Prompt);

/// <summary>Session-scoped scheduler. A 1-second timer moves due jobs to a queue; the TUI (or another host) runs them
/// as turns when the session is idle, so a fire never interrupts work in progress.</summary>
public sealed class Scheduler : IDisposable
{
    private readonly AgentSession _owner;
    private readonly Lock _gate = new();
    private readonly List<ScheduledJob> _jobs = [];
    private readonly Queue<ScheduledFire> _due = new();
    private Timer? _timer;
    private int _counter;

    public const int MaxJobs = 50;

    public Scheduler(AgentSession owner) => _owner = owner;

    /// <summary>Raised (on the timer thread) when a job becomes due.</summary>
    public event Action? Due;

    public IReadOnlyList<ScheduledJob> Jobs { get { lock (_gate) return [.. _jobs.OrderBy(j => j.NextRun)]; } }
    public bool HasDue { get { lock (_gate) return _due.Count > 0; } }

    public ScheduledJob Add(string kind, string prompt, DateTimeOffset firstRun, CronExpression? cron = null, TimeSpan? interval = null, bool recurring = false, string? reason = null)
    {
        lock (_gate)
        {
            if (_jobs.Count >= MaxJobs) throw new InvalidOperationException($"At most {MaxJobs} scheduled jobs per session");
            var job = new ScheduledJob
            {
                Id = $"{kind}_{++_counter}", Kind = kind, Prompt = prompt, Cron = cron, Interval = interval, Recurring = recurring, Reason = reason, NextRun = firstRun,
            };
            _jobs.Add(job);
            _timer ??= new Timer(_ => Tick(DateTimeOffset.UtcNow), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            _owner.Emit(new BackgroundTaskEvent(job.Id, "schedule", "scheduled", Util.TextUtil.FirstLine(prompt, 120), $"next run {job.NextRun.ToLocalTime():yyyy-MM-dd HH:mm:ss}"));
            return job;
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var removed = _jobs.RemoveAll(j => j.Id == id) > 0;
            if (removed) _owner.Emit(new BackgroundTaskEvent(id, "schedule", "deleted", id, null));
            return removed;
        }
    }

    /// <summary>Removes every job of a kind (e.g. "loop" and "wakeup" when a loop stops); returns how many.</summary>
    public int RemoveKind(params string[] kinds)
    {
        lock (_gate)
        {
            var ids = _jobs.Where(j => kinds.Contains(j.Kind)).Select(j => j.Id).ToList();
            foreach (var id in ids) Remove(id);
            var kept = new Queue<ScheduledFire>(_due.Where(f => !kinds.Contains(f.Job.Kind)));
            _due.Clear();
            foreach (var f in kept) _due.Enqueue(f);
            return ids.Count;
        }
    }

    public bool TryDequeue(out ScheduledFire? fire)
    {
        lock (_gate)
        {
            if (_due.Count == 0) { fire = null; return false; }
            fire = _due.Dequeue();
            return true;
        }
    }

    /// <summary>Moves due jobs to the queue (public for tests: pass a time instead of waiting).</summary>
    public int Tick(DateTimeOffset now)
    {
        var fired = 0;
        lock (_gate)
        {
            foreach (var job in _jobs.ToList())
            {
                if (job.NextRun > now) continue;
                // A job is queued once; if the session is busy for a long time it doesn't pile up repeats.
                if (!_due.Any(f => f.Job.Id == job.Id)) { _due.Enqueue(new ScheduledFire(job, job.Prompt)); fired++; }
                job.Runs++;
                if (job.Recurring && job.Cron is { } cron && cron.Next(now) is { } next) job.NextRun = next;
                else if (job.Recurring && job.Interval is { } every) job.NextRun = now + every;
                else _jobs.Remove(job);
                _owner.Emit(new BackgroundTaskEvent(job.Id, "schedule", "fired", Util.TextUtil.FirstLine(job.Prompt, 120), null));
            }
        }
        if (fired > 0) Due?.Invoke();
        return fired;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}

/// <summary>Standard 5-field cron (minute hour day-of-month month day-of-week) in local time: <c>*</c>, numbers,
/// ranges <c>a-b</c>, steps <c>*/n</c> / <c>a-b/n</c> and lists. Day of week 0–7 (0 and 7 are Sunday). When both
/// day fields are restricted, a day matches if either does (Vixie cron).</summary>
public sealed class CronExpression
{
    private readonly bool[] _minutes = new bool[60], _hours = new bool[24], _days = new bool[32], _months = new bool[13], _weekdays = new bool[7];
    private readonly bool _dayRestricted, _weekdayRestricted;
    public string Text { get; }

    private CronExpression(string text, bool dayRestricted, bool weekdayRestricted)
    {
        Text = text;
        _dayRestricted = dayRestricted;
        _weekdayRestricted = weekdayRestricted;
    }

    public static bool TryParse(string text, out CronExpression? cron, out string? error)
    {
        cron = null;
        error = null;
        var f = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5) { error = "a cron expression has 5 fields: minute hour day-of-month month day-of-week"; return false; }
        var c = new CronExpression(string.Join(' ', f), f[2] != "*", f[4] != "*");
        if (!Fill(f[0], 0, 59, c._minutes, out error) || !Fill(f[1], 0, 23, c._hours, out error) || !Fill(f[2], 1, 31, c._days, out error)
            || !Fill(f[3], 1, 12, c._months, out error)) return false;
        var weekdays = new bool[8];
        if (!Fill(f[4], 0, 7, weekdays, out error)) return false;
        for (var i = 0; i < 7; i++) c._weekdays[i] = weekdays[i];
        if (weekdays[7]) c._weekdays[0] = true;
        cron = c;
        return true;
    }

    private static bool Fill(string field, int min, int max, bool[] set, out string? error)
    {
        error = null;
        foreach (var part in field.Split(','))
        {
            var step = 1;
            var range = part;
            var slash = part.IndexOf('/');
            if (slash >= 0)
            {
                if (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1) { error = $"bad step in '{part}'"; return false; }
                range = part[..slash];
            }
            int lo, hi;
            if (range == "*") (lo, hi) = (min, max);
            else if (range.IndexOf('-') is var dash and > 0)
            {
                if (!int.TryParse(range[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out lo) || !int.TryParse(range[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out hi)) { error = $"bad range '{range}'"; return false; }
            }
            else
            {
                if (!int.TryParse(range, NumberStyles.None, CultureInfo.InvariantCulture, out lo)) { error = $"bad value '{range}'"; return false; }
                hi = slash >= 0 ? max : lo;
            }
            if (lo < min || hi > max || lo > hi) { error = $"'{part}' is out of range {min}-{max}"; return false; }
            for (var v = lo; v <= hi; v += step) set[v] = true;
        }
        return true;
    }

    private bool DayMatches(DateTime t)
    {
        var dom = _days[t.Day];
        var dow = _weekdays[(int)t.DayOfWeek];
        if (_dayRestricted && _weekdayRestricted) return dom || dow;
        return dom && dow;
    }

    /// <summary>The next matching minute strictly after <paramref name="after"/> (local time), within ~4 years.</summary>
    public DateTimeOffset? Next(DateTimeOffset after)
    {
        var t = after.ToLocalTime().DateTime;
        t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, DateTimeKind.Local).AddMinutes(1);
        var limit = t.AddYears(4);
        while (t < limit)
        {
            if (!_months[t.Month]) { t = new DateTime(t.Year, t.Month, 1, 0, 0, 0, DateTimeKind.Local).AddMonths(1); continue; }
            if (!DayMatches(t)) { t = t.Date.AddDays(1); continue; }
            if (!_hours[t.Hour]) { t = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Local).AddHours(1); continue; }
            if (!_minutes[t.Minute]) { t = t.AddMinutes(1); continue; }
            return new DateTimeOffset(t);
        }
        return null;
    }
}
