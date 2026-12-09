using System.Text;
using System.Text.Json.Nodes;
using DotCode.Engine;
using DotCode.Engine.Agent;
using DotCode.Engine.Configuration;
using DotCode.Engine.Extensibility;
using DotCode.Engine.Mcp;
using DotCode.Engine.Sessions;
using DotCode.Engine.Util;

namespace DotCode.Cli;

/// <summary>Non-interactive subcommands: serve, mcp, plugin, config, models, sessions, theme, doctor.</summary>
public static class Commands
{
    public static async Task<int> RunAsync(string command, CliOptions options, CancellationToken ct)
    {
        var a = options.CommandArgs;
        var cwd = options.Runtime.Cwd;
        switch (command)
        {
            case "serve":
                return await DotCode.Protocol.AgentServer.RunAsync(options.Runtime, a, ct);

            case "mcp":
                return await Mcp(a, cwd, options, ct);

            case "plugin" or "plugins":
                return Plugin(a, cwd);

            case "config":
                return Config(a, cwd);

            case "audit":
                return Audit(a, cwd);

            case "worktree" or "worktrees":
                return Worktree(a, cwd);

            case "workflow" or "workflows":
                return Workflow(a, cwd);

            case "daemon" or "schedule" or "schedules":
                return await DotCode.Engine.Daemon.DaemonCli.RunAsync(command == "daemon" ? "daemon" : "schedule", a, Console.Out, cwd, interactive: !Console.IsInputRedirected, ct);

            case "theme":
                if (a.Count >= 2 && a[0] == "set")
                {
                    SettingsLoader.SetValue(DotCodePaths.UserSettings, "theme", JsonValue.Create(a[1]));
                    Console.WriteLine($"Theme set to {a[1]}");
                    return 0;
                }
                foreach (var t in DotCode.Tui.Themes.Theme.BuiltinNames()) Console.WriteLine(t);
                return 0;

            case "models":
                if (a.FirstOrDefault() is "add" or "register" or "profiles" or "profile" or "auto") return await Models(a, cwd, options, ct);
            {
                await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
                Console.WriteLine("Configured providers:");
                foreach (var (name, cfg) in runtime.Router.Providers.Where(p => p.Key != "mock"))
                    Console.WriteLine($"  {name,-16} type={cfg.Type}{(cfg.BaseUrl is { } u ? $"  url={u}" : "")}");
                Console.WriteLine($"\nMain model: {runtime.MainModelReference}");
                Console.WriteLine("\nAvailable models:");
                foreach (var m in await runtime.Router.ListAllModelsAsync(ct))
                    Console.WriteLine($"  {m.QualifiedId}");
                return 0;
            }

            case "sessions":
                foreach (var s in SessionStore.List(cwd))
                    Console.WriteLine($"{s.Id[..8]}  {s.Modified.LocalDateTime:yyyy-MM-dd HH:mm}  {s.MessageCount,4} msgs  {(s.Title ?? TextUtil.FirstLine(s.FirstPrompt, 60))}");
                return 0;

            case "doctor":
                return await Doctor(options, ct);

            case "update":
                return await Update(a, ct);

            default:
                Console.Error.WriteLine($"Unknown command: {command}");
                return 2;
        }
    }

    /// <summary>dotcode models add | profiles [--refresh] | auto "&lt;prompt&gt;"</summary>
    private static async Task<int> Models(List<string> a, string cwd, CliOptions options, CancellationToken ct)
    {
        switch (a[0])
        {
            case "add" or "register":
            {
                // dotcode models add [<text|file|url>|-] [--name n] [--type t] [--base-url u] [--api-key k] [--model m]... [--default] [--no-verify] [--dry-run]
                string? name = null, type = null, baseUrl = null, apiKey = null, file = null, url = null;
                var models = new List<string>();
                var text = new StringBuilder();
                bool setDefault = false, verify = true, dryRun = false;
                for (var i = 1; i < a.Count; i++)
                {
                    switch (a[i])
                    {
                        case "--name": name = a[++i]; break;
                        case "--type": type = a[++i]; break;
                        case "--base-url" or "--url": baseUrl = a[++i]; break;
                        case "--api-key" or "--key": apiKey = a[++i]; break;
                        case "--model" or "-m": models.Add(a[++i]); break;
                        case "--file" or "-f": file = a[++i]; break;
                        case "--from-url": url = a[++i]; break;
                        case "--default": setDefault = true; break;
                        case "--no-verify": verify = false; break;
                        case "--dry-run": dryRun = true; break;
                        case "-": text.AppendLine(await Console.In.ReadToEndAsync(ct)); break;
                        default:
                            var (t, f, u) = ModelRegistration.Classify(a[i], cwd);
                            if (t is not null) text.AppendLine(t);
                            file ??= f;
                            url ??= u;
                            break;
                    }
                }
                string source;
                try { source = await ModelRegistration.LoadSourceAsync(text.ToString(), file, url, cwd, ct); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not read the source: {ex.Message}");
                    return 1;
                }
                var specs = ModelRegistration.Prepare(source, name, type, baseUrl, apiKey, models);
                var ready = new List<DotCode.Providers.ExtractedModelSpec>();
                foreach (var spec in specs)
                {
                    Console.WriteLine(spec.Describe());
                    var problems = ModelRegistration.Problems(spec);
                    if (problems.Count > 0) Console.Error.WriteLine($"Missing: {string.Join(", ", problems)} (pass --type/--base-url/--api-key/--model)");
                    else ready.Add(spec);
                    Console.WriteLine();
                }
                if (dryRun) { Console.WriteLine("Dry run: nothing saved."); return 0; }
                if (ready.Count == 0) return 1;
                var saved = new List<(RegistrationResult Result, DotCode.Providers.ExtractedModelSpec Spec)>();
                foreach (var spec in ready)
                {
                    var result = ModelRegistration.Save(spec, DotCodePaths.UserSettings, setDefault && saved.Count == 0);
                    saved.Add((result, spec));
                    Console.WriteLine($"{(result.Updated ? "Updated" : "Registered")} provider \"{result.ProviderName}\" ({string.Join(", ", spec.Models)})");
                    if (result.SecretName is { } secret) Console.WriteLine($"  API key stored in {DotCodePaths.Secrets} as {secret}");
                    if (result.DefaultModel is { } def) Console.WriteLine($"  Default model: {def}");
                }
                Console.WriteLine($"Settings: {DotCodePaths.UserSettings}");
                await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
                foreach (var (result, spec) in saved)
                {
                    var cfg = runtime.Router.Providers.GetValueOrDefault(result.ProviderName);
                    if (verify && cfg is not null)
                    {
                        var (ok, message) = await ModelRegistration.VerifyAsync(result.ProviderName, cfg, spec.Models[0], ct);
                        Console.WriteLine((ok ? "Verified: " : "Verification failed: ") + message);
                    }
                    foreach (var m in spec.Models)
                        Console.WriteLine("  " + DotCode.Providers.ModelProfiles.Describe(DotCode.Providers.ModelProfiles.Build(result.ProviderName, m, cfg, runtime.Router.Auto.Internet)));
                }
                return 0;
            }

            case "profiles" or "profile":
            {
                await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
                var auto = runtime.Router.Auto;
                if (a.Contains("--refresh") || auto.Internet is null && auto.UnknownCandidates().Count > 0 && runtime.Settings.AutoModel?.FetchProfiles != false)
                {
                    Console.WriteLine("Downloading public model data (models.dev, OpenRouter)…");
                    try
                    {
                        var data = await auto.RefreshProfilesAsync(ct);
                        Console.WriteLine($"  {data.Count} models from {data.Source}, cached in {DotCodePaths.ModelProfilesCache}");
                    }
                    catch (HttpRequestException ex) { Console.Error.WriteLine($"  failed: {ex.Message}"); }
                }
                Console.WriteLine($"\"auto\" candidates (strategy {auto.Strategy}):");
                foreach (var p in auto.Candidates().OrderByDescending(p => p.Intelligence).ThenBy(p => p.BlendedPrice))
                    Console.WriteLine("  " + DotCode.Providers.ModelProfiles.Describe(p));
                return 0;
            }

            default: // auto "<prompt>": which model would "auto" pick?
            {
                await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
                var prompt = string.Join(' ', a.Skip(1));
                if (prompt.Length == 0) { Console.Error.WriteLine("usage: dotcode models auto \"<prompt>\""); return 2; }
                var choice = runtime.Router.Auto.ChooseFor(prompt);
                Console.WriteLine(choice is null ? "No candidates." : choice.Reason);
                return choice is null ? 1 : 0;
            }
        }
    }

    private static async Task<int> Mcp(List<string> a, string cwd, CliOptions options, CancellationToken ct)
    {
        var root = DotCodePaths.FindProjectRoot(cwd);
        var sub = a.FirstOrDefault() ?? "list";
        switch (sub)
        {
            case "add":
            {
                // dotcode mcp add [--scope user|project] [--transport stdio|http|sse] [-e KEY=VAL] [-H "K: V"] <name> <command-or-url> [args...]
                var scope = "user";
                string transport = "stdio";
                var env = new Dictionary<string, string>();
                var headers = new Dictionary<string, string>();
                var rest = new List<string>();
                for (var i = 1; i < a.Count; i++)
                {
                    switch (a[i])
                    {
                        case "-s" or "--scope": scope = a[++i]; break;
                        case "-t" or "--transport": transport = a[++i]; break;
                        case "-e" or "--env":
                            var kv = a[++i].Split('=', 2);
                            env[kv[0]] = kv.Length > 1 ? kv[1] : "";
                            break;
                        case "-H" or "--header":
                            var hv = a[++i].Split(':', 2);
                            headers[hv[0].Trim()] = hv.Length > 1 ? hv[1].Trim() : "";
                            break;
                        case "--": rest.AddRange(a.Skip(i + 1)); i = a.Count; break;
                        default: rest.Add(a[i]); break;
                    }
                }
                if (rest.Count < 2) { Console.Error.WriteLine("Usage: dotcode mcp add [--scope user|project] [--transport stdio|http|sse] <name> <command|url> [args...]"); return 2; }
                var config = transport is "http" or "sse"
                    ? new McpServerConfig { Type = transport, Url = rest[1], Headers = headers.Count > 0 ? headers : null }
                    : new McpServerConfig { Type = "stdio", Command = rest[1], Args = rest.Skip(2).ToList(), Env = env.Count > 0 ? env : null };
                var path = McpManager.AddServer(scope, root, rest[0], config);
                Console.WriteLine($"Added {transport} MCP server {rest[0]} to {scope} config ({path})");
                return 0;
            }
            case "add-json":
            {
                if (a.Count < 3) { Console.Error.WriteLine("Usage: dotcode mcp add-json [--scope user|project] <name> '<json>' (or - to read the JSON from stdin)"); return 2; }
                var scope = a.Contains("--scope") ? a[a.IndexOf("--scope") + 1] : "user";
                var args = a.Where((x, i) => x != "--scope" && (i == 0 || a[i - 1] != "--scope")).Skip(1).ToList();
                var jsonText = args[1] == "-" ? await Console.In.ReadToEndAsync(ct) : args[1];
                McpServerConfig? cfg;
                try { cfg = System.Text.Json.JsonSerializer.Deserialize(jsonText, SettingsJsonContext.Default.McpServerConfig); }
                catch (System.Text.Json.JsonException ex) { Console.Error.WriteLine($"Invalid server JSON: {ex.Message}"); return 2; }
                if (cfg is null || (cfg.Command is not { Length: > 0 } && cfg.Url is not { Length: > 0 }))
                {
                    Console.Error.WriteLine("The server JSON needs \"command\" (stdio) or \"url\" (http/sse).");
                    return 2;
                }
                Console.WriteLine($"Added MCP server {args[0]} ({McpManager.AddServer(scope, root, args[0], cfg)})");
                return 0;
            }
            case "remove":
                if (a.Count < 2) { Console.Error.WriteLine("Usage: dotcode mcp remove <name>"); return 2; }
                Console.WriteLine(McpManager.RemoveServer(root, a[1]) ? $"Removed MCP server {a[1]}" : $"No MCP server named {a[1]}");
                return 0;
            case "list" or "get":
            {
                options.Runtime.NoMcp = true;
                await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
                var configs = McpManager.CollectConfigs(runtime.Settings, runtime.ProjectRoot, runtime.Extensions.PluginMcpServers);
                foreach (var extra in options.Runtime.McpConfigs)
                {
                    var json = File.Exists(extra) ? File.ReadAllText(extra) : extra;
                    if (System.Text.Json.JsonSerializer.Deserialize(json, SettingsJsonContext.Default.McpConfigFile)?.McpServers is { } servers)
                        foreach (var (n, s) in servers) configs[n] = (s, "cli");
                }
                if (configs.Count == 0) { Console.WriteLine("No MCP servers configured. Use `dotcode mcp add` to add a server."); return 0; }
                Console.WriteLine("Checking MCP server health...\n");
                var manager = new McpManager();
                var selected = sub == "get" && a.Count > 1 ? configs.Where(c => c.Key == a[1]).ToDictionary(c => c.Key, c => c.Value) : configs;
                await manager.ConnectAllAsync(selected, cwd, ct);
                foreach (var s in manager.Servers)
                {
                    var target = s.Config.Url ?? $"{s.Config.Command} {string.Join(' ', s.Config.Args ?? [])}";
                    var status = s.Status switch
                    {
                        McpServerStatus.Connected => $"✓ Connected ({s.Client!.Transport}, {s.Client.Tools.Count} tools)",
                        McpServerStatus.Disabled => "○ Disabled",
                        _ => $"✗ Failed: {s.Error}",
                    };
                    Console.WriteLine($"{s.Name} [{s.Scope}]: {target} - {status}");
                    if (sub == "get" && s.Client is not null)
                        foreach (var t in s.Client.Tools) Console.WriteLine($"    • {t.Name}: {TextUtil.FirstLine(t.Description, 90)}");
                }
                await manager.DisposeAsync();
                return 0;
            }
            default:
                Console.Error.WriteLine("Usage: dotcode mcp list|get <name>|add|add-json|remove");
                return 2;
        }
    }

    private static int Plugin(List<string> a, string cwd)
    {
        try
        {
            switch (a.FirstOrDefault() ?? "list")
            {
                case "install" or "add" when a.Count > 1:
                {
                    var notes = new List<string>();
                    var p = PluginManager.Install(a[1], cwd, force: a.Contains("--force"), notes);
                    Console.WriteLine($"✓ Installed plugin {p.Name} v{p.Version} → {p.RootDir}");
                    foreach (var n in notes) Console.WriteLine($"  · {n}");
                    return 0;
                }
                case "validate":
                {
                    var strict = a.Contains("--strict");
                    var target = a.Skip(1).FirstOrDefault(x => !x.StartsWith("--", StringComparison.Ordinal)) ?? ".";
                    var dir = PluginManager.ListInstalled().FirstOrDefault(x => x.Name == target)?.RootDir ?? DotCodePaths.Resolve(target, cwd);
                    var issues = PluginValidator.Validate(dir, strict);
                    foreach (var (error, message) in issues) Console.WriteLine($"{(error ? "✗" : "!")} {message}");
                    var errors = issues.Count(i => i.Error);
                    Console.WriteLine(errors == 0 ? $"✓ {dir}: valid{(issues.Count > 0 ? $" ({issues.Count} warning{(issues.Count == 1 ? "" : "s")})" : "")}" : $"✗ {dir}: {errors} error{(errors == 1 ? "" : "s")}");
                    return errors == 0 ? 0 : 1;
                }
                case "configure" when a.Count > 1:
                    return ConfigurePlugin(a[1], a.Skip(2).ToList());
                case "remove" or "uninstall" when a.Count > 1:
                    Console.WriteLine(PluginManager.Uninstall(a[1]) ? $"Removed plugin {a[1]}" : $"Plugin {a[1]} is not installed");
                    return 0;
                case "enable" when a.Count > 1:
                    Console.WriteLine(PluginManager.SetEnabled(a[1], true) ? $"Enabled {a[1]}" : $"Plugin {a[1]} is not installed");
                    return 0;
                case "disable" when a.Count > 1:
                    Console.WriteLine(PluginManager.SetEnabled(a[1], false) ? $"Disabled {a[1]}" : $"Plugin {a[1]} is not installed");
                    return 0;
                case "marketplace":
                    var sub = a.Count > 1 ? a[1] : "list";
                    if (sub == "add" && a.Count > 2)
                    {
                        var m = PluginManager.AddMarketplace(a[2], cwd);
                        Console.WriteLine($"✓ Added marketplace {m.Name} with {m.Plugins.Count} plugins");
                        return 0;
                    }
                    if (sub == "remove" && a.Count > 2)
                    {
                        Console.WriteLine(PluginManager.RemoveMarketplace(a[2]) ? $"Removed marketplace {a[2]}" : "Not found");
                        return 0;
                    }
                    foreach (var mp in PluginManager.ListMarketplaces())
                    {
                        Console.WriteLine($"{mp.Name}  ({mp.Source})");
                        foreach (var e in mp.Plugins) Console.WriteLine($"    {e.Name,-24} {e.Description}");
                    }
                    return 0;
                default:
                    var installed = PluginManager.ListInstalled();
                    if (installed.Count == 0) Console.WriteLine("No plugins installed. Install with: dotcode plugin install <path|git-url|name@marketplace>");
                    foreach (var pl in installed)
                        Console.WriteLine($"{(pl.Enabled ? "●" : "○")} {pl.Id,-30} v{pl.Version,-8} {pl.Description}");
                    return 0;
            }
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    /// <summary><c>dotcode plugin configure &lt;name&gt; [KEY=VALUE…]</c>: sets a plugin's userConfig options (prompting
    /// for each when no pairs are given and stdin is a terminal). Sensitive values are read without echo.</summary>
    private static int ConfigurePlugin(string name, List<string> pairs)
    {
        var plugin = PluginManager.ListInstalled().FirstOrDefault(p => p.Name == name);
        if (plugin is null) { Console.Error.WriteLine($"Plugin {name} is not installed"); return 1; }
        var options = PluginConfig.Options(PluginManager.ReadManifest(plugin.RootDir));
        if (options.Count == 0) { Console.WriteLine($"{name} has no options to configure"); return 0; }
        var values = PluginConfig.Load(name);
        if (pairs.Count == 0 && Console.IsInputRedirected)
        {
            foreach (var o in options)
                Console.WriteLine($"{o.Key,-20} {(values.ContainsKey(o.Key) ? (o.Sensitive ? "(set)" : values[o.Key]) : o.Default is { } d ? $"(default {d})" : o.Required ? "(required, not set)" : "(not set)")}  {o.Description}");
            return 0;
        }
        if (pairs.Count > 0)
        {
            foreach (var pair in pairs)
            {
                var eq = pair.IndexOf('=');
                var option = eq > 0 ? options.FirstOrDefault(o => o.Key == pair[..eq]) : null;
                if (option is null) { Console.Error.WriteLine($"Unknown option '{(eq > 0 ? pair[..eq] : pair)}' (options: {string.Join(", ", options.Select(o => o.Key))})"); return 2; }
                var value = pair[(eq + 1)..];
                if (PluginConfig.Validate(option, value) is { } problem) { Console.Error.WriteLine($"{option.Key}: {problem}"); return 2; }
                values[option.Key] = value;
            }
        }
        else
        {
            foreach (var o in options)
            {
                var current = values.TryGetValue(o.Key, out var c) ? (o.Sensitive ? "set" : c) : o.Default;
                Console.Write($"{o.Title}{(o.Description is { } desc ? $" — {desc}" : "")}{(current is not null ? $" [{current}]" : "")}: ");
                var input = o.Sensitive ? ReadSecret() : Console.ReadLine();
                if (string.IsNullOrEmpty(input)) continue;
                if (PluginConfig.Validate(o, input) is { } problem) { Console.Error.WriteLine($"{o.Key}: {problem}"); return 2; }
                values[o.Key] = input;
            }
        }
        PluginConfig.Save(name, values);
        var missing = options.Where(o => o.Required && !values.ContainsKey(o.Key) && o.Default is null).Select(o => o.Key).ToList();
        Console.WriteLine(missing.Count == 0 ? $"✓ Saved configuration for {name}" : $"Saved; still missing: {string.Join(", ", missing)}");
        return missing.Count == 0 ? 0 : 1;
    }

    private static string ReadSecret()
    {
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }

    /// <summary><c>dotcode workflow list | validate [name]</c> (<c>run</c> is turned into a headless run by the option parser).</summary>
    private static int Workflow(List<string> a, string cwd)
    {
        var registry = ExtensionRegistry.Load(DotCodePaths.FindProjectRoot(cwd), new SettingsLoader(cwd).Load());
        var problems = registry.Errors.Where(e => e.Contains($"{Path.DirectorySeparatorChar}workflows{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                               || e.Contains("/workflows/", StringComparison.Ordinal)).ToList();
        switch (a.FirstOrDefault() ?? "list")
        {
            case "validate":
            {
                var name = a.Skip(1).FirstOrDefault();
                if (name is not null && !registry.Workflows.ContainsKey(name) && problems.Count == 0)
                {
                    Console.Error.WriteLine($"Unknown workflow: {name}");
                    return 1;
                }
                foreach (var p in problems) Console.WriteLine($"✗ {p}");
                foreach (var wf in registry.Workflows.Values.Where(w => name is null || w.QualifiedName == name))
                {
                    var warnings = wf.Steps.Where(s => s.Agent is { } ag && !registry.Agents.ContainsKey(ag)).Select(s => $"step \"{s.Title}\": unknown agent \"{s.Agent}\"").ToList();
                    foreach (var w in warnings) Console.WriteLine($"✗ {wf.FilePath}: {w}");
                    if (warnings.Count == 0) Console.WriteLine($"✓ {wf.QualifiedName} ({wf.Steps.Count} steps)");
                    else problems.AddRange(warnings);
                }
                return problems.Count == 0 ? 0 : 1;
            }
            case "list":
                if (registry.Workflows.Count == 0) Console.WriteLine("No workflows. Add .dotcode/workflows/<name>.md (one \"## Step\" section per step).");
                foreach (var wf in registry.Workflows.Values)
                    Console.WriteLine($"{wf.QualifiedName,-28} {wf.Steps.Count,2} steps  {wf.Description}");
                foreach (var p in problems) Console.WriteLine($"✗ {p}");
                return problems.Count == 0 ? 0 : 1;
            default:
                Console.Error.WriteLine("Usage: dotcode workflow list | validate [name] | run <name> [args]");
                return 2;
        }
    }

    private static int Config(List<string> a, string cwd)
    {
        var sub = a.FirstOrDefault() ?? "list";
        var global = a.Contains("-g") || a.Contains("--global");
        var args = a.Where(x => x is not ("-g" or "--global")).ToList();
        var path = global ? DotCodePaths.UserSettings : DotCodePaths.ProjectSettings(DotCodePaths.FindProjectRoot(cwd));
        switch (sub)
        {
            case "set" when args.Count >= 3:
                JsonNode? value;
                try { value = JsonNode.Parse(args[2]); }
                catch (System.Text.Json.JsonException) { value = JsonValue.Create(args[2]); }
                SettingsLoader.SetValue(path, args[1], value);
                Console.WriteLine($"Set {args[1]} in {path}");
                return 0;
            case "get" when args.Count >= 2:
            {
                var loader = new SettingsLoader(cwd);
                var settings = loader.Load();
                var node = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(settings, SettingsJsonContext.Default.Settings));
                foreach (var part in args[1].Split('.')) node = node?[part];
                Console.WriteLine(node?.ToJsonString() ?? "(not set)");
                return 0;
            }
            default:
            {
                var loader = new SettingsLoader(cwd);
                var settings = loader.Load();
                Console.WriteLine("Settings sources (low → high precedence):");
                foreach (var s in loader.Sources) Console.WriteLine($"  {(s.Exists ? "●" : "○")} {s.Scope,-8} {s.Path}");
                foreach (var e in loader.Errors) Console.WriteLine($"  ! {e}");
                Console.WriteLine();
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(settings, SettingsJsonContext.Default.Settings));
                return 0;
            }
        }
    }

    /// <summary>dotcode update [--check] [--version X] [--prerelease]</summary>
    private static async Task<int> Update(List<string> a, CancellationToken ct)
    {
        var checkOnly = a.Contains("--check");
        var pre = a.Contains("--prerelease");
        var versionIndex = a.IndexOf("--version");
        var wanted = versionIndex >= 0 && versionIndex + 1 < a.Count ? a[versionIndex + 1] : null;
        Console.WriteLine($"Current version: {AppInfo.Version} ({Releases.CurrentRid()})");
        ReleaseInfo? release;
        try { release = await Releases.FindAsync(wanted, pre, ct); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"error: could not check for updates: {ex.Message}");
            return 1;
        }
        if (release is null) { Console.Error.WriteLine(wanted is null ? "No DotCode release found." : $"Release {wanted} not found."); return 1; }
        var newer = Releases.IsNewer(release.Version, AppInfo.Version);
        Console.WriteLine($"{(wanted is null ? "Latest" : "Requested")} release: {release.Version}  {release.HtmlUrl}");
        if (wanted is null && !newer) { Console.WriteLine("DotCode is up to date."); return 0; }
        if (checkOnly) { Console.WriteLine($"Run `dotcode update` to install {release.Version}."); return 0; }

        var (native, path, hint) = Releases.InstallKind();
        if (!native || path is null) { Console.WriteLine(hint); return 0; }
        try
        {
            var message = await Releases.InstallAsync(release, Releases.CurrentRid(), path, m => Console.WriteLine(m), ct);
            Console.WriteLine(message);
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: update failed: {ex.Message}");
            if (ex is UnauthorizedAccessException) Console.Error.WriteLine($"  {path} is not writable; re-run the installer or use sudo.");
            return 1;
        }
    }

    private static int Worktree(List<string> a, string cwd)
    {
        var repo = Worktrees.RepoRoot(cwd);
        if (repo is null) { Console.Error.WriteLine("error: not inside a git repository"); return 1; }
        var list = Worktrees.List(cwd);
        switch (a.FirstOrDefault() ?? "list")
        {
            case "list" or "ls":
                if (list.Count == 0) { Console.WriteLine("No DotCode worktrees. Start one with: dotcode --worktree [name]"); return 0; }
                foreach (var (name, path, branch) in list)
                {
                    var status = Worktrees.Git(path, "status --porcelain").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                    var ahead = Worktrees.Git(repo, $"rev-list --count HEAD..{branch}").Output.Trim();
                    Console.WriteLine($"  {name,-28} {branch,-36} {(status > 0 ? $"{status} changed file(s)" : "clean")}, {ahead} commit(s) ahead");
                }
                return 0;
            case "remove" or "rm" when a.Count >= 2:
            {
                var name = a[1];
                if (!list.Any(w => w.Name == name)) { Console.Error.WriteLine($"error: no DotCode worktree named '{name}'"); return 1; }
                var keepBranch = a.Contains("--keep-branch");
                if (!Worktrees.Remove(repo, name, deleteBranch: !keepBranch)) { Console.Error.WriteLine($"error: could not remove worktree '{name}'"); return 1; }
                Console.WriteLine($"Removed worktree {name}{(keepBranch ? $" (kept branch {Worktrees.BranchPrefix}{name})" : "")}");
                return 0;
            }
            case "prune":
            {
                // Remove worktrees without uncommitted changes whose branch has nothing that is not already in HEAD.
                var removed = 0;
                foreach (var (name, path, branch) in list)
                {
                    var dirty = Worktrees.Git(path, "status --porcelain").Output.Trim().Length > 0;
                    var ahead = Worktrees.Git(repo, $"rev-list --count HEAD..{branch}").Output.Trim();
                    if (dirty || ahead != "0") { Console.WriteLine($"  kept    {name} ({(dirty ? "uncommitted changes" : ahead + " unmerged commit(s)")})"); continue; }
                    if (Worktrees.Remove(repo, name)) { Console.WriteLine($"  removed {name}"); removed++; }
                }
                Console.WriteLine($"{removed} worktree(s) removed.");
                return 0;
            }
            default:
                Console.Error.WriteLine("usage: dotcode worktree list | remove <name> [--keep-branch] | prune");
                return 2;
        }
    }

    /// <summary>End of a --worktree session: an untouched worktree is removed, otherwise it is kept with next steps.</summary>
    public static void FinishSessionWorktree(WorktreeInfo wt)
    {
        try
        {
            var (dirty, commits) = Worktrees.Changes(wt);
            if (!dirty && commits == 0)
            {
                Worktrees.Remove(wt.RepoRoot, wt.Name);
                Console.Error.WriteLine($"Removed worktree {wt.Name} (no changes).");
                return;
            }
            var what = string.Join(", ", new[] { commits > 0 ? $"{commits} commit(s)" : null, dirty ? "uncommitted changes" : null }.Where(x => x is not null));
            Console.Error.WriteLine($"Worktree kept: {wt.Path} (branch {wt.Branch}: {what}).");
            Console.Error.WriteLine($"  Continue:  dotcode --worktree {wt.Name} -c");
            Console.Error.WriteLine($"  Merge:     git merge {wt.Branch}   ·   Remove: dotcode worktree remove {wt.Name}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Console.Error.WriteLine($"warning: could not check worktree {wt.Name}: {ex.Message}");
        }
    }

    private static int Audit(List<string> a, string cwd)
    {
        var sub = a.FirstOrDefault() ?? "verify";
        var file = a.Skip(1).FirstOrDefault();
        if (file is null)
        {
            var configured = new SettingsLoader(cwd).Load().Audit?.Path;
            file = DotCode.Engine.Observability.AuditLog.Create(new Settings { Audit = new AuditSettings { Enabled = true, Path = configured } })?.FilePath;
        }
        if (file is null) { Console.Error.WriteLine("error: no audit log path"); return 1; }
        if (sub == "path") { Console.WriteLine(file); return 0; }
        var result = DotCode.Engine.Observability.AuditLog.Verify(file);
        Console.WriteLine(result.Ok
            ? $"✓ {file}: {result.Message}"
            : $"✗ {file}: {(result.BrokenAtLine is { } l ? $"line {l}: " : "")}{result.Message} ({result.Entries} valid entries before it)");
        return result.Ok ? 0 : 1;
    }

    private static async Task<int> Doctor(CliOptions options, CancellationToken ct)
    {
        Console.WriteLine($"DotCode {AppInfo.Version} — {AppInfo.Credit}\n");
        Console.WriteLine($"  Runtime:        .NET {Environment.Version} ({System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier})");
        Console.WriteLine($"  Native AOT:     {(!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "yes" : "no (JIT)")}");
        Console.WriteLine($"  Executable:     {Environment.ProcessPath}");
        Console.WriteLine($"  Config dir:     {DotCodePaths.UserDir}");
        Console.WriteLine($"  Bash:           {ProcessRunner.BashPath ?? "not found (Bash tool disabled)"}");
        Console.WriteLine($"  PowerShell:     {ProcessRunner.PowerShellPath}");
        Console.WriteLine($"  ripgrep:        {ProcessRunner.FindOnPath("rg") ?? "not found (managed search fallback)"}");
        Console.WriteLine($"  Sandbox:        {DotCode.Engine.Sandbox.ShellSandbox.Available switch { DotCode.Engine.Sandbox.SandboxKind.Bubblewrap => "bubblewrap (file-system isolation)", DotCode.Engine.Sandbox.SandboxKind.Seatbelt => "sandbox-exec (file-system isolation)", DotCode.Engine.Sandbox.SandboxKind.JobObject => "Windows Job Object (process containment only)", _ => "not available (Linux: install bubblewrap)" }}");
        Console.WriteLine($"  git:            {ProcessRunner.FindOnPath("git") ?? "not found"}");
        await using var runtime = AgentRuntime.Create(options.Runtime, connectMcp: false);
        Console.WriteLine($"  Project root:   {runtime.ProjectRoot}");
        Console.WriteLine($"  Main model:     {runtime.MainModelReference}");
        Console.WriteLine($"  Providers:      {string.Join(", ", runtime.Router.Providers.Keys.Where(k => k != "mock"))}");
        Console.WriteLine($"  Memory files:   {runtime.Memory.Count}");
        Console.WriteLine($"  Lang. servers:  {(runtime.Lsp.Enabled ? string.Join("  ", runtime.Lsp.Servers.Select(s => (s.Available ? "✓ " : "✗ ") + s.Name)) : "disabled (lsp.enabled = false)")}");
        Console.WriteLine($"  Skills:         {runtime.Extensions.Skills.Count}   Commands: {runtime.Extensions.Commands.Count}   Agents: {runtime.Extensions.Agents.Count}   Plugins: {runtime.Extensions.Plugins.Count}");
        var issues = DotCode.Engine.Diagnostics.ConfigDiagnostics.Check(runtime);
        Console.WriteLine();
        if (issues.Count == 0) Console.WriteLine("  Configuration:  ✓ no issues");
        else
        {
            Console.WriteLine($"  Configuration:  {issues.Count} issue{(issues.Count == 1 ? "" : "s")}");
            foreach (var i in issues) Console.WriteLine($"    {(i.Level == DotCode.Engine.Diagnostics.IssueLevel.Error ? "✗" : "!")} [{i.Area}] {i.Message}");
        }
        Console.WriteLine();
        try
        {
            var model = runtime.Router.Resolve(runtime.MainModelReference);
            Console.Write($"  Checking {model.Qualified} … ");
            var request = new DotCode.Abstractions.ModelRequest
            {
                Model = model.Model,
                Messages = [DotCode.Abstractions.Message.User("Reply with the single word: ok")],
                MaxOutputTokens = 2000,
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var text = new System.Text.StringBuilder();
            await foreach (var ev in model.Provider.StreamAsync(request, ct))
                if (ev is DotCode.Abstractions.TextDelta td) text.Append(td.Text);
            Console.WriteLine($"✓ {TextUtil.FirstLine(text.ToString().Trim(), 40)} ({sw.ElapsedMilliseconds}ms)");
            return issues.Any(i => i.Level == DotCode.Engine.Diagnostics.IssueLevel.Error) ? 1 : 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ {ex.Message}");
            return 1;
        }
    }
}
