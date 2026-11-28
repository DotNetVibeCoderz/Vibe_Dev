using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Engine.Util;

namespace DotCode.Engine.Hooks;

public static class HookEvents
{
    public const string PreToolUse = "PreToolUse";
    public const string PostToolUse = "PostToolUse";
    public const string UserPromptSubmit = "UserPromptSubmit";
    public const string Stop = "Stop";
    public const string SubagentStop = "SubagentStop";
    public const string SessionStart = "SessionStart";
    public const string SessionEnd = "SessionEnd";
    public const string Notification = "Notification";
    public const string PreCompact = "PreCompact";
    /// <summary>After a tool call failed (tool error); <see cref="PostToolUse"/> runs only for successful calls.</summary>
    public const string PostToolUseFailure = "PostToolUseFailure";
    /// <summary>Before a permission prompt is shown; a hook may allow or deny on the user's behalf.</summary>
    public const string PermissionRequest = "PermissionRequest";
    /// <summary>After a tool call was denied (rule, auto mode, denyInsteadOfPrompting); <c>retry: true</c> tells the model it may try again.</summary>
    public const string PermissionDenied = "PermissionDenied";
    public const string PostCompact = "PostCompact";
    /// <summary>A turn ended because of a model/API error (output is ignored).</summary>
    public const string StopFailure = "StopFailure";
    /// <summary>A subagent is starting; additionalContext is given to the subagent.</summary>
    public const string SubagentStart = "SubagentStart";

    /// <summary>A memory/instructions file (DOTCODE.md, CLAUDE.md, AGENTS.md…) was loaded; matcher: load reason.</summary>
    public const string InstructionsLoaded = "InstructionsLoaded";
    /// <summary>The shell's working directory changed (a <c>cd</c> in Bash/PowerShell).</summary>
    public const string CwdChanged = "CwdChanged";
    /// <summary>A file in the project changed on disk; matcher: file name (e.g. <c>.env|package.json</c>).</summary>
    public const string FileChanged = "FileChanged";
    /// <summary>A settings file changed; matcher: user_settings | project_settings | local_settings.</summary>
    public const string ConfigChange = "ConfigChange";
    /// <summary>Before a subagent worktree is created (exit 2 blocks it) / after an unchanged one was removed.</summary>
    public const string WorktreeCreate = "WorktreeCreate";
    public const string WorktreeRemove = "WorktreeRemove";
    /// <summary>Before a task is created / marked completed with the Task tools (exit 2 refuses, reason to the model).</summary>
    public const string TaskCreated = "TaskCreated";
    public const string TaskCompleted = "TaskCompleted";
    /// <summary>Before a <c>!`command`</c> in a skill or custom command runs (exit 2 skips it); matcher: the command.</summary>
    public const string PreSkillShellCommand = "PreSkillShellCommand";

    public static readonly string[] All = [PreToolUse, PostToolUse, PostToolUseFailure, PermissionRequest, PermissionDenied, UserPromptSubmit,
        Stop, StopFailure, SubagentStart, SubagentStop, SessionStart, SessionEnd, Notification, PreCompact, PostCompact,
        InstructionsLoaded, CwdChanged, FileChanged, ConfigChange, WorktreeCreate, WorktreeRemove, TaskCreated, TaskCompleted, PreSkillShellCommand];
}

/// <summary>Aggregated result of the hooks that ran for one event.</summary>
public sealed class HookOutcome
{
    /// <summary>Block the action (exit code 2 or <c>"decision":"block"</c>); <see cref="Reason"/> is fed back to the model.</summary>
    public bool Block { get; set; }
    public string? Reason { get; set; }
    /// <summary>PreToolUse permission override: allow | deny | ask.</summary>
    public string? PermissionDecision { get; set; }
    public JsonElement? UpdatedInput { get; set; }
    /// <summary>Extra context injected into the conversation (UserPromptSubmit, SessionStart, PostToolUse).</summary>
    public List<string> AdditionalContext { get; } = [];
    /// <summary><c>"continue": false</c> stops the agent entirely.</summary>
    public bool StopAgent { get; set; }
    public string? StopReason { get; set; }
    public List<string> SystemMessages { get; } = [];
    public int HooksRun { get; set; }
    /// <summary>PermissionDenied: a hook said the model may retry the call.</summary>
    public bool Retry { get; set; }

    public static readonly HookOutcome None = new();
}

/// <summary>Runs command hooks configured in settings (Claude Code compatible format and JSON I/O contract):
/// the event payload is written to stdin as JSON; exit 0 = success (stdout may contain a JSON decision),
/// exit 2 = block with stderr as the reason, other codes = non-blocking error.</summary>
public sealed class HookRunner(Dictionary<string, List<HookMatcher>> hooks, string cwd, bool disabled = false)
{
    public Dictionary<string, List<HookMatcher>> Hooks { get; } = hooks;

    public bool Has(string eventName) => !disabled && Hooks.TryGetValue(eventName, out var m) && m.Count > 0;

    /// <summary>Calls an MCP tool for <c>mcp_tool</c> hooks: (server, tool, arguments) → (text, isError). Set by the
    /// runtime; without it mcp_tool hooks fail.</summary>
    public Func<string, string, JsonElement, CancellationToken, Task<(string Text, bool IsError)>>? McpToolCaller { get; set; }

    public static HookRunner Create(Settings settings, Dictionary<string, List<HookMatcher>> pluginHooks, string cwd)
    {
        var merged = new Dictionary<string, List<HookMatcher>>(StringComparer.Ordinal);
        foreach (var source in new[] { settings.Hooks, pluginHooks })
        {
            if (source is null) continue;
            foreach (var (ev, matchers) in source)
            {
                if (!merged.TryGetValue(ev, out var list)) merged[ev] = list = [];
                list.AddRange(matchers);
            }
        }
        return new HookRunner(merged, cwd, settings.DisableAllHooks == true);
    }

    public async Task<HookOutcome> RunAsync(string eventName, string? matchValue, Action<Utf8JsonWriter> writePayload, string sessionId, string transcriptPath, CancellationToken ct)
    {
        if (disabled || !Hooks.TryGetValue(eventName, out var matchers)) return HookOutcome.None;
        var commands = matchers.Where(m => MatcherApplies(m.Matcher, matchValue)).SelectMany(m => m.Hooks)
            .Where(h => h.Type switch
            {
                "command" => h.Command.Length > 0, "http" => h.Url is { Length: > 0 }, "mcp_tool" => h.Server is { Length: > 0 } && h.Tool is { Length: > 0 }, _ => false,
            }).ToList();
        if (commands.Count == 0) return HookOutcome.None;

        var payload = DotCodeJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("session_id", sessionId);
            w.WriteString("transcript_path", transcriptPath);
            w.WriteString("cwd", cwd);
            w.WriteString("hook_event_name", eventName);
            writePayload(w);
            w.WriteEndObject();
        }).GetRawText();

        var outcome = new HookOutcome();
        // Hooks for the same event run in parallel.
        var results = await Task.WhenAll(commands.Select(h => RunOne(h, payload, ct))).ConfigureAwait(false);
        foreach (var (hook, result) in commands.Zip(results))
        {
            outcome.HooksRun++;
            if (result.Failed && string.Equals(hook.OnFailure, "block", StringComparison.OrdinalIgnoreCase))
            {
                outcome.Block = true;
                var why = result.Stderr.Trim().Length > 0 ? result.Stderr.Trim() : $"exit code {result.Code}";
                outcome.Reason = Join(outcome.Reason, $"{eventName} hook failed (onFailure: block): {why}");
                continue;
            }
            Apply(outcome, eventName, result);
        }
        return outcome;
    }

    private static bool MatcherApplies(string? matcher, string? value)
    {
        if (string.IsNullOrEmpty(matcher) || matcher == "*" || value is null) return true;
        if (matcher.All(c => char.IsLetterOrDigit(c) || c is '_' or '|'))
            return matcher.Split('|').Any(m => string.Equals(m, value, StringComparison.Ordinal));
        try { return Regex.IsMatch(value, "^(?:" + matcher + ")$"); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Hook output kept per stream; anything beyond is drained and dropped so a runaway hook can't flood
    /// memory or the model's context.</summary>
    public const int MaxOutputChars = 50_000;

    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly record struct HookRun(int Code, string Stdout, string Stderr, bool Failed);

    private Task<HookRun> RunOne(HookCommand hook, string payload, CancellationToken ct) => hook.Type switch
    {
        "http" => RunHttp(hook, payload, ct),
        "mcp_tool" => RunMcpTool(hook, payload, ct),
        _ => RunCommand(hook, payload, ct),
    };

    /// <summary><c>mcp_tool</c> hooks call a tool of a connected MCP server. Arguments are the hook's <c>input</c>
    /// (default: the event payload); the tool's text result is read like a command's stdout, a tool error fails the hook.</summary>
    private async Task<HookRun> RunMcpTool(HookCommand hook, string payload, CancellationToken ct)
    {
        if (McpToolCaller is not { } call) return new HookRun(1, "", "mcp_tool hooks need MCP servers (not available here)", true);
        var seconds = hook.Timeout ?? 60;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var args = hook.Input is { ValueKind: JsonValueKind.Object } input ? input : DotCodeJson.Parse(payload);
            var (text, isError) = await call(hook.Server!, hook.Tool!, args, linked.Token).ConfigureAwait(false);
            if (text.Length > MaxOutputChars) text = text[..MaxOutputChars];
            return isError ? new HookRun(1, "", $"mcp__{hook.Server}__{hook.Tool}: {TextUtil.FirstLine(text, 300)}", true) : new HookRun(0, text, "", false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HookRun(1, "", $"hook timed out after {seconds}s: mcp__{hook.Server}__{hook.Tool}", true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or KeyNotFoundException)
        {
            return new HookRun(1, "", $"mcp_tool hook failed: {ex.Message}", true);
        }
    }

    private static async Task<HookRun> RunHttp(HookCommand hook, string payload, CancellationToken ct)
    {
        var seconds = hook.Timeout ?? 60;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, hook.Url) { Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json") };
            foreach (var (name, value) in hook.Headers ?? [])
                request.Headers.TryAddWithoutValidation(name, ExpandAllowedEnv(value, hook.AllowedEnvVars));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            var body = await ReadCappedAsync(new StreamReader(stream), linked.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return new HookRun(0, body, "", false);
            var detail = body.Length > 0 ? ": " + TextUtil.FirstLine(body, 300) : "";
            return new HookRun(1, "", $"HTTP {(int)response.StatusCode} from {hook.Url}{detail}", true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HookRun(1, "", $"hook timed out after {seconds}s: {hook.Url}", true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or UriFormatException)
        {
            return new HookRun(1, "", $"hook request failed: {ex.Message}", true);
        }
    }

    /// <summary>Expands <c>$NAME</c> and <c>${NAME}</c> for allow-listed variables; other references become empty so
    /// a header can never leak an environment variable the hook author didn't name.</summary>
    public static string ExpandAllowedEnv(string value, IReadOnlyCollection<string>? allowed) =>
        Regex.Replace(value, @"\$(?:\{([A-Za-z_][A-Za-z0-9_]*)\}|([A-Za-z_][A-Za-z0-9_]*))", m =>
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return allowed is not null && allowed.Contains(name) ? Environment.GetEnvironmentVariable(name) ?? "" : "";
        });

    private static async Task<string> ReadCappedAsync(TextReader reader, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var buffer = new char[8192];
        var truncated = false;
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            var room = MaxOutputChars - sb.Length;
            if (room > 0) sb.Append(buffer, 0, Math.Min(room, n));
            if (n > room) truncated = true;
        }
        if (truncated) sb.Append($"\n… [hook output truncated at {MaxOutputChars:N0} characters]");
        return sb.ToString();
    }

    private async Task<HookRun> RunCommand(HookCommand hook, string payload, CancellationToken ct)
    {
        ProcessStartInfo psi;
        if (ProcessRunner.BashPath is { } bash)
        {
            psi = new ProcessStartInfo(bash) { WorkingDirectory = cwd };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(hook.Command);
        }
        else if (OperatingSystem.IsWindows())
        {
            psi = new ProcessStartInfo("cmd.exe") { WorkingDirectory = cwd };
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(hook.Command);
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = cwd };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(hook.Command);
        }
        psi.Environment["DOTCODE_PROJECT_DIR"] = cwd;
        psi.Environment["CLAUDE_PROJECT_DIR"] = cwd;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;

        try
        {
            using var p = Process.Start(psi);
            if (p is null) return new HookRun(1, "", "failed to start hook", true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(hook.Timeout ?? 60));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            // Read while writing: a hook that prints before reading stdin must not deadlock on a full pipe.
            var stdout = ReadCappedAsync(p.StandardOutput, linked.Token);
            var stderr = ReadCappedAsync(p.StandardError, linked.Token);
            // Hooks that don't read stdin may exit before we finish writing: that's fine.
            try
            {
                await p.StandardInput.WriteAsync(payload).ConfigureAwait(false);
                p.StandardInput.Close();
            }
            catch (IOException) { }
            try
            {
                await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                var o = await stdout.ConfigureAwait(false);
                var e = await stderr.ConfigureAwait(false);
                return new HookRun(p.ExitCode, o, e, p.ExitCode is not (0 or 2));
            }
            catch (OperationCanceledException)
            {
                ProcessRunner.Kill(p);
                if (ct.IsCancellationRequested) throw;
                return new HookRun(1, "", $"hook timed out after {hook.Timeout ?? 60}s: {hook.Command}", true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HookRun(1, "", $"hook failed: {ex.Message}", true);
        }
    }

    private static void Apply(HookOutcome outcome, string eventName, HookRun r)
    {
        if (r.Code == 2)
        {
            outcome.Block = true;
            outcome.Reason = Join(outcome.Reason, r.Stderr.Trim().Length > 0 ? r.Stderr.Trim() : "Blocked by hook");
            return;
        }
        var stdout = r.Stdout.Trim();
        if (r.Code != 0)
        {
            if (r.Stderr.Trim().Length > 0) outcome.SystemMessages.Add($"{eventName} hook error: {r.Stderr.Trim()}");
            return;
        }
        if (stdout.StartsWith('{'))
        {
            try
            {
                var json = DotCodeJson.Parse(stdout);
                if (json.GetBool("continue") == false)
                {
                    outcome.StopAgent = true;
                    outcome.StopReason = json.GetString("stopReason");
                }
                if (json.GetString("systemMessage") is { } sm) outcome.SystemMessages.Add(sm);
                if (json.GetString("decision") is "block")
                {
                    outcome.Block = true;
                    outcome.Reason = Join(outcome.Reason, json.GetString("reason") ?? "Blocked by hook");
                }
                if (json.GetProp("hookSpecificOutput") is { } hso)
                {
                    if (hso.GetString("permissionDecision") is { } pd)
                    {
                        outcome.PermissionDecision = pd;
                        if (pd == "deny") { outcome.Block = true; outcome.Reason = Join(outcome.Reason, hso.GetString("permissionDecisionReason") ?? "Denied by hook"); }
                    }
                    if (hso.GetProp("updatedInput") is { } ui) outcome.UpdatedInput = ui.Clone();
                    // PermissionRequest: {"decision": {"behavior": "allow"|"deny", "updatedInput": ..., "message": ...}}
                    if (hso.GetProp("decision") is { ValueKind: JsonValueKind.Object } d && d.GetString("behavior") is { } behavior)
                    {
                        outcome.PermissionDecision = behavior;
                        if (d.GetProp("updatedInput") is { } dui) outcome.UpdatedInput = dui.Clone();
                        if (behavior == "deny") { outcome.Block = true; outcome.Reason = Join(outcome.Reason, d.GetString("message") ?? "Denied by PermissionRequest hook"); }
                    }
                    if (hso.GetBool("retry") == true) outcome.Retry = true;
                    if (hso.GetString("additionalContext") is { Length: > 0 } ac) outcome.AdditionalContext.Add(ac);
                }
                return;
            }
            catch (JsonException) { }
        }
        // Plain stdout of UserPromptSubmit / SessionStart hooks is added as context.
        if (stdout.Length > 0 && eventName is HookEvents.UserPromptSubmit or HookEvents.SessionStart)
            outcome.AdditionalContext.Add(stdout);
    }

    private static string Join(string? a, string b) => a is null ? b : a + "\n" + b;
}
