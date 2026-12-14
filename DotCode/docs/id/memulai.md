# Memulai

> 🇬🇧 [Read in English](../en/getting-started.md)

DotCode adalah alat *agentic coding* di terminal — implementasi ulang pengalaman Claude Code di atas .NET 10 yang bekerja dengan **LLM apa pun** (Anthropic, OpenAI, Azure OpenAI, Google Gemini, DeepSeek, Ollama, dan server kompatibel OpenAI), lengkap dengan **SDK harness** untuk .NET, TypeScript, Python, Go, dan Java.

*Dibuat oleh Gravicode Studios, dipimpin oleh Kang Fadhil.*

## 1. Instalasi

**macOS / Linux**

```bash
curl -fsSL https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.sh | sh
```

**Windows (PowerShell)**

```powershell
irm https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.ps1 | iex
```

Installer memilih rilis terbaru untuk platform Anda dan memverifikasinya dengan `SHA256SUMS` milik rilis tersebut. Setelah itu installer memasang satu executable `dotcode` untuk pengguna Anda, tanpa hak admin: ke `~/.local/bin` di macOS/Linux, atau ke `%LOCALAPPDATA%\Programs\DotCode` di Windows (ditambahkan ke PATH). Opsi lewat variabel lingkungan:
- `DOTCODE_VERSION=0.2.0` mengunci versi;
- `DOTCODE_INSTALL_DIR=…` memilih folder;
- `DOTCODE_NO_PATH=1` (Windows) tidak mengubah PATH.

**Installer** — lebih suka installer biasa? Setiap [rilis](https://github.com/DotNetVibeCoderz/Vibe_Dev/releases?q=dotcode-v) menyediakan installer per platform:

| Platform | File | Catatan |
|---|---|---|
| Windows | `dotcode-win-x64.msi`, `dotcode-win-arm64.msi` | Per-user, tanpa hak admin; terpasang di `%LOCALAPPDATA%\Programs\DotCode` dan ditambahkan ke PATH; uninstall lewat *Settings → Apps*. Senyap: `msiexec /i dotcode-win-x64.msi /qn` |
| macOS | `dotcode-osx-arm64.pkg` (Apple Silicon), `dotcode-osx-x64.pkg` (Intel) | Memasang `/usr/local/bin/dotcode`. Lewat terminal: `sudo installer -pkg dotcode-osx-arm64.pkg -target /` |
| Debian, Ubuntu | `dotcode-linux-x64.deb`, `dotcode-linux-arm64.deb` | `sudo apt install ./dotcode-linux-x64.deb` → `/usr/bin/dotcode`; hapus dengan `sudo apt remove dotcode` |
| Fedora, RHEL, openSUSE | `dotcode-linux-x64.rpm`, `dotcode-linux-arm64.rpm` | `sudo dnf install ./dotcode-linux-x64.rpm` (atau `zypper install`) |

Installer belum ditandatangani (code signing). Windows SmartScreen mungkin memberi peringatan: pilih *More info → Run anyway*. macOS mungkin memblokir paket: buka *System Settings → Privacy & Security* lalu pilih *Open Anyway*. Paket tercantum di `SHA256SUMS` dan punya attestation build-provenance seperti arsip. Untuk `.deb`/`.rpm`/`.pkg`, update dengan memasang paket yang lebih baru (`dotcode update` akan memberi tahu); instalasi `.msi` bisa diupdate dengan `dotcode update` atau `.msi` yang lebih baru.

| Opsi lain | Perintah |
|---|---|
| Unduh manual | Ambil `dotcode-<rid>.tar.gz` / `.zip` dari [releases](https://github.com/DotNetVibeCoderz/Vibe_Dev/releases?q=dotcode-v), cek dengan `sha256sum -c SHA256SUMS --ignore-missing` |
| Scoop (Windows) | `scoop install https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/packaging/scoop/dotcode.json` |
| .NET global tool | `dotnet tool install -g DotCode.Cli` (butuh runtime .NET 10) |
| Dari source | `git clone … && cd DotCode && dotnet publish src/DotCode.Cli -c Release -r <rid> -o out` |

`<rid>` yang tersedia: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64` (glibc 2.35+, mis. Ubuntu 22.04, Debian 12, RHEL 9), `osx-x64`, dan `osx-arm64`. Masing-masing satu executable NativeAOT (~14 MB) tanpa prasyarat runtime. Untuk musl (Alpine), gunakan .NET tool atau build dari source.

**Update:** `dotcode update` memasang rilis terbaru di tempat (checksum diverifikasi; `--check` hanya melapor, `--version X` mengunci versi). Instalasi .NET tool diperbarui dengan `dotnet tool update -g DotCode.Cli`.

**Verifikasi unduhan:** setiap arsip rilis punya attestation build-provenance GitHub, dan rilis menyertakan SBOM SPDX (`dotcode-sbom.spdx.json`):

```bash
gh attestation verify dotcode-linux-x64.tar.gz --repo DotNetVibeCoderz/Vibe_Dev
```

Periksa instalasi:

```bash
dotcode --version
dotcode doctor
```

`doctor` juga memeriksa konfigurasi: file settings dan agent/skill/command yang tidak terbaca, aturan izin yang tidak menyebut tool apa pun atau tidak pernah berlaku, hook pada event yang tidak dikenal atau dengan matcher yang tidak pernah cocok, agent yang mencantumkan tool tak dikenal, model yang tidak bisa di-resolve, serta uji koneksi API. Exit code 1 bila ada error. Di TUI, `/doctor` menampilkan laporan konfigurasi yang sama, dan DotCode memberi peringatan saat start-up bila ada masalah.

Opsional: **Git** (Git Bash di Windows dan fitur yang sadar git) serta **ripgrep** (`rg`, pencarian lebih cepat; tersedia fallback bawaan).

## 2. Konfigurasi provider model

Cara tercepat: variabel lingkungan yang dideteksi otomatis:

| Provider | Variabel lingkungan |
|---|---|
| Anthropic | `ANTHROPIC_API_KEY` (opsional `ANTHROPIC_BASE_URL`) |
| OpenAI | `OPENAI_API_KEY` (opsional `OPENAI_BASE_URL`) |
| Azure OpenAI | `AZURE_OPENAI_API_KEY` + `AZURE_OPENAI_ENDPOINT` |
| Google Gemini | `GEMINI_API_KEY` (atau `GOOGLE_API_KEY`) |
| DeepSeek | `DEEPSEEK_API_KEY` |
| Ollama | `OLLAMA_HOST` (mis. `http://localhost:11434`) |

Untuk kendali penuh gunakan `~/.dotcode/settings.json` (lihat [Konfigurasi](konfigurasi.md)):

```jsonc
{
  "model": "azure:gpt-5-mini",
  "models": { "fast": "deepseek:deepseek-v4-flash" },
  "providers": {
    "azure":    { "type": "azure", "baseUrl": "https://<resource>.openai.azure.com/openai/v1",
                  "apiKey": "${env:AZURE_OPENAI_API_KEY}", "models": ["gpt-5-mini"] },
    "deepseek": { "type": "deepseek", "apiKey": "${env:DEEPSEEK_API_KEY}" },
    "ollama":   { "type": "ollama", "baseUrl": "http://localhost:11434", "numCtx": 32768 }
  }
}
```

Simpan rahasia di variabel lingkungan dan rujuk dengan `${env:NAMA}` — jangan pernah menempelkan kunci API ke file yang di-commit.

## 3. Mulai sesi

```bash
cd proyek-anda
dotcode                              # sesi interaktif
dotcode "jelaskan codebase ini"       # langsung dengan prompt
dotcode --model deepseek:deepseek-v4-flash
```

![Layar sambutan](../images/welcome.png)

Yang bisa dicoba pertama kali:

- `/init` — membuat `DOTCODE.md` berisi perintah build dan catatan arsitektur repo
- `jelaskan arsitektur proyek ini`
- `tambahkan validasi input di <file> dan tulis unit test-nya`
- `!dotnet test` — menjalankan perintah shell sendiri (mode bash)
- `@src/Program.cs apa fungsi file ini?` — melampirkan file
- **Shift+Tab** — berganti mode *default → accept edits → plan*
- `/model`, `/theme`, `/help`

DotCode menjawab dalam bahasa Anda — prompt berbahasa Indonesia dijawab dalam Bahasa Indonesia:

![Landing page dibuat dari prompt berbahasa Indonesia](../images/web-app-done.png)

## 4. Penggunaan non-interaktif

```bash
dotcode -p "ringkas git log minggu lalu"
git diff | dotcode -p "review diff ini" --output-format json
dotcode -p "perbaiki test yang gagal" --permission-mode acceptEdits --allowedTools "Bash(dotnet test*)"
```

Lihat [Mode headless](headless.md).

## 5. Sematkan ke aplikasi Anda

```python
from dotcode_sdk import DotCodeClient, PermissionHandler
async with DotCodeClient() as client:
    session = await client.create_session(model="openai:gpt-5", on_permission_request=PermissionHandler.approve_all)
    print((await session.send_and_wait("Daftar TODO di repo ini")).result)
```

SDK tersedia untuk .NET, TypeScript, Python, Go, Java, dan Rust, dengan tool, event, dan opsi bertipe — lihat [SDK](sdk.md).

## Langkah berikutnya

- [Mode interaktif](mode-interaktif.md) — UI, pintasan, slash command, tema
- [Izin](izin.md) — mode, aturan, `--dangerously-skip-permissions`
- [Tools](tools.md) — apa saja yang bisa dilakukan agen
- [Ekstensi](ekstensi.md) — skills, commands, subagent, hooks, plugin, MCP
- [Provider](provider.md) — semua LLM yang didukung
- [Arsitektur](arsitektur.md) — cara DotCode dibangun
