using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DotCode.Engine.ComputerUse;

public sealed record Screenshot(byte[] Data, string MediaType, int Width, int Height, int ScreenWidth, int ScreenHeight);

public sealed record WindowInfo(string Title, string App, int X, int Y, int Width, int Height);

/// <summary>Desktop control: screenshots, mouse and keyboard, windows and apps. Coordinates passed in are in
/// screenshot pixels; implementations map them to the screen with the last screenshot's scale.</summary>
public abstract class Desktop
{
    /// <summary>Screen pixels per screenshot pixel.</summary>
    public double Scale { get; protected set; } = 1;

    public static Desktop Create() =>
        OperatingSystem.IsWindows() ? new WindowsDesktop()
        : OperatingSystem.IsMacOS() ? new MacDesktop()
        : new LinuxDesktop();

    private static Desktop? _shared;
    private static readonly Lock SharedGate = new();
    public static Desktop Shared { get { lock (SharedGate) return _shared ??= Create(); } }

    public abstract string Platform { get; }
    public abstract Screenshot Capture(int maxWidth);
    public abstract (int Width, int Height) ScreenSize();
    public abstract void MoveTo(int x, int y);
    /// <summary>button: left | right | middle.</summary>
    public abstract void Click(int x, int y, string button, int count);
    public abstract void Drag(int x1, int y1, int x2, int y2);
    public abstract void Scroll(int x, int y, int dx, int dy);
    public abstract void TypeText(string text);
    /// <summary>Key or chord: "enter", "ctrl+s", "alt+tab", "cmd+shift+4".</summary>
    public abstract void Key(string combo);
    public abstract (int X, int Y) CursorPosition();
    public abstract List<WindowInfo> Windows();
    public abstract bool Focus(string titleOrApp);

    public virtual void Launch(string app)
    {
        Process.Start(new ProcessStartInfo(app) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Screenshot coordinate → screen coordinate.</summary>
    public (int X, int Y) ToScreen(int x, int y) => ((int)Math.Round(x * Scale), (int)Math.Round(y * Scale));
    public (int X, int Y) FromScreen(int x, int y) => ((int)Math.Round(x / Scale), (int)Math.Round(y / Scale));

    private bool _scaled;

    protected void UpdateScale(int screenWidth, int imageWidth, int maxWidth)
    {
        Scale = imageWidth > 0 ? (double)screenWidth / imageWidth : screenWidth > maxWidth ? (double)screenWidth / maxWidth : 1;
        _scaled = true;
    }

    /// <summary>Before the first screenshot, assume the scaling a screenshot would get, so coordinates agree.</summary>
    public void EnsureScale(int maxWidth)
    {
        if (_scaled) return;
        var (sw, _) = ScreenSize();
        UpdateScale(sw, 0, maxWidth);
    }

    protected static (int Exit, string Output) Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(20_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
            return (p.ExitCode, stdout.Result + stderr.Result);
        }
        catch (System.ComponentModel.Win32Exception) { return (127, $"{file} not found"); }
    }

    /// <summary>Splits "ctrl+shift+t" into modifiers and the main key (lower-case names).</summary>
    public static (List<string> Modifiers, string Key) ParseCombo(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.TrimEntries).Where(p => p.Length > 0).Select(p => p.ToLowerInvariant()).ToList();
        if (combo.EndsWith("++", StringComparison.Ordinal)) parts.Add("+");
        if (parts.Count == 0) throw new ArgumentException("Empty key combination");
        static string Norm(string m) => m switch
        {
            "control" or "ctl" => "ctrl",
            "option" or "opt" => "alt",
            "command" or "meta" or "super" or "win" or "windows" => "cmd",
            "return" => "enter",
            "escape" => "esc",
            "del" => "delete",
            "pgup" or "page_up" => "pageup",
            "pgdn" or "page_down" => "pagedown",
            "arrowup" => "up",
            "arrowdown" => "down",
            "arrowleft" => "left",
            "arrowright" => "right",
            "bksp" or "back" => "backspace",
            _ => m,
        };
        var normalized = parts.Select(Norm).ToList();
        var key = normalized[^1];
        return ([.. normalized.Take(normalized.Count - 1)], key);
    }
}

/// <summary>macOS: <c>screencapture</c> + <c>sips</c> for screenshots, Quartz events (CoreGraphics) for input.
/// The terminal needs Screen Recording and Accessibility permission (System Settings → Privacy &amp; Security).</summary>
public sealed partial class MacDesktop : Desktop
{
    private const string Cg = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Cf = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    public override string Platform => "macOS";

#pragma warning disable CS0649 // filled in by native code
    private struct CGPoint { public double X, Y; }
    private struct CGRect { public double X, Y, W, H; }
#pragma warning restore CS0649

    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial uint CGMainDisplayID();
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial CGRect CGDisplayBounds(uint display);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial IntPtr CGEventCreateMouseEvent(IntPtr source, int type, CGPoint point, int button);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort keycode, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool down);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, int units, uint wheelCount, int wheel1, int wheel2, int wheel3);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static unsafe partial void CGEventKeyboardSetUnicodeString(IntPtr ev, nuint length, char* chars);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial void CGEventSetFlags(IntPtr ev, ulong flags);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial void CGEventSetIntegerValueField(IntPtr ev, int field, long value);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial void CGEventPost(int tap, IntPtr ev);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial IntPtr CGEventCreate(IntPtr source);
    [System.Runtime.InteropServices.LibraryImport(Cg)] private static partial CGPoint CGEventGetLocation(IntPtr ev);
    [System.Runtime.InteropServices.LibraryImport(Cf)] private static partial void CFRelease(IntPtr obj);

    private static void Post(IntPtr ev)
    {
        if (ev == IntPtr.Zero) throw new InvalidOperationException("Could not create an input event (grant Accessibility permission to your terminal).");
        CGEventPost(0, ev);
        CFRelease(ev);
    }

    public override (int Width, int Height) ScreenSize()
    {
        var b = CGDisplayBounds(CGMainDisplayID());
        return ((int)b.W, (int)b.H);
    }

    public override Screenshot Capture(int maxWidth)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcode-shot-{Guid.NewGuid():n}.png");
        try
        {
            var r = Run("screencapture", "-x", "-m", "-t", "png", path);
            if (r.Exit != 0 || !File.Exists(path)) throw new InvalidOperationException($"screencapture failed: {r.Output.Trim()} (grant Screen Recording permission to your terminal)");
            var (sw, sh) = ScreenSize();
            if (sw > maxWidth) Run("sips", "--resampleWidth", maxWidth.ToString(CultureInfo.InvariantCulture), path);
            var bytes = File.ReadAllBytes(path);
            var (w, h) = Png.Size(bytes) ?? (sw, sh);
            UpdateScale(sw, w, maxWidth);
            return new Screenshot(bytes, "image/png", w, h, sw, sh);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    private static CGPoint P(int x, int y) => new() { X = x, Y = y };

    public override void MoveTo(int x, int y)
    {
        var (sx, sy) = ToScreen(x, y);
        Post(CGEventCreateMouseEvent(IntPtr.Zero, 5, P(sx, sy), 0));
    }

    public override void Click(int x, int y, string button, int count)
    {
        var (sx, sy) = ToScreen(x, y);
        var (down, up, b) = button switch { "right" => (3, 4, 1), "middle" => (25, 26, 2), _ => (1, 2, 0) };
        Post(CGEventCreateMouseEvent(IntPtr.Zero, 5, P(sx, sy), 0));
        for (var i = 1; i <= Math.Max(1, count); i++)
        {
            var d = CGEventCreateMouseEvent(IntPtr.Zero, down, P(sx, sy), b);
            CGEventSetIntegerValueField(d, 1, i);   // kCGMouseEventClickState
            Post(d);
            var u = CGEventCreateMouseEvent(IntPtr.Zero, up, P(sx, sy), b);
            CGEventSetIntegerValueField(u, 1, i);
            Post(u);
        }
    }

    public override void Drag(int x1, int y1, int x2, int y2)
    {
        var (a, b) = ToScreen(x1, y1);
        var (c, d) = ToScreen(x2, y2);
        Post(CGEventCreateMouseEvent(IntPtr.Zero, 5, P(a, b), 0));
        Post(CGEventCreateMouseEvent(IntPtr.Zero, 1, P(a, b), 0));
        for (var i = 1; i <= 10; i++)
        {
            Post(CGEventCreateMouseEvent(IntPtr.Zero, 6, P(a + (c - a) * i / 10, b + (d - b) * i / 10), 0));
            Thread.Sleep(15);
        }
        Post(CGEventCreateMouseEvent(IntPtr.Zero, 2, P(c, d), 0));
    }

    public override void Scroll(int x, int y, int dx, int dy)
    {
        MoveTo(x, y);
        // Lines; positive wheel1 scrolls up, so invert to make dy>0 mean "down".
        Post(CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, 2, -dy, -dx, 0));
    }

    public override unsafe void TypeText(string text)
    {
        foreach (var chunk in text.Chunk(16))
        {
            fixed (char* p = chunk)
            {
                var down = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, true);
                CGEventKeyboardSetUnicodeString(down, (nuint)chunk.Length, p);
                Post(down);
                var up = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, false);
                CGEventKeyboardSetUnicodeString(up, (nuint)chunk.Length, p);
                Post(up);
            }
            Thread.Sleep(5);
        }
    }

    private static readonly Dictionary<string, ushort> KeyCodes = new()
    {
        ["enter"] = 36, ["tab"] = 48, ["space"] = 49, ["backspace"] = 51, ["esc"] = 53, ["delete"] = 117,
        ["left"] = 123, ["right"] = 124, ["down"] = 125, ["up"] = 126, ["home"] = 115, ["end"] = 119, ["pageup"] = 116, ["pagedown"] = 121,
        ["f1"] = 122, ["f2"] = 120, ["f3"] = 99, ["f4"] = 118, ["f5"] = 96, ["f6"] = 97, ["f7"] = 98, ["f8"] = 100, ["f9"] = 101, ["f10"] = 109, ["f11"] = 103, ["f12"] = 111,
        ["a"] = 0, ["s"] = 1, ["d"] = 2, ["f"] = 3, ["h"] = 4, ["g"] = 5, ["z"] = 6, ["x"] = 7, ["c"] = 8, ["v"] = 9, ["b"] = 11, ["q"] = 12, ["w"] = 13, ["e"] = 14, ["r"] = 15,
        ["y"] = 16, ["t"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21, ["6"] = 22, ["5"] = 23, ["="] = 24, ["9"] = 25, ["7"] = 26, ["-"] = 27, ["8"] = 28, ["0"] = 29,
        ["]"] = 30, ["o"] = 31, ["u"] = 32, ["["] = 33, ["i"] = 34, ["p"] = 35, ["l"] = 37, ["j"] = 38, ["'"] = 39, ["k"] = 40, [";"] = 41, ["\\"] = 42, [","] = 43, ["/"] = 44,
        ["n"] = 45, ["m"] = 46, ["."] = 47, ["`"] = 50,
    };

    public override void Key(string combo)
    {
        var (mods, key) = ParseCombo(combo);
        if (!KeyCodes.TryGetValue(key, out var code)) throw new ArgumentException($"Unknown key '{key}'");
        ulong flags = 0;
        foreach (var m in mods)
            flags |= m switch { "shift" => 0x20000UL, "ctrl" => 0x40000UL, "alt" => 0x80000UL, "cmd" => 0x100000UL, _ => throw new ArgumentException($"Unknown modifier '{m}'") };
        var down = CGEventCreateKeyboardEvent(IntPtr.Zero, code, true);
        if (flags != 0) CGEventSetFlags(down, flags);
        Post(down);
        var up = CGEventCreateKeyboardEvent(IntPtr.Zero, code, false);
        if (flags != 0) CGEventSetFlags(up, flags);
        Post(up);
    }

    public override (int X, int Y) CursorPosition()
    {
        var ev = CGEventCreate(IntPtr.Zero);
        var p = CGEventGetLocation(ev);
        CFRelease(ev);
        return FromScreen((int)p.X, (int)p.Y);
    }

    public override List<WindowInfo> Windows()
    {
        var r = Run("osascript", "-e", "tell application \"System Events\" to get name of every application process whose visible is true");
        return r.Exit != 0 ? [] : [.. r.Output.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(n => new WindowInfo(n, n, 0, 0, 0, 0))];
    }

    public override bool Focus(string titleOrApp) =>
        Run("osascript", "-e", $"tell application \"{titleOrApp.Replace("\"", "", StringComparison.Ordinal)}\" to activate").Exit == 0;

    public override void Launch(string app)
    {
        var r = app.Contains("://", StringComparison.Ordinal) || File.Exists(app) ? Run("open", app) : Run("open", "-a", app);
        if (r.Exit != 0) throw new InvalidOperationException(r.Output.Trim());
    }
}

/// <summary>Linux (X11): <c>xdotool</c> for input and windows; ImageMagick <c>import</c>, <c>scrot</c>,
/// <c>gnome-screenshot</c> or <c>grim</c> (Wayland) for screenshots.</summary>
public sealed class LinuxDesktop : Desktop
{
    public override string Platform => Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } ? "Linux (Wayland)" : "Linux (X11)";

    private static string Xdotool(params string[] args)
    {
        var r = Run("xdotool", args);
        if (r.Exit == 127) throw new InvalidOperationException("xdotool is required for desktop control on Linux (e.g. sudo apt install xdotool). Wayland sessions need XWayland apps or an X11 session.");
        if (r.Exit != 0) throw new InvalidOperationException($"xdotool {string.Join(' ', args)} failed: {r.Output.Trim()}");
        return r.Output;
    }

    private static string N(int v) => v.ToString(CultureInfo.InvariantCulture);

    public override (int Width, int Height) ScreenSize()
    {
        var parts = Xdotool("getdisplaygeometry").Trim().Split(' ');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    public override Screenshot Capture(int maxWidth)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcode-shot-{Guid.NewGuid():n}.png");
        try
        {
            var attempts = new (string File, string[] Args)[]
            {
                ("import", ["-window", "root", "-resize", $"{maxWidth}x>", path]),
                ("grim", [path]),
                ("scrot", ["-o", path]),
                ("gnome-screenshot", ["-f", path]),
            };
            var errors = new List<string>();
            foreach (var (file, args) in attempts)
            {
                var r = Run(file, args);
                if (r.Exit == 0 && File.Exists(path)) break;
                errors.Add($"{file}: {Util.TextUtil.FirstLine(r.Output.Trim(), 80)}");
            }
            if (!File.Exists(path)) throw new InvalidOperationException("No screenshot tool worked (install ImageMagick, scrot or grim): " + string.Join("; ", errors));
            var bytes = File.ReadAllBytes(path);
            var (w, h) = Png.Size(bytes) ?? (0, 0);
            int sw = w, sh = h;
            try { (sw, sh) = ScreenSize(); } catch (InvalidOperationException) { }
            UpdateScale(sw, w, maxWidth);
            return new Screenshot(bytes, "image/png", w, h, sw, sh);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    public override void MoveTo(int x, int y) { var (sx, sy) = ToScreen(x, y); Xdotool("mousemove", N(sx), N(sy)); }

    public override void Click(int x, int y, string button, int count)
    {
        var (sx, sy) = ToScreen(x, y);
        var b = button switch { "right" => "3", "middle" => "2", _ => "1" };
        Xdotool("mousemove", N(sx), N(sy), "click", "--repeat", N(Math.Max(1, count)), b);
    }

    public override void Drag(int x1, int y1, int x2, int y2)
    {
        var (a, b) = ToScreen(x1, y1);
        var (c, d) = ToScreen(x2, y2);
        Xdotool("mousemove", N(a), N(b), "mousedown", "1", "mousemove", "--sync", N(c), N(d), "mouseup", "1");
    }

    public override void Scroll(int x, int y, int dx, int dy)
    {
        MoveTo(x, y);
        if (dy != 0) Xdotool("click", "--repeat", N(Math.Abs(dy)), dy > 0 ? "5" : "4");
        if (dx != 0) Xdotool("click", "--repeat", N(Math.Abs(dx)), dx > 0 ? "7" : "6");
    }

    public override void TypeText(string text) => Xdotool("type", "--delay", "8", "--", text);

    public override void Key(string combo)
    {
        var (mods, key) = ParseCombo(combo);
        var k = key switch
        {
            "enter" => "Return", "esc" => "Escape", "backspace" => "BackSpace", "delete" => "Delete", "tab" => "Tab", "space" => "space",
            "up" => "Up", "down" => "Down", "left" => "Left", "right" => "Right", "home" => "Home", "end" => "End", "pageup" => "Page_Up", "pagedown" => "Page_Down",
            _ when key.Length > 1 && key[0] == 'f' && int.TryParse(key[1..], out _) => key.ToUpperInvariant(),
            _ => key,
        };
        var m = mods.Select(x => x switch { "cmd" => "super", _ => x });
        Xdotool("key", string.Join('+', m.Append(k)));
    }

    public override (int X, int Y) CursorPosition()
    {
        var o = Xdotool("getmouselocation", "--shell");
        int Get(string name) => int.Parse(o.Split('\n').First(l => l.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..], CultureInfo.InvariantCulture);
        return FromScreen(Get("X"), Get("Y"));
    }

    public override List<WindowInfo> Windows()
    {
        var r = Run("wmctrl", "-l");
        if (r.Exit == 0)
            return [.. r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length == 4).Select(p => new WindowInfo(p[3], "", 0, 0, 0, 0))];
        var ids = Run("xdotool", "search", "--onlyvisible", "--name", ".+");
        return [.. ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(60)
            .Select(id => Run("xdotool", "getwindowname", id.Trim()).Output.Trim()).Where(t => t.Length > 0).Distinct().Select(t => new WindowInfo(t, "", 0, 0, 0, 0))];
    }

    public override bool Focus(string titleOrApp) => Run("xdotool", "search", "--onlyvisible", "--name", titleOrApp, "windowactivate", "--sync").Exit == 0;

    public override void Launch(string app)
    {
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        var target = app.Contains("://", StringComparison.Ordinal) || File.Exists(app) ? "xdg-open " + Daemon.DaemonService.ShQuote(app) : app;
        psi.ArgumentList.Add($"setsid {target} >/dev/null 2>&1 &");
        Process.Start(psi)?.WaitForExit(3000);
    }
}

/// <summary>Formats a window list for the model.</summary>
public static class WindowList
{
    public static string Format(IEnumerable<WindowInfo> windows, Desktop desktop)
    {
        var sb = new StringBuilder();
        foreach (var w in windows)
        {
            sb.Append("- ").Append(w.Title);
            if (w.App.Length > 0 && w.App != w.Title) sb.Append(" [").Append(w.App).Append(']');
            if (w.Width > 0)
            {
                var (x, y) = desktop.FromScreen(w.X, w.Y);
                var (r, b) = desktop.FromScreen(w.X + w.Width, w.Y + w.Height);
                sb.Append(CultureInfo.InvariantCulture, $" at ({x},{y})-({r},{b})");
            }
            sb.Append('\n');
        }
        return sb.Length == 0 ? "No visible windows." : sb.ToString().TrimEnd();
    }
}
