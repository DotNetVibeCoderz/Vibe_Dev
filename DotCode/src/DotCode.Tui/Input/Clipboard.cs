using System.Diagnostics;
using System.Text;
using DotCode.Engine.Util;
using DotCode.Tui.Rendering;

namespace DotCode.Tui.Input;

/// <summary>Copies text to the clipboard: the OS clipboard tool when one is available (clip.exe, pbcopy, wl-copy,
/// xclip, xsel) and always an OSC 52 sequence as well, so copying also works over SSH in terminals that support it.</summary>
internal static class Clipboard
{
    public static string Copy(string text, Screen screen)
    {
        // OSC 52: the terminal puts the text on the local clipboard (Windows Terminal, iTerm2, kitty, WezTerm, tmux…).
        screen.Write($"\x1b]52;c;{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}\x07");
        foreach (var (exe, args, bytes) in Candidates(text))
        {
            var path = ProcessRunner.FindOnPath(exe);
            if (path is null) continue;
            try
            {
                var psi = new ProcessStartInfo(path) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p is null) continue;
                p.StandardInput.BaseStream.Write(bytes);
                p.StandardInput.Close();
                if (p.WaitForExit(3000) && p.ExitCode == 0) return exe;
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        return "OSC 52";
    }

    private static IEnumerable<(string Exe, string[] Args, byte[] Bytes)> Candidates(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        if (OperatingSystem.IsWindows())
        {
            // clip.exe takes UTF-16LE with a BOM for full Unicode.
            yield return ("clip", [], [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)]);
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return ("pbcopy", [], utf8);
        }
        else
        {
            if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 }) yield return ("wl-copy", [], utf8);
            if (Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 })
            {
                yield return ("xclip", ["-selection", "clipboard"], utf8);
                yield return ("xsel", ["--clipboard", "--input"], utf8);
            }
        }
    }
}
