"""Regression tests for the WSL reader. No live agent calls."""

import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import AsyncMock, patch
import uuid

from src import sessions as reader


class Recovery(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.registry = root / ".claude/sessions"
        self.registry.mkdir(parents=True)
        self.journal = root / ".claude/state/session-journal/events.jsonl"
        self.journal.parent.mkdir(parents=True)
        self.journal.write_text("")
        self.codex = AsyncMock(return_value=[])
        self.enterContext(
            patch.multiple(
                reader,
                HOME=root,
                CLAUDE=self.registry,
                waiting={},
                codex_rows=self.codex,
                freehand_sessions=AsyncMock(return_value=[]),
            )
        )
        self.enterContext(patch.object(reader, "pane_id", return_value="pane"))
        self.pid = os.getpid()
        self.sid = str(uuid.uuid4())
        self.record = dict(
            pid=self.pid,
            procStart=reader.generation(self.pid),
            sessionId=self.sid,
            messagingSocketPath="sample",
            cwd="/",
            status="busy",
        )
        (self.registry / "new.json").write_text(json.dumps(self.record))
        self.path = root / ".claude/projects/test" / (self.sid + ".jsonl")

    def register(self, path):
        self.journal.write_text(
            json.dumps(
                dict(
                    ev="start",
                    session_id=self.sid,
                    pid=self.pid,
                    transcript_path=str(path),
                )
            )
            + "\n"
        )

    async def scan(self, state, count):
        report = await reader.snapshot()
        self.assertEqual(len(report["Issues"]), count, report["Issues"])
        self.assertEqual(
            [(r["State"], r["Pane"]) for r in report["Sessions"]], [(state, "pane")]
        )
        return report["Issues"]

    async def test_skip_claude_sdk_without_registration(self):
        self.register(self.path)
        sdk = dict(self.record, sessionId=str(uuid.uuid4()), entrypoint="sdk-cli")
        (self.registry / "sdk.json").write_text(json.dumps(sdk))
        await self.scan("work", 0)
        self.assertFalse(reader.waiting)

    async def test_delayed_registration(self):
        await self.scan("starting", 0)
        reader.waiting["claude@wsl/" + self.sid] -= 6
        issues = await self.scan("unavailable", 1)
        self.assertIn("нет пути к сессии", issues[0])
        self.register(self.path)
        await self.scan("work", 0)
        self.assertFalse(reader.waiting)

    async def test_malformed_neighbor_and_failed_provider(self):
        self.register(self.path)
        other = self.registry / "other.json"
        other.write_text("{")
        self.codex.side_effect = OSError("private test data")
        issues = await self.scan("work", 2)
        self.assertNotIn("private test data", str(issues))
        other.unlink()
        self.codex.side_effect = None
        await self.scan("work", 0)

    async def test_wrong_path_rejected_without_grace(self):
        self.register(self.path.with_name("other.jsonl"))
        await self.scan("unavailable", 1)

    async def test_missing_session_removed_during_grace(self):
        await self.scan("starting", 0)
        (self.registry / "new.json").unlink()
        self.assertEqual(await reader.snapshot(), dict(Sessions=[], Issues=[]))
        self.assertFalse(reader.waiting)

    async def test_skip_subagent_with_removed_worktree(self):
        client = reader.Codex()
        client.call = AsyncMock(return_value=dict(data=[str(uuid.uuid4()), self.sid]))
        client.read = AsyncMock(
            side_effect=[
                dict(
                    source={"subAgent": "review"},
                    cwd="/removed",
                    status=dict(type="idle"),
                ),
                dict(source="vscode", cwd="/", status=dict(type="active")),
            ]
        )
        issues = []
        records = await client.sessions(issues)
        self.assertEqual(issues, [])
        self.assertEqual([r["address"] for r in records], ["codex@wsl/" + self.sid])

    async def test_polling_refreshes_active_and_forgets_unloaded_threads(self):
        client = reader.Codex()
        hidden = str(uuid.uuid4())
        client.call = AsyncMock(return_value=dict(data=[hidden, self.sid]))
        idle = dict(source="cli", cwd="/", status=dict(type="idle"))
        active = dict(source="cli", cwd="/", status=dict(type="active"))
        client.read = AsyncMock(
            side_effect=[dict(source={"subAgent": "review"}), idle, active, idle, idle]
        )
        issues = []
        with patch.object(reader, "time") as clock:
            for now, state, reads in [
                (0, "idle", 2),
                (1, "idle", 2),
                (5, "active", 3),
                (6, "idle", 4),
            ]:
                clock.monotonic.return_value = now
                (row,) = await client.sessions(issues)
                self.assertEqual(row["status"], state)
                self.assertEqual(client.read.await_count, reads)
            client.call.return_value = dict(data=[])
            self.assertEqual(await client.sessions(issues), [])
            client.call.return_value = dict(data=[hidden])
            (row,) = await client.sessions(issues)
            self.assertEqual(row["address"], "codex@wsl/" + hidden)
        self.assertEqual(issues, [])

    async def test_bad_thread_keeps_siblings(self):
        client = reader.Codex()
        client.call = AsyncMock(return_value=dict(data=[self.sid, str(uuid.uuid4())]))
        client.read = AsyncMock(
            side_effect=[
                ValueError("invalid"),
                dict(source="cli", cwd="/", status=dict(type="active")),
            ]
        )
        issues = []
        bad, good = await client.sessions(issues)
        self.assertEqual(len(issues), 1)
        self.assertEqual(
            reader.read_row(issues, "Codex", bad, reader.codex_row, None)["Thread"],
            self.sid,
        )
        self.assertEqual(
            reader.read_row(issues, "Codex", good, reader.codex_row, None)["State"],
            "work",
        )
