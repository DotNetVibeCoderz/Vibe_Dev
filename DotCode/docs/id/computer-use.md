# Computer use: browser dan desktop

> 🇬🇧 [English](../en/computer-use.md)

Dua tool bawaan membuat model bisa mengoperasikan software yang tidak punya API atau server MCP.

| Tool | Yang dikendalikan | Cara |
|---|---|---|
| `Browser` | Browser Chromium (Chrome, Edge, Chromium, Brave) | Chrome DevTools Protocol — event mouse/keyboard nyata, snapshot halaman dengan ref elemen, screenshot |
| `Computer` | Seluruh desktop: aplikasi apa pun | Screenshot + mouse dan keyboard (Windows: Win32; macOS: CoreGraphics; Linux/X11: `xdotool` + `import`/`grim`/`scrot`) |

Gunakan `Browser` untuk situs web (lebih hemat: halaman dibaca sebagai teks) dan `Computer` untuk aplikasi desktop.

## Browser: tugas yang perlu login

Browser memakai **profil persisten** (`~/.dotcode/browser-profile`), jadi Anda cukup login sekali — manual di jendela yang dibuka DotCode, atau minta model mengisi formnya — dan sesi berikutnya tetap login. Browser tetap berjalan di antara pemanggilan tool dan dipakai ulang.

Aksi: `navigate`, `snapshot` (tampilan teks dengan ref bernomor untuk link, tombol, input), `screenshot`, `click`, `type` (opsional `submit`), `press` (tombol seperti `Enter`, `ctrl+a`), `select`, `hover`, `scroll`, `back`, `forward`, `reload`, `wait`, `evaluate` (JavaScript), `tabs`, `new_tab`, `switch_tab`, `close_tab`, `dialog` (terima/tolak alert).

Untuk memakai **browser Anda sendiri** beserta login-nya, jalankan dengan `--remote-debugging-port=9222` dan set `computerUse.browser.cdpUrl` ke `http://127.0.0.1:9222`.

URL `file:`, `javascript:`, `chrome:`, `edge:` dan `devtools:` ditolak.

## Computer: aplikasi desktop

Aksi: `screenshot`, `click` (kiri/kanan/tengah, dobel), `move`, `drag`, `scroll`, `type`, `key` (`ctrl+s`, `alt+F4`, `cmd+space`), `wait`, `cursor_position`, `list_windows`, `focus_window`, `open_app`; `screenshot_after: true` mengembalikan screenshot baru setelah aksi. Koordinat mengikuti screenshot (yang diperkecil); DotCode memetakannya ke layar sebenarnya, termasuk HiDPI.

Linux butuh sesi X11 dengan `xdotool` dan tool screenshot; macOS butuh izin Screen Recording dan Accessibility untuk terminal yang menjalankan DotCode.

## Izin

| Aturan | Cocok untuk |
|---|---|
| `Browser` | Semua aksi browser |
| `Browser(domain:github.com)` | Aksi di situs itu (dan subdomainnya); targetnya URL yang dibuka, atau halaman saat ini |
| `Computer` | Aksi desktop (masing-masing butuh persetujuan di mode `default`; `wait` tidak pernah) |

Izinkan sebuah situs sekali dengan "always allow" atau tambahkan `"allow": ["Browser(domain:intranet.example.com)"]`.

## Mematikan

```jsonc
"computerUse": {
  "enabled": false,                 // menghapus kedua tool
  "desktop": false,                 // hanya menghapus Computer
  "browser": { "enabled": false }   // hanya menghapus Browser
}
```

atau dari terminal: `dotcode config set -g computerUse.enabled false` (`-g` = setting user; tanpa itu setting proyek; juga `computerUse.desktop`, `computerUse.browser.enabled`). Setting lain: `maxScreenshotWidth` (default 1280), `browser.executable`, `browser.userDataDir`, `browser.cdpUrl`, `browser.headless`.
