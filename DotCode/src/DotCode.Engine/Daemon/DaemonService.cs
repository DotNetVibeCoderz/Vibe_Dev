using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Text;

namespace DotCode.Engine.Daemon;

public sealed record ServiceQuery(bool Installed, string Manager, string? ManagerState, string? Location);

/// <summary>Registers the daemon with the OS so it starts at login and keeps running without a DotCode session:
/// a per-user Run entry on Windows (no admin rights needed; the daemon runs without a console window), a systemd
/// user unit on Linux (crontab @reboot where systemd isn't available) and a LaunchAgent on macOS.</summary>
public static class DaemonService
{
    public const string Label = "com.gravicode.dotcode.daemon";
    public const string UnitName = "dotcode-daemon.service";
    public const string RunValueName = "DotCodeDaemon";

    /// <summary>Arguments of the service command (config dir passed through so isolated setups keep working).</summary>
    public static string[] RunArgs()
    {
        var args = new List<string> { "daemon", "run" };
        if (Environment.GetEnvironmentVariable("DOTCODE_CONFIG_DIR") is { Length: > 0 } dir) { args.Add("--config-dir"); args.Add(dir); }
        return [.. args];
    }

    public static string SystemdUserDir => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(DotCodePaths.Home, ".config"), "systemd", "user");
    public static string SystemdUnitPath => Path.Combine(SystemdUserDir, UnitName);
    public static string LaunchAgentPath => Path.Combine(DotCodePaths.Home, "Library", "LaunchAgents", Label + ".plist");

    // ---------------------------------------------------------------- unit files (pure; unit-tested)

    public static string SystemdUnit(string commandLine, string? path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Unit]");
        sb.AppendLine("Description=DotCode scheduler daemon (Gravicode Studios)");
        sb.AppendLine("After=network-online.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine($"ExecStart={commandLine}");
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=10");
        if (path is { Length: > 0 }) sb.AppendLine($"Environment=\"PATH={path}\"");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=default.target");
        return sb.ToString();
    }

    public static string LaunchAgentPlist(string fileName, IEnumerable<string> args, string? path, string logPath)
    {
        static string X(string s) => SecurityElement.Escape(s) ?? "";
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">""");
        sb.AppendLine("""<plist version="1.0">""");
        sb.AppendLine("<dict>");
        sb.AppendLine($"  <key>Label</key><string>{Label}</string>");
        sb.AppendLine("  <key>ProgramArguments</key>");
        sb.AppendLine("  <array>");
        foreach (var a in new[] { fileName }.Concat(args)) sb.AppendLine($"    <string>{X(a)}</string>");
        sb.AppendLine("  </array>");
        sb.AppendLine("  <key>RunAtLoad</key><true/>");
        sb.AppendLine("  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>");
        if (path is { Length: > 0 }) sb.AppendLine($"  <key>EnvironmentVariables</key><dict><key>PATH</key><string>{X(path)}</string></dict>");
        sb.AppendLine($"  <key>StandardOutPath</key><string>{X(logPath)}</string>");
        sb.AppendLine($"  <key>StandardErrorPath</key><string>{X(logPath)}</string>");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    /// <summary>Windows Run value: the daemon under a headless console host, so no window appears at login.</summary>
    public static string WindowsRunCommand(string commandLine)
    {
        var conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        return File.Exists(conhost) ? $"\"{conhost}\" --headless {commandLine}" : commandLine;
    }

    // ---------------------------------------------------------------- operations

    public static ServiceQuery Query()
    {
        if (OperatingSystem.IsWindows())
        {
            var value = WindowsRunValue();
            return new ServiceQuery(value is not null, "Windows login (HKCU Run)", null, value is null ? null : @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\" + RunValueName);
        }
        if (OperatingSystem.IsMacOS())
        {
            var installed = File.Exists(LaunchAgentPath);
            string? state = null;
            if (installed && Run("launchctl", ["print", $"gui/{Uid()}/{Label}"]) is { Exit: 0 } p)
                state = p.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("state =", StringComparison.Ordinal))?[8..].Trim();
            return new ServiceQuery(installed, "launchd (LaunchAgent)", state, installed ? LaunchAgentPath : null);
        }
        if (File.Exists(SystemdUnitPath))
        {
            var active = Run("systemctl", ["--user", "is-active", UnitName]);
            return new ServiceQuery(true, "systemd (user unit)", active.Output.Trim() is { Length: > 0 } s ? s : null, SystemdUnitPath);
        }
        var cron = Run("crontab", ["-l"]);
        var hasCron = cron.Exit == 0 && cron.Output.Contains("# dotcode-daemon", StringComparison.Ordinal);
        return new ServiceQuery(hasCron, "crontab @reboot", null, hasCron ? "crontab" : null);
    }

    /// <summary>Installs and starts the service; returns what was done.</summary>
    public static List<string> Install()
    {
        var done = new List<string>();
        var (file, prefix) = SelfLaunch.Command();
        var args = prefix.Concat(RunArgs()).ToList();
        var commandLine = SelfLaunch.CommandLine(RunArgs());
        var path = Environment.GetEnvironmentVariable("PATH");
        Directory.CreateDirectory(DotCodePaths.DaemonDir);

        if (OperatingSystem.IsWindows())
        {
            SetWindowsRunValue(WindowsRunCommand(commandLine));
            done.Add(@"Registered to start at login (HKCU\Software\Microsoft\Windows\CurrentVersion\Run\" + RunValueName + ")");
        }
        else if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchAgentPath)!);
            if (File.Exists(LaunchAgentPath)) Run("launchctl", ["bootout", $"gui/{Uid()}/{Label}"]);
            File.WriteAllText(LaunchAgentPath, LaunchAgentPlist(file, args, path, Path.Combine(DotCodePaths.DaemonDir, "daemon.out")));
            var r = Run("launchctl", ["bootstrap", $"gui/{Uid()}", LaunchAgentPath]);
            if (r.Exit != 0) r = Run("launchctl", ["load", "-w", LaunchAgentPath]);
            if (r.Exit != 0) throw new InvalidOperationException($"launchctl failed: {r.Output.Trim()}");
            done.Add($"Installed LaunchAgent {LaunchAgentPath} (starts at login, restarted if it crashes)");
            return done;   // RunAtLoad started it
        }
        else
        {
            Directory.CreateDirectory(SystemdUserDir);
            File.WriteAllText(SystemdUnitPath, SystemdUnit(commandLine, path));
            if (Run("systemctl", ["--user", "daemon-reload"]).Exit == 0 && Run("systemctl", ["--user", "enable", "--now", UnitName]) is { Exit: 0 })
            {
                done.Add($"Installed systemd user unit {SystemdUnitPath} (enabled, started)");
                // Without lingering, user units stop when the user logs out (e.g. an SSH-only server).
                var linger = Run("loginctl", ["enable-linger", Environment.UserName]);
                done.Add(linger.Exit == 0 ? "Enabled lingering: the daemon keeps running after logout and starts at boot" : "Could not enable lingering (run: sudo loginctl enable-linger $USER) — the daemon stops at logout");
                return done;
            }
            // No systemd user instance (containers, WSL without systemd): crontab @reboot + start now.
            File.Delete(SystemdUnitPath);
            var cron = Run("crontab", ["-l"]);
            var lines = (cron.Exit == 0 ? cron.Output : "").Split('\n').Where(l => l.Length > 0 && !l.Contains("# dotcode-daemon", StringComparison.Ordinal)).ToList();
            lines.Add($"@reboot {commandLine} >/dev/null 2>&1 # dotcode-daemon");
            var write = Run("crontab", ["-"], string.Join('\n', lines) + "\n");
            if (write.Exit != 0) throw new InvalidOperationException($"No systemd user session and crontab failed: {write.Output.Trim()}");
            done.Add("systemd user session not available: added a crontab @reboot entry");
        }
        if (StartDetached() is { } pid) done.Add($"Started the daemon (pid {pid})");
        return done;
    }

    /// <summary>Removes the service registration and stops the daemon; <paramref name="purge"/> also deletes jobs, state and logs.</summary>
    public static List<string> Uninstall(bool purge = false)
    {
        var done = new List<string>();
        Stop(done);
        try { return UninstallService(done); }
        finally { if (purge) Purge(done); }
    }

    private static void Purge(List<string> done)
    {
        var dir = DaemonJobStore.Default.Dir;
        if (!Directory.Exists(dir)) return;
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(dir, true); done.Add($"Deleted jobs, state and logs ({dir})"); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 8) { done.Add($"Could not delete {dir}: {ex.Message}"); return; }
                Thread.Sleep(250);
            }
        }
    }

    private static List<string> UninstallService(List<string> done)
    {
        if (OperatingSystem.IsWindows())
        {
            if (WindowsRunValue() is not null) { DeleteWindowsRunValue(); done.Add("Removed the login entry"); }
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (File.Exists(LaunchAgentPath))
            {
                Run("launchctl", ["bootout", $"gui/{Uid()}/{Label}"]);
                File.Delete(LaunchAgentPath);
                done.Add($"Removed {LaunchAgentPath}");
            }
        }
        else
        {
            if (File.Exists(SystemdUnitPath))
            {
                Run("systemctl", ["--user", "disable", "--now", UnitName]);
                File.Delete(SystemdUnitPath);
                Run("systemctl", ["--user", "daemon-reload"]);
                done.Add($"Removed {SystemdUnitPath}");
            }
            var cron = Run("crontab", ["-l"]);
            if (cron.Exit == 0 && cron.Output.Contains("# dotcode-daemon", StringComparison.Ordinal))
            {
                var lines = cron.Output.Split('\n').Where(l => l.Length > 0 && !l.Contains("# dotcode-daemon", StringComparison.Ordinal));
                Run("crontab", ["-"], string.Join('\n', lines) + "\n");
                done.Add("Removed the crontab entry");
            }
        }
        if (done.Count == 0) done.Add("The daemon was not installed");
        return done;
    }

    public static List<string> Start()
    {
        var store = DaemonJobStore.Default;
        if (DaemonHost.IsRunning(store.LoadState(), out _)) return ["The daemon is already running"];
        if (OperatingSystem.IsMacOS() && File.Exists(LaunchAgentPath))
        {
            var r = Run("launchctl", ["kickstart", $"gui/{Uid()}/{Label}"]);
            if (r.Exit == 0) return ["Started via launchd"];
        }
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && File.Exists(SystemdUnitPath))
        {
            var r = Run("systemctl", ["--user", "start", UnitName]);
            if (r.Exit == 0) return ["Started via systemd"];
        }
        return StartDetached() is { } pid ? [$"Started the daemon (pid {pid})"] : ["Could not start the daemon"];
    }

    public static List<string> Stop()
    {
        var done = new List<string>();
        Stop(done);
        if (done.Count == 0) done.Add("The daemon was not running");
        return done;
    }

    private static void Stop(List<string> done)
    {
        if (OperatingSystem.IsMacOS() && File.Exists(LaunchAgentPath))
            Run("launchctl", ["kill", "SIGTERM", $"gui/{Uid()}/{Label}"]);
        else if (!OperatingSystem.IsWindows() && File.Exists(SystemdUnitPath))
            Run("systemctl", ["--user", "stop", UnitName]);

        var store = DaemonJobStore.Default;
        var state = store.LoadState();
        if (state is null || state.Pid == 0 || !DaemonHost.ProcessAlive(state.Pid)) return;
        Directory.CreateDirectory(store.Dir);
        File.WriteAllText(store.StopFile, "");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && DaemonHost.ProcessAlive(state.Pid)) Thread.Sleep(250);
        if (DaemonHost.ProcessAlive(state.Pid))
        {
            try { using var p = Process.GetProcessById(state.Pid); p.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            done.Add($"Killed the daemon (pid {state.Pid}) after it ignored the stop request");
        }
        else done.Add($"Stopped the daemon (pid {state.Pid})");
        try { File.Delete(store.StopFile); } catch (IOException) { }
    }

    /// <summary>Starts <c>dotcode daemon run</c> in the background, detached from this process.</summary>
    public static int? StartDetached()
    {
        var (file, prefix) = SelfLaunch.Command();
        var psi = new ProcessStartInfo { FileName = file, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = DotCodePaths.Home };
        if (!OperatingSystem.IsWindows())
        {
            // nohup-style: own session so the daemon survives the terminal closing.
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exec setsid " + string.Join(' ', new[] { file }.Concat(prefix).Concat(RunArgs()).Select(ShQuote)) + " </dev/null >/dev/null 2>&1 &");
            using var sh = Process.Start(psi);
            sh?.WaitForExit(5000);
            // Pick the pid up from the heartbeat.
            for (var i = 0; i < 40; i++)
            {
                Thread.Sleep(250);
                if (DaemonJobStore.Default.LoadState() is { Pid: > 0 } st && DaemonHost.IsRunning(st, out _)) return st.Pid;
            }
            return null;
        }
        // No redirection: with CreateNoWindow the daemon gets its own hidden console, so closing this terminal
        // doesn't take it down.
        foreach (var a in prefix.Concat(RunArgs())) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        if (p is null) return null;
        // Wait for the first heartbeat so "started" means running.
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (p.HasExited) return null;
            if (DaemonJobStore.Default.LoadState() is { } st && st.Pid == p.Id) return p.Id;
        }
        return p.Id;
    }

    public static string ShQuote(string s) => s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=' or '@' or '+' or ',') ? s : "'" + s.Replace("'", "'\"'\"'") + "'";

    private static string Uid() => Run("id", ["-u"]).Output.Trim();

    internal static (int Exit, string Output) Run(string file, IEnumerable<string> args, string? stdin = null)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            if (stdin is not null) p.StandardInput.Write(stdin);
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
            return (p.ExitCode, stdout.Result + stderr.Result);
        }
        catch (System.ComponentModel.Win32Exception ex) { return (127, ex.Message); }
    }

    // ---------------------------------------------------------------- Windows registry (HKCU Run)

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [SupportedOSPlatform("windows")]
    private static string? WindowsRunValue()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValueName) as string;
    }

    [SupportedOSPlatform("windows")]
    private static void SetWindowsRunValue(string command)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(RunValueName, command);
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteWindowsRunValue()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(RunValueName, throwOnMissingValue: false);
    }
}

/// <summary>Runs daemon/schedule commands on another machine over SSH (OpenSSH client). The remote side needs
/// DotCode installed (<c>--install-cli</c> installs it) and its own provider keys for prompt jobs.</summary>
public sealed class DaemonRemote(string host, int? port, string? identity, bool interactive)
{
    public const string InstallSh = "https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.sh";
    public const string InstallPs1 = "https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.ps1";

    private bool? _windows;

    private List<string> SshArgs()
    {
        var a = new List<string> { "-o", "ConnectTimeout=15" };
        // From a tool call nobody can type a password: fail fast instead of hanging.
        if (!interactive) a.AddRange(["-o", "BatchMode=yes"]);
        if (port is { } p) a.AddRange(["-p", p.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (identity is { Length: > 0 } i) a.AddRange(["-i", i]);
        a.Add(host);
        return a;
    }

    public (int Exit, string Output) Exec(string remoteCommand)
    {
        var args = SshArgs();
        args.Add(remoteCommand);
        if (interactive)
        {
            // Let ssh talk to the terminal (host key prompts, passwords); output still captured.
            var psi = new ProcessStartInfo("ssh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            try
            {
                using var p = Process.Start(psi)!;
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return (p.ExitCode, output);
            }
            catch (System.ComponentModel.Win32Exception) { return (127, "ssh was not found. Install the OpenSSH client."); }
        }
        var r = DaemonService.Run("ssh", args);
        return r.Exit == 127 && r.Output.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ? (127, "ssh was not found. Install the OpenSSH client.") : r;
    }

    /// <summary>True for a Windows remote (OpenSSH server with cmd/PowerShell as the shell).</summary>
    public bool IsWindows()
    {
        if (_windows is { } w) return w;
        var r = Exec("uname -s");
        if (r.Exit == 255) throw new InvalidOperationException($"SSH to {host} failed: {r.Output.Trim()}");
        return (_windows = !(r.Exit == 0 && r.Output.Trim() is "Linux" or "Darwin" or "FreeBSD")).Value;
    }

    /// <summary>Runs <c>dotcode &lt;args&gt;</c> on the remote host.</summary>
    public (int Exit, string Output) Dotcode(IEnumerable<string> args)
    {
        if (IsWindows())
        {
            var cmd = "dotcode " + string.Join(' ', args.Select(a => a.Length > 0 && a.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/' or '\\') ? a : "\"" + a.Replace("\"", "\\\"") + "\""));
            return Exec(cmd);
        }
        // Login PATH plus the installer's default locations.
        var line = "PATH=\"$HOME/.local/bin:$HOME/.dotcode/bin:$HOME/.dotnet/tools:$PATH\"; export PATH; dotcode " + string.Join(' ', args.Select(DaemonService.ShQuote));
        return Exec("sh -c " + DaemonService.ShQuote(line));
    }

    public bool HasDotcode(out string version)
    {
        var r = Dotcode(["--version"]);
        version = r.Output.Trim();
        return r.Exit == 0;
    }

    public (int Exit, string Output) InstallCli() =>
        IsWindows()
            ? Exec($"powershell -NoProfile -ExecutionPolicy Bypass -Command \"irm {InstallPs1} | iex\"")
            : Exec("sh -c " + DaemonService.ShQuote($"curl -fsSL {InstallSh} | sh"));
}
