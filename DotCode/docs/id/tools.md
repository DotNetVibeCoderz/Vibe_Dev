# Tool bawaan

> 🇬🇧 [English](../en/tools.md)

| Tool | Fungsi | Baca-saja | Butuh izin (mode default) |
|---|---|---|---|
| `Read` | Membaca file dengan nomor baris (offset/limit), gambar, PDF, notebook; `allow_large` membaca melewati batas 512 KB bila muat di konteks | ✔ | di luar direktori kerja / file rahasia |
| `Write` | Membuat/menimpa file (file lama harus di-Read dulu) | | ✔ |
| `Edit` | Penggantian string persis; `replace_all`; mempertahankan CRLF dan BOM | | ✔ |
| `NotebookEdit` | Ganti/sisip/hapus sel Jupyter | | ✔ |
| `Glob` | Cari file berdasarkan pola (`**/*.cs`, `{a,b}`), terbaru dulu | ✔ | |
| `Grep` | Pencarian regex via ripgrep (ada fallback), mode content/files/count | ✔ | |
| `LSP` | Kecerdasan kode dari language server: definisi, implementasi, referensi, hover, simbol dokumen/workspace, diagnostik | ✔ | di luar direktori kerja |
| `Bash` | Menjalankan bash (Git Bash di Windows); direktori kerja persisten; timeout; latar belakang | hanya perintah baca | ✔ |
| `PowerShell` | Menjalankan PowerShell (Windows PowerShell atau pwsh) | hanya perintah baca | ✔ |
| `BashOutput`, `KillShell` | Baca output / hentikan shell latar belakang | ✔ | |
| `Monitor` | Menjalankan perintah berumur panjang yang baris output barunya datang sebagai notifikasi (watcher, tail log, deploy) | hanya perintah baca | ✔ (aturan Bash berlaku) |
| `TaskOutput`, `TaskStop` | Status/output shell, agent atau monitor latar belakang; menghentikannya | ✔ | |
| `SendMessage`, `ListAgents` | Kirim pesan ke agent latar belakang (yang sudah selesai melanjutkan dengan konteksnya) atau ke sesi DotCode lain di mesin ini; daftar siapa yang bisa dikirimi | ✔ | |
| `CronCreate`, `CronList`, `CronDelete`, `ScheduleWakeup` | Menjadwalkan prompt di sesi ini (cron, `/loop` yang mengatur jedanya sendiri); hanya mode interaktif | ✔ | |
| `Scheduler` | Daemon penjadwal persisten (juga di mesin remote via SSH): install/uninstall, status, job — lihat [Daemon penjadwal](penjadwal.md) | status/list/logs | ✔ |
| `WebFetch` | Ambil URL, ubah HTML ke markdown, jawab prompt dengan model cepat | ✔ | ✔ (per domain) |
| `WebSearch` | Pencarian web (Tavily bila ada `TAVILY_API_KEY`, fallback DuckDuckGo) | ✔ | ✔ |
| `Browser` | Mengoperasikan browser Chromium dengan profil login persisten — lihat [Computer use](computer-use.md) | snapshot/screenshot/tabs | ✔ (per domain) |
| `Computer` | Screenshot, mouse dan keyboard untuk aplikasi desktop apa pun — lihat [Computer use](computer-use.md) | | ✔ |
| `RegisterModel` | Mendaftarkan provider/model dari teks bebas, file atau URL (key disimpan di secret store) | dry run | ✔ |
| `TodoWrite` | Mengelola daftar tugas yang terlihat (default) | ✔ | |
| `TaskCreate`, `TaskUpdate`, `TaskList`, `TaskGet` | Daftar tugas terstruktur dengan id, pemilik dan dependensi (`addBlockedBy`); menggantikan TodoWrite dengan `"taskTools": true` | ✔ | |
| `ToolSearch` | Memuat skema tool MCP yang ditunda sesuai kebutuhan (lihat di bawah) | ✔ | |
| `Agent` | Menjalankan subagent dengan konteks sendiri; `run_in_background` untuk kerja paralel | ✔ | |
| `Skill` | Memuat instruksi skill | ✔ | |
| `AskUserQuestion` | Menanyakan 1–4 pertanyaan pilihan ganda | ✔ | |
| `ExitPlanMode` | Menyajikan rencana untuk disetujui (plan mode) | ✔ | |
| `mcp__<server>__<tool>` | Tool dari server MCP | sesuai hint server | ✔ |

## Model eksekusi

- Semua pemanggilan tool dalam satu respons divalidasi, lalu dijalankan: **pemanggilan baca-saja yang berurutan berjalan paralel** (hingga 10), sisanya berurutan; urutan hasil dipertahankan.
- Setiap pemanggilan melewati hook `PreToolUse` → mesin izin (dan dialog bila perlu) → eksekusi → hook `PostToolUse`.
- Error dikembalikan ke model sebagai hasil tool bertanda error; loop tetap berjalan agar model bisa memperbaiki.
- Hasil yang terlalu panjang dipotong (awal+akhir) dan output lengkap disimpan ke file sementara yang bisa dibaca model.
- Direktori kerja shell persisten antar pemanggilan. Timeout default 2 menit, maks 10 menit; seluruh pohon proses dihentikan saat timeout atau `Esc`.

## LSP (language server)

Tool `LSP` memberi model jawaban semantik yang presisi, bukan sekadar pencarian teks:

| Operasi | Input | Jawaban |
|---|---|---|
| `goToDefinition`, `goToImplementation` | `file_path`, `line`, `character` (mulai 1) | `path:baris:kolom` beserta baris kodenya |
| `findReferences` | sama | semua pemakaian di workspace, dengan jumlah per file |
| `hover` | sama | signature tipe dan dokumentasi |
| `documentSymbol` | `file_path` | kerangka file (class, method, field…) dengan nomor baris |
| `workspaceSymbol` | `file_path` (file apa pun dari bahasa itu), `query` | simbol yang cocok di proyek |
| `diagnostics` | `file_path` | error dan warning dari compiler / pemeriksa tipe |

**Server.** DotCode memilih server berdasarkan ekstensi file dan menyalakannya saat pertama dipakai (satu per server dan root workspace; root adalah folder terdekat yang berisi penanda seperti `tsconfig.json`, `pyproject.toml`, `go.mod`, `Cargo.toml`, atau `*.csproj`). Default bawaan dipakai bila executable-nya ada di `PATH` atau di `node_modules/.bin` proyek:

| Nama | Perintah | File | Instalasi |
|---|---|---|---|
| typescript | `typescript-language-server --stdio` | .ts .tsx .js .jsx .mjs .cjs | `npm i -g typescript typescript-language-server` (TypeScript 5.x: compiler native TypeScript 7 tidak lagi menyertakan `tsserver`) |
| python | `pyright-langserver --stdio` | .py .pyi | `npm i -g pyright` |
| go | `gopls` | .go | `go install golang.org/x/tools/gopls@latest` |
| rust | `rust-analyzer` | .rs | `rustup component add rust-analyzer` |
| csharp | `csharp-ls` | .cs | `dotnet tool install -g csharp-ls` |
| cpp | `clangd` | .c .h .cc .cpp .hpp | clangd dari LLVM |
| java | `jdtls` | .java | Eclipse JDT LS |

`dotcode doctor` menampilkan server yang ditemukan. Tambah atau ganti server di pengaturan:

```jsonc
"lsp": {
  "enabled": true,                 // false menghapus tool ini
  "diagnosticsAfterEdit": true,    // laporkan error baru setelah Edit/Write
  "servers": {
    "python": { "command": "pylsp", "args": [] },                         // ganti server bawaan
    "cpp": { "disabled": true },
    "zig": { "command": "zls", "extensions": [".zig"], "rootMarkers": ["build.zig"] }
  }
}
```

**Error setelah edit.** Bila language server sudah berjalan untuk sebuah file, `Edit` dan `Write` mengirim isi terbarunya dan menambahkan error yang kini dilaporkan server (`<new-diagnostics>`), sehingga model langsung memperbaiki error tipe tanpa menjalankan build. Server tidak pernah dinyalakan hanya untuk keperluan ini.

Catatan: permintaan pertama setelah server menyala menunggu (hingga 10 detik) sampai server selesai menganalisis file, karena sebagian server menjawab dengan hasil parsial selagi memuat proyek. Server yang crash dinyalakan ulang pada permintaan berikutnya. Perintah di `PATH` yang sebenarnya tidak bisa berjalan (misalnya proxy rustup tanpa komponennya) tetap tampil "ditemukan" di `doctor`, lalu tool melaporkan error saat menyalakannya.

## Subagent

Tool `Agent` menjalankan sesi anak dengan jendela konteks, system prompt, daftar tool, dan model sendiri. Progresnya tampil bertingkat di bawah pemanggilan, dan hanya laporan akhirnya yang kembali ke percakapan utama. Tipe bawaan: `general-purpose`, `Explore` (baca-saja, model cepat), `Plan` (baca-saja, model planner).

## Pekerjaan latar belakang dan notifikasi

Pekerjaan yang terus berjalan setelah pemanggilan tool selesai akan melapor sendiri, jadi model tidak perlu polling:

| Dimulai oleh | Id | Memberi notifikasi saat |
|---|---|---|
| `Bash`/`PowerShell` dengan `run_in_background` | `bash_N` | perintah selesai (status, exit code, 20 baris output terakhir) |
| `Agent` dengan `run_in_background` | `agent_N` | agent selesai (laporan lengkapnya) |
| Tool MCP dengan dukungan task | `mcp_N` | task server selesai (hasilnya) — lihat [task MCP](ekstensi.md#server-mcp) |
| `Monitor` | `monitor_N` | setiap kumpulan baris output baru (dikirim tiap detik, paling banyak 60 baris per event dan 30 event per menit), dan saat perintah selesai; `timeout_ms` menghentikannya |

Notifikasi sampai ke model sebagai blok `<task-notification>`: bersama pemanggilan model berikutnya bila sebuah turn sedang berjalan, atau sesi memulai turn baru untuknya. Di TUI hal itu terjadi saat prompt diam dan kosong. `dotcode -p` menunggu shell dan agent latar belakang (bukan monitor) sebelum mencetak hasil, dengan baris `Waiting for N background tasks…` di stderr. `dotcode serve` langsung menjalankan turn itu dan mengalirkannya seperti biasa. Task yang dihentikan (`TaskStop`, `/tasks stop <id>`, `KillShell`) tidak memberi notifikasi. Setiap perubahan status juga menjadi event `background.task` untuk SDK.

`Ctrl+B` saat perintah shell berjalan (atau `session.background` / `background()` di SDK) memindahkannya ke latar belakang: turn berlanjut dan perintah itu memberi notifikasi saat selesai.

**Sesi lain.** Sesi interaktif mendaftar di `~/.dotcode/live/` (`"localMessaging"`; mati untuk `-p` dan `serve` kecuali diatur). `ListAgents` menampilkan sesi hidup lain berdasarkan nama (`/rename`) dan id; `SendMessage(to="<nama atau id>")` menaruh pesan di inbox sesi itu, dan pesan tiba di sana sebagai `<message from="…">` yang ditandai berasal dari rekan, bukan pengguna.

Agent latar belakang berbagi izin dengan sesi utama, tetapi alirannya tidak ditampilkan. `SendMessage(to="agent_1")` mengantrekan pesan untuk agent yang sedang berjalan, atau melanjutkan agent yang sudah selesai dengan konteks sebelumnya.

### Prompt terjadwal

`/loop 5m <prompt>` menjalankan prompt sekarang lalu setiap 5 menit (`s`, `m`, `h`, `d`; minimal 1 menit). `/loop <prompt>` tanpa interval mengatur jedanya sendiri: model memanggil `ScheduleWakeup` (60–3600 detik) untuk menentukan kapan iterasi berikutnya, atau `ScheduleWakeup(stop=true)` bila sudah selesai. `CronCreate` menjadwalkan prompt dengan ekspresi cron 5 field dalam waktu lokal (`*/15 * * * *`, `0 9 * * 1-5`; `recurring: false` menjalankannya sekali). Prompt yang jatuh tempo hanya berjalan saat sesi diam, tidak pernah diantrekan dua kali, dan hanya hidup selama DotCode berjalan (maksimal 50 per sesi). Pakai `/loop` untuk melihat daftarnya, `/loop stop` untuk mengakhiri loop, dan `/tasks` untuk melihat semua yang sedang berjalan.

## Tool yang ditunda dan ToolSearch

Bila jumlah tool MCP melebihi `toolSearchThreshold` (default 40), skemanya tidak ikut dikirim: system prompt hanya mencantumkan namanya dan model memanggil `ToolSearch` (`"select:mcp__github__create_issue"` atau kata kunci seperti `"+slack send"`) untuk memuat yang dibutuhkan. Tool yang sudah dimuat dikirim mulai request berikutnya, tetap dimuat setelah resume, dan tool tertunda yang dipanggil langsung juga ikut dimuat. `0` selalu menunda, `-1` mematikannya.

## Manajemen konteks

Saat percakapan mendekati ambang auto-compact (85% dari jendela konteks), DotCode meringkas riwayat menjadi pesan lanjutan yang terstruktur (permintaan, file, error, tugas tertunda, langkah berikutnya, dan daftar tugas) lalu melanjutkan. `/compact` melakukannya sesuai permintaan; `/context` menampilkan rinciannya.

**Idle compaction.** Dengan prompt cache satu jam (`"promptCacheTtl": "1h"`, Anthropic / Bedrock / Vertex), percakapan 100k+ token yang menganggur 55 menit dikompaksi tepat sebelum cache kedaluwarsa, sehingga pesan berikutnya tidak memproses ulang seluruh riwayat. Atur dengan `idleCompactMinTokens` dan `idleCompactAfterMinutes`, atau matikan dengan `"idleCompaction": false`. Berjalan di TUI dan di `dotcode serve` (dicek tiap 30 detik; tidak pernah saat turn berjalan). Dengan cache default 5 menit fitur ini tidak pernah berjalan (cache sudah hilang setelah jeda sungguhan, jadi hanya menambah satu panggilan model).
