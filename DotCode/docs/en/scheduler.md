# Scheduler daemon

> 🇮🇩 [Bahasa Indonesia](../id/penjadwal.md)

`CronCreate` / `/loop` schedule prompts **inside a session**: they stop when DotCode exits. The scheduler daemon keeps running without any session (and across reboots), on your own computer or on a machine you prepared and reach over SSH. Jobs are either **prompts** (run as `dotcode -p` with the job's model, permission mode and allowed tools) or **shell commands**.

You can drive everything from the terminal or simply ask DotCode in a prompt ("install the scheduler on my server and run the backup report every morning at 7") — the model uses the `Scheduler` tool.

## Quick start

```bash
dotcode daemon install            # register as a user service and start it
dotcode schedule add --daily 07:00 --name brief "Summarize yesterday's git log and open TODOs"
dotcode schedule add --every 30m --command "npm run healthcheck"
dotcode daemon status             # installed? running? healthy? next runs and last results
```

## Commands

| Command | What it does |
|---|---|
| `daemon install` | Register the daemon as a per-user service and start it |
| `daemon uninstall [--purge]` | Stop it and remove the service; `--purge` also deletes all jobs, state and run logs |
| `daemon start` / `stop` / `restart` | Start in the background (no service needed) / ask it to stop gracefully |
| `daemon status [--json]` | Service installed, process running, heartbeat, health and every job's last/next run |
| `daemon logs [--tail N]` | The daemon's own log |
| `daemon run` | Run in the foreground (what the service executes) |
| `schedule add [options] <prompt>` | Add a job (see below) |
| `schedule list [--json]` · `remove` · `enable` · `disable` `<id\|name>` | Manage jobs |
| `schedule run <id\|name>` | Run now (through the daemon when it runs, else inline) |
| `schedule logs <id\|name> [--tail N]` | Output of the latest run |

Job options: `--cron "0 9 * * 1-5"`, `--every 15m|2h|1d`, `--daily HH:MM`, `--at "2026-12-24 08:00"` or `--at +2h` (one-time); `--name`, `--cwd`, `--model` (any model reference, also `auto`), `--permission-mode`, `--allowed-tools "Read,Bash(git *)"`, `--timeout <minutes>` (default 60), `--command` (shell command instead of a prompt), `--disabled`.

Prompt jobs run unattended, so they can't ask for permission: pre-approve what they need with `--allowed-tools` (or a permission mode). Anything else is denied.

## Health

`daemon status` reports one of:

| Health | Meaning |
|---|---|
| `healthy` | Running, heartbeat fresh, last runs succeeded |
| `degraded` | Running, but a job's last run failed (shown with the tail of its log) |
| `stale` | A state file exists but the process is gone or its heartbeat is older than 2 minutes |
| `stopped` | Installed but not running |
| `not-installed` | No service registered (it may still run via `daemon start`) |

## Service per OS

| OS | Registration |
|---|---|
| Windows | `HKCU\…\Run` value `DotCodeDaemon` (runs at logon, hidden via `conhost --headless`; no admin rights) |
| Linux | systemd user unit `dotcode-daemon.service` + `loginctl enable-linger` (runs without a login); falls back to a crontab `@reboot` entry |
| macOS | LaunchAgent `com.gravicode.dotcode.daemon` (`RunAtLoad`, `KeepAlive`) |

## Remote machines over SSH

Every `daemon` and `schedule` command takes `--host user@host` (plus `--port`, `-i/--identity`). DotCode runs the same command on the remote machine through your `ssh` client (key-based auth; the tool runs in BatchMode, so no password prompts):

```bash
dotcode daemon install --host deploy@build-01 --install-cli   # installs the dotcode CLI there first if missing
dotcode schedule add --host deploy@build-01 --every 1h --command "df -h"
dotcode daemon status --host deploy@build-01
```

`--install-cli` uses the official install script (`install.sh` on Linux/macOS, `install.ps1` on Windows). Configure providers/API keys on the remote machine (`dotcode models add …` works there too).

## Files

Under `~/.dotcode/daemon/`: `jobs.json` (jobs), `state.json` (pid, heartbeat, per-job runs/failures/next run), `daemon.log`, `runs/<job>/*.log` (last 20 runs per job), `requests/` (run-now requests), `daemon.lock`. `--config-dir` / `DOTCODE_CONFIG_DIR` select another config directory (the service keeps it).
