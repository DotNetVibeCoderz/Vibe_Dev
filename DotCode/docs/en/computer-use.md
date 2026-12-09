# Computer use: browser and desktop

> 🇮🇩 [Bahasa Indonesia](../id/computer-use.md)

Two built-in tools let the model operate software that has no API or MCP server.

| Tool | What it drives | How |
|---|---|---|
| `Browser` | A Chromium browser (Chrome, Edge, Chromium, Brave) | Chrome DevTools Protocol — real mouse/keyboard events, page snapshots with element refs, screenshots |
| `Computer` | The whole desktop: any application | Screenshots + mouse and keyboard (Windows: Win32; macOS: CoreGraphics; Linux/X11: `xdotool` + `import`/`grim`/`scrot`) |

Prefer `Browser` for websites (cheaper: the page is read as text) and `Computer` for desktop apps.

## Browser: tasks that need a login

The browser uses a **persistent profile** (`~/.dotcode/browser-profile`), so you log in once — by hand in the window DotCode opens, or by asking the model to fill the form — and later sessions stay logged in. The browser keeps running between tool calls and is reused.

Actions: `navigate`, `snapshot` (text view with numbered refs for links, buttons, inputs), `screenshot`, `click`, `type` (optionally `submit`), `press` (keys like `Enter`, `ctrl+a`), `select`, `hover`, `scroll`, `back`, `forward`, `reload`, `wait`, `evaluate` (JavaScript), `tabs`, `new_tab`, `switch_tab`, `close_tab`, `dialog` (accept/dismiss alerts).

To use **your own browser** with its existing logins, start it with `--remote-debugging-port=9222` and set `computerUse.browser.cdpUrl` to `http://127.0.0.1:9222`.

`file:`, `javascript:`, `chrome:`, `edge:` and `devtools:` URLs are refused.

## Computer: desktop applications

Actions: `screenshot`, `click` (left/right/middle, double), `move`, `drag`, `scroll`, `type`, `key` (`ctrl+s`, `alt+F4`, `cmd+space`), `wait`, `cursor_position`, `list_windows`, `focus_window`, `open_app`; `screenshot_after: true` returns a fresh screenshot after an action. Coordinates are those of the (scaled-down) screenshot; DotCode maps them to the real screen, including HiDPI.

Linux needs an X11 session with `xdotool` and a screenshot tool; macOS needs Screen Recording and Accessibility permission for the terminal running DotCode.

## Permissions

| Rule | Matches |
|---|---|
| `Browser` | Every browser action |
| `Browser(domain:github.com)` | Actions on that site (and subdomains); the target is the URL being opened, or the current page |
| `Computer` | Desktop actions (each needs approval in `default` mode; `wait` never does) |

Allow a site once with "always allow" or add `"allow": ["Browser(domain:intranet.example.com)"]`.

## Turning it off

```jsonc
"computerUse": {
  "enabled": false,                 // removes both tools
  "desktop": false,                 // removes only Computer
  "browser": { "enabled": false }   // removes only Browser
}
```

or from the terminal: `dotcode config set -g computerUse.enabled false` (`-g` = user settings; without it the project settings; also `computerUse.desktop`, `computerUse.browser.enabled`). Other settings: `maxScreenshotWidth` (default 1280), `browser.executable`, `browser.userDataDir`, `browser.cdpUrl`, `browser.headless`.
