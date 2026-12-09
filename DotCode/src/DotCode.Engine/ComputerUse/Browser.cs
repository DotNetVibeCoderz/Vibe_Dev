using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotCode.Engine.Configuration;

namespace DotCode.Engine.ComputerUse;

/// <summary>A Chrome DevTools Protocol connection to one page target.</summary>
public sealed class CdpSession : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _id;
    private Task? _reader;

    public string TargetId { get; }
    /// <summary>Raised for protocol events (method, params) on the reader thread.</summary>
    public event Action<string, JsonElement>? Event;
    public bool IsOpen => _ws.State == WebSocketState.Open;

    private CdpSession(string targetId) => TargetId = targetId;

    public static async Task<CdpSession> ConnectAsync(string webSocketUrl, string targetId, CancellationToken ct)
    {
        var s = new CdpSession(targetId);
        s._ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        await s._ws.ConnectAsync(new Uri(webSocketUrl), ct).ConfigureAwait(false);
        s._reader = Task.Run(s.ReadLoopAsync);
        return s;
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                buffer.Clear();
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer.GetMemory(64 * 1024), _cts.Token).ConfigureAwait(false);
                    buffer.Advance(r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close) break;
                using var doc = JsonDocument.Parse(buffer.WrittenMemory);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && _pending.TryRemove(idEl.GetInt32(), out var tcs))
                {
                    if (root.TryGetProperty("error", out var err))
                        tcs.TrySetException(new InvalidOperationException(err.TryGetProperty("message", out var m) ? m.GetString() : err.GetRawText()));
                    else tcs.TrySetResult(root.TryGetProperty("result", out var res) ? res.Clone() : default);
                }
                else if (root.TryGetProperty("method", out var method))
                    Event?.Invoke(method.GetString() ?? "", root.TryGetProperty("params", out var p) ? p.Clone() : default);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or ObjectDisposedException) { }
        foreach (var (_, tcs) in _pending) tcs.TrySetException(new InvalidOperationException("The browser connection closed."));
        _pending.Clear();
    }

    /// <summary>Sends a command; <paramref name="writeParams"/> writes the params object's properties.</summary>
    public async Task<JsonElement> SendAsync(string method, Action<Utf8JsonWriter>? writeParams, CancellationToken ct, int timeoutSeconds = 30)
    {
        var id = Interlocked.Increment(ref _id);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteString("method", method);
            w.WriteStartObject("params");
            writeParams?.Invoke(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try { await _ws.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { _send.Release(); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"{method} did not answer within {timeoutSeconds}s (a dialog may be open).");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException or OperationCanceledException) { }
        _ws.Dispose();
        if (_reader is not null) try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { }
    }
}

public sealed record BrowserTab(string Id, string Title, string Url, string WebSocketUrl);

/// <summary>Drives a Chromium browser (Chrome, Edge, Chromium, Brave) over the DevTools protocol. The browser
/// uses a persistent profile (<c>~/.dotcode/browser-profile</c>) so a site the user logs into once stays logged
/// in, and it keeps running between DotCode sessions; it can also attach to the user's own browser started with
/// <c>--remote-debugging-port</c> (<c>computerUse.browser.cdpUrl</c>).</summary>
public sealed class BrowserController : IAsyncDisposable
{
    private static BrowserController? _shared;
    private static readonly SemaphoreSlim SharedGate = new(1, 1);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _endpoint = "";
    private CdpSession? _page;
    private string? _pendingDialog;

    public string? CurrentUrl { get; private set; }
    public string? CurrentTitle { get; private set; }

    public static async Task<BrowserController> GetAsync(BrowserSettings? settings, CancellationToken ct)
    {
        await SharedGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _shared ??= new BrowserController();
            await _shared.EnsureBrowserAsync(settings, ct).ConfigureAwait(false);
            return _shared;
        }
        finally { SharedGate.Release(); }
    }

    /// <summary>Last known page URL (for permission checks; null before the browser is used).</summary>
    public static string? KnownUrl => _shared?.CurrentUrl;

    public Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct) => Locked(action, ct);

    private async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    // ---------------------------------------------------------------- browser process

    private async Task<bool> AliveAsync(string endpoint, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(endpoint + "/json/version", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }

    private async Task EnsureBrowserAsync(BrowserSettings? settings, CancellationToken ct)
    {
        if (_endpoint.Length > 0 && await AliveAsync(_endpoint, ct).ConfigureAwait(false)) return;
        if (_page is not null) { await _page.DisposeAsync().ConfigureAwait(false); _page = null; }

        if (settings?.CdpUrl is { Length: > 0 } cdp)
        {
            var endpoint = cdp.TrimEnd('/').Replace("ws://", "http://", StringComparison.OrdinalIgnoreCase);
            if (!await AliveAsync(endpoint, ct).ConfigureAwait(false))
                throw new InvalidOperationException($"No browser answers at {endpoint}. Start Chrome/Edge with --remote-debugging-port=9222 (and a --user-data-dir), or remove computerUse.browser.cdpUrl.");
            _endpoint = endpoint;
            return;
        }

        var profile = settings?.UserDataDir is { Length: > 0 } dir ? DotCodePaths.ExpandHome(dir) : DotCodePaths.BrowserProfile;
        Directory.CreateDirectory(profile);
        var portFile = Path.Combine(profile, "DevToolsActivePort");
        // A DotCode browser from an earlier session may still be open: reuse it (tabs and logins intact).
        if (TryReadPort(portFile) is { } existing && await AliveAsync($"http://127.0.0.1:{existing}", ct).ConfigureAwait(false))
        {
            _endpoint = $"http://127.0.0.1:{existing}";
            return;
        }
        try { File.Delete(portFile); } catch (IOException) { }

        var exe = settings?.Executable is { Length: > 0 } e ? e : FindBrowser()
            ?? throw new InvalidOperationException("No Chromium-based browser found (Chrome, Edge, Chromium or Brave). Install one or set computerUse.browser.executable.");
        var args = new List<string> { "--remote-debugging-port=0", $"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check", "--disable-features=Translate" };
        if (settings?.Headless == true) args.Add("--headless=new");
        args.Add("about:blank");
        LaunchDetached(exe, args);

        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            if (TryReadPort(portFile) is { } port && await AliveAsync($"http://127.0.0.1:{port}", ct).ConfigureAwait(false))
            {
                _endpoint = $"http://127.0.0.1:{port}";
                return;
            }
        }
        throw new InvalidOperationException($"{Path.GetFileName(exe)} started but its DevTools endpoint did not come up. If that profile is already open in a browser without remote debugging, close it first ({profile}).");
    }

    /// <summary>Starts the browser without inheriting DotCode's stdio handles: the browser outlives DotCode, and
    /// <c>dotcode -p … | other-program</c> must not wait for the browser to close.</summary>
    private static void LaunchDetached(string exe, List<string> args)
    {
        if (OperatingSystem.IsWindows())
        {
            // ShellExecute never passes handles on.
            var psi = new ProcessStartInfo(exe, string.Join(' ', args.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a))) { UseShellExecute = true };
            Process.Start(psi)?.Dispose();
            return;
        }
        var sh = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        sh.ArgumentList.Add("-c");
        var setsid = OperatingSystem.IsMacOS() ? "" : "setsid ";
        sh.ArgumentList.Add($"{setsid}{string.Join(' ', new[] { exe }.Concat(args).Select(Daemon.DaemonService.ShQuote))} </dev/null >/dev/null 2>&1 &");
        using var p = Process.Start(sh);
        p?.StandardInput.Close();
        p?.WaitForExit(5000);
    }

    private static int? TryReadPort(string portFile)
    {
        try
        {
            if (!File.Exists(portFile)) return null;
            using var fs = new FileStream(portFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            return int.TryParse(r.ReadLine(), out var p) && p > 0 ? p : null;
        }
        catch (IOException) { return null; }
    }

    public static string? FindBrowser()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LOCALAPPDATA") })
                if (root is { Length: > 0 })
                    candidates.AddRange([
                        Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"),
                        Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"),
                        Path.Combine(root, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                        Path.Combine(root, "Chromium", "Application", "chrome.exe"),
                    ]);
        }
        else if (OperatingSystem.IsMacOS())
            candidates.AddRange([
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
                "/Applications/Chromium.app/Contents/MacOS/Chromium",
                "/Applications/Brave Browser.app/Contents/MacOS/Brave Browser",
            ]);
        else
            foreach (var name in new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable", "brave-browser" })
                foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
                    candidates.Add(Path.Combine(dir, name));
        return candidates.FirstOrDefault(File.Exists);
    }

    // ---------------------------------------------------------------- tabs

    public async Task<List<BrowserTab>> TabsAsync(CancellationToken ct)
    {
        var json = await _http.GetStringAsync(_endpoint + "/json/list", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.EnumerateArray()
            .Where(t => t.TryGetProperty("type", out var type) && type.GetString() == "page")
            .Select(t => new BrowserTab(t.GetProperty("id").GetString()!, t.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "",
                t.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "", t.TryGetProperty("webSocketDebuggerUrl", out var ws) ? ws.GetString() ?? "" : ""))];
    }

    private async Task<CdpSession> PageAsync(CancellationToken ct)
    {
        if (_page is { IsOpen: true }) return _page;
        var tabs = await TabsAsync(ct).ConfigureAwait(false);
        var tab = tabs.FirstOrDefault(t => t.Id == _page?.TargetId && t.WebSocketUrl.Length > 0) ?? tabs.FirstOrDefault(t => t.WebSocketUrl.Length > 0);
        if (tab is null) tab = await NewTabAsync("about:blank", ct, attach: false).ConfigureAwait(false);
        await AttachAsync(tab, ct).ConfigureAwait(false);
        return _page!;
    }

    private async Task AttachAsync(BrowserTab tab, CancellationToken ct)
    {
        if (_page is not null) await _page.DisposeAsync().ConfigureAwait(false);
        _page = await CdpSession.ConnectAsync(tab.WebSocketUrl, tab.Id, ct).ConfigureAwait(false);
        _page.Event += OnEvent;
        await _page.SendAsync("Page.enable", null, ct).ConfigureAwait(false);
        await _page.SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);
        CurrentUrl = tab.Url;
        CurrentTitle = tab.Title;
    }

    private void OnEvent(string method, JsonElement p)
    {
        if (method != "Page.javascriptDialogOpening") return;
        var type = p.TryGetProperty("type", out var t) ? t.GetString() : "alert";
        var message = p.TryGetProperty("message", out var m) ? m.GetString() : "";
        if (type is "alert" or "beforeunload")
        {
            // Nothing to decide: accept so the page doesn't hang.
            var page = _page;
            _ = Task.Run(async () =>
            {
                try { if (page is not null) await page.SendAsync("Page.handleJavaScriptDialog", w => w.WriteBoolean("accept", true), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or WebSocketException or TimeoutException) { }
            });
            _pendingDialog = $"An {type} dialog said: {message} (accepted)";
        }
        else _pendingDialog = $"A {type} dialog is open: \"{message}\". Answer it with action=dialog (accept true/false{(type == "prompt" ? ", text" : "")}).";
    }

    /// <summary>Dialog notice to append to the next result (and clear).</summary>
    public string? TakeDialogNotice()
    {
        var d = _pendingDialog;
        if (d is not null && d.EndsWith("(accepted)", StringComparison.Ordinal)) _pendingDialog = null;
        return d;
    }

    public async Task<BrowserTab> NewTabAsync(string url, CancellationToken ct, bool attach = true)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, _endpoint + "/json/new?" + Uri.EscapeDataString(url));
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var t = doc.RootElement;
        var tab = new BrowserTab(t.GetProperty("id").GetString()!, "", url, t.GetProperty("webSocketDebuggerUrl").GetString()!);
        if (attach)
        {
            await AttachAsync(tab, ct).ConfigureAwait(false);
            await WaitForLoadAsync(ct).ConfigureAwait(false);
        }
        return tab;
    }

    public async Task<BrowserTab> SwitchTabAsync(string idOrIndex, CancellationToken ct)
    {
        var tabs = await TabsAsync(ct).ConfigureAwait(false);
        var tab = int.TryParse(idOrIndex, out var i) && i >= 1 && i <= tabs.Count ? tabs[i - 1] : tabs.FirstOrDefault(t => t.Id == idOrIndex)
            ?? throw new ArgumentException($"No tab {idOrIndex} (1–{tabs.Count})");
        await _http.GetAsync(_endpoint + "/json/activate/" + tab.Id, ct).ConfigureAwait(false);
        await AttachAsync(tab, ct).ConfigureAwait(false);
        return tab;
    }

    public async Task CloseTabAsync(string idOrIndex, CancellationToken ct)
    {
        var tabs = await TabsAsync(ct).ConfigureAwait(false);
        var tab = int.TryParse(idOrIndex, out var i) && i >= 1 && i <= tabs.Count ? tabs[i - 1] : tabs.FirstOrDefault(t => t.Id == idOrIndex)
            ?? throw new ArgumentException($"No tab {idOrIndex}");
        await _http.GetAsync(_endpoint + "/json/close/" + tab.Id, ct).ConfigureAwait(false);
        if (_page?.TargetId == tab.Id) { await _page.DisposeAsync().ConfigureAwait(false); _page = null; }
    }

    // ---------------------------------------------------------------- page operations

    public async Task<JsonElement> EvaluateAsync(string expression, CancellationToken ct, int timeoutSeconds = 30)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        var r = await page.SendAsync("Runtime.evaluate", w =>
        {
            w.WriteString("expression", expression);
            w.WriteBoolean("returnByValue", true);
            w.WriteBoolean("awaitPromise", true);
            w.WriteBoolean("userGesture", true);
        }, ct, timeoutSeconds).ConfigureAwait(false);
        if (r.TryGetProperty("exceptionDetails", out var ex))
        {
            var text = ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() : ex.TryGetProperty("text", out var t) ? t.GetString() : "error";
            throw new InvalidOperationException($"JavaScript error: {Util.TextUtil.FirstLine(text ?? "", 300)}");
        }
        return r.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var v) ? v.Clone() : default;
    }

    public async Task NavigateAsync(string url, CancellationToken ct)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        var r = await page.SendAsync("Page.navigate", w => w.WriteString("url", url), ct).ConfigureAwait(false);
        if (r.TryGetProperty("errorText", out var err) && err.GetString() is { Length: > 0 } e) throw new InvalidOperationException($"Navigation failed: {e}");
        await WaitForLoadAsync(ct).ConfigureAwait(false);
    }

    public async Task WaitForLoadAsync(CancellationToken ct, int timeoutMs = 15_000)
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(150, ct).ConfigureAwait(false);
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                var state = await EvaluateAsync("document.readyState", ct, 5).ConfigureAwait(false);
                if (state.ValueKind == JsonValueKind.String && state.GetString() == "complete") break;
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        await RefreshLocationAsync(ct).ConfigureAwait(false);
    }

    public async Task RefreshLocationAsync(CancellationToken ct)
    {
        try
        {
            var loc = await EvaluateAsync("JSON.stringify([location.href, document.title])", ct, 5).ConfigureAwait(false);
            if (loc.ValueKind == JsonValueKind.String)
            {
                using var doc = JsonDocument.Parse(loc.GetString()!);
                CurrentUrl = doc.RootElement[0].GetString();
                CurrentTitle = doc.RootElement[1].GetString();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException) { }
    }

    public async Task<string> SnapshotAsync(int maxText, CancellationToken ct)
    {
        var v = await EvaluateAsync(BrowserScripts.Snapshot.Replace("__MAXTEXT__", maxText.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal), ct).ConfigureAwait(false);
        await RefreshLocationAsync(ct).ConfigureAwait(false);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    /// <summary>Center of an element (CSS px in the viewport) after scrolling it into view.</summary>
    public async Task<(double X, double Y, string Label)> LocateAsync(string? reference, string? selector, CancellationToken ct)
    {
        var sel = reference is { Length: > 0 } r ? $"[data-dotcode-ref=\"{r.TrimStart('#', '@', 'e')}\"]" : selector ?? throw new ArgumentException("Give ref or selector");
        var v = await EvaluateAsync(BrowserScripts.Locate.Replace("__SEL__", BrowserScripts.Literal(sel), StringComparison.Ordinal), ct).ConfigureAwait(false);
        if (v.ValueKind != JsonValueKind.String) throw new ArgumentException(reference is not null ? $"No element with ref {reference} (take a new snapshot; refs change when the page changes)" : $"No element matches {selector}");
        using var doc = JsonDocument.Parse(v.GetString()!);
        return (doc.RootElement[0].GetDouble(), doc.RootElement[1].GetDouble(), doc.RootElement[2].GetString() ?? "");
    }

    public async Task MouseAsync(string type, double x, double y, string button = "left", int clickCount = 1, double deltaX = 0, double deltaY = 0, CancellationToken ct = default)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        await page.SendAsync("Input.dispatchMouseEvent", w =>
        {
            w.WriteString("type", type);
            w.WriteNumber("x", x);
            w.WriteNumber("y", y);
            if (type is "mousePressed" or "mouseReleased") { w.WriteString("button", button); w.WriteNumber("clickCount", clickCount); }
            if (type == "mouseWheel") { w.WriteNumber("deltaX", deltaX); w.WriteNumber("deltaY", deltaY); }
        }, ct).ConfigureAwait(false);
    }

    public async Task ClickAsync(double x, double y, string button, int count, CancellationToken ct)
    {
        await MouseAsync("mouseMoved", x, y, ct: ct).ConfigureAwait(false);
        for (var i = 1; i <= Math.Max(1, count); i++)
        {
            await MouseAsync("mousePressed", x, y, button, i, ct: ct).ConfigureAwait(false);
            await MouseAsync("mouseReleased", x, y, button, i, ct: ct).ConfigureAwait(false);
        }
    }

    public async Task InsertTextAsync(string text, CancellationToken ct)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        await page.SendAsync("Input.insertText", w => w.WriteString("text", text), ct).ConfigureAwait(false);
    }

    public async Task KeyAsync(string combo, CancellationToken ct)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        var (mods, key) = Desktop.ParseCombo(combo);
        var modifiers = mods.Sum(m => m switch { "alt" => 1, "ctrl" => 2, "cmd" => 4, "shift" => 8, _ => 0 });
        var (keyName, code, vk, text) = BrowserScripts.KeyInfo(key, mods.Contains("shift"));
        foreach (var type in new[] { "keyDown", "keyUp" })
            await page.SendAsync("Input.dispatchKeyEvent", w =>
            {
                w.WriteString("type", type);
                w.WriteString("key", keyName);
                w.WriteString("code", code);
                w.WriteNumber("windowsVirtualKeyCode", vk);
                w.WriteNumber("nativeVirtualKeyCode", vk);
                if (modifiers != 0) w.WriteNumber("modifiers", modifiers);
                if (type == "keyDown" && text is not null && (modifiers & ~8) == 0) w.WriteString("text", text);
            }, ct).ConfigureAwait(false);
    }

    public async Task<(byte[] Data, int Width, int Height)> ScreenshotAsync(bool fullPage, CancellationToken ct)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        var metrics = await EvaluateAsync("JSON.stringify([innerWidth, innerHeight, devicePixelRatio, scrollX, scrollY, document.documentElement.scrollHeight])", ct).ConfigureAwait(false);
        using var m = JsonDocument.Parse(metrics.GetString()!);
        double vw = m.RootElement[0].GetDouble(), vh = m.RootElement[1].GetDouble(), dpr = m.RootElement[2].GetDouble(), sx = m.RootElement[3].GetDouble(), sy = m.RootElement[4].GetDouble(), docH = m.RootElement[5].GetDouble();
        var height = fullPage ? Math.Min(docH, 8000) : vh;
        var r = await page.SendAsync("Page.captureScreenshot", w =>
        {
            w.WriteString("format", "jpeg");
            w.WriteNumber("quality", 75);
            w.WriteBoolean("captureBeyondViewport", fullPage);
            // CSS-pixel image: screenshot coordinates are the coordinates click(x,y) takes.
            w.WriteStartObject("clip");
            w.WriteNumber("x", fullPage ? 0 : sx);
            w.WriteNumber("y", fullPage ? 0 : sy);
            w.WriteNumber("width", vw);
            w.WriteNumber("height", height);
            w.WriteNumber("scale", 1 / Math.Max(dpr, 0.1));
            w.WriteEndObject();
        }, ct, 60).ConfigureAwait(false);
        return (Convert.FromBase64String(r.GetProperty("data").GetString()!), (int)vw, (int)height);
    }

    public async Task HandleDialogAsync(bool accept, string? text, CancellationToken ct)
    {
        var page = await PageAsync(ct).ConfigureAwait(false);
        await page.SendAsync("Page.handleJavaScriptDialog", w =>
        {
            w.WriteBoolean("accept", accept);
            if (text is not null) w.WriteString("promptText", text);
        }, ct).ConfigureAwait(false);
        _pendingDialog = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_page is not null) await _page.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
    }
}

/// <summary>JavaScript run in the page and key metadata for CDP key events.</summary>
public static class BrowserScripts
{
    /// <summary>A JavaScript string literal.</summary>
    public static string Literal(string s) => "\"" + JsonEncodedText.Encode(s, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    /// <summary>Text snapshot: URL, title, interactive elements tagged with stable <c>data-dotcode-ref</c> numbers,
    /// then the visible text. Elements outside the viewport are marked (scrolling isn't needed to use them).</summary>
    public const string Snapshot = """
        (() => {
          const maxText = __MAXTEXT__;
          window.__dotcodeRef = window.__dotcodeRef || 0;
          const sel = 'a[href],button,input,select,textarea,summary,[role=button],[role=link],[role=checkbox],[role=radio],[role=tab],[role=menuitem],[role=option],[role=switch],[role=combobox],[role=textbox],[contenteditable=""],[contenteditable=true],[onclick],[tabindex]:not([tabindex="-1"])';
          const vh = innerHeight, vw = innerWidth;
          const out = [];
          const seen = new Set();
          for (const el of document.querySelectorAll(sel)) {
            if (out.length >= 250) break;
            const r = el.getBoundingClientRect();
            if (r.width < 1 || r.height < 1) continue;
            const cs = getComputedStyle(el);
            if (cs.visibility === 'hidden' || cs.display === 'none' || el.disabled && el.tagName === 'INPUT' && el.type === 'hidden') continue;
            if (el.type === 'hidden') continue;
            let ref = el.getAttribute('data-dotcode-ref');
            if (!ref) { ref = String(++window.__dotcodeRef); el.setAttribute('data-dotcode-ref', ref); }
            if (seen.has(ref)) continue; seen.add(ref);
            const tag = el.tagName.toLowerCase();
            const role = el.getAttribute('role') || (tag === 'a' ? 'link' : tag === 'select' ? 'select' : tag === 'textarea' ? 'textbox' : tag === 'input' ? (el.type || 'text') : tag);
            let name = el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('title') || el.getAttribute('alt') || '';
            if (!name && el.labels && el.labels.length) name = el.labels[0].innerText;
            if (!name) name = (el.innerText || el.value || '').trim();
            name = name.replace(/\s+/g, ' ').slice(0, 80);
            let line = `[${ref}] ${role}`;
            if (name) line += ` "${name}"`;
            if (tag === 'input' || tag === 'textarea') { if (el.type === 'password') line += el.value ? ' value=•••' : ''; else if (el.value) line += ` value="${String(el.value).slice(0, 60)}"`; }
            if (tag === 'select' && el.selectedOptions.length) line += ` selected="${el.selectedOptions[0].text.slice(0, 40)}"`;
            if (el.checked) line += ' checked';
            if (el.disabled) line += ' disabled';
            if (tag === 'a' && el.href && !el.href.startsWith('javascript:')) line += ` -> ${el.getAttribute('href').slice(0, 80)}`;
            if (r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) line += ' (offscreen)';
            out.push(line);
          }
          const text = (document.body ? document.body.innerText : '').replace(/\n{3,}/g, '\n\n').trim();
          return `URL: ${location.href}\nTitle: ${document.title}\nViewport: ${vw}x${vh}, scrolled ${Math.round(scrollY)}/${Math.max(0, document.documentElement.scrollHeight - vh)}\n\nInteractive elements (use ref):\n${out.join('\n') || '(none)'}\n\nText:\n${text.length > maxText ? text.slice(0, maxText) + `\n… (${text.length - maxText} more characters; use evaluate or scroll)` : text}`;
        })()
        """;

    public const string Locate = """
        (() => {
          const el = document.querySelector(__SEL__);
          if (!el) return null;
          el.scrollIntoView({block: 'center', inline: 'center', behavior: 'instant'});
          const r = el.getBoundingClientRect();
          const label = (el.getAttribute('aria-label') || el.innerText || el.value || el.tagName).toString().replace(/\s+/g, ' ').trim().slice(0, 60);
          return JSON.stringify([r.left + r.width / 2, r.top + r.height / 2, label]);
        })()
        """;

    /// <summary>Focuses the element and, when <c>clear</c>, selects its current content so typing replaces it.</summary>
    public const string Focus = """
        (() => {
          const el = document.querySelector(__SEL__);
          if (!el) return false;
          el.scrollIntoView({block: 'center', behavior: 'instant'});
          el.focus();
          if (__CLEAR__) {
            if (typeof el.select === 'function' && el.tagName !== 'SELECT') el.select();
            else if (el.isContentEditable) { const r = document.createRange(); r.selectNodeContents(el); const s = getSelection(); s.removeAllRanges(); s.addRange(r); }
          }
          return true;
        })()
        """;

    public const string SelectOption = """
        (() => {
          const el = document.querySelector(__SEL__);
          if (!el || el.tagName !== 'SELECT') return 'not a <select>';
          const want = __VALUE__;
          const opt = [...el.options].find(o => o.value === want || o.text.trim() === want) || [...el.options].find(o => o.text.toLowerCase().includes(want.toLowerCase()));
          if (!opt) return 'no option ' + want + '; options: ' + [...el.options].map(o => o.text.trim()).join(', ');
          el.value = opt.value;
          el.dispatchEvent(new Event('input', {bubbles: true}));
          el.dispatchEvent(new Event('change', {bubbles: true}));
          return 'selected ' + opt.text.trim();
        })()
        """;

    public static (string Key, string Code, int Vk, string? Text) KeyInfo(string key, bool shift) => key switch
    {
        "enter" => ("Enter", "Enter", 13, "\r"),
        "tab" => ("Tab", "Tab", 9, null),
        "esc" => ("Escape", "Escape", 27, null),
        "backspace" => ("Backspace", "Backspace", 8, null),
        "delete" => ("Delete", "Delete", 46, null),
        "space" => (" ", "Space", 32, " "),
        "up" => ("ArrowUp", "ArrowUp", 38, null),
        "down" => ("ArrowDown", "ArrowDown", 40, null),
        "left" => ("ArrowLeft", "ArrowLeft", 37, null),
        "right" => ("ArrowRight", "ArrowRight", 39, null),
        "home" => ("Home", "Home", 36, null),
        "end" => ("End", "End", 35, null),
        "pageup" => ("PageUp", "PageUp", 33, null),
        "pagedown" => ("PageDown", "PageDown", 34, null),
        _ when key.Length > 1 && key[0] == 'f' && int.TryParse(key[1..], out var f) => ($"F{f}", $"F{f}", 111 + f, null),
        _ when key.Length == 1 && char.IsLetter(key[0]) => (shift ? key.ToUpperInvariant() : key, "Key" + key.ToUpperInvariant(), char.ToUpperInvariant(key[0]), shift ? key.ToUpperInvariant() : key),
        _ when key.Length == 1 && char.IsDigit(key[0]) => (key, "Digit" + key, key[0], key),
        _ when key.Length == 1 => (key, "", key[0], key),
        _ => throw new ArgumentException($"Unknown key '{key}'"),
    };
}
