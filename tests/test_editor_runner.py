"""Offline tests for the editor / portable runner boundary. No server, model or Unity required."""

import json
import os
import shutil
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "runtime/python"))
import candidates
import development
import development_runner
from common import read, save
import task_compare
from core.registry import Registry


def exchange(folder, body):
    messages = body["messages"]
    order = json.loads(messages[1]["content"])["input"]
    tools = [json.loads(m["content"]) for m in messages if m["role"] == "tool"]
    if not tools and body.get("tools"):
        name, args = "lookup_stock", dict(sku=order["sku"])
    elif len(tools) == 1:
        available = tools[0]["available"] >= order["quantity"]
        name, args = (
            "record_order",
            dict(
                orderId=order["orderId"],
                action="ship" if available else "backorder",
                code="ready" if available else "waiting",
            ),
        )
    else:
        name = None
    if name:
        msg = dict(
            role="assistant",
            tool_calls=[dict(id=name, type="function", function=dict(name=name, arguments=json.dumps(args)))],
        )
    else:
        msg = dict(role="assistant", content=json.dumps(dict(status="recorded" if tools else "approved")))
    response = dict(
        model=body["model"], usage=dict(prompt_tokens=16, completion_tokens=8), choices=[dict(message=msg)]
    )
    save(folder / "response.json", response)
    return response


class EditorRunner(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.package = self.root / "renamed orders"
        shutil.copytree(ROOT / "examples/fulfillment", self.package)
        self.entry = self.package / "agent.manifest.json"
        self.source = self.package / "clerk/agent.definition.json"
        self.enterContext(patch.object(candidates, "STORE", self.root / "store"))
        self.enterContext(patch.object(development_runner, "check_model"))
        self.enterContext(patch("core.registry.local_provider", return_value=lambda *args: exchange(*args)))

    def command(self, action, value=None):
        return development.command(self.entry, action, value)

    def test_source_to_history_publish_and_rollback(self):
        self.assertEqual(self.command("list")["suite"]["resources"], [])
        # An opened package is data, even when it contains files named like host plugins.
        (self.package / "tools.py").write_text("raise RuntimeError('untrusted')", encoding="utf8")
        doc = read(self.source)
        doc["responsibilities"][0]["description"] += " EDITED"
        self.source.write_text(json.dumps(doc), encoding="utf8")
        tag = self.command("prepare", "v1")["id"]
        self.assertIn("EDITED", str(self.command("inspect", tag)["candidate"]))
        self.source.unlink()
        self.assertTrue(self.command("list")["candidates"][0]["changedSources"])
        with self.assertRaisesRegex(ValueError, "draft_changed"):
            self.command("run", tag)
        first, second = self.command("run-snapshot", tag), self.command("run-snapshot", tag)
        self.assertNotEqual(first["id"], second["id"])
        self.assertEqual(first["context"], second["context"])
        self.assertEqual(first["results"]["candidate"]["actual"], second["results"]["candidate"]["actual"])
        self.assertEqual(first["results"]["candidate"]["cases"], {"R101": "pass", "R102": "pass"})
        index = self.command("list")
        self.assertEqual(len(index["history"]), 2)
        self.assertIn(
            "EDITED",
            str(
                read(
                    Path(index["root"])
                    / "batches"
                    / first["id"]
                    / "candidate/work/case-0/step-0/m01/request.json"
                )
            ),
        )
        label = index["candidates"][0]["candidate"]
        for action, target in [("publish", tag), ("switch", label), ("rollback", "v1")]:
            index = self.command(action, json.dumps(dict(target=target, revision=index["revision"])))
            if action == "switch":
                self.assertEqual(index["current"], label)
            with patch.object(Registry, "install", side_effect=AssertionError("plugin during offline score")):
                self.assertEqual(self.command("rescore", first["id"]), first)
        self.assertEqual(index["current"], "v1")
        batch = development.batch_path(self.entry, first["id"])
        self.assertEqual(first["results"]["candidate"]["state"], "dual")
        self.assertTrue(first["results"]["candidate"]["rawVerified"])
        self.assertEqual(
            [row["rawChecks"][0]["keys"] for row in first["results"]["candidate"]["details"]],
            [["R101", "R101"], ["R102", "R102"]],
        )
        original = (batch / "report.json").read_bytes()
        actual = task_compare.csharp

        def altered(dest, digest, seal):
            report = actual(dest, digest, seal)
            if dest.name == "candidate":
                report["cases"][0]["assertions"][0] = False
            return report

        with patch.object(task_compare, "csharp", side_effect=altered):
            mismatch = self.command("rescore", first["id"])["results"]
            self.assertEqual(mismatch["candidate"]["state"], "disagreement")
            self.assertFalse(mismatch["candidate"]["agreed"])
            self.assertEqual(set(mismatch["candidate"]["cases"].values()), {"unknown"})
            self.assertTrue(mismatch["baseline"]["agreed"])
            cached = next(item for item in self.command("list")["history"] if item["id"] == first["id"])
            self.assertEqual(cached["results"], mismatch)
        self.assertEqual((batch / "report.json").read_bytes(), original)
        (batch / "candidate/work/case-0/step-0/m01/tool.json").unlink()
        result = self.command("rescore", first["id"])["results"]
        self.assertTrue(result["baseline"]["agreed"])
        self.assertFalse(result["candidate"]["agreed"])
        self.assertEqual(result["candidate"]["state"], "insufficient_evidence")
        self.assertEqual(set(result["candidate"]["cases"].values()), {"unknown"})

    def test_runtime_binding_is_registered_and_keeps_history_separate(self):
        tag = self.command("prepare", "v1")["id"]
        registration = development_runner.register(self.entry, tag, self.root / "default")[1]
        with patch.dict(os.environ, ADEAP_MODEL_ENDPOINT="http://127.0.0.1:1234/v1/chat/completions",
                        ADEAP_MODEL_ALIAS="test-model", ADEAP_MODEL_VERSION="build-2"):
            batch = self.command("run", tag)
        self.assertNotEqual(batch["context"], registration["context"])
        for arm in ("baseline", "candidate"):
            run = development.batch_path(self.entry, batch["id"]) / arm
            self.assertEqual(read(run / "frozen/suite.json")["model"], batch["binding"])
            self.assertEqual(read(run / "work/case-0/step-0/m01/request.json")["model"], "test-model")
            self.assertTrue(batch["results"][arm]["rawVerified"])
        with patch.object(Registry, "install", side_effect=AssertionError("replay loaded a plugin")):
            view = self.command("deliveries", batch["id"])
            self.assertEqual(view["candidate"]["R101"]["artifacts"]["dispatch.json"]["action"], "ship")
            (run / "work/case-0/step-1/delivery.json").unlink()
            changed = self.command("deliveries", batch["id"])
            self.assertEqual(changed["candidate"], {"state": "insufficient_evidence"})
            self.assertEqual(view["baseline"], changed["baseline"])

    def test_invalid_runtime_binding_never_reaches_a_provider(self):
        tag = self.command("prepare", "v1")["id"]
        for url in ("https://example.org/v1/chat/completions", "http://x@127.0.0.1:10/v1/chat/completions",
                    "http://127.0.0.1:80/v1/chat/completions?token=example", "file:///demo"):
            with patch.dict(os.environ, ADEAP_MODEL_ENDPOINT=url):
                with self.assertRaisesRegex(ValueError, "invalid_model_binding"):
                    self.command("run", tag)
        development_runner.check_model.assert_not_called()

    def test_delivery_teams_accept_a_brief_and_replay_actual_outputs(self):
        def draft(folder, body):
            name = body.get("tools", [{}])[0].get("function", {}).get("name")
            data = json.loads(body["messages"][1]["content"])
            self.assertEqual(data["input"]["brief"], "custom user task")
            if name:
                args = dict(featureId=data["input"]["featureId"], content="proposal", verification="measure")
                msg = dict(role="assistant", tool_calls=[
                    dict(id=name, type="function", function=dict(name=name, arguments=json.dumps(args)))])
            else:
                status = "approved" if "artifacts" in data else "recorded"
                msg = dict(role="assistant", content=json.dumps(dict(status=status)))
            response = dict(model=body["model"], usage=dict(prompt_tokens=20, completion_tokens=10),
                            choices=[dict(message=msg)])
            save(folder / "response.json", response)
            return response

        for group, count in (("full-stack", 5), ("unity-studio", 6)):
            self.entry = ROOT / "examples" / group / "agent.manifest.json"
            tag = self.command("prepare", "v1")["id"]
            with patch.dict(os.environ, ADEAP_TASK_BRIEF="custom user task"), patch(
                    "core.registry.local_provider", return_value=draft):
                result = self.command("run", tag)
            self.assertEqual(self.command("rescore", result["id"]), result)
            for arm in result["results"].values():
                self.assertEqual(arm["state"], "dual")
                self.assertEqual(list(arm["cases"].values()), ["pass"])
                self.assertEqual(arm["toolCalls"], count)
                self.assertEqual(arm["modelRequests"], 2 * count + 1)

    def test_trusted_registry_and_suite_drift(self):
        copy = self.root / "profile.json"
        suite = self.root / "suite.json"
        profiles = read(candidates.PROFILES)
        config = profiles["urn:fulfillment:team"]
        shutil.copyfile(ROOT / config["suite"], suite)
        config["suite"] = str(suite)
        save(copy, profiles)
        with patch.object(candidates, "PROFILES", copy):
            tag = self.command("prepare")["id"]
            first = self.command("run", tag)
            change = read(suite)
            change["budget"]["elapsedMs"] += 1
            suite.write_text(json.dumps(change), encoding="utf8")
            with self.assertRaisesRegex(ValueError, "stale_candidate"):
                self.command("run", tag)
            second = self.command("run", self.command("prepare")["id"])
            self.assertNotEqual(first["context"], second["context"])
            self.assertEqual(self.command("rescore", first["id"]), first)

    def test_unregistered_identity_and_changed_rights(self):
        draft = read(self.source)
        draft["tools"][0]["access"] = "write"
        self.source.write_text(json.dumps(draft), encoding="utf8")
        with self.assertRaisesRegex(ValueError, "tool_permission"):
            self.command("prepare")
        manifest = read(self.entry)
        manifest["target"]["id"] = "urn:other:group"
        self.entry.write_text(json.dumps(manifest), encoding="utf8")
        with self.assertRaisesRegex(ValueError, "unsupported_package"):
            self.command("list")

    def test_locked_log_after_test_does_not_erase_observation(self):
        from adapters.unity.tools import scratch

        with patch("adapters.unity.tools.TemporaryDirectory") as tmp, patch("adapters.unity.tools.time.sleep"):
            tmp.return_value.cleanup.side_effect = [PermissionError("log is in use"), None]
            with scratch():
                pass
            self.assertEqual(tmp.return_value.cleanup.call_count, 2)

    def test_unity_group_binds_actual_development_team(self):
        self.entry = ROOT / "docs/spec/examples/core/agents/unity-team/agent.manifest.json"
        info = self.command("list")
        self.assertEqual(info["suite"]["resources"], ["ADEAP_UNITY_EDITOR"])
        tag = self.command("prepare", "v2")["id"]
        with patch.dict(os.environ, ADEAP_UNITY_EDITOR=str(ROOT / "README.md")):
            development_runner.register(self.entry, tag, self.root / "trial")
        for arm in ("baseline", "candidate"):
            folder = self.root / "trial" / arm
            plan = read(folder / "frozen/case-0.plan.json")
            self.assertEqual({m["memberId"] for m in plan["members"]}, {"developer", "lead", "tester"})
            self.assertEqual(read(folder / "lock.json")["plans"][0]["batches"], [["developer"], ["tester"]])
            self.assertEqual(plan["requiredChecks"], ["compile"])


if __name__ == "__main__":
    unittest.main()
