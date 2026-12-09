using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.ComputerUse;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>Browser automation over the DevTools protocol in a persistent-profile browser (logins survive).</summary>
public sealed class BrowserTool : Tool
{
    public override string Name => "Browser";
    public override string Description => """
        Controls a real Chromium browser (Chrome/Edge/Chromium/Brave) for web tasks that need a logged-in session or real page interaction — web apps without an API or MCP server. The browser uses DotCode's own persistent profile, so when a site needs login, navigate to it and ask the user to sign in in the browser window (AskUserQuestion), then continue: the session is remembered for later runs. Typical loop: navigate → snapshot (text with [ref] numbers for interactive elements) → click/type/select by ref → snapshot again to check. Use screenshot when layout or visuals matter (its pixel coordinates work with click x/y). Never type passwords or payment details yourself unless the user explicitly provided them for this purpose; prefer letting the user log in.
        Actions: navigate(url) · snapshot(max_text) · screenshot(full_page) · click(ref|selector|x,y, button, double) · type(ref|selector, text, clear, submit) · press(keys, e.g. "Enter", "ctrl+a") · select(ref|selector, value) · hover(ref|selector|x,y) · scroll(dy, ref) · back · forward · reload · wait(ms | text | selector, timeout_ms) · evaluate(script) · tabs · new_tab(url) · switch_tab(tab) · close_tab(tab) · dialog(accept, text).
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "action":{"type":"string","enum":["navigate","snapshot","screenshot","click","type","press","select","hover","scroll","back","forward","reload","wait","evaluate","tabs","new_tab","switch_tab","close_tab","dialog"]},
          "url":{"type":"string"},
          "ref":{"type":"string","description":"Element ref from the last snapshot"},
          "selector":{"type":"string","description":"CSS selector (alternative to ref)"},
          "x":{"type":"number"},"y":{"type":"number"},
          "text":{"type":"string","description":"type: text to enter; wait: text to wait for; dialog: prompt answer"},
          "keys":{"type":"string"},
          "value":{"type":"string","description":"select: option value or label"},
          "button":{"type":"string","enum":["left","right","middle"]},
          "double":{"type":"boolean"},
          "clear":{"type":"boolean","description":"type: replace existing content (default true)"},
          "submit":{"type":"boolean","description":"type: press Enter afterwards"},
          "dy":{"type":"number","description":"scroll: pixels, positive = down (default 600)"},
          "ms":{"type":"integer"},
          "timeout_ms":{"type":"integer"},
          "script":{"type":"string","description":"evaluate: JavaScript expression (may be async); its value is returned as JSON"},
          "tab":{"type":"string","description":"Tab number from tabs (1-based) or id"},
          "accept":{"type":"boolean"},
          "full_page":{"type":"boolean"},
          "max_text":{"type":"integer","description":"snapshot: max characters of page text (default 4000)"},
          "snapshot":{"type":"boolean","description":"Return a snapshot after the action"}},
         "required":["action"]}
        """);

    private static string Action(JsonElement input) => input.GetString("action") ?? "snapshot";

    public override bool IsReadOnly(JsonElement input) => Action(input) is "snapshot" or "screenshot" or "tabs" or "wait";
    public override bool IsConcurrencySafe(JsonElement input) => false;
    public override bool IsEnabled(AgentSession session) => session.Runtime.Settings.ComputerUse is not { Enabled: false } and not { Browser.Enabled: false };
    public override int MaxResultChars => 40_000;

    public override string DisplayName(JsonElement input, AgentSession s)
    {
        var action = Action(input);
        var detail = input.GetString("url") ?? (input.GetString("ref") is { } r ? $"[{r}]" : null);
        detail ??= input.GetString("selector") ?? input.GetString("keys") ?? input.GetString("tab");
        if (action == "type" && input.GetString("text") is { } t) detail = $"{detail} \"{Util.TextUtil.FirstLine(t, 30)}\"".Trim();
        return $"Browser({action}{(detail is { Length: > 0 } ? " " + detail : "")})";
    }

    /// <summary>Navigation is checked against the target URL; everything else against the page it acts on, so
    /// "Browser(domain:example.com)" allows working on that site.</summary>
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession session) =>
        Action(input) is "navigate" or "new_tab" && input.GetString("url") is { } url
            ? new(PermissionKind.Web, url)
            : new(PermissionKind.Web, BrowserController.KnownUrl is { Length: > 0 } known && !known.StartsWith("about:", StringComparison.Ordinal) ? known : "browser://current-page");

    public override string? Validate(JsonElement input, AgentSession session)
    {
        var action = Action(input);
        if (action is "navigate" or "new_tab" && input.GetString("url") is { } u)
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) && !Uri.TryCreate("https://" + u, UriKind.Absolute, out uri)) return $"Invalid URL: {u}";
            if (uri.Scheme is "file" or "javascript" or "chrome" or "edge" or "devtools") return $"{uri.Scheme}: URLs are not allowed";
        }
        if (action == "navigate" && input.GetString("url") is null) return "navigate needs url";
        if (action == "type" && input.GetString("text") is null) return "type needs text";
        if (action == "press" && input.GetString("keys") is null) return "press needs keys";
        if (action == "evaluate" && input.GetString("script") is null) return "evaluate needs script";
        return null;
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        BrowserController browser;
        try { browser = await BrowserController.GetAsync(ctx.Session.Runtime.Settings.ComputerUse?.Browser, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or HttpRequestException) { return ToolResult.Error(ex.Message); }

        try
        {
            return await browser.LockedAsync(() => RunAsync(browser, input, ctx, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or TimeoutException or HttpRequestException or WebSocketException or JsonException or FormatException)
        {
            var notice = browser.TakeDialogNotice();
            return ToolResult.Error(ex.Message + (notice is null ? "" : "\n" + notice));
        }
    }

    private static string Url(string u) => Uri.TryCreate(u, UriKind.Absolute, out _) ? u : "https://" + u;

    private static async Task<ToolResult> RunAsync(BrowserController b, JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var action = Action(input);
        string? message;
        var wantSnapshot = input.GetBool("snapshot") == true;
        var maxText = input.GetProp("max_text") is { ValueKind: JsonValueKind.Number } mt ? mt.GetInt32() : 4000;
        string? reference = input.GetString("ref"), selector = input.GetString("selector");
        double? X() => input.GetProp("x") is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
        double? Y() => input.GetProp("y") is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
        string Sel() => reference is { Length: > 0 } r ? $"[data-dotcode-ref=\"{r.TrimStart('#', '@', 'e')}\"]" : selector ?? throw new ArgumentException("Give ref or selector");

        switch (action)
        {
            case "navigate":
                ctx.Progress($"Opening {input.GetString("url")}");
                await b.NavigateAsync(Url(input.GetString("url")!), ct).ConfigureAwait(false);
                return Text(b, await b.SnapshotAsync(Math.Min(maxText, 3000), ct).ConfigureAwait(false), $"{b.CurrentTitle} ({b.CurrentUrl})");
            case "snapshot":
                return Text(b, await b.SnapshotAsync(maxText, ct).ConfigureAwait(false), $"Snapshot of {b.CurrentUrl}");
            case "screenshot":
            {
                var (data, w, h) = await b.ScreenshotAsync(input.GetBool("full_page") == true, ct).ConfigureAwait(false);
                await b.RefreshLocationAsync(ct).ConfigureAwait(false);
                return new ToolResult
                {
                    Content = [new TextPart($"Screenshot of {b.CurrentUrl} ({w}x{h} CSS px; click x/y use these coordinates{(input.GetBool("full_page") == true ? ", measured from the top of the page" : "")}).{Dialog(b)}"), new ImagePart(Convert.ToBase64String(data), "image/jpeg")],
                    Summary = $"Screenshot {w}x{h}",
                };
            }
            case "click":
            {
                double x, y;
                string label;
                if (X() is { } cx && Y() is { } cy && reference is null && selector is null) (x, y, label) = (cx, cy, $"({cx:0},{cy:0})");
                else (x, y, label) = await b.LocateAsync(reference, selector, ct).ConfigureAwait(false);
                var before = b.CurrentUrl;
                await b.ClickAsync(x, y, input.GetString("button") ?? "left", input.GetBool("double") == true ? 2 : 1, ct).ConfigureAwait(false);
                await Task.Delay(400, ct).ConfigureAwait(false);
                await b.WaitForLoadAsync(ct, 8000).ConfigureAwait(false);
                message = $"Clicked {(reference is { } r ? $"[{r}] " : "")}\"{label}\"" + (b.CurrentUrl != before ? $" → now at {b.CurrentUrl} ({b.CurrentTitle})" : "");
                break;
            }
            case "hover":
            {
                var (x, y, label) = X() is { } hx && Y() is { } hy && reference is null && selector is null ? (hx, hy, "") : await b.LocateAsync(reference, selector, ct).ConfigureAwait(false);
                await b.MouseAsync("mouseMoved", x, y, ct: ct).ConfigureAwait(false);
                message = $"Hovering {label}";
                break;
            }
            case "type":
            {
                var text = input.GetString("text")!;
                if (reference is not null || selector is not null)
                {
                    var focused = await b.EvaluateAsync(BrowserScripts.Focus.Replace("__SEL__", BrowserScripts.Literal(Sel()), StringComparison.Ordinal)
                        .Replace("__CLEAR__", input.GetBool("clear") == false ? "false" : "true", StringComparison.Ordinal), ct).ConfigureAwait(false);
                    if (focused.ValueKind != JsonValueKind.True) throw new ArgumentException(reference is not null ? $"No element with ref {reference} (take a new snapshot)" : $"No element matches {selector}");
                }
                await b.InsertTextAsync(text, ct).ConfigureAwait(false);
                if (input.GetBool("submit") == true)
                {
                    await b.KeyAsync("enter", ct).ConfigureAwait(false);
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    await b.WaitForLoadAsync(ct, 10_000).ConfigureAwait(false);
                }
                var shown = LooksSecret(input) ? new string('•', Math.Min(text.Length, 12)) : Util.TextUtil.FirstLine(text, 60);
                message = $"Typed \"{shown}\"{(reference is { } r ? $" into [{r}]" : "")}{(input.GetBool("submit") == true ? $" and pressed Enter → {b.CurrentUrl}" : "")}";
                break;
            }
            case "press":
                await b.KeyAsync(input.GetString("keys")!, ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
                await b.RefreshLocationAsync(ct).ConfigureAwait(false);
                message = $"Pressed {input.GetString("keys")}";
                break;
            case "select":
            {
                var r = await b.EvaluateAsync(BrowserScripts.SelectOption.Replace("__SEL__", BrowserScripts.Literal(Sel()), StringComparison.Ordinal)
                    .Replace("__VALUE__", BrowserScripts.Literal(input.GetString("value") ?? input.GetString("text") ?? ""), StringComparison.Ordinal), ct).ConfigureAwait(false);
                message = r.ValueKind == JsonValueKind.String ? r.GetString() : "done";
                break;
            }
            case "scroll":
            {
                var dy = input.GetProp("dy") is { ValueKind: JsonValueKind.Number } d ? d.GetDouble() : 600;
                double x, y;
                if (reference is not null || selector is not null) (x, y, _) = await b.LocateAsync(reference, selector, ct).ConfigureAwait(false);
                else
                {
                    var size = await b.EvaluateAsync("JSON.stringify([innerWidth/2, innerHeight/2])", ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(size.GetString()!);
                    (x, y) = (doc.RootElement[0].GetDouble(), doc.RootElement[1].GetDouble());
                }
                await b.MouseAsync("mouseWheel", x, y, deltaY: dy, ct: ct).ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false);
                var pos = await b.EvaluateAsync("Math.round(scrollY) + '/' + Math.max(0, document.documentElement.scrollHeight - innerHeight)", ct).ConfigureAwait(false);
                message = $"Scrolled {dy:0}px; position {pos.GetString()}";
                break;
            }
            case "back" or "forward":
                await b.EvaluateAsync(action == "back" ? "history.back()" : "history.forward()", ct).ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false);
                await b.WaitForLoadAsync(ct).ConfigureAwait(false);
                message = $"Now at {b.CurrentUrl} ({b.CurrentTitle})";
                break;
            case "reload":
                await b.EvaluateAsync("location.reload()", ct).ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false);
                await b.WaitForLoadAsync(ct).ConfigureAwait(false);
                message = $"Reloaded {b.CurrentUrl}";
                break;
            case "wait":
            {
                var timeout = input.GetProp("timeout_ms") is { ValueKind: JsonValueKind.Number } t ? t.GetInt32() : 10_000;
                if (input.GetString("text") is { } text || selector is not null)
                {
                    var probe = selector is not null ? $"!!document.querySelector({BrowserScripts.Literal(selector)})" : $"document.body && document.body.innerText.includes({BrowserScripts.Literal(input.GetString("text")!)})";
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        if ((await b.EvaluateAsync(probe, ct).ConfigureAwait(false)).ValueKind == JsonValueKind.True) { message = $"Found after {sw.ElapsedMilliseconds} ms"; break; }
                        if (sw.ElapsedMilliseconds > timeout) return ToolResult.Error($"Not found within {timeout} ms");
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var ms = input.GetProp("ms") is { ValueKind: JsonValueKind.Number } m ? Math.Clamp(m.GetInt32(), 0, 60_000) : 1000;
                    await Task.Delay(ms, ct).ConfigureAwait(false);
                    message = $"Waited {ms} ms";
                }
                break;
            }
            case "evaluate":
            {
                var v = await b.EvaluateAsync(input.GetString("script")!, ct, 60).ConfigureAwait(false);
                message = v.ValueKind == JsonValueKind.Undefined ? "undefined" : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                break;
            }
            case "tabs":
            {
                var tabs = await b.TabsAsync(ct).ConfigureAwait(false);
                var sb = new StringBuilder();
                for (var i = 0; i < tabs.Count; i++) sb.Append(CultureInfo.InvariantCulture, $"{i + 1}. {tabs[i].Title} — {tabs[i].Url}\n");
                return ToolResult.Ok(sb.Length == 0 ? "No tabs." : sb.ToString().TrimEnd(), Util.TextUtil.Plural(tabs.Count, "tab"));
            }
            case "new_tab":
                await b.NewTabAsync(Url(input.GetString("url") ?? "about:blank"), ct).ConfigureAwait(false);
                message = $"Opened {b.CurrentUrl} ({b.CurrentTitle})";
                break;
            case "switch_tab":
            {
                var tab = await b.SwitchTabAsync(input.GetString("tab") ?? throw new ArgumentException("switch_tab needs tab"), ct).ConfigureAwait(false);
                await b.RefreshLocationAsync(ct).ConfigureAwait(false);
                message = $"Switched to {tab.Title} ({b.CurrentUrl})";
                break;
            }
            case "close_tab":
                await b.CloseTabAsync(input.GetString("tab") ?? throw new ArgumentException("close_tab needs tab"), ct).ConfigureAwait(false);
                message = "Closed the tab";
                break;
            case "dialog":
                await b.HandleDialogAsync(input.GetBool("accept") != false, input.GetString("text"), ct).ConfigureAwait(false);
                message = input.GetBool("accept") != false ? "Accepted the dialog" : "Dismissed the dialog";
                break;
            default:
                return ToolResult.Error($"Unknown action {action}");
        }

        if (wantSnapshot) return Text(b, message + "\n\n" + await b.SnapshotAsync(maxText, ct).ConfigureAwait(false), message ?? action);
        return Text(b, message ?? "Done.", message ?? action);
    }

    private static bool LooksSecret(JsonElement input) =>
        (input.GetString("ref") ?? input.GetString("selector") ?? "").Contains("password", StringComparison.OrdinalIgnoreCase);

    private static string Dialog(BrowserController b) => b.TakeDialogNotice() is { } d ? "\n" + d : "";

    private static ToolResult Text(BrowserController b, string text, string summary) =>
        ToolResult.Ok(text + Dialog(b), Util.TextUtil.FirstLine(summary, 100));
}

/// <summary>Desktop control: screenshots, mouse, keyboard, windows and apps — for applications with no API.</summary>
public sealed class ComputerTool : Tool
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public override string Name => "Computer";
    public override string Description => """
        Controls this computer's desktop like a person would: takes screenshots and uses the mouse and keyboard, for desktop applications that have no API, CLI or MCP server. Start with screenshot; x/y coordinates are pixels in the most recent screenshot (scaled to fit), so take a fresh screenshot after the screen changes. For web pages prefer the Browser tool (faster, more reliable). Every action asks the user's permission unless allowed by a rule.
        Actions: screenshot · click(x, y, button, count) · move(x, y) · drag(x, y, to_x, to_y) · scroll(x, y, dy, dx; positive dy = down, in wheel notches) · type(text) · key(keys, e.g. "enter", "ctrl+s", "alt+tab", "cmd+space") · wait(ms) · cursor_position · list_windows · focus_window(window) · open_app(app: name, path or URL). Set screenshot_after=true to get a screenshot right after an action.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "action":{"type":"string","enum":["screenshot","click","move","drag","scroll","type","key","wait","cursor_position","list_windows","focus_window","open_app"]},
          "x":{"type":"integer"},"y":{"type":"integer"},
          "to_x":{"type":"integer"},"to_y":{"type":"integer"},
          "button":{"type":"string","enum":["left","right","middle"]},
          "count":{"type":"integer","description":"click: 2 for double-click"},
          "dx":{"type":"integer"},"dy":{"type":"integer"},
          "text":{"type":"string"},
          "keys":{"type":"string"},
          "ms":{"type":"integer"},
          "window":{"type":"string","description":"focus_window: part of the window title or the app/process name"},
          "app":{"type":"string"},
          "screenshot_after":{"type":"boolean"}},
         "required":["action"]}
        """);

    private static string Action(JsonElement input) => input.GetString("action") ?? "screenshot";

    public override bool IsReadOnly(JsonElement input) => Action(input) is "cursor_position" or "list_windows" or "wait";
    public override bool IsConcurrencySafe(JsonElement input) => false;
    public override bool IsEnabled(AgentSession session) => session.Runtime.Settings.ComputerUse is not { Enabled: false } and not { Desktop: false };

    public override string DisplayName(JsonElement input, AgentSession s)
    {
        var a = Action(input);
        var detail = a switch
        {
            "click" or "move" or "scroll" => $" {input.GetProp("x")?.ToString()},{input.GetProp("y")?.ToString()}",
            "drag" => $" {input.GetProp("x")?.ToString()},{input.GetProp("y")?.ToString()} → {input.GetProp("to_x")?.ToString()},{input.GetProp("to_y")?.ToString()}",
            "type" => $" \"{Util.TextUtil.FirstLine(input.GetString("text") ?? "", 30)}\"",
            "key" => " " + input.GetString("keys"),
            "focus_window" => " " + input.GetString("window"),
            "open_app" => " " + input.GetString("app"),
            _ => "",
        };
        return $"Computer({a}{detail})";
    }

    // Seeing or driving the desktop always needs consent ("Computer" rule allows it for the session).
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession session) =>
        Action(input) == "wait" ? new(PermissionKind.None) : new(PermissionKind.Other, Action(input));

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var maxWidth = Math.Clamp(ctx.Session.Runtime.Settings.ComputerUse?.MaxScreenshotWidth ?? 1280, 320, 3840);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Run(Desktop.Shared, input, maxWidth, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            return ToolResult.Error(ex is DllNotFoundException or EntryPointNotFoundException ? $"Desktop control is not available here: {ex.Message}" : ex.Message);
        }
        finally { Gate.Release(); }
    }

    private static int Int(JsonElement input, string name) =>
        input.GetProp(name) is { ValueKind: JsonValueKind.Number } v ? (int)Math.Round(v.GetDouble()) : throw new ArgumentException($"{name} is required");

    private static ToolResult Shot(Desktop d, int maxWidth, string? prefix)
    {
        var s = d.Capture(maxWidth);
        var text = $"{prefix}{(prefix is null ? "" : "\n")}Screenshot {s.Width}x{s.Height} of a {s.ScreenWidth}x{s.ScreenHeight} screen ({d.Platform}); use these image coordinates for x/y.";
        return new ToolResult { Content = [new TextPart(text), new ImagePart(Convert.ToBase64String(s.Data), s.MediaType)], Summary = prefix ?? $"Screenshot {s.Width}x{s.Height}" };
    }

    private static ToolResult Run(Desktop d, JsonElement input, int maxWidth, CancellationToken ct)
    {
        var action = Action(input);
        // Coordinates refer to a screenshot: without one yet, assume the default scaling.
        if (action is not ("screenshot" or "wait" or "type" or "key" or "open_app")) d.EnsureScale(maxWidth);
        string message;
        switch (action)
        {
            case "screenshot":
                return Shot(d, maxWidth, null);
            case "click":
                d.Click(Int(input, "x"), Int(input, "y"), input.GetString("button") ?? "left", input.GetProp("count") is { ValueKind: JsonValueKind.Number } c ? c.GetInt32() : 1);
                message = $"Clicked at ({Int(input, "x")},{Int(input, "y")})";
                break;
            case "move":
                d.MoveTo(Int(input, "x"), Int(input, "y"));
                message = $"Moved to ({Int(input, "x")},{Int(input, "y")})";
                break;
            case "drag":
                d.Drag(Int(input, "x"), Int(input, "y"), Int(input, "to_x"), Int(input, "to_y"));
                message = "Dragged";
                break;
            case "scroll":
            {
                var dy = input.GetProp("dy") is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : 3;
                var dx = input.GetProp("dx") is { ValueKind: JsonValueKind.Number } h ? h.GetInt32() : 0;
                d.Scroll(Int(input, "x"), Int(input, "y"), dx, dy);
                message = $"Scrolled {dy} notch(es)";
                break;
            }
            case "type":
                d.TypeText(input.GetString("text") ?? throw new ArgumentException("text is required"));
                message = $"Typed {input.GetString("text")!.Length} characters";
                break;
            case "key":
                d.Key(input.GetString("keys") ?? throw new ArgumentException("keys is required"));
                message = $"Pressed {input.GetString("keys")}";
                break;
            case "wait":
            {
                var ms = input.GetProp("ms") is { ValueKind: JsonValueKind.Number } m ? Math.Clamp(m.GetInt32(), 0, 60_000) : 1000;
                Task.Delay(ms, ct).Wait(ct);
                message = $"Waited {ms} ms";
                break;
            }
            case "cursor_position":
            {
                var (x, y) = d.CursorPosition();
                return ToolResult.Ok($"Cursor at ({x},{y}) in screenshot coordinates", $"({x},{y})");
            }
            case "list_windows":
            {
                var windows = d.Windows();
                return ToolResult.Ok(WindowList.Format(windows, d), Util.TextUtil.Plural(windows.Count, "window"));
            }
            case "focus_window":
            {
                var w = input.GetString("window") ?? throw new ArgumentException("window is required");
                if (!d.Focus(w)) return ToolResult.Error($"No window matching \"{w}\" (list_windows shows them)");
                message = $"Focused {w}";
                break;
            }
            case "open_app":
                d.Launch(input.GetString("app") ?? throw new ArgumentException("app is required"));
                Task.Delay(1500, ct).Wait(ct);
                message = $"Opened {input.GetString("app")}";
                break;
            default:
                return ToolResult.Error($"Unknown action {action}");
        }
        if (input.GetBool("screenshot_after") == true)
        {
            Task.Delay(400, ct).Wait(ct);
            return Shot(d, maxWidth, message);
        }
        return ToolResult.Ok(message, message);
    }
}
