using System.Collections.Concurrent;
using DotCode.Engine.Agent;
using DotCode.Engine.Configuration;

namespace DotCode.Engine.Hooks;

/// <summary>File-system watchers behind the <c>FileChanged</c> and <c>ConfigChange</c> hook events. They exist only
/// while hooks for those events are configured; changes are debounced per path (500 ms) and build output, VCS and
/// dependency folders are ignored.</summary>
internal sealed class HookWatchers : IDisposable
{
    private static readonly string[] IgnoredDirs = [".git", "node_modules", "bin", "obj", ".vs", ".idea", "target", "dist", "__pycache__"];
    private readonly AgentSession _session;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);

    private HookWatchers(AgentSession session) => _session = session;

    public static HookWatchers? Start(AgentSession session)
    {
        var hooks = session.Runtime.Hooks;
        var files = hooks.Has(HookEvents.FileChanged);
        var config = hooks.Has(HookEvents.ConfigChange);
        if (!files && !config) return null;
        var w = new HookWatchers(session);
        try
        {
            if (files) w.WatchProject(session.Cwd);
            if (config) w.WatchSettings(session.Runtime.Loader.Sources);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            session.Emit(new Abstractions.NoticeEvent(Abstractions.NoticeLevel.Warning, $"File watching for hooks is unavailable: {ex.Message}"));
        }
        return w;
    }

    private void WatchProject(string root)
    {
        var fsw = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        fsw.Changed += (_, e) => OnFile(root, e.FullPath, "changed");
        fsw.Created += (_, e) => OnFile(root, e.FullPath, "created");
        fsw.Deleted += (_, e) => OnFile(root, e.FullPath, "deleted");
        fsw.Renamed += (_, e) => OnFile(root, e.FullPath, "renamed");
        fsw.EnableRaisingEvents = true;
        _watchers.Add(fsw);
    }

    private void WatchSettings(IEnumerable<SettingsSource> sources)
    {
        foreach (var group in sources.Where(s => s.Scope is SettingsScope.User or SettingsScope.Project or SettingsScope.Local)
                     .GroupBy(s => Path.GetDirectoryName(s.Path)!, StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(group.Key)) continue;
            var byName = group.ToDictionary(s => Path.GetFileName(s.Path), s => s, StringComparer.OrdinalIgnoreCase);
            var fsw = new FileSystemWatcher(group.Key) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler handler = (_, e) =>
            {
                if (byName.TryGetValue(e.Name ?? "", out var src)) OnConfig(src);
            };
            fsw.Changed += handler;
            fsw.Created += handler;
            fsw.Deleted += handler;
            fsw.Renamed += (_, e) => { if (byName.TryGetValue(e.Name ?? "", out var src)) OnConfig(src); };
            fsw.EnableRaisingEvents = true;
            _watchers.Add(fsw);
        }
    }

    private bool Debounced(string key)
    {
        var now = DateTime.UtcNow;
        if (_recent.TryGetValue(key, out var last) && (now - last).TotalMilliseconds < 500) return true;
        _recent[key] = now;
        if (_recent.Count > 2000) _recent.Clear();
        return false;
    }

    private void OnFile(string root, string path, string change)
    {
        var rel = Path.GetRelativePath(root, path);
        if (rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => IgnoredDirs.Contains(p, StringComparer.OrdinalIgnoreCase))) return;
        if (Directory.Exists(path) || Debounced("f:" + path)) return;
        _ = _session.FireHookAsync(HookEvents.FileChanged, Path.GetFileName(path), w =>
        {
            w.WriteString("file_path", path);
            w.WriteString("change_type", change);
        });
    }

    private void OnConfig(SettingsSource src)
    {
        if (Debounced("c:" + src.Path)) return;
        var source = src.Scope switch { SettingsScope.User => "user_settings", SettingsScope.Project => "project_settings", _ => "local_settings" };
        _ = _session.FireHookAsync(HookEvents.ConfigChange, source, w =>
        {
            w.WriteString("source", source);
            w.WriteString("file_path", src.Path);
        });
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }
}
