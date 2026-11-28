# Ekstensi: skills, commands, subagent, hooks, plugin, MCP

> 🇬🇧 [English](../en/extensions.md)

DotCode membaca tata letaknya sendiri (`.dotcode/`, `~/.dotcode/`) sekaligus milik Claude Code (`.claude/`, `~/.claude/`), sehingga skill, command, dan agent yang sudah ada tetap berfungsi. Definisi proyek menimpa milik pengguna.

## Skills

Skill adalah folder berisi `SKILL.md`. Model melihat nama dan deskripsi setiap skill di tool `Skill` dan hanya memuat instruksi lengkapnya bila tugas cocok. Pengguna juga bisa memanggil langsung dengan `/nama-skill [argumen]`.

```
.dotcode/skills/csv-insights/
├── SKILL.md
└── analyze.py
```

```markdown
---
name: csv-insights
description: Analisis file CSV dan buat laporan insight Markdown. Gunakan bila pengguna meminta analisis data CSV.
---
1. Jalankan `python "{baseDir}/analyze.py" <file.csv>` …
2. Tulis `<nama>-report.md` berisi Ringkasan, Angka kunci, Insight, Rekomendasi.
```

`{baseDir}` (atau `${DOTCODE_PLUGIN_ROOT}` / `${CLAUDE_PLUGIN_ROOT}`) diganti dengan path folder skill.

![Skill beraksi](../images/skill-csv-report.png)

## Slash command kustom

File markdown di `.dotcode/commands/` (proyek) atau `~/.dotcode/commands/` (pengguna). Subfolder menjadi namespace (`commands/frontend/lint.md` → `/frontend:lint`).

```markdown
---
description: Buat entri CHANGELOG
argument-hint: [sejak-ref]
allowed-tools: Bash(git log:*)
---
Commit terbaru:
!`git log --oneline -n 20`

Buat entri CHANGELOG untuk perubahan sejak $ARGUMENTS.
```

`$ARGUMENTS` dan `$1…$9` disubstitusi. `` !`cmd` `` menjalankan perintah shell (hanya bila diizinkan `allowed-tools`) dan menyisipkan outputnya.

## Subagent

`.dotcode/agents/<nama>.md`:

```markdown
---
name: code-reviewer
description: Reviewer kode ahli. Gunakan setelah menulis atau mengubah kode.
tools: Read, Grep, Glob, Bash
model: inherit          # inherit | fast | planner | subagent | provider:model
isolation: worktree     # opsional: bekerja di git worktree sendiri
effort: low             # opsional: tingkat reasoning (low | medium | high | xhigh)
autoCompactWindow: 60000  # opsional: kompaksi konteks subagent lebih awal dari jendela model
---
Anda adalah reviewer kode senior. …
```

Dengan `isolation: worktree` (atau input tool `"isolation": "worktree"`) subagent mendapat git worktree baru di branch sendiri — lihat [Git worktree](worktree.md). Tool Agent juga menerima `effort`; tanpa itu berlaku `effort` definisi, lalu setting `subagentEffort`, lalu effort pemanggil.

## Hooks

Perintah shell yang berjalan pada event agen, dengan format Claude Code:

```json
{
  "hooks": {
    "PostToolUse": [ { "matcher": "Edit|Write", "hooks": [ { "type": "command", "command": "dotnet format", "timeout": 60 } ] } ],
    "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "echo \"Branch: $(git branch --show-current)\"" } ] } ]
  }
}
```

| Event | Matcher | Kapan | Bisa |
|---|---|---|---|
| `PreToolUse` | nama tool | Sebelum tool berjalan | blokir, allow/deny/ask, ubah input |
| `PermissionRequest` | nama tool | Dialog izin akan muncul | menjawabnya: `"decision":{"behavior":"allow"\|"deny","message":…}` |
| `PermissionDenied` | nama tool | Panggilan ditolak (rule, auto mode, `denyInsteadOfPrompting`, hook) | `"retry": true` memberi tahu model boleh mencoba lagi |
| `PostToolUse` | nama tool | Setelah tool berhasil | tambah umpan balik/konteks |
| `PostToolUseFailure` | nama tool | Setelah tool gagal (`error` di payload) | tambah umpan balik/konteks |
| `UserPromptSubmit` | — | Sebelum prompt dikirim | blokir, tambah konteks |
| `Stop` / `SubagentStop` | — / tipe agen | Saat agen hendak berhenti | blokir dengan alasan → agen lanjut |
| `StopFailure` | kode error | Turn berakhir karena error model/API | — (output diabaikan) |
| `SubagentStart` | tipe agen | Subagent mulai | blokir, tambah konteks untuk subagent |
| `SessionStart` / `SessionEnd` | `startup`/`resume`… / alasan | Mulai/lanjut, keluar | tambah konteks |
| `Notification` | `permission_prompt` | Dialog izin muncul | notifikasi |
| `PreCompact` / `PostCompact` | `manual` / `auto` | Sebelum / sesudah kompaksi (`compact_summary`) | tambah konteks setelah kompaksi |
| `InstructionsLoaded` | `session_start` / `compact` | Setiap file memori (DOTCODE.md, CLAUDE.md, AGENTS.md…) yang masuk ke prompt (`file_path`, `memory_type`) | amati |
| `CwdChanged` | — | Direktori kerja shell berubah (`old_cwd`, `new_cwd`) | amati |
| `FileChanged` | nama file (`.env\|package.json`) | File proyek berubah di disk (`file_path`, `change_type`); `.git`, `node_modules`, `bin`, `obj`… diabaikan | amati |
| `ConfigChange` | `user_settings` / `project_settings` / `local_settings` | File pengaturan berubah (`file_path`) | amati |
| `WorktreeCreate` / `WorktreeRemove` | tipe agen / — | Sebelum worktree subagent dibuat / setelah worktree yang tidak berubah dihapus | blokir pembuatan |
| `TaskCreated` / `TaskCompleted` | — | Sebelum task dibuat / ditandai selesai (`task_subject`, `task_id`) | tolak (alasan ke model) |
| `PreSkillShellCommand` | perintahnya | Sebelum `` !`perintah` `` di custom command atau skill dijalankan | lewati |

Hook bertipe `"type": "command"` (payload lewat stdin), `"type": "http"` (payload di-POST sebagai JSON; body respons 2xx dibaca seperti stdout, selain itu dianggap gagal) atau `"type": "mcp_tool"` (memanggil tool dari server MCP yang terhubung: `{"type":"mcp_tool","server":"policy","tool":"check","input":{…}}`; argumen default-nya payload hook, teks hasil tool dibaca seperti stdout dan error tool dianggap gagal):

```json
{ "type": "http", "url": "https://policy.example.com/hook", "timeout": 10,
  "headers": { "Authorization": "Bearer $POLICY_TOKEN" }, "allowedEnvVars": ["POLICY_TOKEN"], "onFailure": "block" }
```

Nilai header hanya mengekspansi `$VAR` / `${VAR}` untuk nama di `allowedEnvVars` (lainnya menjadi kosong). `"onFailure": "block"` membuat hook yang gagal start, timeout, keluar dengan kode selain 0/2, atau membalas non-2xx memblokir aksi alih-alih meloloskannya. Output hook dibatasi 50.000 karakter per stream.

**Kontrak:** hook menerima JSON di stdin (`session_id`, `cwd`, `hook_event_name`, `tool_name`, `tool_input`, `tool_response`, `prompt` …). Keluar `0` = sukses (stdout boleh JSON keputusan), keluar `2` = blokir dengan stderr sebagai alasan, kode lain = error non-blokir. Di Windows hook dijalankan dengan Git Bash.

## Workflow

Workflow adalah daftar langkah berurutan yang disimpan. Tiap langkah berjalan sebagai turn tersendiri, atau sebagai pemanggilan subagent, sehingga pekerjaan multi-langkah yang sama bisa dijalankan ulang tanpa diketik ulang. Simpan satu file Markdown per workflow di `.dotcode/workflows/<nama>.md` (proyek), `~/.dotcode/workflows/` (pengguna), atau folder `workflows/` milik plugin (`plugin:nama`):

````markdown
---
description: Siapkan rilis
arguments: [version]            # argumen bernama: $version (juga $1…, $ARGUMENTS)
model: sonnet                   # opsional, untuk seluruh workflow
permission-mode: acceptEdits    # opsional: default | acceptEdits | plan
allowed-tools: Bash(git:*)      # opsional, aturan sesi selama berjalan
---

## Changelog
Ringkas commit sejak tag terakhir untuk $version.

## Notes
```yaml
save-as: notes                  # langkah berikutnya dapat memakai {{steps.notes}}
```
Tulis catatan rilis dari: {{steps.changelog}}

## Review
```yaml
agent: code-reviewer            # dijalankan subagent, bukan sesi utama
isolation: worktree             # opsional: di git worktree tersendiri
retry: 1                        # ulangi sekali bila gagal
continue-on-error: true
```
Periksa akurasi catatan ini: {{previous}}

## Fix
```yaml
when: "(?i)tidak akurat|salah"  # jalan hanya bila output sebelumnya cocok (regex)
```
Perbaiki masalah yang ditemukan review.
````

Tiap bagian `## Judul` adalah satu langkah, dan teks sebelum bagian pertama diabaikan. Blok opsi harus berada paling atas di bagiannya. Opsi langkah lainnya adalah `model`, `unless` (lewati bila regex cocok), dan `when-step` (uji output langkah bernama, bukan langkah sebelumnya). Kunci langkah adalah nilai `save-as`, atau bila tidak ada, judulnya dalam kebab-case (`## Check tests` → `{{steps.check-tests}}`).

Jalankan workflow dengan `/workflow <nama> [argumen]` di TUI. Di `-p`, jalankan `dotcode -p "/workflow release 1.2.0"` atau `dotcode workflow run release 1.2.0`, dan letakkan flag seperti `--model` sebelum `workflow`. Lewat `serve` atau SDK, kirim `/workflow …` sebagai prompt. `/workflows` dan `dotcode workflow list` menampilkan workflow yang tersedia, dan `dotcode workflow validate [nama]` memeriksa file-filenya.

- Langkah berjalan berurutan dalam satu sesi, sehingga langkah berikutnya juga melihat percakapan sebelumnya.
- Bila sebuah langkah gagal, workflow berhenti dan hasilnya error, kecuali langkah itu memakai `continue-on-error`.
- Hasil akhir adalah output langkah terakhir yang selesai.
- Setiap perubahan status menjadi event `workflow.step` (`started`, `retrying`, `completed`, `failed`, `skipped`) untuk TUI dan SDK.
- Workflow dapat dijadwalkan: `/loop 1h /workflow nightly-check`.
- File yang rusak tidak dimuat. `/doctor` menampilkannya, beserta langkah yang menyebut agent tak dikenal.

## Output style

`default`, `explanatory` (menambah catatan "★ Insight"), `learning` (meminta Anda menulis bagian kecil kode, `TODO(human)`), atau kustom `.dotcode/output-styles/<nama>.md`.

## Plugin

Plugin membundel commands, agents, skills, hooks, dan server MCP (kompatibel dengan plugin Claude Code):

```
plugin-saya/
├── .dotcode-plugin/plugin.json     # atau .claude-plugin/plugin.json
├── commands/*.md                   # → /plugin-saya:command
├── agents/*.md
├── skills/<nama>/SKILL.md
├── hooks/hooks.json
└── .mcp.json
```

```bash
dotcode plugin install ./plugin-saya
dotcode plugin install https://github.com/org/plugin.git
dotcode plugin marketplace add ./samples/marketplace
dotcode plugin install gravicode-toolkit@gravicode
dotcode plugin list | enable <nama> | disable <nama> | remove <nama>
dotcode plugin validate ./plugin-saya [--strict]   # periksa sebelum dipublikasikan
dotcode plugin configure <nama> [KEY=VALUE…]       # isi opsi userConfig plugin
```

**Tambahan manifest** (semuanya opsional):

```jsonc
{
  "name": "weather-tools",
  "version": "1.2.0",
  "engines": { "dotcode": ">=0.7.0 <1.0" },          // rentang gaya npm: ^ ~ x-range, ||
  "dependencies": ["base-tools"],                     // dipasang lebih dulu (dari marketplace yang sama)
  "optionalDependencies": ["map-tools"],              // hanya catatan bila tidak ada
  "userConfig": {
    "API_KEY": { "type": "string", "required": true, "sensitive": true, "description": "Kunci API cuaca" },
    "UNITS":   { "type": "string", "default": "metric", "description": "metric atau imperial" }
  }
}
```

- `engines.dotcode`: instalasi menolak plugin yang tidak mencakup versi DotCode ini (`--force` untuk memaksa); plugin terpasang yang tidak lagi cocok tidak dimuat, dengan peringatan saat start-up.
- `userConfig` (tipe `string`, `number`, `boolean`, `directory`, `file`): nilai disimpan per plugin di `~/.dotcode/plugins/config/<nama>.json` (hanya pemilik di macOS/Linux) dan disisipkan sebagai `${user_config.KEY}` di hooks, konfigurasi server MCP, dan skill. Plugin dengan opsi wajib yang belum diisi tidak dimuat sampai Anda menjalankan `dotcode plugin configure <nama>` (menanyakan tiap opsi, menyembunyikan nilai sensitif; atau berikan `KEY=VALUE`).
- `validate` melaporkan hal yang membuat plugin gagal dimuat atau diam-diam tidak berfungsi: JSON tidak valid, `name` tidak ada, rentang versi dan nama dependensi yang salah, event hook tak dikenal, path di manifest atau `${CLAUDE_PLUGIN_ROOT}/…` yang tidak ada, server MCP tanpa `command`/`url`, `${user_config.X}` yang tidak dideklarasikan, agent dan skill tanpa description. `--strict` juga melaporkan field manifest yang tidak dikenal dan gagal pada peringatan (exit 1), untuk CI.

Contoh plugin di [`samples/plugins/gravicode-toolkit`](../../samples/plugins/gravicode-toolkit): `/gravicode-toolkit:changelog`, `/gravicode-toolkit:explain`, subagent `code-reviewer`, skill `readme-writer`, dan hook edit-log.

![Command plugin](../images/plugin-command.png)

## Server MCP

DotCode adalah klien Model Context Protocol lewat stdio, Streamable HTTP, dan transport lama HTTP+SSE. Tool tampil sebagai `mcp__<server>__<tool>`, prompt sebagai `/mcp__<server>__<prompt>`.

```bash
dotcode mcp add notes node samples/mcp-server-notes/server.mjs
dotcode mcp add --scope project github --transport http https://api.githubcopilot.com/mcp/ -H "Authorization: Bearer $GH_TOKEN"
dotcode mcp add --transport sse legacy http://localhost:3001/sse   # server HTTP+SSE versi lama
dotcode mcp list
dotcode mcp get notes
dotcode mcp remove notes
```

**Transport.** `"type": "stdio"` (default bila ada `command`), `"http"` (Streamable HTTP, spesifikasi terkini; default bila ada `url`) dan `"sse"` (transport HTTP+SSE 2024-11-05: stream GET mengumumkan `endpoint` tujuan POST). Server `http` yang menolak request Streamable HTTP dengan 400/404/405 otomatis dicoba ulang sebagai `sse`, jadi server lama tetap berfungsi; `/mcp` dan `dotcode mcp list` menampilkan transport yang dipakai. Bila proses server berhenti atau stream SSE putus, panggilan yang tertunda langsung gagal dengan "disconnected" alih-alih menggantung; gunakan `/mcp reconnect <nama>` (atau `/mcp reconnect all`).


**Menambah dari JSON.** `dotcode mcp add-json <nama> -` membaca JSON server dari stdin (`cat server.json | dotcode mcp add-json fs -`); JSON harus berisi `command` atau `url`.

**Elicitation.** Server dapat meminta input pengguna di tengah pemanggilan (`elicitation/create`). Form (skema JSON datar berisi string, angka, boolean, dan enum) ditanyakan per field di dialog yang sama dengan `AskUserQuestion` (SDK: question handler), dan jawaban yang sudah bertipe dikirim balik; field opsional boleh dikosongkan. Mode URL (protokol 2025-11-25) menampilkan tautan untuk dibuka — tidak pernah dibuka otomatis, dan hanya tautan `http(s)` yang ditawarkan — lalu berlanjut saat Anda memilih *Done*. Tanpa pengguna (`dotcode -p`) semua elicitation ditolak.

**Task.** Tool yang mendeklarasikan `execution.taskSupport` pada server dengan kapabilitas `tasks` (2025-11-25) berjalan sebagai task di sisi server: tool `required` selalu berjalan di latar belakang, tool `optional` bila model mengirim `run_in_background: true` (DotCode menambahkan flag itu ke skemanya dan membuangnya sebelum memanggil). Pemanggilan langsung kembali dengan id task `mcp_N`; hasilnya tiba sebagai `<task-notification>` seperti shell dan agent latar belakang, dan `TaskStop` membatalkan task server (`tasks/cancel`).

**Skill dari server.** Resource bernama `skill://<nama>/SKILL.md` (atau `skill://<nama>`) dimuat sebagai skill `<server>:<nama>` — tersedia untuk tool `Skill` dan sebagai `/<server>:<nama>` — dan diperbarui saat `/mcp reconnect`. Skill file dengan nama sama yang menang.

![Server MCP notes](../images/mcp-notes.png)
