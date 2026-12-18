"""Read-only WSL bridge. Send titles and status tokens, never conversation bodies."""

import asyncio
from contextlib import closing
from functools import lru_cache
import json
from pathlib import Path
import re
import sqlite3
import os
import socket
import stat
import struct
import uuid
import signal
from websockets.asyncio.client import unix_connect

HOME = Path.home()
CODEX_SOCKET = HOME / ".codex/app-server-control/app-server-control.sock"
CLAUDE = HOME / ".claude/sessions"


def generation(pid):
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


def claude_sessions():
    records = []
    for path in sorted(CLAUDE.glob("*.json")):
        try:
            value = json.loads(path.read_text())
        except (OSError, ValueError) as exc:
            raise ValueError(f"cannot read session record {path}: {exc}") from exc
        pid = value.get("pid")
        live = generation(pid)
        if live is None or live != str(value.get("procStart")):
            continue
        identifier = value["sessionId"]
        key = f"claude@wsl/{identifier}"
        if str(uuid.UUID(identifier)) != identifier:
            raise ValueError("Invalid Claude session ID")
        if not isinstance(value.get("messagingSocketPath"), str):
            raise ValueError(f"live Claude session has no messaging socket: {path}")
        records.append(
            {
                "address": key,
                "name": value.get("name"),
                "cwd": value["cwd"],
                "status": value.get("status"),
                "pid": pid,
                "generation": live,
                "socket": value["messagingSocketPath"],
            }
        )
    return records


class RpcError(Exception):
    pass


class Codex:
    async def __aenter__(self):
        self.ws = await unix_connect(
            str(CODEX_SOCKET), open_timeout=5, max_size=8_388_608
        )
        self.counter = 0
        try:
            await self.call(
                "initialize",
                {"clientInfo": {"name": "terminal-drawer", "version": "1"}},
            )
            await self.ws.send(json.dumps({"method": "initialized"}))
        except BaseException:
            await self.ws.close()
            raise
        return self

    async def __aexit__(self, *_):
        await self.ws.close()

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

    async def sessions(self):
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
        for identifier in identifiers:
            value = await self.read(identifier)
            if value.get("canAcceptDirectInput") is True:
                records.append(
                    {
                        "address": f"codex@wsl/{identifier}",
                        "name": value.get("name"),
                        "cwd": value["cwd"],
                        "status": value["status"]["type"],
                        "activeFlags": value["status"].get("activeFlags"),
                    }
                )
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


async def freehand_sessions():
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
        *(describe(p) for p in sorted(root.glob("*.sock")))
    ):
        if item:
            key = item["address"]
            if key not in records or priority(item) > priority(records[key]):
                records[key] = item
    return list(records.values())


def row(session, agent, titles, state, turn=""):
    return dict(
        Id=session["address"], Agent=agent, Titles=titles, State=state, Turn=str(turn)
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


async def codex_rows():
    if not CODEX_SOCKET.exists():
        return []
    async with Codex() as client:
        sessions = await client.sessions()
    rows = []
    db = HOME / ".codex/thread_history_1.sqlite"
    with closing(
        sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=1)
    ) as conn:
        for s in sessions:
            if not s.get("name"):
                continue
            title = s["name"] + " | " + Path(s["cwd"]).name
            titles = [title] + [f"{ch} {title}" for ch in "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"]
            rows.append(row(s, "Codex", titles, *codex_state(s, conn)))
    return rows


@lru_cache(maxsize=64)
def last_result(path, agent, revision):
    # Scan backwards so even long-running sessions only require a small tail read.
    with path.open("rb") as stream:
        end = revision[0]
        tail = b""
        while end:
            start = max(0, end - 16384)
            stream.seek(start)
            parts = (stream.read(end - start) + tail).split(b"\n")
            end = start
            tail = parts.pop(0) if start else b""
            for line in reversed(parts):
                if not line:
                    continue
                e = json.loads(line)
                if agent == "FreeHand":
                    kind = e["kind"]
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
                        return "error", e["uuid"]
                    if e["message"].get("stop_reason") == "end_turn":
                        return "done", e["uuid"]
                    return "idle", ""
    return "idle", ""


def result(path, agent):
    stat = path.stat()
    return last_result(path, agent, (stat.st_size, stat.st_mtime_ns))


def freehand_row(s):
    name = re.sub(r"[\x80-\x9f]", "", " ".join(s["name"].split()))
    if len(name) > 80:  # FreeHand session.clip_title
        name = name[:79]
        if name.rfind(" ") > 40:
            name = name[: name.rfind(" ")]
        name = name.rstrip(" ,;:-") + "…"
    directory = HOME / ".freehand/sessions" / s["address"].split("/")[1]
    state = (
        ("work", "")
        if s["status"] != "idle"
        else result(directory / "log/journal.jsonl", "FreeHand")
    )
    return row(s, "FreeHand", ["𝓯 " + name, "𝓯 ? " + name], *state)


@lru_cache(maxsize=32)
def claude_path(sid, pid, revision):
    with (HOME / ".claude/state/session-journal/events.jsonl").open() as f:
        starts = [
            e
            for e in map(json.loads, f)
            if e["ev"] == "start" and e["session_id"] == sid and e["pid"] == pid
        ]
    if not starts or not starts[-1].get("transcript_path"):
        raise ValueError("Claude Code: нет пути к сессии в журнале запуска")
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


def claude_row(s):
    sid = s["address"].split("/")[1]
    stamp = (HOME / ".claude/state/session-journal/events.jsonl").stat().st_mtime_ns
    path = claude_path(sid, s["pid"], stamp)
    topic = title_reader(sid).update(path, sid) if path.exists() else None
    name = topic or "Claude Code"
    titles = [name] + [ch + " " + name for ch in "✳⠂⠐◐◓◑◒"]
    if s["status"] == "idle":
        state = result(path, "Claude") if path.exists() else ("idle", "")
    else:
        state = (
            {"waiting": "question", "busy": "work", "shell": "work"}[s["status"]],
            "",
        )
    return row(s, "Claude", titles, *state)


async def snapshot():
    codex, freehand = await asyncio.gather(codex_rows(), freehand_sessions())
    rows = codex + [freehand_row(s) for s in freehand if s["name"]]
    rows.extend(claude_row(s) for s in claude_sessions())
    return rows


async def run():
    # Exit with the reader; never leave a background WSL poller after closing the UI.
    signal.signal(signal.SIGPIPE, signal.SIG_DFL)
    while True:
        rows = await asyncio.wait_for(snapshot(), 6)
        print(json.dumps(rows, ensure_ascii=True), flush=True)
        await asyncio.sleep(1)


if __name__ == "__main__":
    asyncio.run(run())
