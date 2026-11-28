using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Engine.Hooks;
using DotCode.Engine.Util;

namespace DotCode.Engine.Extensibility;

/// <summary>npm-style version ranges for <c>engines.dotcode</c>: <c>&gt;=0.6.0</c>, <c>^0.7</c>, <c>~1.2.3</c>,
/// <c>0.7.x</c>, <c>&gt;=0.6 &lt;1.0</c> (space = and), <c>a || b</c>, <c>*</c>. Pre-release tags are ignored.</summary>
public static partial class VersionRange
{
    public static bool IsValid(string range) => TryParse(range, out _);

    public static bool Satisfies(string version, string range) =>
        TryParse(range, out var alternatives) && Parse(version) is { } v && alternatives.Any(set => set.All(c => c(v)));

    private static (int, int, int)? Parse(string text)
    {
        var m = VersionPattern().Match(text.Trim().TrimStart('v', '='));
        if (!m.Success) return null;
        static int Part(Group g) => g.Success && g.Value is not ("x" or "X" or "*") ? int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return (Part(m.Groups[1]), Part(m.Groups[2]), Part(m.Groups[3]));
    }

    private static bool TryParse(string range, out List<List<Func<(int, int, int), bool>>> alternatives)
    {
        alternatives = [];
        foreach (var alt in range.Split("||"))
        {
            var set = new List<Func<(int, int, int), bool>>();
            foreach (var token in alt.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token is "*" or "x" or "X") { set.Add(_ => true); continue; }
                var m = ComparatorPattern().Match(token);
                if (!m.Success) return false;
                var op = m.Groups[1].Value;
                var parts = m.Groups[2].Value.Split('.');
                var given = parts.TakeWhile(p => p is not ("x" or "X" or "*")).Count();
                if (Parse(m.Groups[2].Value) is not { } b) return false;
                var (ma, mi, pa) = b;
                var upper = given switch { 1 => (ma + 1, 0, 0), 2 => (ma, mi + 1, 0), _ => (ma, mi, pa + 1) };
                switch (op)
                {
                    case ">=": set.Add(v => Cmp(v, b) >= 0); break;
                    case ">": set.Add(v => Cmp(v, given >= 3 ? b : upper) >= (given >= 3 ? 1 : 0)); break;
                    case "<=": set.Add(v => given >= 3 ? Cmp(v, b) <= 0 : Cmp(v, upper) < 0); break;
                    case "<": set.Add(v => Cmp(v, b) < 0); break;
                    case "^":
                        var caret = ma > 0 || given == 1 ? (ma + 1, 0, 0) : mi > 0 || given == 2 ? (0, mi + 1, 0) : (0, 0, pa + 1);
                        set.Add(v => Cmp(v, b) >= 0 && Cmp(v, caret) < 0); break;
                    case "~":
                        var tilde = given == 1 ? (ma + 1, 0, 0) : (ma, mi + 1, 0);
                        set.Add(v => Cmp(v, b) >= 0 && Cmp(v, tilde) < 0); break;
                    default:   // "", "=": exact, or a partial version / x-range
                        set.Add(v => given >= 3 ? Cmp(v, b) == 0 : Cmp(v, b) >= 0 && Cmp(v, upper) < 0); break;
                }
            }
            if (set.Count == 0) return false;
            alternatives.Add(set);
        }
        return alternatives.Count > 0;
    }

    private static int Cmp((int, int, int) a, (int, int, int) b) => a.CompareTo(b);

    [GeneratedRegex(@"^(\d+|[xX*])(?:\.(\d+|[xX*]))?(?:\.(\d+|[xX*]))?(?:[-+].*)?$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^(>=|<=|>|<|\^|~|=)?v?((?:\d+|[xX*])(?:\.(?:\d+|[xX*])){0,2}(?:[-+][0-9A-Za-z.\-]+)?)$")]
    private static partial Regex ComparatorPattern();
}

/// <summary>One <c>userConfig</c> option a plugin asks for (API keys, endpoints…). Values are kept per plugin in
/// <c>plugins/config/&lt;name&gt;.json</c> (owner-only where the OS supports it) and substituted as
/// <c>${user_config.KEY}</c> in hooks, MCP server configs and skills.</summary>
public sealed record PluginOption(string Key, string Type, string Title, string? Description, bool Required, bool Sensitive, string? Default);

public static class PluginConfig
{
    public static string ConfigDir => Path.Combine(DotCodePaths.PluginsDir, "config");

    public static string FileFor(string plugin) => Path.Combine(ConfigDir, plugin + ".json");

    public static List<PluginOption> Options(PluginManifest? manifest)
    {
        var list = new List<PluginOption>();
        if (manifest?.UserConfig is not { ValueKind: JsonValueKind.Object } uc) return list;
        foreach (var p in uc.EnumerateObject())
        {
            var o = p.Value;
            if (o.ValueKind != JsonValueKind.Object) continue;
            var def = o.GetProp("default") is { } d ? (d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText()) : null;
            list.Add(new PluginOption(p.Name, o.GetString("type") ?? "string", o.GetString("title") ?? p.Name, o.GetString("description"),
                o.GetProp("required")?.ValueKind == JsonValueKind.True, o.GetProp("sensitive")?.ValueKind == JsonValueKind.True, def));
        }
        return list;
    }

    public static Dictionary<string, string> Load(string plugin)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FileFor(plugin)) && JsonNode.Parse(File.ReadAllText(FileFor(plugin))) is JsonObject obj)
                foreach (var (k, v) in obj)
                    if (v is JsonValue jv) values[k] = jv.ToString();
        }
        catch (Exception ex) when (ex is JsonException or IOException) { }
        return values;
    }

    public static void Save(string plugin, IReadOnlyDictionary<string, string> values)
    {
        Directory.CreateDirectory(ConfigDir);
        var obj = new JsonObject();
        foreach (var (k, v) in values) obj[k] = v;
        var path = FileFor(plugin);
        File.WriteAllText(path, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Saved values plus defaults; the keys of required options with neither.</summary>
    public static (Dictionary<string, string> Values, List<string> Missing) Resolve(string plugin, PluginManifest? manifest)
    {
        var saved = Load(plugin);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var o in Options(manifest))
        {
            if (saved.TryGetValue(o.Key, out var v) || (v = o.Default) is not null) values[o.Key] = v;
            else if (o.Required) missing.Add(o.Key);
        }
        return (values, missing);
    }

    /// <summary>Replaces <c>${user_config.KEY}</c>; <paramref name="json"/> escapes for a JSON string context.</summary>
    public static string Expand(string text, IReadOnlyDictionary<string, string> values, bool json)
    {
        if (!text.Contains("${user_config.", StringComparison.Ordinal)) return text;
        foreach (var (k, v) in values)
            text = text.Replace("${user_config." + k + "}", json ? JsonEncodedText.Encode(v).ToString() : v);
        return text;
    }

    /// <summary>Checks and converts a typed value (string | number | boolean | directory | file).</summary>
    public static string? Validate(PluginOption option, string value) => option.Type switch
    {
        "number" when !double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) => "must be a number",
        "boolean" when value is not ("true" or "false") => "must be true or false",
        "directory" when !Directory.Exists(value) => "directory not found",
        "file" when !File.Exists(value) => "file not found",
        _ => null,
    };
}

/// <summary><c>dotcode plugin validate</c>: everything that would make a plugin fail to load or silently do nothing.
/// With <c>strict</c>, warnings fail too and unknown manifest fields are reported.</summary>
public static partial class PluginValidator
{
    private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
    {
        "name", "version", "description", "author", "homepage", "repository", "license", "keywords", "commands", "agents",
        "skills", "hooks", "mcpServers", "outputStyles", "lspServers", "engines", "dependencies", "optionalDependencies", "userConfig", "$schema",
    };

    public static List<(bool Error, string Message)> Validate(string root, bool strict)
    {
        var issues = new List<(bool, string)>();
        void Error(string m) => issues.Add((true, m));
        void Warn(string m) => issues.Add((strict, m));

        var path = PluginManager.FindManifestPath(root);
        if (path is null) { Error("no .dotcode-plugin/plugin.json or .claude-plugin/plugin.json"); return issues; }
        JsonElement doc;
        try { doc = DotCodeJson.Parse(File.ReadAllText(path)); }
        catch (JsonException ex) { Error($"plugin.json is not valid JSON: {ex.Message}"); return issues; }
        if (doc.ValueKind != JsonValueKind.Object) { Error("plugin.json must be an object"); return issues; }
        PluginManifest? manifest;
        try { manifest = JsonSerializer.Deserialize(doc.GetRawText(), SettingsJsonContext.Default.PluginManifest); }
        catch (JsonException ex) { Error($"plugin.json: {ex.Message}"); return issues; }

        if (manifest?.Name is not { Length: > 0 } name) Error("\"name\" is required");
        else if (!NamePattern().IsMatch(name)) Warn($"name \"{name}\" should be kebab-case (lowercase letters, digits, -)");
        if (manifest?.Version is { } version && !SemverPattern().IsMatch(version)) Warn($"version \"{version}\" is not semver (x.y.z)");
        if (manifest?.Version is null) Warn("no \"version\"; installs show 0.0.0");
        if (manifest?.Description is not { Length: > 0 }) Warn("no \"description\"");
        if (strict)
            foreach (var p in doc.EnumerateObject())
                if (!KnownFields.Contains(p.Name)) Warn($"unknown field \"{p.Name}\"");

        if (manifest?.Engines is { } engines)
            foreach (var (engine, range) in engines)
            {
                if (!VersionRange.IsValid(range)) Error($"engines.{engine}: \"{range}\" is not a valid version range");
                else if (engine == "dotcode" && !VersionRange.Satisfies(AppInfo.Version, range)) Warn($"engines.dotcode \"{range}\" excludes this DotCode ({AppInfo.Version})");
            }
        foreach (var (list, deps) in new[] { ("dependencies", manifest?.Dependencies), ("optionalDependencies", manifest?.OptionalDependencies) })
            foreach (var d in deps ?? [])
                if (!DependencyPattern().IsMatch(d)) Error($"{list}: \"{d}\" is not a plugin name (name or name@marketplace)");

        foreach (var o in PluginConfig.Options(manifest))
        {
            if (o.Type is not ("string" or "number" or "boolean" or "directory" or "file")) Error($"userConfig.{o.Key}: unknown type \"{o.Type}\" (string | number | boolean | directory | file)");
            if (!KeyPattern().IsMatch(o.Key)) Error($"userConfig key \"{o.Key}\" must be letters, digits and _");
            if (o.Description is null) Warn($"userConfig.{o.Key} has no description");
            if (o.Sensitive && o.Default is not null) Warn($"userConfig.{o.Key} is sensitive but has a default value");
        }

        foreach (var (field, dflt) in new[] { ("commands", "commands"), ("agents", "agents"), ("skills", "skills") })
        {
            var el = field switch { "commands" => manifest?.Commands, "agents" => manifest?.Agents, _ => manifest?.Skills };
            var paths = el switch
            {
                { ValueKind: JsonValueKind.String } s => [s.GetString()!],
                { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
                _ => new List<string>(),
            };
            foreach (var p in paths)
                if (!File.Exists(Path.Combine(root, p)) && !Directory.Exists(Path.Combine(root, p))) Error($"{field}: \"{p}\" does not exist");
            var dir = Path.Combine(root, dflt);
            if (!Directory.Exists(dir)) continue;
            if (field == "skills")
            {
                foreach (var sd in Directory.EnumerateDirectories(dir))
                {
                    var skill = Path.Combine(sd, "SKILL.md");
                    if (!File.Exists(skill)) { Warn($"skills/{Path.GetFileName(sd)} has no SKILL.md"); continue; }
                    CheckFrontmatter(skill, $"skills/{Path.GetFileName(sd)}/SKILL.md", needDescription: true, Error, Warn);
                }
            }
            else
                foreach (var f in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
                    CheckFrontmatter(f, $"{dflt}/{Path.GetRelativePath(dir, f).Replace('\\', '/')}", needDescription: field == "agents", Error, Warn);
        }

        var hooksPath = manifest?.Hooks is { ValueKind: JsonValueKind.String } hp ? Path.Combine(root, hp.GetString()!) : Path.Combine(root, "hooks", "hooks.json");
        string? hooksJson = manifest?.Hooks is { ValueKind: JsonValueKind.Object } inline ? inline.GetRawText() : File.Exists(hooksPath) ? File.ReadAllText(hooksPath) : null;
        if (manifest?.Hooks is { ValueKind: JsonValueKind.String } && !File.Exists(hooksPath)) Error($"hooks: \"{manifest.Hooks.Value.GetString()}\" does not exist");
        if (hooksJson is not null)
        {
            try
            {
                var file = JsonSerializer.Deserialize(hooksJson, SettingsJsonContext.Default.HooksFile);
                var hooks = file?.Hooks ?? JsonSerializer.Deserialize(hooksJson, SettingsJsonContext.Default.DictionaryStringListHookMatcher);
                foreach (var ev in hooks?.Keys.ToList() ?? [])
                    if (!HookEvents.All.Contains(ev)) Error($"hooks: unknown event \"{ev}\"");
                foreach (Match m in RootRefPattern().Matches(hooksJson))
                {
                    var rel = m.Groups[1].Value.TrimStart('/');
                    if (rel.Length > 0 && !File.Exists(Path.Combine(root, rel)) && !Directory.Exists(Path.Combine(root, rel))) Warn($"hooks reference ${{CLAUDE_PLUGIN_ROOT}}/{rel}, which does not exist");
                }
            }
            catch (JsonException ex) { Error($"hooks: {ex.Message}"); }
        }

        string? mcpJson = manifest?.McpServers is { ValueKind: JsonValueKind.Object } mi ? "{\"mcpServers\":" + mi.GetRawText() + "}"
            : File.Exists(Path.Combine(root, ".mcp.json")) ? File.ReadAllText(Path.Combine(root, ".mcp.json")) : null;
        if (mcpJson is not null)
        {
            try
            {
                var cfg = JsonSerializer.Deserialize(mcpJson, SettingsJsonContext.Default.McpConfigFile);
                foreach (var (n, s) in cfg?.McpServers ?? [])
                    if (s.Command is not { Length: > 0 } && s.Url is not { Length: > 0 }) Error($"mcpServers.{n}: needs \"command\" or \"url\"");
            }
            catch (JsonException ex) { Error($".mcp.json: {ex.Message}"); }
        }
        var options = PluginConfig.Options(manifest).Select(o => o.Key).ToHashSet();
        foreach (var text in new[] { hooksJson, mcpJson })
            foreach (Match m in UserConfigRefPattern().Matches(text ?? ""))
                if (!options.Contains(m.Groups[1].Value)) Error($"${{user_config.{m.Groups[1].Value}}} is used but not declared in userConfig");
        return issues;
    }

    private static void CheckFrontmatter(string file, string display, bool needDescription, Action<string> error, Action<string> warn)
    {
        string text;
        try { text = File.ReadAllText(file); }
        catch (IOException ex) { error($"{display}: {ex.Message}"); return; }
        var t = text.TrimStart('﻿');
        if (!t.StartsWith("---", StringComparison.Ordinal)) { if (needDescription) warn($"{display}: no frontmatter (name/description)"); return; }
        var end = t.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) { error($"{display}: frontmatter is not closed with ---"); return; }
        var fm = t[3..end];
        if (needDescription && !DescriptionPattern().IsMatch(fm)) warn($"{display}: no description, so the model can't tell when to use it");
    }

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*$")] private static partial Regex NamePattern();
    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.\-]+)?$")] private static partial Regex SemverPattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]*(?:@[A-Za-z0-9._\-]+)?$")] private static partial Regex DependencyPattern();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")] private static partial Regex KeyPattern();
    [GeneratedRegex(@"\$\{(?:CLAUDE|DOTCODE)_PLUGIN_ROOT\}([^""\s']*)")] private static partial Regex RootRefPattern();
    [GeneratedRegex(@"\$\{user_config\.([A-Za-z0-9_]+)\}")] private static partial Regex UserConfigRefPattern();
    [GeneratedRegex(@"(?m)^\s*description\s*:\s*\S")] private static partial Regex DescriptionPattern();
}
