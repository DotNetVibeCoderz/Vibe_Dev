<div align="center">

<img src="assets/icon.png" width="120" alt="DotCode logo">

# DotCode

**Agentic coding di terminal Anda — dengan LLM apa pun.**
Port pengalaman Claude Code ke .NET 10, lengkap dengan SDK harness untuk .NET, TypeScript, Python, Go, Java, dan Rust.

*Dibuat oleh **Gravicode Studios**, dipimpin oleh **Kang Fadhil**.*

🇬🇧 [Read in English](README.md)

</div>

![DotCode membangun aplikasi konsol .NET](docs/images/console-app-working.png)

DotCode membaca codebase Anda, mengedit file, menjalankan perintah dan test, lalu menjelaskan apa yang dilakukannya — dari UI terminal yang tampilan dan rasanya seperti Claude Code (tata letak, dialog, tampilan diff, spinner, pintasan, slash command, dan mode izin yang sama), namun dengan model pilihan Anda: **Anthropic (langsung, Amazon Bedrock, atau Google Vertex AI), OpenAI, Azure OpenAI (API key atau Entra ID), Google Gemini (API atau Vertex AI), DeepSeek, Ollama (sepenuhnya lokal), atau server kompatibel OpenAI**. Engine yang sama diekspos lewat JSON-RPC sehingga aplikasi Anda sendiri dapat menyematkan agen ini.

## Fitur utama

- **UI terminal ala Claude Code** — markdown streaming, blok `● Tool(argumen)` / `⎿ hasil`, diff berwarna, spinner beranimasi dengan kata berkilau, daftar tugas, dialog izin dan rencana, menu `/`, sebutan file `@`, mode bash `!`, memori `#`, rewind Esc-Esc, riwayat prompt dengan pencarian Ctrl+R, penampil transkrip Ctrl+O, mode vim, UI Inggris / Indonesia, notifikasi terminal, 15 tema, set glyph untuk semua font (unicode / ascii / Nerd Font), tema kustom, status line.
- **Model apa pun, satu engine** — adapter Anthropic Messages, OpenAI Responses & Chat, Azure, Gemini, DeepSeek, Ollama, dan server kompatibel OpenAI (profil quirk), dengan prompt caching, round-trip reasoning, sanitasi skema, retry, rantai fallback, pelacakan biaya, serta text tool protocol untuk model tanpa function calling. Ganti model di tengah sesi dengan `/model`.
- **Tool agen lengkap** — Read, Write, Edit, Glob, Grep, LSP (definisi, referensi, hover, diagnostik lewat language server), Bash (Git Bash di Windows), PowerShell, shell latar belakang, WebFetch, WebSearch, TodoWrite, subagent, Skill, AskUserQuestion, plan mode, notebook, tool & resource MCP.
- **Aman secara default** — mode izin (default, acceptEdits, plan, bypass lewat `--dangerously-skip-permissions`), aturan kompatibel Claude Code, analisis perintah majemuk, checkpoint dan `/rewind`, hooks.
- **Dapat diperluas dan kompatibel** — skills (`SKILL.md`), command kustom, subagent, hooks, output style, plugin & marketplace, server MCP (stdio / HTTP). Membaca `CLAUDE.md`, `AGENTS.md`, dan `.claude/`.
- **Model auto** — `--model auto` memilih model per prompt (murah untuk permintaan sederhana, kuat untuk pekerjaan berat) dari profil kapabilitas yang diisi dari internet; daftarkan model baru cukup dengan menempel catatan, file atau URL (`dotcode models add`, atau minta saja).
- **Computer use** — tool `Browser` (Chromium dengan profil login persisten) dan `Computer` (screenshot, mouse, keyboard untuk aplikasi desktop apa pun); bisa dimatikan lewat setting.
- **Daemon penjadwal** — job yang berjalan tanpa sesi, dipasang sebagai service user secara lokal atau via SSH (`dotcode daemon install`, `dotcode schedule add`, `dotcode daemon status`).
- **Headless & CI** — `dotcode -p` dengan output text / json / stream-json.
- **SDK harness** — `dotcode serve` (JSON-RPC 2.0 via stdio atau WebSocket) dengan SDK **.NET** (juga in-process), **TypeScript**, **Python**, **Go**, **Java**, dan **Rust**: tool kustom, handler izin, event streaming, BYOK.
- **Ekstensi VS Code** — [DotCode di Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=GravicodeStudios.dotcode-vscode): panel chat, dialog izin dengan pratinjau diff, tanya-tentang-seleksi (`code --install-extension GravicodeStudios.dotcode-vscode`).
- **Cepat dan kecil** — binary tunggal NativeAOT (~14 MB, langsung jalan).

## Screenshot

Semua screenshot diambil dari sesi nyata (Azure OpenAI gpt-5-mini dan DeepSeek V4 Flash) menggunakan harness terminal berskrip di [`tools/DotCode.TermCapture`](tools/DotCode.TermCapture).

| | |
|---|---|
| **Layar sambutan** ![](docs/images/welcome.png) | **Slash command** ![](docs/images/slash-commands.png) |
| **Dialog izin** ![](docs/images/permission-bash.png) | **Plan mode** ![](docs/images/plan-mode.png) |
| **Tool server MCP** ![](docs/images/mcp-notes.png) | **Pemilih model (multi-LLM)** ![](docs/images/model-picker.png) |
| **Pemakaian konteks & biaya** ![](docs/images/cost-context.png) | **Tema** ![](docs/images/theme-dracula.png) |

**Dibuat dengan DotCode** — landing page dari prompt berbahasa Indonesia (DeepSeek), aplikasi konsol .NET (Azure OpenAI), laporan insight CSV lewat skill, dan command plugin:

| Sesi | Hasil |
|---|---|
| ![](docs/images/web-app-done.png) | ![](docs/images/web-app-result.png) |
| ![](docs/images/skill-csv-report.png) | ![](docs/images/plugin-command.png) |

## Mulai cepat

```bash
# 1. Instal (macOS/Linux; Windows: irm https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.ps1 | iex)
curl -fsSL https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.sh | sh
# 2. Atur satu provider
export DEEPSEEK_API_KEY=...        # atau ANTHROPIC_API_KEY, OPENAI_API_KEY, GEMINI_API_KEY,
                                   # AZURE_OPENAI_API_KEY + AZURE_OPENAI_ENDPOINT, OLLAMA_HOST
# 3. Jalankan
cd proyek-anda
dotcode
```

**Lebih suka installer biasa?** Setiap [rilis](https://github.com/DotNetVibeCoderz/Vibe_Dev/releases?q=dotcode-v) menyediakan installer per platform: **Windows** `dotcode-win-x64.msi` / `dotcode-win-arm64.msi` (per-user, tanpa admin) · **macOS** `dotcode-osx-arm64.pkg` (Apple Silicon) / `dotcode-osx-x64.pkg` (Intel) · **Linux** `dotcode-linux-x64.deb` / `.rpm` (juga `arm64`). Detail: [Memulai → Instalasi](docs/id/memulai.md#1-instalasi).

```bash
dotcode --model deepseek:deepseek-v4-flash
dotcode -p "ringkas perubahan terbaru" --output-format json
dotcode mcp add notes node samples/mcp-server-notes/server.mjs
dotcode plugin marketplace add ./samples/marketplace && dotcode plugin install gravicode-toolkit@gravicode
dotcode --dangerously-skip-permissions              # hanya untuk sandbox / CI
```

## Dokumentasi

| Bahasa Indonesia | English |
|---|---|
| [Memulai](docs/id/memulai.md) | [Getting started](docs/en/getting-started.md) |
| [Konfigurasi](docs/id/konfigurasi.md) | [Configuration](docs/en/configuration.md) |
| [Provider LLM](docs/id/provider.md) | [LLM providers](docs/en/providers.md) |
| [Mode interaktif](docs/id/mode-interaktif.md) | [Interactive mode](docs/en/interactive-mode.md) |
| [Izin & keamanan](docs/id/izin.md) | [Permissions & safety](docs/en/permissions.md) |
| [Tools](docs/id/tools.md) | [Tools](docs/en/tools.md) |
| [Ekstensi](docs/id/ekstensi.md) | [Extensions](docs/en/extensions.md) |
| [Mode headless](docs/id/headless.md) | [Headless mode](docs/en/headless.md) |
| [SDK & protokol](docs/id/sdk.md) | [SDK & protocol](docs/en/sdk.md) |
| [Ekstensi VS Code](docs/id/vscode.md) | [VS Code extension](docs/en/vscode.md) |
| [Git worktree](docs/id/worktree.md) | [Git worktrees](docs/en/worktrees.md) |
| [Daemon penjadwal](docs/id/penjadwal.md) | [Scheduler daemon](docs/en/scheduler.md) |
| [Computer use: browser & desktop](docs/id/computer-use.md) | [Computer use](docs/en/computer-use.md) |
| [Observabilitas: audit log & OpenTelemetry](docs/id/observabilitas.md) | [Observability](docs/en/observability.md) |
| [Arsitektur](docs/id/arsitektur.md) | [Architecture](docs/en/architecture.md) |
| [Pengembangan](docs/id/pengembangan.md) | [Development](docs/en/development.md) |

Roadmap: [PLAN.md](PLAN.md) · Progres: [Progress.md](Progress.md) · Desain: [solution-design.md](solution-design.md)

## Build dari source

```bash
dotnet build DotCode.slnx
dotnet test tests/DotCode.Tests
dotnet publish src/DotCode.Cli -c Release -r win-x64 -o artifacts/win-x64    # NativeAOT
```

## Kredit dan legal

DotCode adalah proyek independen (clean-room) **yang dibuat oleh Gravicode Studios, dipimpin oleh Kang Fadhil**. Terinspirasi oleh perilaku Claude Code dari Anthropic yang terdokumentasi publik dan arsitektur GitHub Copilot SDK; tidak mengandung kode dari keduanya. "Claude" dan "Claude Code" adalah merek dagang Anthropic. Dirilis di bawah [Lisensi MIT](LICENSE).
