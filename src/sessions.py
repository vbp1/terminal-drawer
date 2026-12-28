"""Read-only WSL and Windows bridge. Send titles and status tokens, never conversation bodies."""

import asyncio
from contextlib import asynccontextmanager, closing
from functools import lru_cache
import json
from pathlib import Path
import re
import sqlite3
import os
import socket
import stat
import struct
import time
import uuid
import signal
import subprocess

WINDOWS = os.name == "nt"
HOST = "windows" if WINDOWS else "wsl"
if WINDOWS:
    from websockets.asyncio.client import connect as websocket_connect
else:
    from websockets.asyncio.client import unix_connect

HOME = Path.home()
CODEX_HOME = Path(os.environ.get("CODEX_HOME") or HOME / ".codex")
CODEX_SOCKET = CODEX_HOME / "app-server-control/app-server-control.sock"
CLAUDE = HOME / ".claude/sessions"


def windows_generation(pid):
    import ctypes
    from ctypes import wintypes as w

    if type(pid) is not int or not 0 < pid < 2**32:
        raise ValueError("Invalid process ID")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = w.HANDLE
    kernel.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
    kernel.GetProcessTimes.argtypes = [w.HANDLE] + [ctypes.POINTER(w.FILETIME)] * 4
    kernel.CloseHandle.argtypes = [w.HANDLE]
    handle = kernel.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        if ctypes.get_last_error() == 87:  # Process already exited.
            return None
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        times = [w.FILETIME() for _ in range(4)]
        if not kernel.GetProcessTimes(handle, *map(ctypes.byref, times)):
            raise ctypes.WinError(ctypes.get_last_error())
        return str((times[0].dwHighDateTime << 32) | times[0].dwLowDateTime)
    finally:
        kernel.CloseHandle(handle)


def generation(pid):
    if WINDOWS:
        return windows_generation(pid)
    try:
        return (
            (Path("/proc") / str(pid) / "stat")
            .read_text()
            .rsplit(")", 1)[1]
            .split()[19]
        )
    except FileNotFoundError:
        return None


def credentials(sock):
    pid, uid, _ = struct.unpack(
        "3i", sock.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12)
    )
    if uid != os.getuid():
        raise ValueError("IPC peer is owned by a different user")
    return pid


def claude_record(path):
    try:
        value = json.loads(path.read_text())
    except (OSError, ValueError) as exc:
        raise ValueError(f"cannot read session record {path}: {exc}") from exc
    # Background Claude SDK runs have no terminal tab or WSL start event.
    if not WINDOWS and value.get("entrypoint") == "sdk-cli":
        return None
    pid = value.get("pid")
    live = generation(pid)
    if live is None or live != str(value.get("procStart")):
        return None
    identifier = value["sessionId"]
    key = f"claude@{HOST}/{identifier}"
    if str(uuid.UUID(identifier)) != identifier:
        raise ValueError("Invalid Claude session ID")
    if not isinstance(value.get("messagingSocketPath"), str):
        raise ValueError(f"live Claude session has no messaging socket: {path}")
    return {
        "address": key,
        "name": value.get("name"),
        "cwd": value["cwd"],
        "status": value.get("status"),
        "pid": pid,
        "generation": live,
        "socket": value["messagingSocketPath"],
    }


def claude_sessions(issues):
    records = []
    for path in sorted(CLAUDE.glob("*.json")):
        try:
            record = claude_record(path)
            if record:
                records.append(record)
        except Exception as exc:
            problem(issues, "Claude", exc)  # Other registrations are independent.
    return records


class RpcError(Exception):
    pass


@asynccontextmanager
async def windows_socket():
    # The native CLI forwards a WebSocket byte stream over stdio. Keep one
    # proxy across polls; don't open a listening port or spawn a CLI per tick.
    exe = CODEX_HOME / "packages/app-server-daemon/current/bin/codex.exe"
    proc = await asyncio.create_subprocess_exec(
        str(exe),
        "app-server",
        "proxy",
        "--sock",
        str(CODEX_SOCKET),
        stdin=asyncio.subprocess.PIPE,
        stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    loop = asyncio.get_running_loop()
    client, relay = socket.socketpair()
    relay.setblocking(False)
    client.setblocking(False)

    async def send():
        try:
            while data := await loop.sock_recv(relay, 65536):
                proc.stdin.write(data)
                await proc.stdin.drain()
        finally:
            proc.stdin.close()

    async def receive():
        try:
            while data := await proc.stdout.read(65536):
                await loop.sock_sendall(relay, data)
        finally:
            relay.close()

    tasks = [asyncio.create_task(send()), asyncio.create_task(receive())]
    try:
        async with websocket_connect(
            "ws://localhost",
            sock=client,
            proxy=None,
            open_timeout=3,
            close_timeout=0.25,
            max_size=8_388_608,
        ) as ws:
            yield ws
    finally:
        for task in tasks:
            task.cancel()
        outcomes = await asyncio.gather(*tasks, return_exceptions=True)
        relay.close()
        client.close()
        if proc.returncode is None:
            proc.kill()
        await proc.wait()
        for outcome in outcomes:
            if isinstance(outcome, Exception):
                raise outcome


class Codex:
    def __init__(self):
        self.subagents = set()
        self.idle = {}

    async def __aenter__(self):
        self.transport = (
            windows_socket()
            if WINDOWS
            else unix_connect(str(CODEX_SOCKET), open_timeout=5, max_size=8_388_608)
        )
        self.ws = await self.transport.__aenter__()
        self.counter = 0
        try:
            await self.call(
                "initialize",
                {"clientInfo": {"name": "terminal-drawer", "version": "1"}},
            )
            await self.ws.send(json.dumps({"method": "initialized"}))
        except BaseException:
            await self.transport.__aexit__(None, None, None)
            raise
        return self

    async def __aexit__(self, *_):
        await self.transport.__aexit__(None, None, None)

    async def call(self, method, params):
        self.counter += 1
        request_id = self.counter
        await self.ws.send(
            json.dumps({"id": request_id, "method": method, "params": params})
        )

        async def receive():
            while True:
                value = json.loads(await self.ws.recv())
                if value.get("id") == request_id:
                    if "error" in value:
                        raise RpcError(json.dumps(value["error"], ensure_ascii=False))
                    return value["result"]

        return await asyncio.wait_for(receive(), 10)

    async def read(self, identifier):
        return (
            await self.call(
                "thread/read", {"threadId": identifier, "includeTurns": False}
            )
        )["thread"]

    async def sessions(self, issues):
        identifiers, cursor = [], None
        while True:
            params = {"limit": 100}
            if cursor is not None:
                params["cursor"] = cursor
            result = await self.call("thread/loaded/list", params)
            identifiers.extend(result["data"])
            cursor = result.get("nextCursor")
            if cursor is None:
                break
        records = []
        now = time.monotonic()
        subagents = set()
        idle = {}
        for identifier in identifiers:
            try:
                identifier = str(uuid.UUID(identifier))
            except (AttributeError, TypeError, ValueError) as exc:
                problem(issues, "Codex", exc)
                continue
            if identifier in self.subagents:
                subagents.add(identifier)
                continue
            if identifier in self.idle:
                checked, record = self.idle[identifier]
                if now - checked < 5:
                    idle[identifier] = (checked, record)
                    records.append(record)
                    continue
            try:
                value = await self.read(identifier)
                # Subagents have no terminal tab and can outlive their worktree.
                source = value["source"]
                if isinstance(source, dict) and "subAgent" in source:
                    subagents.add(identifier)
                    continue
                record = {
                    "address": f"codex@{HOST}/{identifier}",
                    "name": value.get("name"),
                    "direct": value.get("canAcceptDirectInput") is True,
                    "cwd": value["cwd"],
                    "status": value["status"]["type"],
                    "activeFlags": value["status"].get("activeFlags"),
                }
                records.append(record)
                if record["status"] == "idle" and not record["activeFlags"]:
                    idle[identifier] = (now, record)
            except Exception as exc:
                problem(issues, "Codex", exc)
                # Keep the thread reserved even if its metadata could not be read.
                records.append(
                    {"address": f"codex@{HOST}/{identifier}", "unavailable": True}
                )
        # Only retain entries present in this complete loaded-thread list.
        self.subagents = subagents
        self.idle = idle
        return records


PREFIX = "freehand@wsl/"


def session_id(value):
    if not isinstance(value, str) or not re.fullmatch(
        r"[0-9]{8}-[0-9]{6}-[0-9a-f]{6}", value
    ):
        raise ValueError(
            f"invalid Freehand session ID {value!r}; expected YYYYMMDD-HHMMSS-xxxxxx"
        )
    return value


async def connect(path):
    reader, writer = await asyncio.wait_for(asyncio.open_unix_connection(str(path)), 3)
    try:
        pid = credentials(writer.get_extra_info("socket"))
        start = generation(pid)
        if start is None:
            raise ProcessLookupError(f"Freehand process {pid} exited")
        return reader, writer, pid, start
    except BaseException:
        writer.close()
        await writer.wait_closed()
        raise


async def exchange(reader, writer, request):
    writer.write((json.dumps(request, ensure_ascii=False) + "\n").encode())
    await writer.drain()
    line = await asyncio.wait_for(reader.readline(), 5)
    if not line.endswith(b"\n"):
        raise ConnectionError("Freehand disconnected without a complete receipt")
    data = json.loads(line)
    if not isinstance(data, dict):
        raise ValueError("expected a Freehand JSON object")
    return data


async def describe(path):
    try:
        reader, writer, pid, start = await connect(path)
    except (FileNotFoundError, ConnectionRefusedError):
        # A process that was killed may leave a socket on disk. It is not a live endpoint.
        return None
    try:
        value = await exchange(reader, writer, {"op": "info"})
    finally:
        writer.close()
        await writer.wait_closed()
    if value == {"status": "closed"}:
        return None
    if "error" in value:
        raise ValueError(f"{path}: {value['error']}")
    if value.get("status") not in ("idle", "busy", "background") or not isinstance(
        value.get("cwd"), str
    ):
        raise ValueError(f"{path}: invalid Freehand session info")
    record = {
        "address": PREFIX + session_id(value.get("session")),
        "socket": str(path),
        "pid": pid,
        "generation": start,
        "cwd": value["cwd"],
        "name": value.get("name"),
        "status": value["status"],
    }
    if "accepts_next" in value:
        if not isinstance(value["accepts_next"], bool):
            raise ValueError(
                f"{path}: invalid Freehand accepts_next: {value['accepts_next']!r}"
            )
        record["accepts_next"] = value["accepts_next"]
    return record


async def freehand_sessions(issues):
    root = (
        Path(os.environ.get("XDG_RUNTIME_DIR") or Path.home() / ".cache")
        / "freehand-live"
    )
    try:
        st = root.lstat()
    except FileNotFoundError:
        return []
    if (
        not stat.S_ISDIR(st.st_mode)
        or st.st_uid != os.getuid()
        or stat.S_IMODE(st.st_mode) != 0o700
    ):
        raise PermissionError(
            f"{root} must be owned by the current user with mode 0700"
        )
    records = {}

    # The same conversation can be open in both the terminal and a browser. Prefer its active owner.
    def priority(record):
        return (
            {"idle": 0, "busy": 1, "background": 2}[record["status"]],
            record.get("accepts_next", False),
        )

    for item in await asyncio.gather(
        *(asyncio.wait_for(describe(p), 4) for p in sorted(root.glob("*.sock"))),
        return_exceptions=True,
    ):
        if isinstance(item, Exception):
            problem(issues, "FreeHand", item)
        elif item:
            key = item["address"]
            if key not in records or priority(item) > priority(records[key]):
                records[key] = item
    return list(records.values())


def pane_id(pid, start):
    # Read only WT_SESSION from the environment of the validated live owner.
    try:
        with open(f"/proc/{pid}/environ", "rb") as f:
            value = next(
                (
                    item[11:]
                    for item in f.read().split(b"\0")
                    if item.startswith(b"WT_SESSION=")
                ),
                None,
            )
    except (FileNotFoundError, ProcessLookupError):
        return None
    if not value or generation(pid) != start:
        return None
    return str(uuid.UUID(value.decode("ascii")))


@lru_cache(maxsize=128)
def project_name(cwd, interval):
    # The first entry is the main worktree, even for a nested linked checkout.
    proc = subprocess.run(
        ["git", "-C", cwd, "worktree", "list", "--porcelain"],
        capture_output=True,
        timeout=2,
        env={
            **{k: v for k, v in os.environ.items() if not k.startswith("GIT_")},
            "LC_ALL": "C",
        },
        creationflags=subprocess.CREATE_NO_WINDOW if WINDOWS else 0,
    )
    if proc.returncode == 128 and proc.stderr.startswith(
        b"fatal: not a git repository (or any of the parent directories): .git"
    ):
        return None
    proc.check_returncode()
    entry = proc.stdout.decode("utf-8").splitlines()[0]
    if not entry.startswith("worktree "):
        raise ValueError("Invalid Git worktree record")
    return Path(entry.removeprefix("worktree ")).name


def row(session, agent, titles, state, turn=""):
    pane = (
        pane_id(session["pid"], session["generation"])
        if not WINDOWS and "pid" in session
        else None
    )
    return dict(
        Id=session["address"],
        Agent=agent,
        Titles=titles,
        State=state,
        Turn=str(turn),
        Pane=pane,
        cwd=session["cwd"],
    )


def codex_state(session, db):
    flags = session["activeFlags"] or []
    if "waitingOnUserInput" in flags:
        return "question", ""
    if "waitingOnApproval" in flags:
        return "approval", ""
    if session["status"] == "active":
        return "work", ""
    thread = session["address"].split("/")[1]
    last = db.execute(
        "SELECT turn_id,status FROM thread_turns WHERE thread_id=? "
        "ORDER BY rollout_ordinal DESC LIMIT 1",
        (thread,),
    ).fetchone()
    if session["status"] == "systemError":
        return "error", last[0] if last else "system"
    if not last or session["status"] != "idle":
        return "idle", ""
    return {
        "failed": "error",
        "completed": "done",
        "interrupted": "stopped",
        "inProgress": "idle",
    }[last[1]], last[0]


def codex_row(s, conn):
    project = Path(s["cwd"]).name
    topic = " | ".join(part for part in (s.get("name"), project) if part) or "Codex"
    aliases = []
    # A bare directory is not enough evidence for matching a legacy tab.
    if s.get("name") and s["direct"]:
        aliases = [topic] + [f"{ch} {topic}" for ch in "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"]
        aliases.extend(f"[ {mark} ] Action Required | {topic}" for mark in "!.")
    item = row(s, "Codex", aliases, *codex_state(s, conn))
    item["Topic"] = topic
    item["Thread"] = str(uuid.UUID(s["address"].split("/")[1]))
    return item


native_client = None


async def disconnect():
    global native_client
    if native_client is not None:
        client, native_client = native_client, None
        await client.__aexit__(None, None, None)


async def codex_rows(issues):
    global native_client
    if not CODEX_SOCKET.exists():
        await disconnect()
        return []
    try:
        if native_client is None:
            native_client = await Codex().__aenter__()
        sessions = await native_client.sessions(issues)
    except BaseException:
        await disconnect()
        raise
    db = CODEX_HOME / "thread_history_1.sqlite"
    try:
        db_conn = sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=1)
    except sqlite3.Error as exc:
        problem(issues, "Codex", exc)
        return [unavailable(issues, s, "Codex") for s in sessions]
    with closing(db_conn) as conn:
        return [read_row(issues, "Codex", s, codex_row, conn) for s in sessions]


@lru_cache(maxsize=64)
def last_result(path, agent, revision):
    # Scan backwards so even long-running sessions only require a small tail read.
    with path.open("rb") as stream:
        end = revision[0]
        tail = b""
        while end:
            start = max(0, end - 16384)
            stream.seek(start)
            block = stream.read(end - start) + tail
            parts = block.split(b"\n")
            if end == revision[0] and not block.endswith(b"\n"):
                # Discard the incomplete record, including its preceding chunks.
                while len(parts) == 1 and start:
                    earlier = max(0, start - 16384)
                    stream.seek(earlier)
                    parts = stream.read(start - earlier).split(b"\n")
                    start = earlier
                parts.pop()
            end = start
            tail = parts.pop(0) if start else b""
            for line in reversed(parts):
                if not line:
                    continue
                e = json.loads(line)
                if agent == "FreeHand":
                    kind = e["kind"]
                    if kind == "tool_call" and e.get("tool") == "request_user_input":
                        return "question", e["ts"]
                    if kind == "tool_result" and e.get("tool") == "request_user_input":
                        return "idle", ""
                    if kind in ("user", "tool_call"):
                        return "idle", ""
                    if kind == "interrupt":
                        return "stopped", e["ts"]
                    if kind == "turn_end" and e["status"] == "error":
                        return "error", e["ts"]
                    if kind == "assistant":
                        return "done", e["ts"]
                elif e["type"] == "user":
                    return "idle", ""
                elif e["type"] == "assistant":
                    if e.get("isApiErrorMessage"):
                        if e.get("apiError") == "usage_limit_reached":
                            return "limit", e["uuid"]
                        return "error", e["uuid"]
                    if e["message"].get("stop_reason") == "end_turn":
                        return "done", e["uuid"]
                    return "idle", ""
    return "idle", ""


def result(path, agent):
    stat = path.stat()
    return last_result(path, agent, (stat.st_size, stat.st_mtime_ns))


def clip_title(name):
    if len(name) > 80:
        name = name[:79]
        if name.rfind(" ") > 40:
            name = name[: name.rfind(" ")]
        name = name.rstrip(" ,;:-") + "…"
    return name


@lru_cache(maxsize=32)
def first_title(path, revision):
    data = json.loads(path.read_bytes())
    items = data["items"] if isinstance(data, dict) else data
    for message in items:
        if message.get("role") != "user":
            continue
        content = message.get("content") or ""
        if isinstance(content, list):
            content = "".join(
                p["text"]
                for p in content
                if isinstance(p, dict) and isinstance(p.get("text"), str)
            )
        text = content.rsplit("</context>", 1)[-1].strip()
        return clip_title(text.splitlines()[0]) if text else ""
    return ""


def freehand_row(s):
    directory = HOME / ".freehand/sessions" / s["address"].split("/")[1]
    name = s.get("name")
    transcript = directory / "transcript.json"
    if not name and transcript.exists():
        name = first_title(transcript, transcript.stat().st_mtime_ns)
    name = re.sub(
        r"\x1b\[[0-9;?<>=]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[()][A-Z0-9]|[\x00-\x08\x0b-\x1f\x7f]",
        "",
        name or "Freehand",
    )
    name = clip_title(re.sub(r"[\x80-\x9f]", "", " ".join(name.split()))) or "Freehand"
    journal = directory / "log/journal.jsonl"
    state = result(journal, "FreeHand") if journal.exists() else ("idle", "")
    if s["status"] != "idle" and state[0] != "question":
        state = ("work", "")
    elif s["status"] == "idle" and state[0] == "question":
        state = ("idle", "")
    return row(s, "FreeHand", ["𝓯 " + name, "𝓯 ? " + name], *state)


class PendingStart(ValueError):
    pass


@lru_cache(maxsize=32)
def claude_path(sid, pid, revision):
    with (HOME / ".claude/state/session-journal/events.jsonl").open() as f:
        starts = [
            e
            for e in map(json.loads, f)
            if e["ev"] == "start" and e["session_id"] == sid and e["pid"] == pid
        ]
    if not starts or not starts[-1].get("transcript_path"):
        raise PendingStart("Claude Code: нет пути к сессии в журнале запуска")
    path = Path(starts[-1]["transcript_path"]).resolve()
    if path.parent.parent != HOME / ".claude/projects" or path.name != sid + ".jsonl":
        raise ValueError("Claude Code: путь к сессии не совпадает с идентификатором")
    return path


class ClaudeTitle:
    """Read appended title metadata, including the first auto-title after launch."""

    def __init__(self):
        self.offset = 0
        self.custom = self.ai = None

    def update(self, path, sid):
        with path.open("rb") as stream:
            if path.stat().st_size < self.offset:
                self.__init__()
            stream.seek(self.offset)
            for line in stream:
                if not line.endswith(b"\n"):
                    break
                self.offset += len(line)
                if b'"ai-title"' not in line and b'"custom-title"' not in line:
                    continue
                item = json.loads(line)
                if item.get("sessionId") != sid:
                    continue
                if item["type"] == "custom-title":
                    self.custom = item["customTitle"]
                if item["type"] == "ai-title":
                    self.ai = item["aiTitle"]
        return self.custom or self.ai


@lru_cache(maxsize=32)
def title_reader(sid):
    return ClaudeTitle()


def claude_transcript(sid, pid):
    if WINDOWS:
        # An interactive session has a registry record before the first turn.
        root = (HOME / ".claude/projects").resolve()
        paths = [path.resolve() for path in root.glob(f"*/{sid}.jsonl")]
        if not paths:
            return None
        if (
            len(paths) != 1
            or paths[0].parent.parent != root
            or paths[0].name != sid + ".jsonl"
        ):
            raise ValueError("Ambiguous or invalid Claude session path")
        return paths[0]
    try:
        stamp = (HOME / ".claude/state/session-journal/events.jsonl").stat().st_mtime_ns
        return claude_path(sid, pid, stamp)
    except FileNotFoundError as exc:
        raise PendingStart("Claude Code: нет журнала запуска") from exc


def claude_row(s):
    sid = s["address"].split("/")[1]
    path = claude_transcript(sid, s["pid"])
    recorded = path is not None and path.exists()
    topic = title_reader(sid).update(path, sid) if recorded else None
    name = topic or "Claude Code"
    titles = [name] + [ch + " " + name for ch in "✳⠂⠐◐◓◑◒"]
    if s["status"] == "idle":
        state = result(path, "Claude") if recorded else ("idle", "")
    else:
        state = (
            {"waiting": "question", "busy": "work", "shell": "work"}[s["status"]],
            "",
        )
    return row(s, "Claude", titles, *state)


# No exception messages from RPCs, files or transcripts go into the log.
def problem(issues, agent, exc):
    location = exc.__traceback__
    while location and location.tb_next:
        location = location.tb_next
    detail = str(exc) if isinstance(exc, PendingStart) else type(exc).__name__
    if location:
        detail += f" at {location.tb_frame.f_code.co_name}:{location.tb_lineno}"
    issues.append(f"{agent}: {detail}")


def unavailable(issues, s, agent, state="unavailable"):
    item = dict(Id=s["address"], Agent=agent, Titles=[], State=state, Turn="")
    if agent == "Codex":
        item["Thread"] = str(uuid.UUID(s["address"].split("/")[1]))
    elif not WINDOWS and "pid" in s:
        try:
            item["Pane"] = pane_id(s["pid"], s["generation"])
        except (OSError, ValueError) as exc:
            problem(issues, agent, exc)
    return item


# Keep polling instead of sleeping inside the scan while the start hook runs.
waiting = {}


def read_row(issues, agent, record, read, *args):
    key = record["address"]
    if record.get("unavailable"):
        return unavailable(issues, record, agent)
    try:
        item = read(record, *args)
    except PendingStart as exc:
        now = time.monotonic()
        if now - waiting.setdefault(key, now) < 5:
            return unavailable(issues, record, agent, "starting")
        problem(issues, agent, exc)
    except Exception as exc:
        problem(issues, agent, exc)
    else:
        waiting.pop(key, None)
        return item
    return unavailable(issues, record, agent)


async def freehand_rows(issues):
    records = await freehand_sessions(issues)
    return [read_row(issues, "FreeHand", s, freehand_row) for s in records]


async def claude_rows(issues):
    records = claude_sessions(issues)
    live = {s["address"] for s in records}
    for key in waiting.keys() - live:
        del waiting[key]
    return [read_row(issues, "Claude", s, claude_row) for s in records]


async def snapshot():
    issues = []

    async def scan(agent, read):
        try:
            return await asyncio.wait_for(read(issues), 5)
        except Exception as exc:
            problem(issues, agent, exc)
            return []

    scans = [scan("Codex", codex_rows), scan("Claude", claude_rows)]
    if not WINDOWS:
        scans.append(scan("FreeHand", freehand_rows))
    rows = [item for group in await asyncio.gather(*scans) for item in group]
    directories = set()
    for item in rows:
        if "cwd" not in item:
            continue
        cwd = item["cwd"]
        if not isinstance(cwd, str) or not Path(cwd).is_absolute():
            problem(issues, "Git", ValueError("Expected an absolute working directory"))
            del item["cwd"]
            continue
        directories.add(cwd)

    async def resolve(cwd):
        try:
            return cwd, await asyncio.to_thread(
                project_name, cwd, int(time.monotonic() // 30)
            )
        except Exception as exc:
            problem(issues, "Git", exc)
            return cwd, None

    projects = dict(await asyncio.gather(*(resolve(cwd) for cwd in directories)))
    for item in rows:
        if "cwd" in item:
            item["Project"] = projects[item.pop("cwd")]
    return dict(Sessions=rows, Issues=sorted(set(issues)))


async def run():
    # Exit with the reader; never leave a background WSL poller after closing the UI.
    if not WINDOWS:
        signal.signal(signal.SIGPIPE, signal.SIG_DFL)
    try:
        while True:
            rows = await asyncio.wait_for(snapshot(), 9)
            print(json.dumps(rows, ensure_ascii=True), flush=True)
            await asyncio.sleep(1)
    finally:
        await disconnect()


if __name__ == "__main__":
    asyncio.run(run())
