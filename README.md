# Terminal Drawer

A slide-out tab switcher for Windows Terminal, with local status indicators for FreeHand, Codex and Claude Code running in WSL. The interface is in Russian.

Hover over the left edge of the active terminal below its tab bar. Click anywhere on a card to switch tabs. There are no close buttons on cards. Search, pin the drawer, or switch between **Внимание** (attention), **В работе** (working) and **Все** (all).

The tray icon opens the drawer. A thick green frame means at least one tab across all Terminal windows is marked as working. A thin blue frame means none are. Hover for counts. Only new requests for attention trigger a sound, not changes to the frame. Red means a question, approval or error; blue means a new reply. Red takes precedence. Right-click to toggle notification sounds or quit. Completed turns already present at startup are treated as seen. A new reply is marked seen after two seconds on the focused tab with recent desktop input. Errors have a separate acknowledgement button.

## Build and check

Tested on Windows 11 x64 with Windows Terminal 1.25, .NET Framework 4.8, and Ubuntu 22.04 in WSL with Python 3.11. Requires WSL interop, Windows on `C:`, `powershell.exe` on the WSL PATH, and `websockets` available to `/usr/bin/python3` in the selected distribution. The build uses the Windows .NET Framework compiler, not the .NET SDK.

From the repository root in an open Windows Terminal tab in WSL:

```bash
/usr/bin/python3 -m pip install --user -r requirements.txt
./build.sh --check
```

The check reads real tab and agent metadata and exercises the UI off-screen without switching tabs. `./build.sh` builds without the check. Copy `dist/TerminalDrawer.exe` to a trusted folder writable only by you and administrators. The executable includes the WSL reader and image resources; keep the Python dependency installed in WSL. Double-click to run against the default distro, or pass `--distro NAME` for a distro name without spaces. Only one instance runs per Windows desktop session.

## Optional Bash startup

If installed at `C:\Utils\TerminalDrawer\TerminalDrawer.exe`, add the following to the interactive section of `~/.bashrc` in the intended distro. Change the distro name if needed. The example uses `setsid` from util-linux and a per-user log directory.

```bash
if [[ $- == *i* && -n ${WT_SESSION-} && ${WSL_DISTRO_NAME-} == Ubuntu-22.04 ]]; then
    mkdir -p "$HOME/.local/state"
    /usr/bin/setsid -f /mnt/c/Utils/TerminalDrawer/TerminalDrawer.exe --distro "$WSL_DISTRO_NAME" </dev/null >/dev/null 2>>"$HOME/.local/state/terminal-drawer.log"
fi
```

The drawer runs independently of the tab that started it and keeps the WSL reader running until you exit from the tray. Remove the block to disable automatic startup. Quit the running instance before replacing the executable.

## Data and limitations

The Windows app enumerates tabs through UI Automation. It pipes the embedded Python reader to the selected local WSL distro. The reader inspects local metadata and turn results, including records in transcript files. It returns titles, session and turn identifiers, and states through a pipe, not the conversation bodies. The application has no cloud service or telemetry. Treat titles, notifications and local error output as potentially sensitive.

Agent integration depends on the local tools' session formats; it is not a universal terminal protocol:

- FreeHand: the live session info socket and per-session journal.
- Codex: the app-server control socket, loaded threads accepting direct input, and `thread_history_1.sqlite`. Tab titles must follow `name | directory`.
- Claude Code: live session records, transcript title events and a **custom session-start journal** at `~/.claude/state/session-journal/events.jsonl`. This journal is not installed by the drawer. Each start record must contain `ev` (`start`), `session_id`, `pid` and `transcript_path`. The transcript must belong to that session under `~/.claude/projects/`.

Matching requires a unique full title in both directions, allowing known title indicators. Duplicates and renamed tabs can remain unmatched. An unrelated tab with the same unique title can still be misidentified. Missing required data for a live session or incompatible formats can stop the reader; the drawer reports the error instead of continuing with stale alerts.

Agent names and logos identify the respective applications. This project is not affiliated with Microsoft, OpenAI or Anthropic.
