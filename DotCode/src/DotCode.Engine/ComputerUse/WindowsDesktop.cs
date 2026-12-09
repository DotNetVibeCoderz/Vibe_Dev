using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DotCode.Engine.ComputerUse;

/// <summary>Windows: GDI screen capture (scaled with HALFTONE), SendInput for mouse/keyboard, top-level window
/// enumeration. The process is made per-monitor DPI aware so coordinates are physical pixels.</summary>
public sealed unsafe partial class WindowsDesktop : Desktop
{
    public override string Platform => "Windows";

    private static int _dpiAware;

    private static void EnsureDpiAware()
    {
        if (Interlocked.Exchange(ref _dpiAware, 1) == 0)
            SetProcessDpiAwarenessContext(-4);   // PER_MONITOR_AWARE_V2; fails harmlessly if already set
    }

    public override (int Width, int Height) ScreenSize()
    {
        EnsureDpiAware();
        return (GetSystemMetrics(0), GetSystemMetrics(1));
    }

    public override Screenshot Capture(int maxWidth)
    {
        var (sw, sh) = ScreenSize();
        var w = Math.Min(sw, maxWidth);
        var h = (int)Math.Round(sh * (double)w / sw);
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        try
        {
            SetStretchBltMode(mem, 4);   // HALFTONE
            SetBrushOrgEx(mem, 0, 0, IntPtr.Zero);
            if (!StretchBlt(mem, 0, 0, w, h, screen, 0, 0, sw, sh, 0x00CC0020 | 0x40000000))   // SRCCOPY | CAPTUREBLT
                throw new InvalidOperationException("Screen capture failed (is the session locked or disconnected?)");
            SelectObject(mem, old);
            var stride = w * 4;
            var pixels = new byte[stride * h];
            var info = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            fixed (byte* p = pixels)
                if (GetDIBits(mem, bmp, 0, (uint)h, p, &info, 0) == 0) throw new InvalidOperationException("GetDIBits failed");
            UpdateScale(sw, w, maxWidth);
            return new Screenshot(Png.EncodeBgra(pixels, w, h, stride), "image/png", w, h, sw, sh);
        }
        finally
        {
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public override void MoveTo(int x, int y)
    {
        EnsureDpiAware();
        var (sx, sy) = ToScreen(x, y);
        SetCursorPos(sx, sy);
    }

    private static void Mouse(uint flags, int data = 0)
    {
        var input = new INPUT { type = 0, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };
        SendInput(1, &input, sizeof(INPUT));
    }

    public override void Click(int x, int y, string button, int count)
    {
        MoveTo(x, y);
        Thread.Sleep(30);
        var (down, up) = button switch { "right" => (0x0008u, 0x0010u), "middle" => (0x0020u, 0x0040u), _ => (0x0002u, 0x0004u) };
        for (var i = 0; i < Math.Max(1, count); i++)
        {
            Mouse(down);
            Mouse(up);
            if (i + 1 < count) Thread.Sleep(40);
        }
    }

    public override void Drag(int x1, int y1, int x2, int y2)
    {
        MoveTo(x1, y1);
        Mouse(0x0002);
        for (var i = 1; i <= 12; i++)
        {
            var (sx, sy) = ToScreen(x1 + (x2 - x1) * i / 12, y1 + (y2 - y1) * i / 12);
            SetCursorPos(sx, sy);
            Thread.Sleep(15);
        }
        Mouse(0x0004);
    }

    public override void Scroll(int x, int y, int dx, int dy)
    {
        MoveTo(x, y);
        if (dy != 0) Mouse(0x0800, -dy * 120);   // WHEEL: positive = away from the user (up)
        if (dx != 0) Mouse(0x1000, dx * 120);    // HWHEEL
    }

    private static void KeyEvent(ushort vk, ushort scan, uint flags)
    {
        var input = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };
        SendInput(1, &input, sizeof(INPUT));
    }

    public override void TypeText(string text)
    {
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            if (c == '\n') { KeyEvent(0x0D, 0, 0); KeyEvent(0x0D, 0, 2); }
            else if (c == '\t') { KeyEvent(0x09, 0, 0); KeyEvent(0x09, 0, 2); }
            else { KeyEvent(0, c, 4); KeyEvent(0, c, 4 | 2); }   // KEYEVENTF_UNICODE
            Thread.Sleep(2);
        }
    }

    private static readonly Dictionary<string, ushort> Keys = new()
    {
        ["enter"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["backspace"] = 0x08, ["delete"] = 0x2E, ["insert"] = 0x2D, ["space"] = 0x20,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["printscreen"] = 0x2C, ["capslock"] = 0x14, ["menu"] = 0x5D,
        ["ctrl"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["cmd"] = 0x5B,
    };

    private static bool Extended(ushort vk) => vk is 0x26 or 0x28 or 0x25 or 0x27 or 0x24 or 0x23 or 0x21 or 0x22 or 0x2D or 0x2E or 0x5B or 0x5D;

    private static ushort Vk(string key)
    {
        if (Keys.TryGetValue(key, out var vk)) return vk;
        if (key.Length > 1 && key[0] == 'f' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24) return (ushort)(0x70 + f - 1);
        if (key.Length == 1)
        {
            var scan = VkKeyScanW((ushort)key[0]);
            if (scan != -1) return (ushort)(scan & 0xFF);
        }
        throw new ArgumentException($"Unknown key '{key}'");
    }

    public override void Key(string combo)
    {
        var (mods, key) = ParseCombo(combo);
        var modVks = mods.Select(Vk).ToList();
        var vk = Vk(key);
        foreach (var m in modVks) KeyEvent(m, 0, Extended(m) ? 1u : 0u);
        KeyEvent(vk, 0, Extended(vk) ? 1u : 0u);
        KeyEvent(vk, 0, (Extended(vk) ? 1u : 0u) | 2);
        foreach (var m in Enumerable.Reverse(modVks)) KeyEvent(m, 0, (Extended(m) ? 1u : 0u) | 2);
    }

    public override (int X, int Y) CursorPosition()
    {
        EnsureDpiAware();
        GetCursorPos(out var p);
        return FromScreen(p.X, p.Y);
    }

    private static List<(IntPtr Hwnd, string Title)> TopLevel()
    {
        var result = new List<(IntPtr, string)>();
        var hwnd = IntPtr.Zero;
        var buffer = stackalloc char[512];
        while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, null, null)) != IntPtr.Zero)
        {
            if (!IsWindowVisible(hwnd)) continue;
            var len = GetWindowTextW(hwnd, buffer, 512);
            if (len <= 0) continue;
            var exStyle = GetWindowLongW(hwnd, -20);
            if ((exStyle & 0x80) != 0) continue;   // WS_EX_TOOLWINDOW
            if (GetWindow(hwnd, 4) != IntPtr.Zero) continue;   // owned popups (GW_OWNER)
            // Cloaked: hidden shell surfaces (Start, Search), apps on other virtual desktops, UWP placeholders.
            int cloaked = 0;
            if (DwmGetWindowAttribute(hwnd, 14, &cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            result.Add((hwnd, new string(buffer, 0, len)));
        }
        return result;
    }

    public override List<WindowInfo> Windows()
    {
        EnsureDpiAware();
        var list = new List<WindowInfo>();
        foreach (var (hwnd, title) in TopLevel())
        {
            if (title is "Program Manager") continue;
            GetWindowRect(hwnd, out var r);
            GetWindowThreadProcessId(hwnd, out var pid);
            string app;
            try { using var p = Process.GetProcessById((int)pid); app = p.ProcessName; }
            catch (ArgumentException) { app = ""; }
            if (IsIconic(hwnd)) { list.Add(new WindowInfo(title + " (minimized)", app, 0, 0, 0, 0)); continue; }
            if (r.Right - r.Left <= 1 || r.Bottom - r.Top <= 1) continue;
            list.Add(new WindowInfo(title, app, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
        }
        return list;
    }

    public override bool Focus(string titleOrApp)
    {
        EnsureDpiAware();
        var match = TopLevel().FirstOrDefault(w => w.Title.Contains(titleOrApp, StringComparison.OrdinalIgnoreCase));
        if (match.Hwnd == IntPtr.Zero)
        {
            foreach (var (hwnd, _) in TopLevel())
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                try
                {
                    using var p = Process.GetProcessById((int)pid);
                    if (p.ProcessName.Equals(titleOrApp, StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals(Path.GetFileNameWithoutExtension(titleOrApp), StringComparison.OrdinalIgnoreCase)) { match = (hwnd, ""); break; }
                }
                catch (ArgumentException) { }
            }
        }
        if (match.Hwnd == IntPtr.Zero) return false;
        if (IsIconic(match.Hwnd)) ShowWindow(match.Hwnd, 9);   // SW_RESTORE
        // Windows only lets the foreground process change focus; a synthetic Alt press lifts that lock.
        KeyEvent(0x12, 0, 0);
        var ok = SetForegroundWindow(match.Hwnd);
        KeyEvent(0x12, 0, 2);
        return ok;
    }

    // ---------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public int mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
        // BITMAPINFO's color table (unused for 32-bit BI_RGB) — room so GetDIBits never writes past the struct.
        public uint c0, c1, c2;
    }

    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetProcessDpiAwarenessContext(nint value);
    [LibraryImport("user32.dll")] private static partial IntPtr GetDC(IntPtr hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetCursorPos(int x, int y);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out POINT p);
    [LibraryImport("user32.dll")] private static partial uint SendInput(uint count, INPUT* inputs, int size);
    [LibraryImport("user32.dll")] private static partial short VkKeyScanW(ushort c);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? cls, string? title);
    [LibraryImport("user32.dll")] private static partial int GetWindowTextW(IntPtr hwnd, char* text, int max);
    [LibraryImport("user32.dll")] private static partial int GetWindowLongW(IntPtr hwnd, int index);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(IntPtr hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(IntPtr hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(IntPtr hwnd, int cmd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(IntPtr hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [LibraryImport("user32.dll")] private static partial IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, void* value, int size);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateCompatibleDC(IntPtr dc);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [LibraryImport("gdi32.dll")] private static partial IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(IntPtr obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(IntPtr dc);
    [LibraryImport("gdi32.dll")] private static partial int SetStretchBltMode(IntPtr dc, int mode);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr prev);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [LibraryImport("gdi32.dll")] private static partial int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte* bits, BITMAPINFOHEADER* info, uint usage);
}
