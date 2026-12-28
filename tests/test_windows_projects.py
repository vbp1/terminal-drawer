"""Windows reader and project metadata without live agent processes."""

import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import AsyncMock, patch
import uuid

from src import sessions as reader


class Projects(unittest.TestCase):
    def test_primary_checkout_from_nested_worktree(self):
        with TemporaryDirectory() as temp:
            root = Path(temp) / "project with spaces"
            root.mkdir()
            other = Path(temp) / "feature"

            def git(*args):
                subprocess.run(
                    ["git", "-C", root, *args], capture_output=True, check=True
                )

            git("init", "-q")
            git(
                "-c",
                "user.name=Testing",
                "-c",
                "user.email=test@example.org",
                "-c",
                "commit.gpgSign=false",
                "commit",
                "--allow-empty",
                "-m",
                "fixture",
            )
            git("worktree", "add", "--detach", other)
            for directory in [root, other]:
                child = directory / "nested"
                child.mkdir()
                self.assertEqual(reader.project_name(str(child), 1), root.name)
            self.assertIsNone(reader.project_name(temp, 1))
            with self.assertRaises(subprocess.CalledProcessError):
                reader.project_name(str(root / "missing"), 1)


class NativeWindows(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.root = Path(self.enterContext(TemporaryDirectory()))
        self.sid = str(uuid.uuid4())
        registry = self.root / ".claude/sessions"
        registry.mkdir(parents=True)
        self.record = registry / "123.json"
        self.transcript = self.root / ".claude/projects/example" / (self.sid + ".jsonl")
        self.transcript.parent.mkdir(parents=True)
        self.enterContext(
            patch.multiple(
                reader,
                HOME=self.root,
                WINDOWS=True,
                HOST="windows",
                CLAUDE=registry,
                windows_generation=lambda pid: "456",
                waiting={},
                codex_rows=AsyncMock(return_value=[]),
            )
        )
        self.project = self.enterContext(
            patch.object(reader, "project_name", return_value="example")
        )
        self.register("idle")

    def register(self, status, started="456"):
        self.record.write_text(
            json.dumps(
                dict(
                    pid=123,
                    procStart=started,
                    sessionId=self.sid,
                    cwd=str(self.root),
                    status=status,
                    messagingSocketPath="test",
                )
            )
        )

    async def test_before_first_turn_then_title_and_reply(self):
        for status, expected in [
            ("idle", "idle"),
            ("waiting", "question"),
            ("busy", "work"),
        ]:
            self.register(status)
            report = await reader.snapshot()
            self.assertEqual(report["Issues"], [])
            (item,) = report["Sessions"]
            self.assertEqual(item["Id"], "claude@windows/" + self.sid)
            self.assertEqual(item["State"], expected)
            self.assertIn("✳ Claude Code", item["Titles"])
            self.assertEqual(item["Project"], "example")
            self.assertNotIn("cwd", item)
            self.assertIsNone(item["Pane"])
        self.register("idle")
        self.transcript.write_text(
            "".join(
                json.dumps(event) + "\n"
                for event in [
                    dict(type="custom-title", customTitle="Test", sessionId=self.sid),
                    dict(
                        type="assistant",
                        uuid="answer",
                        message=dict(stop_reason="end_turn"),
                    ),
                ]
            )
        )
        report = await reader.snapshot()
        (item,) = report["Sessions"]
        self.assertEqual((item["State"], item["Turn"]), ("done", "answer"))
        self.assertIn("✳ Test", item["Titles"])
        self.register("idle", "different")
        self.assertEqual((await reader.snapshot())["Sessions"], [])

    async def test_ambiguous_transcript(self):
        self.transcript.touch()
        duplicate = self.transcript.parent.parent / "other" / self.transcript.name
        duplicate.parent.mkdir()
        duplicate.touch()
        report = await reader.snapshot()
        self.assertEqual(report["Sessions"][0]["State"], "unavailable")
        self.assertTrue(report["Issues"][0].startswith("Claude:"))

    async def test_git_failure_preserves_agent_status(self):
        self.project.side_effect = OSError("private path")
        self.register("waiting")
        report = await reader.snapshot()
        (item,) = report["Sessions"]
        self.assertEqual(item["State"], "question")
        self.assertIsNone(item["Project"])
        self.assertTrue(report["Issues"][0].startswith("Git:"))
        self.assertNotIn("private path", repr(report))

    async def test_native_codex_waiting_and_unnamed(self):
        client = reader.Codex()
        client.call = AsyncMock(return_value={"data": [self.sid]})
        client.read = AsyncMock(
            return_value=dict(
                cwd=str(self.root),
                source="cli",
                canAcceptDirectInput=True,
                status=dict(type="active", activeFlags=["waitingOnApproval"]),
            )
        )
        (record,) = await client.sessions([])
        item = reader.codex_row(record, None)
        self.assertEqual(item["Id"], "codex@windows/" + self.sid)
        self.assertEqual(item["State"], "approval")
        self.assertEqual(item["Thread"], self.sid)
        self.assertEqual(item["Titles"], [])
