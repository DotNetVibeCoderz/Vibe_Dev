# Getting started

> 🇮🇩 [Baca dalam Bahasa Indonesia](../id/memulai.md)

DotCode is an agentic coding tool for your terminal — a .NET 10 re-implementation of the Claude Code experience that works with **any LLM** (Anthropic, OpenAI, Azure OpenAI, Google Gemini, DeepSeek, Ollama and any OpenAI-compatible server) and ships a **harness SDK** for .NET, TypeScript, Python, Go and Java.

*Built by Gravicode Studios, led by Kang Fadhil.*

## 1. Install

**macOS / Linux**

```bash
curl -fsSL https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.sh | sh
```

**Windows (PowerShell)**

```powershell
irm https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/install/install.ps1 | iex
```

The installers pick the latest release for your platform and verify it against the release's `SHA256SUMS`. They then install the single `dotcode` executable for your user, with no admin rights needed: to `~/.local/bin` on macOS/Linux or `%LOCALAPPDATA%\Programs\DotCode` on Windows, which is added to your PATH. Environment options:
- `DOTCODE_VERSION=0.2.0` pins a version;
- `DOTCODE_INSTALL_DIR=…` chooses the folder;
- `DOTCODE_NO_PATH=1` (Windows) leaves PATH alone.

**Installers** — prefer a regular installer? Each [release](https://github.com/DotNetVibeCoderz/Vibe_Dev/releases?q=dotcode-v) has one per platform:

| Platform | File | Notes |
|---|---|---|
| Windows | `dotcode-win-x64.msi`, `dotcode-win-arm64.msi` | Per-user, no admin rights; installs to `%LOCALAPPDATA%\Programs\DotCode` and adds it to PATH; uninstall from *Settings → Apps*. Silent: `msiexec /i dotcode-win-x64.msi /qn` |
| macOS | `dotcode-osx-arm64.pkg` (Apple Silicon), `dotcode-osx-x64.pkg` (Intel) | Installs `/usr/local/bin/dotcode`. Command line: `sudo installer -pkg dotcode-osx-arm64.pkg -target /` |
| Debian, Ubuntu | `dotcode-linux-x64.deb`, `dotcode-linux-arm64.deb` | `sudo apt install ./dotcode-linux-x64.deb` → `/usr/bin/dotcode`; remove with `sudo apt remove dotcode` |
| Fedora, RHEL, openSUSE | `dotcode-linux-x64.rpm`, `dotcode-linux-arm64.rpm` | `sudo dnf install ./dotcode-linux-x64.rpm` (or `zypper install`) |

The installers aren't code-signed yet. Windows SmartScreen may warn: choose *More info → Run anyway*. macOS may block the package: open *System Settings → Privacy & Security* and choose *Open Anyway*. Packages are listed in `SHA256SUMS` and have build-provenance attestations like the archives. With the `.deb`/`.rpm`/`.pkg`, update by installing the newer package (`dotcode update` tells you so); the `.msi` install updates with `dotcode update` or a newer `.msi`.

| Other options | Command |
|---|---|
| Manual download | Grab `dotcode-<rid>.tar.gz` / `.zip` from the [releases](https://github.com/DotNetVibeCoderz/Vibe_Dev/releases?q=dotcode-v) and check it with `sha256sum -c SHA256SUMS --ignore-missing` |
| Scoop (Windows) | `scoop install https://raw.githubusercontent.com/DotNetVibeCoderz/Vibe_Dev/main/DotCode/packaging/scoop/dotcode.json` |
| .NET global tool | `dotnet tool install -g DotCode.Cli` (requires the .NET 10 runtime) |
| From source | `git clone … && cd DotCode && dotnet publish src/DotCode.Cli -c Release -r <rid> -o out` |

Prebuilt `<rid>`s: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64` (glibc 2.35+, e.g. Ubuntu 22.04, Debian 12, RHEL 9), `osx-x64` and `osx-arm64`. Each is a single NativeAOT executable (~14 MB) with no runtime prerequisites. For musl (Alpine), use the .NET tool or build from source.

**Updating:** `dotcode update` installs the latest release in place (checksum-verified; `--check` only reports, `--version X` pins). .NET tool installs update with `dotnet tool update -g DotCode.Cli`.

**Verifying a download:** every release archive has a GitHub build-provenance attestation and the release ships an SPDX SBOM (`dotcode-sbom.spdx.json`):

```bash
gh attestation verify dotcode-linux-x64.tar.gz --repo DotNetVibeCoderz/Vibe_Dev
```

Check the installation:

```bash
dotcode --version
dotcode doctor
```

`doctor` also checks your configuration: unreadable settings and agent/skill/command files, permission rules that name no tool or can never apply, hooks on unknown events or with matchers that never match, agents listing unknown tools, models that don't resolve, and an API round trip. It exits with 1 when it finds errors. Inside the TUI, `/doctor` shows the same configuration report, and DotCode warns at start-up when there are issues.

Optional helpers: **Git** (for Git Bash on Windows and git-aware features) and **ripgrep** (`rg`, faster search; a managed fallback is built in).

## 2. Configure a model provider

The quickest path is an environment variable — DotCode auto-detects these:

| Provider | Environment variables |
|---|---|
| Anthropic | `ANTHROPIC_API_KEY` (optional `ANTHROPIC_BASE_URL`) |
| OpenAI | `OPENAI_API_KEY` (optional `OPENAI_BASE_URL`) |
| Azure OpenAI | `AZURE_OPENAI_API_KEY` + `AZURE_OPENAI_ENDPOINT` |
| Google Gemini | `GEMINI_API_KEY` (or `GOOGLE_API_KEY`) |
| DeepSeek | `DEEPSEEK_API_KEY` |
| Ollama | `OLLAMA_HOST` (e.g. `http://localhost:11434`) |

For full control use `~/.dotcode/settings.json` (see [Configuration](configuration.md)):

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

Keep secrets in environment variables and reference them with `${env:NAME}` — never paste keys into files you commit.

## 3. Start a session

```bash
cd your-project
dotcode                         # interactive session
dotcode "explain this codebase"  # start with a prompt
dotcode --model deepseek:deepseek-v4-flash
```

![Welcome screen](../images/welcome.png)

Things to try first:

- `/init` — generate a `DOTCODE.md` with build commands and architecture notes for this repo
- `explain the architecture of this project`
- `add input validation to <file> and write tests`
- `!dotnet test` — run a shell command yourself (bash mode)
- `@src/Program.cs what does this do?` — attach a file
- **Shift+Tab** — cycle *default → accept edits → plan mode*
- `/model`, `/theme`, `/help`

## 4. Non-interactive use

```bash
dotcode -p "summarize the git log of the last week"
git diff | dotcode -p "review this diff" --output-format json
dotcode -p "fix the failing test" --permission-mode acceptEdits --allowedTools "Bash(dotnet test*)"
```

See [Headless mode](headless.md).

## 5. Embed it in your app

```ts
import { DotCodeClient, approveAll } from "dotcode-sdk";
const client = new DotCodeClient();
const session = await client.createSession({ model: "openai:gpt-5", onPermissionRequest: approveAll });
console.log((await session.sendAndWait({ prompt: "List the TODOs in this repo" })).result);
await client.stop();
```

SDKs exist for .NET, TypeScript, Python, Go, Java and Rust, with typed tools, events and options — see [SDK](sdk.md).

## Next steps

- [Interactive mode](interactive-mode.md) — the UI, shortcuts, slash commands, themes
- [Permissions](permissions.md) — modes, rules, `--dangerously-skip-permissions`
- [Tools](tools.md) — what the agent can do
- [Extensions](extensions.md) — skills, commands, subagents, hooks, plugins, MCP
- [Providers](providers.md) — every supported LLM and its quirks
- [Architecture](architecture.md) — how DotCode is built
