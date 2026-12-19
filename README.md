# Terminal Drawer

A slide-out tab switcher for Windows Terminal, with local status indicators for
FreeHand, Codex and Claude Code running in WSL, plus optional native Windows
monitoring for Codex and Claude Code. The interface is in Russian.

Hover over the left edge of the active terminal below its tab bar. Click anywhere on a card to switch tabs. There are no close buttons on cards. Search, pin the drawer, or switch between **Внимание** (attention), **В работе** (working) and **Все** (all).

Left-click the tray icon to jump straight to a tab when **Внимание** contains exactly one card across all windows, including an unread reply. With zero or multiple cards, the click opens the drawer. Right-click and choose **Открыть панель** to always open the drawer. One dot at the bottom right shows the highest-priority state across all windows: red for a question, approval or error; yellow for an unread reply; green for ongoing work. No dot means none of these. Hover for all counts. Only new requests for attention trigger a sound. Right-click to toggle notification sounds or quit. Completed turns already present at startup are treated as seen. New replies and Claude Code usage limits (`usage_limit_reached`) are marked seen after two seconds on the focused tab with recent desktop input. A limit shows a red dot until seen; its status remains on the card. Other errors require explicit acknowledgement.

Cards show the main Git checkout's directory name next to the agent. Hover over
a truncated project name to see the full name. Search matches both topics and
projects. Outside Git the project is blank. The working directory comes from
the session, not from shell commands within a turn. Git is queried once per
distinct directory per 30-second interval.

## Build and check

Tested on Windows 11 x64 with Windows Terminal 1.25, .NET Framework 4.8, and Ubuntu 22.04 in WSL with Python 3.11. Requires WSL interop, Windows on `C:`, `powershell.exe` on the WSL PATH, and `websockets` available to `/usr/bin/python3` in the selected distribution. The build uses the Windows .NET Framework compiler, not the .NET SDK.

From the repository root in an open Windows Terminal tab in WSL:

```bash
/usr/bin/python3 -m pip install --user -r requirements.txt
./build.sh --check
```

The check reads real tab and agent metadata and exercises the UI off-screen without switching tabs. `./build.sh` builds without the check. Copy `dist/TerminalDrawer.exe` to a trusted folder writable only by you and administrators. The executable includes the WSL reader and image resources; keep the Python dependency installed in WSL. Double-click to run against the default distro, or pass `--distro NAME` for a distro name without spaces. Only one instance runs per Windows desktop session.

## Optional native Windows agents

Install Git in each monitored environment. To also monitor native Windows
sessions (including PowerShell), run the following in Windows PowerShell with
Python 3.12. The private environment enables the Windows reader at drawer
startup. It uses the same embedded code as WSL and does not depend on a
PowerShell profile.

```powershell
$venv = "$env:LOCALAPPDATA\TerminalDrawer\venv"
python.exe -m venv $venv
& "$venv\Scripts\python.exe" -I -m pip install --only-binary=:all: `
    websockets==15.0.1
```

- Codex CLI 0.179.0: requires the running managed app-server and its
  `packages/app-server-daemon/current/bin/codex.exe` under the Windows Codex
  home. The reader connects through `app-server proxy`, reads loaded thread
  metadata and opens local turn history read-only. Set `terminal_title` as
  shown below in the Windows Codex configuration too. Restart Codex for the
  change to apply. An unnamed tab without an ID cannot be identified by its
  directory alone.
- Claude Code 2.1.337: the Windows reader checks live process creation times
  against `procStart` and locates the transcript by exact session ID under
  `.claude/projects`. No custom hook is required on Windows. Before the first
  turn, the live status is available without a transcript. Windows Claude tabs
  require a unique title in both directions. Ambiguous tabs are left unlinked.

The two readers are supervised independently. Windows reader errors are
recorded in `%LOCALAPPDATA%\TerminalDrawer\windows-reader.log`. To disable
native monitoring, quit the drawer and move its private `venv` directory out of
`TerminalDrawer` before restarting.

## Optional Bash startup

If installed at `C:\Utils\TerminalDrawer\TerminalDrawer.exe`, add the following to the interactive section of `~/.bashrc` in the intended distro. Change the distro name if needed. The example uses `setsid` from util-linux and a per-user log directory.

```bash
if [[ $- == *i* && -n ${WT_SESSION-} && ${WSL_DISTRO_NAME-} == Ubuntu-22.04 ]]; then
    mkdir -p "$HOME/.local/state"
    if [[ -t 1 && ${TERMINAL_DRAWER_PANE-} != "$WT_SESSION" ]]; then
        read -r _td_nonce < /proc/sys/kernel/random/uuid
        printf '\033]0;TD-%s\007' "$_td_nonce"
        if /mnt/c/Utils/TerminalDrawer/TerminalDrawer.exe --register "$_td_nonce" "$WT_SESSION"; then
            export TERMINAL_DRAWER_PANE="$WT_SESSION"
        fi
        unset _td_nonce
    fi
    /usr/bin/setsid -f /mnt/c/Utils/TerminalDrawer/TerminalDrawer.exe --distro "$WSL_DISTRO_NAME" </dev/null >/dev/null 2>>"$HOME/.local/state/terminal-drawer.log"
fi
```

The drawer runs independently of the tab that started it and keeps the WSL reader running until you exit from the tray. Remove the block to disable automatic startup. Quit the running instance before replacing the executable.

## Data and limitations

The Windows app enumerates tabs through UI Automation. It pipes the embedded
Python reader to the selected local WSL distro. The reader inspects local
metadata and turn results, including records in transcript files. Each reader
returns titles, project names, session and turn identifiers, and states through
a pipe, not the conversation bodies. The application has no cloud service or
telemetry. Treat titles, notifications and local error output as potentially
sensitive.

Agent integration depends on the local tools' session formats; it is not a universal terminal protocol:

- FreeHand: the live session info socket and per-session journal.
- Codex: the app-server control socket, loaded threads and `thread_history_1.sqlite`. In the existing `[tui]` section of `~/.codex/config.toml`, set `terminal_title = ["activity", "thread-name", "project-name", "thread-id"]`. The suffix stays visible in Terminal, but not on a matched card. A short ID must uniquely identify one loaded thread. Legacy matching uses `name | directory` only for threads accepting direct input.
- Claude Code in WSL: live session records, transcript title events and a
  **custom session-start journal** at
  `~/.claude/state/session-journal/events.jsonl`. This journal is not installed
  by the drawer. Each start record must contain `ev` (`start`), `session_id`,
  `pid` and `transcript_path`. The transcript must belong to that session under
  `~/.claude/projects/`.

On startup Bash briefly sets a random tab title. Registration associates the UI
Automation runtime ID, window handle and Terminal process lifetime with the
pane's `WT_SESSION` under `%LOCALAPPDATA%\TerminalDrawer\panes`. The next
prompt restores the title. In WSL, FreeHand and Claude Code use the live
owner's `WT_SESSION`; reconnecting the drawer does not require renaming
registered tabs. Multiple registered panes in one tab cannot be selected
separately. Moving a tab to another window or suppressing application titles
can invalidate registration. Existing unregistered tabs still require a unique
title in both directions. Unrelated tabs with the same title can be
misidentified in this mode.

## Recovery

A new Claude Code process can appear before its start hook runs. The reader gives it five seconds to register and keeps checking afterwards. Session failures are isolated. A linked tab shows `Регистрация…` or `Статус недоступен`; a warning in the drawer and tray tooltip identifies incomplete data even when the affected tab cannot be linked. The remaining tabs stay usable.

If the WSL reader exits or times out, the drawer clears unavailable agent states, keeps tab switching available and retries in the background with a delay of 1–30 seconds. Native Terminal progress remains independent. Status failures and recovery are logged with timestamps under `%LOCALAPPDATA%\TerminalDrawer\reader.log` (one rotated backup). The log excludes transcript bodies, titles and raw agent errors. `--check` treats missing sources reported by the reader as failures.

Agent names and logos identify the respective applications. This project is not affiliated with Microsoft, OpenAI or Anthropic.
