using System.Diagnostics;
using DotCode.Engine.Util;

namespace DotCode.Tui.Input;

/// <summary>Reads an image from the OS clipboard as PNG bytes (Ctrl+V / Alt+V in the prompt). Terminals only paste
/// text, so the image is fetched with the platform's clipboard tool: PowerShell on Windows, osascript (or pngpaste) on
/// macOS, wl-paste or xclip on Linux.</summary>
internal static class ClipboardImage
{
    private const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>PNG bytes, or null when the clipboard holds no image; <paramref name="hint"/> says what to install
    /// when no clipboard tool was found.</summary>
    public static byte[]? TryRead(out string? hint)
    {
        hint = null;
        var file = Path.Combine(Path.GetTempPath(), $"dotcode-paste-{Guid.NewGuid():n}.png");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows Forms clipboard access needs an STA thread: -STA.
                var script = "Add-Type -AssemblyName System.Windows.Forms; Add-Type -AssemblyName System.Drawing; " +
                             "$i = [System.Windows.Forms.Clipboard]::GetImage(); " +
                             $"if ($i -ne $null) {{ $i.Save('{file.Replace("'", "''")}', [System.Drawing.Imaging.ImageFormat]::Png) }}";
                Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-STA", "-Command", script], null);
                return ReadFile(file);
            }
            if (OperatingSystem.IsMacOS())
            {
                if (ProcessRunner.FindOnPath("pngpaste") is { } pngpaste) { Run(pngpaste, [file], null); return ReadFile(file); }
                Run("osascript",
                [
                    "-e", $"set f to open for access POSIX file \"{file}\" with write permission",
                    "-e", "try",
                    "-e", "write (the clipboard as «class PNGf») to f",
                    "-e", "end try",
                    "-e", "close access f",
                ], null);
                return ReadFile(file);
            }
            if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } && ProcessRunner.FindOnPath("wl-paste") is { } wl)
                return Run(wl, ["--no-newline", "--type", "image/png"], capture: true);
            if (ProcessRunner.FindOnPath("xclip") is { } xclip)
                return Run(xclip, ["-selection", "clipboard", "-t", "image/png", "-o"], capture: true);
            hint = "install wl-clipboard (Wayland) or xclip (X11) to paste images";
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private static byte[]? ReadFile(string file)
    {
        if (!File.Exists(file)) return null;
        var bytes = File.ReadAllBytes(file);
        return IsPng(bytes) && bytes.Length <= MaxBytes ? bytes : null;
    }

    private static bool IsPng(byte[] b) => b.Length > 8 && b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G';

    private static byte[]? Run(string exe, string[] args, bool? capture)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return null;
        using var ms = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10_000)) { ProcessRunner.Kill(p); return null; }
        copy.Wait(2000);
        if (capture != true || p.ExitCode != 0) return null;
        var bytes = ms.ToArray();
        return IsPng(bytes) && bytes.Length <= MaxBytes ? bytes : null;
    }
}
