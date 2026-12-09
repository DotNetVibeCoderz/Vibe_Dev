# Daemon penjadwal

> 🇬🇧 [English](../en/scheduler.md)

`CronCreate` / `/loop` menjadwalkan prompt **di dalam sesi**: berhenti ketika DotCode ditutup. Daemon penjadwal tetap berjalan tanpa sesi (dan setelah reboot), di komputer Anda sendiri atau di mesin yang Anda siapkan dan diakses lewat SSH. Job berupa **prompt** (dijalankan sebagai `dotcode -p` dengan model, mode izin dan tool yang diizinkan milik job) atau **perintah shell**.

Semuanya bisa dari terminal atau cukup minta lewat prompt ("pasang scheduler di server saya dan jalankan laporan backup tiap pagi jam 7") — model memakai tool `Scheduler`.

## Mulai cepat

```bash
dotcode daemon install            # daftarkan sebagai service user lalu jalankan
dotcode schedule add --daily 07:00 --name brief "Ringkas git log kemarin dan TODO yang terbuka"
dotcode schedule add --every 30m --command "npm run healthcheck"
dotcode daemon status             # terpasang? berjalan? sehat? jadwal berikut dan hasil terakhir
```

## Perintah

| Perintah | Fungsi |
|---|---|
| `daemon install` | Daftarkan daemon sebagai service per-user lalu jalankan |
| `daemon uninstall [--purge]` | Hentikan dan hapus service; `--purge` juga menghapus semua job, state dan log run |
| `daemon start` / `stop` / `restart` | Jalankan di latar belakang (tanpa service) / minta berhenti dengan rapi |
| `daemon status [--json]` | Service terpasang, proses berjalan, heartbeat, kesehatan dan run terakhir/berikut tiap job |
| `daemon logs [--tail N]` | Log daemon |
| `daemon run` | Jalan di foreground (yang dieksekusi service) |
| `schedule add [opsi] <prompt>` | Tambah job (lihat di bawah) |
| `schedule list [--json]` · `remove` · `enable` · `disable` `<id\|nama>` | Kelola job |
| `schedule run <id\|nama>` | Jalankan sekarang (lewat daemon bila berjalan, jika tidak langsung) |
| `schedule logs <id\|nama> [--tail N]` | Output run terakhir |

Opsi job: `--cron "0 9 * * 1-5"`, `--every 15m|2h|1d`, `--daily HH:MM`, `--at "2026-12-24 08:00"` atau `--at +2h` (sekali); `--name`, `--cwd`, `--model` (rujukan model apa pun, termasuk `auto`), `--permission-mode`, `--allowed-tools "Read,Bash(git *)"`, `--timeout <menit>` (default 60), `--command` (perintah shell, bukan prompt), `--disabled`.

Job prompt berjalan tanpa pengawasan sehingga tidak bisa meminta izin: setujui di muka apa yang dibutuhkan lewat `--allowed-tools` (atau mode izin). Selain itu ditolak.

## Kesehatan

`daemon status` melaporkan salah satu:

| Kesehatan | Arti |
|---|---|
| `healthy` | Berjalan, heartbeat segar, run terakhir sukses |
| `degraded` | Berjalan, tetapi run terakhir sebuah job gagal (ditampilkan dengan ekor log-nya) |
| `stale` | Ada file state tetapi prosesnya hilang atau heartbeat lebih tua dari 2 menit |
| `stopped` | Terpasang tetapi tidak berjalan |
| `not-installed` | Belum ada service terdaftar (tetap bisa jalan via `daemon start`) |

## Service per OS

| OS | Pendaftaran |
|---|---|
| Windows | Nilai `HKCU\…\Run` `DotCodeDaemon` (jalan saat logon, tersembunyi via `conhost --headless`; tanpa hak admin) |
| Linux | Unit systemd user `dotcode-daemon.service` + `loginctl enable-linger` (jalan tanpa login); cadangan entri crontab `@reboot` |
| macOS | LaunchAgent `com.gravicode.dotcode.daemon` (`RunAtLoad`, `KeepAlive`) |

## Mesin remote lewat SSH

Setiap perintah `daemon` dan `schedule` menerima `--host user@host` (plus `--port`, `-i/--identity`). DotCode menjalankan perintah yang sama di mesin remote lewat klien `ssh` Anda (autentikasi kunci; tool berjalan dalam BatchMode, jadi tanpa prompt password):

```bash
dotcode daemon install --host deploy@build-01 --install-cli   # pasang CLI dotcode di sana dulu bila belum ada
dotcode schedule add --host deploy@build-01 --every 1h --command "df -h"
dotcode daemon status --host deploy@build-01
```

`--install-cli` memakai skrip instalasi resmi (`install.sh` di Linux/macOS, `install.ps1` di Windows). Konfigurasikan provider/API key di mesin remote (`dotcode models add …` juga berfungsi di sana).

## File

Di `~/.dotcode/daemon/`: `jobs.json` (job), `state.json` (pid, heartbeat, run/kegagalan/jadwal berikut per job), `daemon.log`, `runs/<job>/*.log` (20 run terakhir per job), `requests/` (permintaan run-now), `daemon.lock`. `--config-dir` / `DOTCODE_CONFIG_DIR` memilih direktori konfigurasi lain (service mempertahankannya).
