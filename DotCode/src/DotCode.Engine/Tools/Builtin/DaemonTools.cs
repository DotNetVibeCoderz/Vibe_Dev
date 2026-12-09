using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Daemon;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>Manages the persistent scheduler daemon (here or on another machine over SSH): install, status, jobs.
/// Unlike CronCreate, these jobs survive the session and run without DotCode open.</summary>
public sealed class SchedulerTool : Tool
{
    public override string Name => "Scheduler";
    public override string Description => """
        Manages DotCode's persistent scheduler daemon, which runs jobs (prompts run headless, or shell commands) on a schedule even when no DotCode session is open — unlike CronCreate, whose jobs end with the session. Actions: status (installed? running? healthy? jobs and their last runs), install / uninstall (purge=true also deletes jobs and logs) (register the background service: Windows login entry, systemd user unit, macOS LaunchAgent), start, stop, restart, add, list, remove, enable, disable, run_now, logs. Set host ("user@server") to do any of this on another machine over SSH (key-based auth; install_cli=true installs DotCode there first). Prompt jobs run with the daemon machine's settings and keys; give them permission_mode/allowed_tools when they must edit files or run commands unattended.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "action":{"type":"string","enum":["status","install","uninstall","start","stop","restart","add","list","remove","enable","disable","run_now","logs"]},
          "host":{"type":"string","description":"user@host to manage over SSH (default: this machine)"},
          "port":{"type":"integer"},
          "identity":{"type":"string","description":"SSH private key file"},
          "install_cli":{"type":"boolean","description":"Install DotCode on the remote host if missing"},
          "purge":{"type":"boolean","description":"With uninstall: also delete all jobs, state and run logs"},
          "id":{"type":"string","description":"Job id or name (remove/enable/disable/run_now/logs)"},
          "name":{"type":"string"},
          "prompt":{"type":"string","description":"add: prompt to run headless"},
          "command":{"type":"string","description":"add: shell command to run instead of a prompt"},
          "cron":{"type":"string","description":"add: 5-field cron, local time of the daemon machine"},
          "every":{"type":"string","description":"add: interval such as 30m, 2h, 1d"},
          "daily":{"type":"string","description":"add: HH:MM every day"},
          "at":{"type":"string","description":"add: one-time run, \"yyyy-MM-dd HH:mm\", \"HH:mm\" or \"+30m\""},
          "cwd":{"type":"string","description":"add: working directory (default: current)"},
          "model":{"type":"string"},
          "permission_mode":{"type":"string","description":"add: default | acceptEdits | plan | bypassPermissions"},
          "allowed_tools":{"type":"array","items":{"type":"string"},"description":"add: permission rules allowed without asking, e.g. [\"Bash(git *)\",\"Edit\"]"},
          "timeout_minutes":{"type":"integer"}},
         "required":["action"]}
        """);

    private static bool ReadOnlyAction(JsonElement input) => input.GetString("action") is "status" or "list" or "logs";

    public override bool IsReadOnly(JsonElement input) => ReadOnlyAction(input) && input.GetString("host") is null;
    public override bool IsEnabled(AgentSession session) => !session.IsSubagent;

    public override string DisplayName(JsonElement input, AgentSession s)
    {
        var action = input.GetString("action") ?? "status";
        var target = input.GetString("id") ?? input.GetString("name");
        return $"Scheduler({action}{(target is null ? "" : " " + target)}{(input.GetString("host") is { } h ? " @" + h : "")})";
    }

    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession session) =>
        IsReadOnly(input) ? new(PermissionKind.None) : new(PermissionKind.Other, $"{input.GetString("action")}{(input.GetString("host") is { } h ? "@" + h : "")}");

    public override (string Title, string? Detail, string? Diff) DescribeForPermission(JsonElement input, AgentSession session)
    {
        var args = BuildArgs(input, session.Cwd, out var group);
        return (DisplayName(input, session), "dotcode " + group + " " + string.Join(' ', args.Select(DaemonService.ShQuote)), null);
    }

    internal static List<string> BuildArgs(JsonElement input, string cwd, out string group)
    {
        var action = input.GetString("action") ?? "status";
        var args = new List<string>();
        group = action is "status" or "install" or "uninstall" or "start" or "stop" or "restart" ? "daemon" : "schedule";
        switch (action)
        {
            case "add":
                args.Add("add");
                void Opt(string flag, string? value) { if (value is { Length: > 0 }) { args.Add(flag); args.Add(value); } }
                Opt("--name", input.GetString("name"));
                Opt("--cron", input.GetString("cron"));
                Opt("--every", input.GetString("every"));
                Opt("--daily", input.GetString("daily"));
                Opt("--at", input.GetString("at"));
                // A remote job runs in the remote user's home unless a cwd is given.
                Opt("--cwd", input.GetString("cwd") ?? (input.GetString("host") is null ? cwd : null));
                Opt("--model", input.GetString("model"));
                Opt("--permission-mode", input.GetString("permission_mode"));
                if (input.GetProp("allowed_tools") is { ValueKind: JsonValueKind.Array } tools)
                    Opt("--allowed-tools", string.Join(',', tools.EnumerateArray().Select(t => t.GetString()).OfType<string>()));
                if (input.GetProp("timeout_minutes") is { ValueKind: JsonValueKind.Number } t) Opt("--timeout", t.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (input.GetString("command") is { Length: > 0 } command) { args.Add("--command"); args.Add(command); }
                else args.Add(input.GetString("prompt") ?? "");
                break;
            case "run_now":
                args.AddRange(["run", input.GetString("id") ?? ""]);
                break;
            case "remove" or "enable" or "disable" or "logs":
                args.AddRange([action, input.GetString("id") ?? ""]);
                break;
            default:
                args.Add(action);
                if (action == "uninstall" && input.GetBool("purge") == true) args.Add("--purge");
                break;
        }
        if (input.GetString("host") is { Length: > 0 } host)
        {
            args.AddRange(["--host", host]);
            if (input.GetProp("port") is { ValueKind: JsonValueKind.Number } port) args.AddRange(["--port", port.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            if (input.GetString("identity") is { Length: > 0 } id) args.AddRange(["--identity", id]);
            if (input.GetBool("install_cli") == true) args.Add("--install-cli");
        }
        return args;
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var args = BuildArgs(input, ctx.Cwd, out var group);
        if (input.GetString("action") == "add" && input.GetString("prompt") is null && input.GetString("command") is null)
            return ToolResult.Error("add needs a prompt or a command");
        using var output = new StringWriter();
        // Service and SSH operations block (process waits); keep them off the caller's thread.
        var exit = await Task.Run(() => DaemonCli.RunAsync(group, args, output, ctx.Cwd, interactive: false, ct), ct).ConfigureAwait(false);
        var text = output.ToString().TrimEnd();
        if (text.Length == 0) text = exit == 0 ? "Done." : $"Failed (exit {exit}).";
        return exit == 0
            ? ToolResult.Ok(text, Util.TextUtil.FirstLine(text, 100))
            : new ToolResult { Content = [new TextPart(text)], IsError = true, Summary = Util.TextUtil.FirstLine(text, 100) };
    }
}
