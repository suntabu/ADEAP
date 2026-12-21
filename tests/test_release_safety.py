"""Run after building the trusted local solution. No provider, adapter or package code runs."""
import json
import os
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1] / "runtime/python"
sys.path.insert(0, str(HERE))
import compare
from common import child_environment, save, sha
from adapters.unity.resources import check_profile
from freeze import freeze
from view import view


class ReleaseSafety(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.run_dir = Path(tmp.name).resolve()
        self.frozen = self.run_dir / "frozen"
        save(self.frozen / "test.json", {"assertions": [{"eventId": "event"}]})
        (self.frozen / "replay.py").write_bytes(b"raise Exception('do not run')")
        (self.frozen / "Replay.dll").write_bytes(b"never run")
        self.lock = {"config": "test.json", "plans": {"allow": {}},
                     "files": {p.name: sha(p) for p in self.frozen.iterdir()}}
        self.register()

    def register(self):
        path = self.run_dir / "lock.json"
        path.unlink(missing_ok=True)
        save(path, self.lock)
        self.digest = sha(path)

    def test_local_default(self):
        cmds = compare.commands(self.run_dir, self.digest)
        self.assertEqual(cmds["python"][-1], HERE / "adapters/unity/replay.py")
        self.assertIn("-I", cmds["python"])
        self.assertTrue(cmds["csharp"][-1].is_relative_to(HERE))
        self.assertEqual(compare.commands(self.run_dir, self.digest, trust_frozen_code=True)["python"][-1],
                         self.frozen / "replay.py")

    def test_extra_unregistered_code(self):
        (self.frozen / "extra.py").touch()
        with self.assertRaises(ValueError):
            compare.commands(self.run_dir, self.digest, trust_frozen_code=True)

    def test_reject_tampering(self):
        with self.assertRaises(ValueError):
            compare.commands(self.run_dir, "wrong")
        (self.frozen / "replay.py").write_bytes(b"changed")
        with self.assertRaises(ValueError):
            compare.commands(self.run_dir, self.digest)

    def test_outside_package(self):
        self.lock["files"]["../other"] = "test"
        self.register()
        with self.assertRaises(ValueError):
            compare.commands(self.run_dir, self.digest)
        with self.assertRaises(ValueError):
            check_profile(self.run_dir, {"project": "../other"})

    def test_config_cannot_choose_an_executable(self):
        fixture = json.loads((HERE / "independent.json").read_bytes())
        for binding in ("untrusted.exe", "env:ADEAP_MODEL_SERVER"):
            fixture["host"]["checker"]["editor"] = binding
            config = self.run_dir / "invalid.json"
            config.write_text(json.dumps(fixture))
            with self.assertRaisesRegex(ValueError, "ADEAP_UNITY_EDITOR"):
                freeze(config, self.run_dir / "output")
            self.assertFalse((self.run_dir / "output").exists())

    def test_credential_isolation(self):
        with patch.dict(os.environ, {"ADEAP_GLM_API_KEY": "example", "OTHER_TOKEN": "example"}):
            self.assertFalse({"ADEAP_GLM_API_KEY", "OTHER_TOKEN"} & child_environment().keys())

    def test_no_free_text_in_exports(self):
        path = self.run_dir / "outcomes.json"
        save(path, {"events": {"private": {"status": "reply", "message": "private"}},
                    "usage": {"modelRequests": 1, "inputTokens": "private"}})
        report = view(path)
        self.assertFalse(report["verified"])
        self.assertNotIn("private", json.dumps(report))
        self.assertEqual(report["eventCounts"]["reply"], 1)
        export = compare.summary({"python": {"private": {"private": "pass", "toolCalls": 2}}})
        self.assertEqual(export, [{"pass": 1, "fail": 0, "toolCalls": 2}])


if __name__ == "__main__":
    unittest.main()
