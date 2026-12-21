"""Run the public new-project workflow against both real offline verifiers."""
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

from jsonschema import ValidationError

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "runtime/python"))
import candidates
import development
import runner
import starter
import task_compare
from common import jcs, read, save, sha, validate
from core.registry import Registry


def rewrite(path, content):
    path.write_text(json.dumps(content, ensure_ascii=False), encoding="utf8")


class FirstUse(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve(strict=True)
        self.enterContext(patch.object(candidates, "STORE", self.root / "runs"))
        self.enterContext(patch.dict(os.environ, {"ADEAP_DECISION_MODE": "offline"}))
        self.manifest = self.create("decision")
        self.draft = self.manifest.parent / "agent.definition.json"

    def create(self, kind):
        args = json.dumps(dict(kind=kind, name="My first project"))
        return Path(development.command(self.root, "create", args)["entry"])

    def invoke(self, action, value=None):
        return development.command(self.manifest, action, value)

    def test_templates_and_identities(self):
        for kind in starter.DRAFTS:
            draft = read(self.create(kind))
            self.assertEqual(draft["agentType"], kind)
            validate(starter.SCHEMA, draft)
        group = self.create("group")
        self.assertTrue(candidates.prepare(group))
        self.assertNotEqual(read(self.create("decision"))["target"], read(self.manifest)["target"])
        self.assertRaises(ValueError, self.create, "../bad")
        src = read(self.draft)
        rewrite(self.draft, dict(src, agentId="urn:another"))
        self.assertRaises(ValueError, self.invoke, "prepare")

    def test_edit_run_switch_rollback_and_rescore(self):
        src = read(self.draft)
        for item, word in zip(src["parameters"]["choices"], ("布局", "鉴权")):
            item["criteria"] += "," + word
        rewrite(self.draft, src)
        tag = self.invoke("prepare")["id"]
        first = self.invoke("run", tag)
        folder = development.batch_path(self.manifest, first["id"])
        validate(starter.SCHEMA, read(folder / "evaluation/suite.json"))
        self.assertEqual(first["binding"]["provider"], "simulation")
        for arm, count in (("baseline", 8), ("candidate", 10)):
            row = first["results"][arm]
            self.assertTrue(row["agreed"])
            self.assertEqual(list(row["cases"].values()).count("pass"), count)
        self.assertEqual(self.invoke("deliveries", first["id"])["baseline"]["R04"]["actual"], "other")
        def change(action, target):
            self.invoke(action, json.dumps(dict(revision=self.invoke("list")["revision"], target=target)))
            return self.invoke("list")["current"]
        self.assertEqual(change("publish", tag), "v1")
        new = first["results"]["candidate"]["label"]
        self.assertEqual(change("switch", new), new)
        self.assertEqual(change("rollback", "v1"), "v1")
        old = self.invoke("cases")
        def replace(rows):
            self.invoke("save-cases", json.dumps(dict(old, source=json.dumps(rows))))
        case = dict(id="Mine", text="更换按钮", expected="backend")
        self.assertRaises(ValueError, replace, [case, case])
        replace([case])
        self.assertRaises(ValueError, replace, [case])
        other = self.invoke("run", tag)
        self.assertNotEqual(first["context"], other["context"])
        self.assertEqual(other["results"]["candidate"]["cases"], {"Mine": "fail"})
        self.assertEqual(self.invoke("rescore", first["id"])["results"], first["results"])
        next((folder / "candidate/work").rglob("response.json")).unlink()
        missing = self.invoke("rescore", first["id"])["results"]
        self.assertTrue(missing["baseline"]["agreed"])
        self.assertEqual(missing["candidate"]["state"], "insufficient_evidence")

    def test_labels_survive_replay_without_changing_comparability(self):
        view = self.invoke("list")
        self.assertEqual(view["projectName"], "My first project")
        self.assertEqual(self.invoke("cases")["choiceIds"], ["frontend", "backend", "other"])
        note = dict(baseline="v1", name="接单一", note="增加借阅")
        bad = json.dumps(dict(note, name="a" * 61))
        self.assertRaises(ValueError, self.invoke, "prepare-named", bad)
        edit = self.invoke("cases")
        edit["source"] = json.dumps([dict(id="Q", text="页面", expected="frontend")])
        self.invoke("save-cases", json.dumps(edit))
        first = self.invoke("prepare-named", json.dumps(note))["id"]
        second = self.invoke("prepare-named", json.dumps(dict(note, name="接单二")))["id"]
        report = self.invoke("run", first)
        self.assertEqual(report["context"], self.invoke("run", second)["context"])
        rewrite(self.draft, dict(read(self.draft), name="New title"))
        self.assertEqual(self.invoke("list")["projectName"], "New title")
        meta = self.invoke("rescore", report["id"])["presentation"]
        self.assertEqual(meta, dict(projectName="My first project", snapshotName="接单一", note="增加借阅"))
        self.assertEqual(self.invoke("list")["history"][-1]["presentation"], meta)

    def test_stale_draft_is_detected_before_any_execution(self):
        tag = self.invoke("prepare")["id"]
        original = read(self.draft)
        rewrite(self.draft, original)
        self.assertEqual(self.invoke("list")["candidates"][0]["changedSources"], [])
        original["parameters"]["choices"][0]["criteria"] = "price"
        rewrite(self.draft, original)
        self.assertEqual(self.invoke("list")["candidates"][0]["changedSources"], ["agent.definition.json"])
        with self.assertRaisesRegex(ValueError, "draft_changed"):
            self.invoke("run", tag)
        self.assertEqual(self.invoke("list")["history"], [])
        fresh = self.invoke("prepare")["id"]
        self.assertNotEqual(tag, fresh)
        self.assertEqual(self.invoke("list")["candidates"][0]["changedSources"], [])

    def test_new_domain_and_control(self):
        source = read(self.draft)
        source["parameters"].update(question="哪个组负责售后工单？", choices=[
            dict(id="returns", criteria="退款,退货"), dict(id="shipping", criteria="快递,物流"),
            dict(id="other", criteria="其他")])
        rewrite(self.draft, source)
        tag = self.invoke("prepare")["id"]
        cases = [dict(id="A1", text="我想退款", expected="returns"),
                 dict(id="A2", text="怎么查物流", expected="shipping"),
                 dict(id="A3", text="退货快递费由谁承担", expected="other")]
        for expected, count in (("returns", 3), ("shipping", 2)):
            cases[0]["expected"] = expected
            edit = self.invoke("cases")
            edit["source"] = json.dumps(cases)
            self.invoke("save-cases", json.dumps(edit))
            report = self.invoke("run", tag)
            rows = report["results"]
            self.assertTrue(self.invoke("list")["candidates"][0]["candidateOnly"])
            self.assertEqual(set(rows), {"candidate"})
            self.assertTrue(rows["candidate"]["agreed"])
            self.assertEqual(list(rows["candidate"]["cases"].values()).count("pass"), count)
            folder = development.batch_path(self.manifest, report["id"])
            self.assertFalse((folder/"baseline").exists())
            self.assertEqual(read(folder/"registration.json")["baselineExcluded"]["reason"], "choice_ids_differ")
            self.assertEqual(self.invoke("rescore", report["id"])["results"], rows)
            self.assertEqual(set(self.invoke("deliveries", report["id"])), {"candidate"})

        index = self.invoke("list")
        self.invoke("publish", json.dumps(dict(revision=index["revision"], target=tag)))
        self.assertEqual(self.invoke("list")["current"], "v1")
        source["parameters"]["choices"][:2] = reversed(source["parameters"]["choices"][:2])
        rewrite(self.draft, source)
        next_tag = self.invoke("prepare", rows["candidate"]["label"])["id"]
        self.assertFalse(self.invoke("list")["candidates"][0]["candidateOnly"])
        pair = self.invoke("run", next_tag)
        self.assertEqual(pair["results"]["baseline"]["snapshot"], rows["candidate"]["snapshot"])
        self.assertEqual(pair["context"], report["context"])
        self.assertEqual(self.invoke("rescore", report["id"])["results"], rows)

    def test_obsolete_answers_stop_before_dispatch(self):
        source = read(self.draft)
        source["parameters"]["choices"][0]["id"] = "fresh"
        rewrite(self.draft, source)
        tag = self.invoke("prepare")["id"]
        with patch.object(runner, "execute") as dispatch:
            self.assertRaisesRegex(ValueError, "incompatible_cases", self.invoke, "run", tag)
            dispatch.assert_not_called()

    def exercise_role(self, kind):
        origin = starter.ROLES / (kind + ".definition.json")
        agent = read(origin)
        registry = Registry()
        registry._source = jcs("fixture")
        if kind == "research":
            registry.tool(agent["tools"][0]["toolId"], "lookup", "read", lambda *_: ({"secondExpiry":30}, {}))
        output = read(starter.ROLES / (kind + ".output.json"))
        initial = {}
        if kind == "research":
            initial["research.public-source.json"] = read(starter.ROLES / "research.public-source.json")

        def answer(folder, body):
            msg = dict(role="assistant", content=json.dumps(output))
            response = dict(model="fixture", choices=[dict(message=msg)], usage=dict(prompt_tokens=2, completion_tokens=2))
            save(folder / "response.json", response)
            return response
        registry.provider("fixed", lambda _: answer)
        case = dict(id="trial", input=dict(situation="unknown"), initial=initial, artifacts=[],
                    assertions=[dict(pointer="/output/status", op="equals", expected=output["status"])])
        suite = dict(rendererId=starter.RID, templates=[dict(templateId="development", content="check")],
                     model=dict(provider="fixed", endpoint="", alias="fixture", version="1",
                                modelId=agent["model"]["modelId"], parameters=dict(temperature=0, maxOutputTokens=512)),
                     budget=dict(modelRequests=3, inputTokens=50000, outputTokens=4096, toolCalls=2, elapsedMs=90000),
                     cases=[case])
        path = self.root / "trial"
        save(self.root / "suite.json", suite)
        lock = runner.prepare(origin.parent, origin, self.root / "suite.json", path, registry)
        _, seal = runner.execute(path, lock, registry)
        self.assertEqual(task_compare.compare(path, lock, seal)["verdict"], "pass")
        return path

    def test_output_resolution_does_not_enable_external_schema_loading(self):
        from core.planning import resolve_output
        from core.registry import safe_schema
        schema = read(starter.SCHEMA / "protocol.schema.json")
        for candidate in ({"$ref": "https://example.invalid/output"},
                          {"$ref": "urn:adeap:schema:0.7#/$defs/ResearchReportOutput"},
                          {"items": {"$ref": "file:///outside"}},
                          {"$ref": "urn:adeap:schema:0.7#/$defs/DecisionOutput", "x": True}):
            with self.assertRaisesRegex(ValueError, "external schema reference"):
                safe_schema(resolve_output(schema, "decision", candidate))

    def test_official_research(self):
        self.exercise_role("research")

    def test_calendar_mismatch_with_recomputed_hashes(self):
        path = self.exercise_role("decision")
        lock, seal = read(path / "lock.json"), read(path / "seal.json")
        frozen = path / "frozen"
        snap = frozen / lock["target"]["uri"]
        obj = dict(read(snap), createdAt="2026-02-30T01:00:00Z")
        self.assertRaises(ValidationError, validate, starter.SCHEMA, obj)
        rewrite(snap, obj)
        lock["target"]["digest"] = jcs(obj)
        link = lock["plans"][0]["plan"]
        plan_file = frozen / link["uri"]
        plan = read(plan_file)
        plan["targetSnapshot"] = plan["members"][0]["snapshot"] = lock["target"]
        rewrite(plan_file, plan)
        link["digest"] = jcs(plan)
        rewrite(path / "lock.json", dict(lock, files=runner.inventory(frozen)))
        digest = sha(path / "lock.json")
        rewrite(path / "seal.json", dict(seal, lock=digest))
        self.assertEqual(task_compare.compare(path, digest, sha(path / "seal.json"))["verdict"], "insufficient_evidence")


if __name__ == "__main__":
    unittest.main()
