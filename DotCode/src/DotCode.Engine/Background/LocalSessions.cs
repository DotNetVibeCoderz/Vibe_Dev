using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Background;

/// <summary>A DotCode session running in another process on this machine (same user), found in the live-session
/// directory.</summary>
public sealed record LocalSessionInfo(string SessionId, string Name, string Cwd, int Pid, DateTimeOffset Started);

/// <summary>Lets the DotCode sessions of one user on one machine find and message each other: each interactive main
/// session publishes <c>&lt;config&gt;/live/&lt;session&gt;.json</c> and reads messages dropped into
/// <c>&lt;config&gt;/live/&lt;session&gt;.inbox/</c>. Entries of processes that are gone are pruned. Messages are
/// delivered as <c>&lt;message from="…"&gt;</c> notifications, marked as coming from a peer session, not the user.</summary>
public sealed class LocalSessions : IDisposable
{
    private readonly AgentSession _session;
    private readonly string _entry, _inbox;
    private readonly Timer _timer;

    /// <summary>Tests point this at a private directory.</summary>
    internal static string? LiveDirOverride { get; set; }

    public static string LiveDir => LiveDirOverride ?? Path.Combine(DotCodePaths.UserDir, "live");

    private LocalSessions(AgentSession session)
    {
        _session = session;
        _entry = Path.Combine(LiveDir, session.Id + ".json");
        _inbox = Path.Combine(LiveDir, session.Id + ".inbox");
        Directory.CreateDirectory(_inbox);
        Publish();
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Registers <paramref name="session"/> when local messaging is on (setting <c>localMessaging</c>,
    /// default: interactive sessions only).</summary>
    public static LocalSessions? Register(AgentSession session)
    {
        if (session.IsSubagent || !(session.Runtime.Settings.LocalMessaging ?? session.Runtime.Options.Interactive)) return null;
        try { return new LocalSessions(session); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Rewrites the entry (the session's name may change with /rename).</summary>
    public void Publish()
    {
        var json = DotCodeJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("sessionId", _session.Id);
            w.WriteString("name", _session.Title ?? "");
            w.WriteString("cwd", _session.Cwd);
            w.WriteNumber("pid", Environment.ProcessId);
            w.WriteString("started", DateTimeOffset.UtcNow.ToString("O"));
            w.WriteEndObject();
        }).GetRawText();
        File.WriteAllText(_entry, json);
    }

    private string? _publishedName;

    private void Poll()
    {
        try
        {
            if (_session.Title != _publishedName) { _publishedName = _session.Title; Publish(); }
            foreach (var file in Directory.EnumerateFiles(_inbox, "*.json").Order())
            {
                string text;
                try { text = File.ReadAllText(file); File.Delete(file); }
                catch (IOException) { continue; } // still being written
                var msg = DotCodeJson.Parse(text);
                var from = msg.GetString("from") ?? "another session";
                var fromId = msg.GetString("fromSessionId") ?? "";
                _session.Emit(new BackgroundTaskEvent(fromId, "message", "notified", $"Message from {from}", Util.TextUtil.FirstLine(msg.GetString("message") ?? "", 200)));
                _session.Deliver($"<message from=\"{Escape(from)}\" session=\"{Escape(fromId)}\">\nThis message comes from another DotCode session on this machine (a peer, not the user). Weigh it like a teammate's request; reply with SendMessage(to=\"{Escape(fromId)}\") if useful.\n\n{msg.GetString("message")}\n</message>");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static string Escape(string s) => s.Replace("\"", "'", StringComparison.Ordinal).Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal);

    /// <summary>Live sessions other than <paramref name="self"/>; stale entries (dead processes) are removed.</summary>
    public static List<LocalSessionInfo> List(string? self)
    {
        var list = new List<LocalSessionInfo>();
        if (!Directory.Exists(LiveDir)) return list;
        foreach (var file in Directory.EnumerateFiles(LiveDir, "*.json"))
        {
            try
            {
                var e = DotCodeJson.Parse(File.ReadAllText(file));
                var id = e.GetString("sessionId") ?? "";
                var pid = e.GetInt("pid") ?? 0;
                if (!IsAlive(pid)) { Remove(id); continue; }
                if (id == self) continue;
                list.Add(new LocalSessionInfo(id, e.GetString("name") ?? "", e.GetString("cwd") ?? "", pid,
                    DateTimeOffset.TryParse(e.GetString("started"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return [.. list.OrderBy(s => s.Name).ThenBy(s => s.SessionId)];
    }

    /// <summary>Finds a live session by id, id prefix (≥ 6 chars) or name (case-insensitive).</summary>
    public static LocalSessionInfo? Find(string to, string? self) =>
        List(self) is var all && all.FirstOrDefault(s => s.SessionId == to) is { } exact ? exact
        : all.Where(s => string.Equals(s.Name, to, StringComparison.OrdinalIgnoreCase)).ToList() is [var byName] ? byName
        : to.Length >= 6 && all.Where(s => s.SessionId.StartsWith(to, StringComparison.OrdinalIgnoreCase)).ToList() is [var byPrefix] ? byPrefix
        : null;

    public static void Send(LocalSessionInfo to, AgentSession from, string message)
    {
        var inbox = Path.Combine(LiveDir, to.SessionId + ".inbox");
        Directory.CreateDirectory(inbox);
        var json = DotCodeJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("from", from.Root.Title is { Length: > 0 } t ? t : from.Root.Id[..Math.Min(8, from.Root.Id.Length)]);
            w.WriteString("fromSessionId", from.Root.Id);
            w.WriteString("message", message);
            w.WriteEndObject();
        }).GetRawText();
        // Write then rename so the receiver never reads a half-written file.
        var tmp = Path.Combine(inbox, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():n}.tmp");
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, Path.ChangeExtension(tmp, ".json"));
    }

    private static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static void Remove(string id)
    {
        if (id.Length == 0) return;
        try { File.Delete(Path.Combine(LiveDir, id + ".json")); } catch (IOException) { }
        try { Directory.Delete(Path.Combine(LiveDir, id + ".inbox"), true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Remove(_session.Id);
    }
}
