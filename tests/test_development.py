"""Source-to-run controls. Fake file bindings only, no model, Unity, or provider credentials."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"runtime/python"))
import candidates
import development
import publication
from common import follow, read, ref, sha
from core.model import system_text
from freeze import freeze
from jsonschema import ValidationError


def replace(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf8")


class Development(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.temp = Path(work.name).resolve()
        self.root = self.temp/"core"
        for name in ["agents", "evaluation"]:
            shutil.copytree(candidates.CORE/name, self.root/name)
        spec = read(candidates.PROFILE)["spec"]
        shutil.copyfile(candidates.CORE/spec, self.root/spec)
        self.group = self.root/"agents/unity-team"
        self.entry = self.group/"agent.manifest.json"
        self.source = self.group/"agent.definition.json"
        self.developer = self.root/"agents/developer/agent.definition.json"
        self.store = patch.object(candidates, "STORE", self.temp/"editor")
        self.store.start()
        self.addCleanup(self.store.stop)
        placeholder = self.temp/"placeholder"
        placeholder.write_bytes(b"not executable")
        self.binding = patch.dict(os.environ, {name:str(placeholder) for name in
            ("ADEAP_MODEL_SERVER","ADEAP_MODEL_WEIGHTS","ADEAP_UNITY_EDITOR")})
        self.binding.start()
        self.addCleanup(self.binding.stop)

    def test_draft_drives_bound_request_job_and_policy_without_publication(self):
        old = {p:sha(p) for p in self.group.glob("*.json") if p != self.source}
        source = read(self.developer)
        marker = "development test marker"
        source["responsibilities"][0]["description"] = marker
        replace(self.developer, source)
        team = read(self.source)
        team["policy"]["execution"]["maxReworkRounds"] = 0
        replace(self.source, team)
        tag = candidates.prepare(self.entry, "v3")
        source["responsibilities"][0]["description"] = "changed after preparation"
        replace(self.developer, source)
        pair = candidates.load_pair(self.entry, tag)
        self.assertEqual(old, {p:sha(p) for p in old})
        self.assertEqual(pair["arms"]["baseline"]["snapshot"]["digest"], read(self.entry)["currentSnapshot"]["digest"])
        batches = [self.temp/"first", self.temp/"second"]
        for batch in batches:
            digest = freeze(candidates.PROFILE, batch, experiment=pair)
            lock = read(batch/"lock.json")
            frozen = batch/"frozen"
            self.assertEqual(digest, sha(batch/"lock.json"))
            for arm,limit in [("baseline",2),("candidate",0)]:
                plan = follow(frozen, lock["plans"][arm]["audit"], frozen)[1]
                group = follow(frozen, plan["targetSnapshot"], frozen)[1]["effectiveConfiguration"]["settings"]
                self.assertEqual(group["policy"]["execution"]["maxReworkRounds"],limit)
                member = next(m for m in group["members"] if m["memberId"]=="developer")
                effective = follow(frozen,member["snapshot"],frozen)[1]["effectiveConfiguration"]
                prompt = effective["settings"]["prompt"]
                actual = system_text(effective,follow(frozen,prompt["templates"],frozen)[1])
                self.assertEqual(marker in actual, arm=="candidate")
                self.assertEqual(marker in str(plan["delegations"]),arm=="candidate")
                self.assertNotIn("changed after preparation",actual)
        for name in ["group-candidate.json","group-baseline.json","candidate-member-developer.json"]:
            self.assertEqual(*(sha(batch/"frozen"/name) for batch in batches))

    def test_invalid_source_never_falls_back_to_an_old_snapshot(self):
        source = read(self.developer)
        for key, value, error in [("agentId","urn:example:agent:wrong", ValueError),
                                  ("name","",ValidationError), ("tools",[],ValueError)]:
            replace(self.developer, {**source, key:value})
            with self.assertRaises(error):
                candidates.prepare(self.entry)
        self.assertEqual(development.candidate_list(self.entry), [])

    def test_wrong_target_widened_scope_and_invalid_baseline(self):
        with self.assertRaises(ValueError):
            candidates.prepare(self.entry, "v1")
        group = read(self.source)
        group["members"][0]["writeScope"] = ["Assets/"]
        replace(self.source, group)
        with self.assertRaisesRegex(ValueError, "scope_expansion"):
            candidates.prepare(self.entry)
        group["groupId"] = "urn:example:group:unrelated"
        replace(self.source, group)
        with self.assertRaisesRegex(ValueError, "wrong_group"):
            candidates.prepare(self.entry)

    def test_publication_pins_the_selected_candidate_and_preserves_history(self):
        original = read(self.entry)
        draft = read(self.source)
        draft["policy"]["execution"]["maxReworkRounds"] = 0
        replace(self.source, draft)
        marker = "saved developer instructions"
        source = read(self.developer)
        source["responsibilities"][0]["description"] = marker
        replace(self.developer,source)
        tag = candidates.prepare(self.entry)
        pair = candidates.load_pair(self.entry,tag)
        label = pair["arms"]["candidate"]["label"]
        draft["policy"]["execution"]["maxReworkRounds"] = 1
        replace(self.source,draft)
        first = publication.status(self.entry)
        historical = self.temp/"historical"
        freeze(candidates.PROFILE, historical, experiment=pair)
        hashes = {p:sha(p) for p in historical.rglob("*") if p.is_file()}
        published = publication.update(self.entry,"publish",first["revision"],tag)
        self.assertEqual(read(self.entry)["currentSnapshot"],original["currentSnapshot"])
        self.assertEqual(published["published"][label],pair["arms"]["candidate"]["snapshot"]["digest"])
        self.assertEqual(publication.update(self.entry,"publish",published["revision"],tag),published)
        with patch.object(candidates, "STORE", self.temp/"detached"):
            self.assertEqual(publication.status(self.entry),published)
        active = publication.update(self.entry,"switch",published["revision"],label)
        self.assertEqual((active["current"],active["previous"]),(label,"v3"))
        next_run = self.temp/"active"
        freeze(candidates.PROFILE,next_run,manifest=self.entry)
        frozen = next_run/"frozen"
        prior = historical/"frozen"
        plan = read(frozen/"plan-current-audit.json")
        self.assertEqual(plan["targetSnapshot"]["digest"], read(prior/"plan-candidate-audit.json")["targetSnapshot"]["digest"])
        self.assertIn(marker,str(plan["delegations"]))
        self.assertEqual(read(frozen/"group-current.json")["effectiveConfiguration"]["settings"]["policy"]["execution"]["maxReworkRounds"],0)
        self.assertEqual(read(self.source)["policy"]["execution"]["maxReworkRounds"],1)
        default_pair = candidates.load_pair(self.entry,candidates.prepare(self.entry))
        self.assertEqual(default_pair["arms"]["baseline"]["label"],label)
        rolled = publication.update(self.entry,"rollback",active["revision"],"v3")
        self.assertEqual(rolled["current"],"v3")
        self.assertIsNone(rolled["previous"])
        self.assertIn(label,rolled["published"])
        self.assertEqual(read(self.entry)["currentSnapshot"],original["currentSnapshot"])
        self.assertEqual(hashes,{p:sha(p) for p in hashes})
        self.assertEqual(read(frozen/"plan-current-audit.json"),plan)
        changes = [read(p) for p in sorted((self.group/".adeap").glob("change-*.json"))]
        self.assertEqual([r["reason"] for r in changes],["switch","rollback"])
        self.assertEqual(changes[0]["after"],changes[1]["before"])
        self.assertEqual(changes[0]["before"],changes[1]["after"])
        with self.assertRaisesRegex(ValueError,"manifest_conflict"):
            publication.update(self.entry,"switch",published["revision"],"v2")
        with self.assertRaisesRegex(ValueError,"no_rollback"):
            publication.update(self.entry,"rollback",rolled["revision"],label)

    def test_stale_view_wrong_pin_and_broken_prompt_never_switch(self):
        state = publication.status(self.entry)
        manifest = read(self.entry)
        replace(self.entry,manifest)
        with self.assertRaisesRegex(ValueError,"manifest_conflict"):
            publication.update(self.entry,"switch",state["revision"],"v2")
        current = publication.status(self.entry)
        path = self.group/"snapshot.v2.json"
        baseline = read(path)
        baseline["effectiveConfiguration"]["settings"]["members"][0]["agentId"] = "urn:example:agent:wrong"
        replace(path,baseline)
        manifest["snapshots"][1] = ref(self.group,path)
        replace(self.entry,manifest)
        with self.assertRaisesRegex(ValueError,"member_identity"):
            publication.update(self.entry,"switch",current["revision"],"v2")
        self.assertEqual(read(self.entry)["currentSnapshot"],manifest["currentSnapshot"])
        shutil.copyfile(candidates.CORE/"agents/unity-team/snapshot.v2.json",path)
        manifest["snapshots"][1] = ref(self.group,path)
        replace(self.entry,manifest)
        replace(self.root/"agents/shared/templates.json",{})
        with self.assertRaisesRegex(ValueError,"broken reference"):
            publication.update(self.entry,"switch",current["revision"],"v2")

    def test_writer_lock_failed_replace_and_interrupted_journal(self):
        initial = publication.status(self.entry)
        with publication.locked(self.entry):
            with self.assertRaisesRegex(ValueError,"manifest_conflict"):
                publication.update(self.entry,"switch",initial["revision"],"v2")
        with patch.object(publication.os,"replace",side_effect=OSError("simulated disk error")):
            with self.assertRaises(OSError):
                publication.update(self.entry,"switch",initial["revision"],"v2")
        self.assertEqual(publication.status(self.entry),initial)
        write = publication.write_file
        def stop(path,*args,**kwargs):
            if path.name.startswith("change-"):
                raise OSError("interrupted after replacement")
            return write(path,*args,**kwargs)
        with patch.object(publication,"write_file",side_effect=stop):
            with self.assertRaises(OSError):
                publication.update(self.entry,"switch",initial["revision"],"v2")
        recovered = publication.status(self.entry)
        self.assertEqual((recovered["current"],recovered["previous"],recovered["sequence"]),("v2","v3",1))
        self.assertEqual(publication.status(self.entry),recovered)
        self.assertFalse((self.group/".adeap/pending.json").exists())

    def test_prevent_overwrite_and_gate_bypass(self):
        tag = candidates.prepare(self.entry)
        pair = candidates.load_pair(self.entry,tag)
        before = publication.status(self.entry)
        existing = self.root/pair["arms"]["candidate"]["snapshot"]["uri"]
        replace(existing,{"previous":"content"})
        with self.assertRaisesRegex(ValueError,"snapshot_collision"):
            publication.update(self.entry,"publish",before["revision"],tag)
        self.assertEqual(read(existing),{"previous":"content"})
        self.assertEqual(publication.status(self.entry),before)
        doc = read(self.entry)
        doc["activationGate"] = read(candidates.CORE/"operational-assurance/activation/agent.manifest.json")["activationGate"]
        replace(self.entry,doc)
        with self.assertRaisesRegex(ValueError,"activation_required"):
            publication.update(self.entry,"switch",before["revision"],"v2")

    def test_sealed_inputs_and_missing_observations(self):
        tag = candidates.prepare(self.entry, "v2")
        pair = candidates.load_pair(self.entry, tag)
        batch = self.temp/"not-started"
        digest = freeze(candidates.PROFILE, batch, experiment=pair)
        report = development.score(batch,digest)
        self.assertEqual(report["results"]["baseline"]["state"], "not_started")
        self.assertFalse(report["results"]["candidate"]["agreed"])
        path = Path(pair["directory"])/"candidate"/pair["arms"]["candidate"]["snapshot"]["uri"]
        path.write_bytes(b"{}")
        with self.assertRaisesRegex(ValueError,"stale_candidate"):
            candidates.load_pair(self.entry,tag)


if __name__ == "__main__":
    unittest.main()
