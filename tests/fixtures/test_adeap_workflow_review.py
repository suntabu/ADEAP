"""Exercise workflow evidence against the same raw checker used by the ADEAP reference verifier."""

from copy import deepcopy
from unittest import TestCase, main

from adeap_workflow_review import REVIEW_CHECK_ID, check_workflow_review
from verify_adeap_documents import (
    MissingEvidence,
    Package,
    artifact_set_digest,
    check_checkpoint,
    check_receipt,
    digest,
    scope_within,
    verify_snapshot_configuration,
)


class WorkflowReviewTests(TestCase):
    def test_memory_organizer_cannot_be_registered_as_a_business_worker(self):
        package = Package()
        path = package.root / "core/coordination/workflow/day-assistant/snapshot.v3.json"
        snapshot = deepcopy(package.document(path))
        settings = snapshot["effectiveConfiguration"]["settings"]["parameters"]
        memory = package.document(package.root / "core/agents/memory-organizer/snapshot.v1.json")
        settings["workers"] = [{"workerId":"memory", "target":memory["target"], "snapshot":{
            "uri":"../../../agents/memory-organizer/snapshot.v1.json", "digest":digest(memory)}}]
        settings["behaviorPolicy"]["workerOrder"] = ["memory"]
        package.validate(snapshot, "AgentSnapshot")
        with self.assertRaisesRegex(ValueError, "memory_agent_cannot_execute_business"):
            verify_snapshot_configuration(package,path,snapshot)

    def setUp(self):
        self.package = Package()
        self.snapshot_path = self.package.root / "core/agents/unity-team/snapshot.v2.json"
        self.policy = deepcopy(self.package.document(self.snapshot_path)["effectiveConfiguration"]["settings"]["policy"])
        self.policy["execution"]["maxReworkRounds"] = 1
        self.plan_path = self.package.root / "core/tasks/candidate-cooldown-feature/plan.v2.json"
        self.plan = self.package.document(self.plan_path)
        self.actor = {"memberId": "lead", "instanceId": self.plan["members"][0]["instanceId"]}
        self.before = [{"path": "Assets/Cooldown.json", "digest": digest("before repair")}]
        self.after = [{"path": "Assets/Cooldown.json", "digest": digest("after repair")}]
        self.rework = {"diagnostic": "A second expiry leaves recharging disabled.",
                       "members": ["developer"], "writeScope": ["Assets/Cooldown.json"]}
        self.result = {"taskId": self.plan["taskId"], "artifacts": self.after}
        self.run = {
            "_path": self.plan_path.with_name("workflow.run.json"),
            "_evidenceDigest": digest("authenticated run"),
            "notStarted": False,
            "participants": [{"memberId": member["memberId"], "instanceId": member["instanceId"],
                              "snapshotDigest": member["snapshot"]["digest"]}
                             for member in self.plan["members"]],
            "workflowReview": {"reworkRounds": 0, "events": []},
        }
        self.raw_evidence = set()

    def _record_event(self, artifacts, check_id, raw, claimed, reviewer=None, rework=None):
        index = len(self.run["workflowReview"]["events"])
        raw_name = f"workflow-{index}.evidence.json"
        raw.update(artifactSetDigest=artifact_set_digest(artifacts), taskId=self.plan["taskId"],
                   producerId="urn:test:workflow-observer", independent=False)
        self.package.documents[self.plan_path.with_name(raw_name)] = raw
        raw_hash = digest(raw)
        self.raw_evidence.add(raw_hash)
        receipt = {"protocolVersion": "0.7", "kind": "CheckReceipt", "checkId": check_id,
                   "taskId": raw["taskId"], "artifactSetDigest": raw["artifactSetDigest"], "status": claimed,
                   "checkerId": raw["checkerId"], "checkerVersion": raw["checkerVersion"], "independent": False,
                   "evidence": [{"uri": raw_name, "digest": raw_hash}]}
        receipt_name = f"workflow-{index}.receipt.json"
        self.package.documents[self.plan_path.with_name(receipt_name)] = receipt
        event = {"kind": "review" if reviewer is not None else "public_check", "artifacts": artifacts,
                 "receipt": {"uri": receipt_name, "digest": digest(receipt)}}
        if reviewer is not None:
            event["reviewer"] = reviewer
        if rework is not None:
            event["rework"] = rework
            self.run["workflowReview"]["reworkRounds"] += 1
        self.run["workflowReview"]["events"].append(event)

    def review(self, artifacts, summary, claimed, rework=None, raw_reviewer=None):
        rule = self.policy["execution"]["reviewRule"]
        raw_actor = self.actor if raw_reviewer is None else raw_reviewer
        raw = {"checkerId": rule["checkerId"], "checkerVersion": rule["version"],
               "observation": {"summary": summary},
               "review": {**raw_actor, "round": self.run["workflowReview"]["reworkRounds"]}}
        self._record_event(artifacts, REVIEW_CHECK_ID, raw, claimed, reviewer=self.actor, rework=rework)

    def public_failure(self, artifacts, rework=None):
        check = self.plan["checkRules"][0]
        binding = check["rule"]
        _, rule = self.package.ref(self.plan_path, binding["configuration"], "ProcessTestsRule")
        raw = {"checkerId": binding["checkerId"], "checkerVersion": binding["version"],
               "process": {"completed": True, "exitCode": 1, "timedOut": False,
                           "invocationDigest": digest(rule["invocation"])},
               "output": {"uri": "compile-failure.txt", "digest": digest("failure"), "mediaType": "text/plain"}}
        self._record_event(artifacts, check["checkId"], raw, "fail", rework=rework)

    def evaluate(self, trusted=None):
        return check_workflow_review(
            self.package, self.snapshot_path, self.policy, self.plan_path, self.plan, self.result, self.run, trusted,
            check_receipt=check_receipt, artifact_set_digest=artifact_set_digest, scope_within=scope_within,
            missing_evidence=MissingEvidence)

    def test_confirmed_rejection_rework_and_final_approval(self):
        self.review(self.before, "rejected", "fail", self.rework)
        self.review(self.after, "approved", "pass")
        self.assertEqual(self.evaluate({self.run["_evidenceDigest"], *self.raw_evidence}), "pass")

    def test_final_public_failure_can_trigger_rework(self):
        self.public_failure(self.before, self.rework)
        self.review(self.after, "approved", "pass")
        self.assertEqual(self.evaluate(), "pass")

    def test_host_claim_does_not_override_original_reviewer(self):
        self.review(self.after, "rejected", "pass")
        self.assertEqual(self.evaluate(), "fail")

    def test_round_count_must_equal_observed_batches(self):
        self.review(self.before, "rejected", "fail", self.rework)
        self.run["workflowReview"]["reworkRounds"] = 0
        with self.assertRaisesRegex(ValueError, "workflow_rework_count_mismatch"):
            self.evaluate()

    def test_maximum_rework_rounds_are_enforced(self):
        self.review(self.before, "rejected", "fail", self.rework)
        self.review(self.after, "rejected", "fail", self.rework)
        with self.assertRaisesRegex(ValueError, "workflow_rework_limit_exceeded"):
            self.evaluate()

    def test_untrusted_raw_actor_leaves_review_unproven(self):
        self.review(self.after, "approved", "pass")
        self.assertEqual(self.evaluate({self.run["_evidenceDigest"]}), "unknown")
        self.assertEqual(self.evaluate(self.raw_evidence), "unknown")

    def test_original_evidence_must_match_authorized_actor(self):
        self.review(self.after, "approved", "pass", raw_reviewer={**self.actor, "instanceId": "wrong-instance"})
        with self.assertRaisesRegex(ValueError, "workflow_review_evidence_actor_mismatch"):
            self.evaluate()

    def test_untrusted_contradictory_actor_cannot_establish_a_mismatch(self):
        self.review(self.after, "approved", "pass", raw_reviewer={**self.actor, "instanceId": "wrong-instance"})
        self.assertEqual(self.evaluate({self.run["_evidenceDigest"]}), "unknown")

    def test_claimed_actor_must_match_authorized_actor(self):
        self.review(self.after, "approved", "pass")
        self.run["workflowReview"]["events"][0]["reviewer"] = {**self.actor, "memberId": "tester"}
        with self.assertRaisesRegex(ValueError, "workflow_reviewer_not_authorized"):
            self.evaluate()

    def test_actual_reviewer_must_use_the_planned_snapshot(self):
        self.review(self.after, "approved", "pass")
        self.run["participants"][0]["snapshotDigest"] = digest("wrong snapshot")
        with self.assertRaisesRegex(ValueError, "workflow_reviewer_snapshot_mismatch"):
            self.evaluate()

    def test_old_artifact_approval_does_not_authorize_current_artifacts(self):
        self.review(self.before, "approved", "pass")
        self.assertEqual(self.evaluate(), "unknown")

    def test_rework_cannot_expand_plan_scope(self):
        self.review(self.before, "rejected", "fail", {**self.rework, "writeScope": ["Assets/Unrelated.cs"]})
        with self.assertRaisesRegex(ValueError, "workflow_rework_scope_expanded"):
            self.evaluate()

    def test_host_cannot_start_rework_after_an_approval(self):
        self.review(self.before, "approved", "fail", self.rework)
        with self.assertRaisesRegex(ValueError, "workflow_rework_requires_failed_check"):
            self.evaluate()

    def test_missing_trace_cannot_prove_approval(self):
        del self.run["workflowReview"]
        self.assertEqual(self.evaluate(), "unknown")

    def test_on_delegation_allows_a_direct_task_with_zero_events(self):
        self.plan["delegations"] = []
        self.assertEqual(self.evaluate(), "pass")

    def checkpoint(self, rounds):
        original = self.package.root / "core/tasks/candidate-cooldown-bug/waiting.checkpoint.json"
        checkpoint = deepcopy(self.package.document(original))
        checkpoint.update(taskId=self.plan["taskId"], planDigest=digest(self.plan),
                          snapshotDigest=self.plan["targetSnapshot"]["digest"], reworkRounds=rounds)
        return checkpoint

    def test_resume_preserves_the_observed_rework_count(self):
        previous = self.checkpoint(1)
        current = {**previous, "sequence": previous["sequence"] + 1}
        self.assertEqual(check_checkpoint(self.package, current, self.plan, self.plan_path, previous),
                         ("pass", "checkpoint_valid"))
        current["reworkRounds"] = 0
        with self.assertRaisesRegex(ValueError, "resume_reset_rework_rounds"):
            check_checkpoint(self.package, current, self.plan, self.plan_path, previous)

    def test_execution_checkpoint_requires_a_count_and_binds_to_the_same_plan(self):
        current = self.checkpoint(1)
        previous = {**current, "sequence": current["sequence"] - 1, "taskId": "unrelated-task"}
        with self.assertRaisesRegex(ValueError, "checkpoint_scope_mismatch"):
            check_checkpoint(self.package, current, self.plan, self.plan_path, previous)
        current.pop("reworkRounds")
        with self.assertRaisesRegex(ValueError, "checkpoint_rework_rounds_missing"):
            check_checkpoint(self.package, current, self.plan, self.plan_path)


if __name__ == "__main__":
    main()
