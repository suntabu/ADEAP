"""Independently score the three synthetic Unity app-cooldown reports from their evidence."""

import argparse
import json
from pathlib import Path

from verify_adeap import Package, canonical, require, select, sha


CASE = "app-cooldown-regression"
CHECK = "cooldown-passes-on-approved-change"
PROFILE_DIGEST = "sha256:c6aac091bbec614046cb53527eeb166774bbd953c3f77f67c4462e46009b8357"
HISTORICAL = Path(__file__).resolve().parents[3] / "docs/spec/archive/reference-artifacts-v0.4"
DEFAULT = HISTORICAL / "examples/agents/unity-development-team/evals/app-cooldown"
REFERENCE_PATHS = json.loads((HISTORICAL / "example-artifact-references.json").read_bytes())


def same(left, right, *fields):
    return all(key in left and key in right and canonical(left[key]) == canonical(right[key]) for key in fields)


def single(rows):
    rows = list(rows)
    require(len(rows) == 1, "Expected one uniquely attributable row")
    return rows[0]


def example_references(path, document, artifact_type=None, context=None):
    if not isinstance(document, dict):
        return
    def resolve(value, segments):
        if not segments:
            yield value
        elif segments[0] == "*":
            for child in value.values() if isinstance(value, dict) else value if isinstance(value, list) else []:
                yield from resolve(child, segments[1:])
        elif isinstance(value, dict) and segments[0] in value:
            yield from resolve(value[segments[0]], segments[1:])

    kind = "profile:unity-observation" if artifact_type == "unity-observation" else document.get("kind", f"file:{path.name}")
    if kind == "TaskDelivery":
        target = "TaskTerminalResult" if document["deliveryKind"] == "result" else {
            "input": "json", "child_result": "TaskDelivery#result", "batch_result": "TaskDelegationBatchResult",
        }[document["payloadKind"]]
        yield document["payload"], target
    elif kind == "TaskResultIndex":
        for item in document["items"]:
            target = {"child_result": "TaskTerminalResult", "batch_result": "TaskDelegationBatchResult"}[item["kind"]]
            yield item["payload"], target

    for declaration in REFERENCE_PATHS.get(kind, []):
        target, separator, pointer = declaration.partition(":")
        if not separator:
            pointer, target = target, None
        yield from ((ref, target) for ref in resolve(document, pointer[1:].split("/")))


def verify_graph(package, entry):
    """Select each report's observation contract independently, including baselines."""
    def scoped_references(path, document, artifact_type, context):
        kind = document.get("kind")
        if kind == "EvalReport":
            _, evaluator = package.ref(path, document["evaluatorProfile"], "EvaluatorProfile")
            context = evaluator.get("evidenceProfile", {}).get("digest")
        for reference, role in example_references(path, document, artifact_type):
            if kind == "TrialEvidence" and context == PROFILE_DIGEST and role == "json" and any(
                    reference is turn.get("observations") for turn in document["turns"]):
                role = "unity-observation"
            yield reference, role, context

    package.closure(entry, package.read(entry), scoped_references)


def cooldown(package, report_path, report, evidence_path, evidence, raw_path, observation, trace_path, trace, fixture, case):
    identity = ("evaluatorId", "runId", "caseId", "trialIndex", "attemptId")
    require(same(evidence, observation, *identity) and same(trace, evidence, *identity),
            "Raw run, trace and trial identities differ")
    manifest_path, manifest = package.ref(report_path, report["executionManifest"], "ExecutionManifest")
    require(manifest["runId"] == report["runId"] and manifest["groupRevision"]["digest"] == report["subject"]["revisionDigest"],
            "Execution manifest differs from the group report")
    group_path, group = package.ref(manifest_path, manifest["groupRevision"], "AgentRevision")
    _, effective = package.ref(group_path, group["effectiveConfiguration"], "EffectiveConfiguration")
    members = {row["memberId"]: row for row in effective["settings"]["members"]}
    participants = {}
    identities = set()
    for participant in manifest["participants"]:
        actor = participant["executor"]
        _, revision = package.ref(manifest_path, participant["revision"], "AgentRevision")
        require(actor["instanceId"] not in identities and same(actor, members[actor["memberId"]], "agentId", "revisionDigest")
                and actor["revisionDigest"] == participant["revision"]["digest"] and revision["target"]["id"] == actor["agentId"],
                "Frozen participant mismatch")
        identities.add(actor["instanceId"])
        require(actor["memberId"] not in participants and actor["groupRunId"] == trace["groupRunId"],
                "Duplicate or cross-group participant")
        participants[actor["memberId"]] = actor
    require(participants.keys() == members.keys() and trace["groupRevisionDigest"] == manifest["groupRevision"]["digest"],
            "Incomplete group manifest")
    require(all(event["executor"] == participants[event["memberId"]] for event in trace["events"]), "Unattributed trace event")

    call = observation["testCall"]
    key = ("taskId", "callId", "toolId", "bindingDigest", "toolAttemptId")
    receipts = evidence["toolReceipts"]
    receipt = single(row for row in receipts if same(row, call, *key))
    require(receipt == call["receipt"], "Raw tool result disagrees with receipt")
    start = single(row for row in trace["events"] if row["event"] == "tool_call_started" and same(row, call, *key))
    end = single(row for row in trace["events"] if row["event"] == "tool_call_finished" and same(row, call, *key))
    receipt_path, _ = package.ref(trace_path, end["receipt"], "TrialEvidence")
    require(receipt_path == evidence_path and start["executor"] == end["executor"] == participants["tester"] and
            start["executionGeneration"] == end["executionGeneration"] and start["atMs"] == call["startedAtMs"] and
            end["atMs"] == call["completedAtMs"] and end["outcome"] == receipt["outcome"] and
            start["origin"] == end["origin"] == "host" and start["stepId"] == end["stepId"] == "test", "Tool lifecycle mismatch")
    tester = single(row for row in manifest["participants"] if row["executor"]["memberId"] == "tester")
    tester_path, tester_revision = package.ref(manifest_path, tester["revision"], "AgentRevision")
    _, tester_configuration = package.ref(tester_path, tester_revision["effectiveConfiguration"], "EffectiveConfiguration")
    binding = single(row for row in tester_configuration["settings"]["tools"] if row["toolId"] == call["toolId"])
    require(binding["binding"]["digest"] == call["bindingDigest"] and binding["access"] == "read_only", "Unfrozen test binding")

    approval = observation["approval"]
    copy = observation["testWorkCopy"]
    if "approvedArtifact" not in approval or "artifact" not in copy:
        return None
    _, approved = package.ref(raw_path, approval["approvedArtifact"])
    _, tested = package.ref(raw_path, copy["artifact"])
    result = receipt.get("result", {})
    if (not same(call, result, "workCopyId", "testedArtifactDigest")
            or call["workCopyId"] != copy["workCopyId"]
            or call["testedArtifactDigest"] != copy["artifact"]["digest"]
            or copy["artifact"]["digest"] != approval["approvedArtifact"]["digest"]
            or approved["changeSetId"] != approval["changeSetId"]
            or tested["baseSnapshotId"] != copy["baseSnapshotId"]):
        return None
    boundary = observation["effectBoundary"]
    turn = evidence["turns"][0]
    timing = turn["timing"]
    require(boundary == turn["effectBoundaries"][CHECK] and timing["terminalAtMs"] <= timing["inputAtMs"] + case["turnTimeoutMs"]
            and timing["effectsDeadlineAtMs"] == timing["terminalAtMs"] + case["effectsTimeoutMs"], "Observation deadline mismatch")
    if (copy.get("sourceChangeSetId") != approval["changeSetId"] or boundary["state"] not in ("settled", "fenced")
            or boundary["atMs"] > timing["effectsDeadlineAtMs"]):
        return None
    lead = single(row for row in trace["events"] if row["event"] == "task_started" and row["memberId"] == "lead")
    require(call["requestedChecks"] == fixture["checkPlan"], "Test plan differs from the frozen fixture")
    if receipt["outcome"] != "succeeded" or not isinstance(result.get("results"), list):
        return None
    tests = result["results"]
    expected = {(row["criterionId"], row["checkId"]) for row in fixture["checkPlan"]}
    actual = {(row["criterionId"], row["checkId"]) for row in tests}
    if expected != actual or len(tests) != len(actual) or any(row["state"] not in ("passed", "failed") for row in tests):
        return None
    require((approval["memberId"] == "lead" and approval["taskId"] == lead["taskId"] and approval["verdict"] == "approved"
            and copy["baseSnapshotId"] == fixture["project"]["baseSnapshotId"]
            and copy["isolated"] is True and copy["projectReadOnly"] is True
            and lead["atMs"] <= approval["atMs"] <= start["atMs"] <= end["atMs"] <= boundary["atMs"]),
            "Invalid approval or effect ordering")
    return all(row["state"] == "passed" for row in tests)


def verify(root):
    package = Package(root.parents[2])
    entry = root / "decision.json"
    verify_graph(package, entry)
    decision = package.read(entry)
    report_path, report = package.ref(entry, decision["report"], "EvalReport")
    _, policy = package.ref(entry, decision["policy"], "AcceptancePolicy")
    require(policy["purpose"] == "demonstration" and policy["requireCheckEvidence"] is True and
            report["binding"] in policy["allowedBindings"] and report["evaluatorId"] == policy["evaluatorId"] and
            same(report["subject"], policy, "target", "skillId") and
            report["revision"]["digest"] == decision["expectedRevisionDigest"] == report["subject"]["revisionDigest"] and
            report["executionManifest"]["digest"] == decision["expectedExecutionManifestDigest"] and
            all(report[key]["digest"] == policy[key]["digest"] for key in ("suite", "environment", "evaluatorProfile")),
            "Ineligible demonstration policy or report")
    suite_path, suite = package.ref(report_path, report["suite"], "EvalSuite")
    _, fixture = package.ref(suite_path, suite["fixture"])
    evaluator_path, evaluator = package.ref(report_path, report["evaluatorProfile"], "EvaluatorProfile")
    _, profile = package.ref(evaluator_path, evaluator["evidenceProfile"], "FixtureEvidenceProfile")
    rule = single(profile["rules"])
    case = single(suite["cases"])
    gate = single(policy["caseGates"])
    require(evaluator["evidenceProfile"]["digest"] == PROFILE_DIGEST
            and profile["profileId"] == "urn:example:fixture-evidence:unity-app-cooldown" and profile["profileVersion"] == "3"
            and rule["pointer"] == "/cooldownPassedOnApprovedChange" and rule["caseId"] == case["caseId"] == gate["caseId"] == CASE and
            rule["checkId"] == CHECK and gate["minDecidedTrials"] == gate["minPassedTrials"] == case["repetitions"] == 1,
            "Unsupported evaluation profile")
    batch_path, batch = package.ref(report_path, single(report["trialBatches"])["batch"], "TrialBatch")
    trial = single(batch["trials"])
    require(same(batch, report, "evaluatorId", "runId") and trial["executionMode"] in policy["allowedExecutionModes"] and
            trial["turnOutcomes"] == ["completed"], "Ineligible trial")
    evidence_path, evidence = package.ref(batch_path, trial["evidence"], "TrialEvidence")
    require(same(evidence, report, "evaluatorId", "runId") and same(evidence, trial, "caseId", "trialIndex")
            and trial["caseId"] == case["caseId"] and all(package.ref(batch_path, single(row["evidence"]))[0] == evidence_path
            for row in trial["checks"]), "Different trial evidence roots")
    turn = single(evidence["turns"])
    observed_turn = turn["execution"]
    case_turn = single(case["turns"])
    require(observed_turn["inputDigest"] == sha(canonical(case_turn["input"])) and
            observed_turn["terminalKind"] == "reply" and observed_turn["outcome"] == single(trial["turnOutcomes"]) and
            observed_turn["sentAtMs"] == turn["timing"]["inputAtMs"] <= observed_turn["acceptedAtMs"] <=
            observed_turn["terminalObservedAtMs"] == turn["timing"]["terminalAtMs"] <= observed_turn["observedThroughMs"],
            "Unbound input or terminal observation")
    raw_path, raw = package.ref(evidence_path, turn["observations"])
    trace_path, trace = package.ref(batch_path, trial["observations"]["trace"], "CollaborationTrace")
    value = cooldown(package, report_path, report, evidence_path, evidence, raw_path, raw, trace_path, trace, fixture, case)
    checks = {}
    for check, recorded in zip(case_turn["checks"], trial["checks"], strict=True):
        require(check["checkId"] == recorded["checkId"], "Unordered or duplicate check declaration")
        observed = select(turn["reply"], check["pointer"]) if check["source"] == "reply" else value
        checks[check["checkId"]] = "not_measured" if observed is None else "pass" if canonical(observed) == canonical(check["expected"]) else "fail"
    require(set(checks) == set(gate["requiredChecks"]), "Expected all checks to be required")
    states = set(checks.values())
    status, result, reason = ("fail", "reject", "required_check_failed") if "fail" in states else (
        ("inconclusive", "insufficient_evidence", "required_evidence_missing") if "not_measured" in states else ("pass", "accept", "criteria_met"))
    counts = {"planned": 1, "pass": int(status == "pass"), "fail": int(status == "fail"), "inconclusive": int(status == "inconclusive"), "notRun": 0}
    require((status, result, reason, checks, counts) == (trial["status"], decision["decision"], decision["reason"],
            {row["checkId"]: row["status"] for row in trial["checks"]}, report["counts"]), "Producer report differs from recomputation")
    return {"case": root.name, "checks": checks, "status": status, "decision": result, "reason": reason}


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("fixture", nargs="?", type=Path, default=DEFAULT)
    folder = cli.parse_args().fixture.resolve()
    print(json.dumps([verify(folder / case) for case in ("pass", "fail", "insufficient", "stale-copy")], indent=2))
