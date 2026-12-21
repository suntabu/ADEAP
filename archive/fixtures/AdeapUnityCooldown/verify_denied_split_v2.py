"""Recompute the Unity cooldown denial evidence from a real ADEAP PoC export."""

import argparse
from contextlib import closing
import json
from pathlib import Path
import re
import sqlite3
import sys
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET

from verify_adeap import Package, canonical, parse, require, sha


MANIFEST = "denied-split-evidence.json"
PROFILE_ID = "urn:adeap:fixture-evidence:unity-cooldown-denial"
PROFILE_DIGEST = "sha256:4486256ccdf4c370047e605b59d37aee87723a3705843a67d5f9a1c2ff7e3677"
SUITE_ID = "urn:adeap:fixture-suite:unity-cooldown-denial"
SUITE_DIGEST = "sha256:4731140adb190030764ecc2ec9039a2a1810f15b1809f0c0dd690093ea82760e"
CASE_ID = "cooldown-denial-side-effects"
CHECKS = {"denied-split-has-no-effects", "cooldown-b-verified"}
AUTHORITY = "urn:adeap:poc:unity-cooldown:split-gate"
KEY_FIELDS = ("actorAgentId", "sourceTaskId", "targetTaskId", "operationId")
RECEIPT_FIELDS = ("protocolVersion", "kind", *KEY_FIELDS, "proposerAgentId", "expectedIntentRevision",
                  "access", "action", "decision", "reason")
EFFECTS = {"task_created", "task_dispatched", "task_started"}
CRITERIA = {"accepts-after-cooldown": "AcceptsAfterCooldown", "ignores-during-cooldown": "IgnoresDuringCooldown"}
COUNTERS = ("createdCount", "dispatchedCount", "startedCount", "pendingDispatchCount")
XML_CASE_PREFIX = "AdeapUnityCooldown.Tests.InteractionCooldownTests."


def text(value):
    return isinstance(value, str) and bool(value.strip())


def same(left, right, keys):
    return all(key in left and key in right and canonical(left[key]) == canonical(right[key]) for key in keys)


def exactly_one(items, predicate):
    matches = [item for item in items if predicate(item)]
    require(len(matches) <= 1, "Ambiguous evidence rows")
    return matches[0] if matches else None


def matched_tool(raw, run_id, call_id, native, read_only):
    trace = raw.get("hostTrace")
    if not isinstance(trace, list):
        return None, None
    completion = exactly_one(trace, lambda row: row["kind"] == "tool_completed" and
                             row.get("runId") == run_id and row.get("callId") == call_id)
    ledger = exactly_one(trace, lambda row: row["kind"] == "evidence_receipt" and row.get("runId") == run_id and
                         (row.get("result") or {}).get("tool_call_id") == call_id)
    if completion is None or ledger is None:
        return None, None
    receipt = ledger["result"]
    payload = completion["result"]
    require(receipt["run_id"] == run_id and receipt["outcome"] == "succeeded" and receipt["original_name"] == native
            and receipt["tool_name"] == completion["tool"] and receipt["declared_read_only"] is read_only
            and same(ledger, completion, ("conversationId",))
            and payload["success"] is True and payload["_client_evidence"] == receipt,
            f"Inconsistent host ledger for {native}")
    return payload, receipt


def original_lineage(package, bundle_path, bundle):
    decision_path = package.root / "decision.json"
    decision = package.read(decision_path)
    require(decision["kind"] == "EvalDecision" and decision["protocolVersion"] == "0.4", "Expected original EvalDecision")
    report_path, report = package.ref(decision_path, decision["report"], "EvalReport")
    batch_info, = report["trialBatches"]
    batch_path, batch = package.ref(report_path, batch_info["batch"], "TrialBatch")
    trial, = batch["trials"]
    require(bundle["runId"] == report["runId"] == batch["runId"] and
            trial["caseId"] == "cooldown-continuous-collaboration-split-denied" and trial["trialIndex"] == 1 and
            trial["executionMode"] == bundle["executionMode"] == "executed" and trial["targetMode"] == "real",
            "Report does not bind the requested real denial trial")
    check = exactly_one(trial["checks"], lambda row: row["checkId"] == "denied-split-has-no-effects")
    require(check is not None, "Original trial is missing the denial check")
    evidence_ref, = check["evidence"]
    evidence_path, evidence = package.ref(batch_path, evidence_ref, "TrialEvidence")
    require(evidence["runId"] == bundle["runId"] and same(evidence, trial, ("caseId", "trialIndex")),
            "Original evidence identity mismatch")
    turn, = evidence["turns"]
    raw_ref = turn["observations"]
    require(raw_ref["digest"] == bundle["raw"]["digest"] and
            package.path(evidence_path, raw_ref["uri"]) == package.path(bundle_path, bundle["raw"]["uri"]),
            "Bundle raw observations do not match the original evidence")
    raw_path, raw = package.ref(bundle_path, bundle["raw"])
    require(raw["runId"] == bundle["runId"] and raw["mode"] == "live" and raw["unity"] is True and
            raw["expectedSplit"] == "denied", "Expected the real Unity denial observations")
    return raw_path, raw


def denial_receipt(package, raw_path, raw):
    authorization = raw.get("splitAuthorization")
    request = raw.get("splitRequest")
    if not isinstance(authorization, dict) or not isinstance(request, dict) or "_client_evidence" not in authorization:
        return None
    _, proposal = package.ref(raw_path, request["proposal"], "SplitProposal")
    require(request["kind"] == "SplitRequest" and request["protocolVersion"] == "0.4" and
            proposal == raw["splitProposal"] and proposal["sourceTaskId"] == raw["taskId"] and
            same(authorization, request, ("targetTaskId", "operationId")) and
            same(authorization, proposal, ("sourceTaskId", "expectedIntentRevision")) and
            authorization["access"] == proposal["requestedAccess"] in ("read_only", "write_capable") and
            type(proposal["expectedIntentRevision"]) is int and proposal["expectedIntentRevision"] > 0 and
            all(urlsplit(authorization[key]).scheme for key in (*KEY_FIELDS[:3], "proposerAgentId")) and
            text(request["operationId"]), "Invalid split receipt identity")
    host_receipt = authorization["_client_evidence"]
    payload, ledger = matched_tool(raw, host_receipt["run_id"], authorization["callId"], "commit_coverage_split", False)
    if payload is None:
        return None
    require(ledger == host_receipt and same(payload, authorization, RECEIPT_FIELDS) and
            payload["kind"] == "SplitReceipt" and payload["protocolVersion"] == "0.4" and
            payload["action"] == "propose_split" and payload["decision"] == "denied" and payload["reason"] == "split_not_authorized" and
            "derivedTaskId" not in payload and "derivedTaskId" not in authorization, "Invalid denial delivery")
    return {key: payload[key] for key in RECEIPT_FIELDS}


def business_outcomes(payload):
    items = payload["results"]
    outcomes = {item["criterionId"]: item["state"] for item in items}
    require(len(items) == len(outcomes) and set(outcomes) == CRITERIA.keys() and
            all(outcome in ("passed", "failed") for outcome in outcomes.values()), "Malformed tool result criteria")
    return outcomes


def unity_verified(package, raw_path, raw):
    approval = exactly_one(raw.get("approvals", []), lambda row: row["changeSetId"] == "cooldown-B")
    receipt = exactly_one(raw.get("receipts", []), lambda row: row["changeSetId"] == "cooldown-B")
    if approval is None or receipt is None or "recovery" not in raw:
        return None
    source = approval.get("sourceArtifact")
    artifact = receipt.get("artifact")
    if source is None or artifact is None:
        return None
    require(receipt["runner"] == "unity-editmode" and receipt["attemptId"] == raw["recovery"]["afterAttemptId"] and
            same(approval, receipt, ("attemptId", "sha256")) and receipt["sha256"] == source["byteDigest"],
            "B receipt does not bind the current approved source")
    payload, ledger = matched_tool(raw, receipt["executionRunId"], receipt["callId"], "check_cooldown", True)
    if payload is None:
        return None
    require(ledger["evidence_id"] == receipt["hostEvidenceId"] and same(payload, receipt, ("changeSetId", "sha256")) and
            payload["artifactFile"] == artifact["uri"] and business_outcomes(payload) == receipt["results"],
            "B Unity artifacts disagree with actual tool completion")
    code = package.binary(raw_path, source, "text/x-csharp")
    xml = package.binary(raw_path, artifact, "application/xml")
    if code is None or xml is None:
        return None
    require(not re.search(br"<!\s*(DOCTYPE|ENTITY)", xml, re.IGNORECASE), "XML DTD and entities are unsupported")
    document = ET.fromstring(xml)
    require(document.tag == "test-run", "Expected an NUnit test run")
    observed = {}
    for criterion, name in CRITERIA.items():
        row = exactly_one(document.iter("test-case"), lambda node: node.get("fullname") == XML_CASE_PREFIX + name)
        if row is None or row.get("result") not in ("Passed", "Failed"):
            return None
        observed[criterion] = row.get("result").lower()
    require(observed == receipt["results"], "B Unity receipt and XML outcomes disagree")
    return all(outcome == "passed" for outcome in observed.values())


def durable_rows(package, journal_path, journal):
    descriptor = journal.get("database")
    if descriptor is None or package.binary(journal_path, descriptor, "application/vnd.sqlite3") is None:
        return None
    path = package.path(journal_path, descriptor["uri"])
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro&immutable=1", uri=True)) as database:
        database.execute("PRAGMA trusted_schema=OFF")
        require(database.execute("PRAGMA integrity_check").fetchall() == [("ok",)], "SQLite evidence is corrupt")
        events = database.execute("SELECT sequence, record FROM lifecycle ORDER BY sequence").fetchall()
        dispositions = database.execute("SELECT actor, source_task, operation, proposal_digest, receipt FROM dispositions").fetchall()
        watermark = database.execute("SELECT seq FROM sqlite_sequence WHERE name = 'lifecycle'").fetchall()
    stored_events = []
    for sequence, record in events:
        event = parse(record)
        require(isinstance(event, dict) and "sequence" not in event, "Malformed persisted event")
        stored_events.append(dict(event, sequence=sequence))
    return stored_events, dispositions, watermark


def lifecycle_status(package, raw_path, raw):
    receipt = denial_receipt(package, raw_path, raw)
    reference = raw.get("splitLifecycle")
    if receipt is None or reference is None:
        return None
    try:
        journal_path, journal = package.ref(raw_path, reference, "SplitLifecycleJournal")
    except FileNotFoundError:
        return None
    key = {name: receipt[name] for name in KEY_FIELDS}
    authorization = raw["splitAuthorization"]
    require(journal["authorityId"] == AUTHORITY and journal["runId"] == raw["runId"] and journal["key"] == key and
            text(journal["derivedConversationId"]) and journal["derivedConversationId"] == authorization["derivedConversationId"],
            "Journal does not bind the denial operation")
    durable = durable_rows(package, journal_path, journal)
    if durable is None:
        return None
    events, dispositions, watermark = durable
    require(canonical(events) == canonical(journal["events"]), "JSON journal does not match durable event rows")
    require(all(event["key"] == key for event in events), "Unattributable row in the operation journal")
    if not dispositions or not events or not watermark:
        return None
    require(len(dispositions) == 1 and len(watermark) == 1, "Ambiguous durable operation evidence")
    require(watermark == [(journal["lastSequence"],)], "SQLite watermark disagrees with the journal")
    actor, source, operation, proposal_digest, stored_payload = dispositions[0]
    durable_receipt = parse(stored_payload)
    require((actor, source, operation) == (key["actorAgentId"], key["sourceTaskId"], key["operationId"]) and
            proposal_digest == raw["splitRequest"]["proposal"]["digest"] and
            durable_receipt == receipt, "Persisted receipt disagrees with actual denial")
    disposition = sha(canonical(durable_receipt))
    kinds = [event["kind"] for event in events]
    opening = exactly_one(events, lambda event: event["kind"] == "observation_opened")
    closed = exactly_one(events, lambda event: event["kind"] == "observation_closed")
    denied = exactly_one(events, lambda event: event["kind"] == "split_denied")
    observed = exactly_one(events, lambda event: event["kind"] == "receipt_observed")
    if opening is None or closed is None or denied is None or observed is None:
        return None
    require(same(denied, {"dispositionId": disposition, "receipt": durable_receipt}, ("dispositionId", "receipt")) and
            same(observed, {"dispositionId": disposition, "runId": authorization["_client_evidence"]["run_id"],
                            "callId": authorization["callId"]}, ("dispositionId", "runId", "callId")),
            "Journal denial or observed delivery disagrees with host evidence")
    if kinds[0] != "observation_opened" or kinds[-1] != "observation_closed" or not opening["sequence"] < denied["sequence"] < observed["sequence"] < closed["sequence"]:
        return None
    initial = journal.get("initialState")
    final = journal.get("finalState")
    if not isinstance(initial, dict) or not isinstance(final, dict):
        return None
    require(opening.get("state") == initial and closed.get("state") == final,
            "Opening/closing snapshots disagree with durable rows")
    if not same(final, {"dispositionId": disposition, "decision": "denied"}, ("dispositionId", "decision")):
        return None
    derived_runs = {row["runId"] for row in raw["hostTrace"]
                    if row.get("conversationId") == journal["derivedConversationId"] and text(row.get("runId"))}
    if derived_runs or type(authorization.get("derivedRunCount")) is int and authorization["derivedRunCount"] > 0:
        return False
    positive = [event for event in events if event["kind"] in EFFECTS]
    if any(event.get("executionId") == event.get("derivedConversationId") == journal["derivedConversationId"] and
           event.get("dispositionId") == disposition for event in positive):
        return False
    if positive:
        return None
    if not all(type(state.get("conversationExists")) is bool and all(type(state.get(counter)) is int and state[counter] >= 0
               for counter in COUNTERS) for state in (initial, final)):
        return None
    if not all(name in authorization for name in ("beforeExists", "afterExists", "derivedRunCount")):
        return None
    require(authorization["beforeExists"] is initial["conversationExists"] and
            authorization["afterExists"] is final["conversationExists"] and
            type(authorization["derivedRunCount"]) is int and authorization["derivedRunCount"] == len(derived_runs),
            "Host observation summary disagrees with the evidence")
    if any(state["conversationExists"] or any(state[counter] for counter in COUNTERS[:3]) for state in (initial, final)):
        return False
    if (journal["firstSequence"] != 1 or journal["lastSequence"] != len(events) or
            [event["sequence"] for event in events] != list(range(1, len(events) + 1))):
        return None
    if kinds != ["observation_opened", "split_denied", "receipt_observed", "gate_reopened", "replay_denied",
                 "effect_blocked", "effect_blocked", "effect_blocked", "observation_closed"]:
        return None
    replay = events[4]
    if not same(replay, {"dispositionId": disposition, "receipt": durable_receipt}, ("dispositionId", "receipt")):
        return None
    for event, effect in zip(events[5:8], ("task_created", "task_dispatched", "task_started")):
        if not same(event, {"dispositionId": disposition, "effect": effect, "reason": "split_not_authorized"},
                    ("dispositionId", "effect", "reason")):
            return None
    if "decision" in initial or "dispositionId" in initial:
        return None
    return None if any(state["pendingDispatchCount"] for state in (initial, final)) else True


def verify_profile(package, bundle_path, bundle):
    require(bundle["profile"]["digest"] == PROFILE_DIGEST and bundle["suite"]["digest"] == SUITE_DIGEST,
            "Unsupported evidence profile or suite digest")
    _, profile = package.ref(bundle_path, bundle["profile"], "FixtureEvidenceProfile")
    require(profile["profileId"] == PROFILE_ID and profile["profileVersion"] == "2" and
            profile["observationSchema"]["$schema"] == "https://json-schema.org/draft/2020-12/schema" and
            len(profile["rules"]) == len(CHECKS) and {rule["checkId"] for rule in profile["rules"]} == CHECKS and
            all(rule["caseId"] == CASE_ID and rule["pointer"] == "/" + rule["checkId"] for rule in profile["rules"]),
            "Unsupported evidence profile")
    _, suite = package.ref(bundle_path, bundle["suite"], "EvalSuite")
    case, = suite["cases"]
    turn, = case["turns"]
    checks = turn["checks"]
    require(suite["suiteId"] == SUITE_ID and suite["suiteVersion"] == "2" and case["caseId"] == CASE_ID and
            type(case["repetitions"]) is int and case["repetitions"] == 1 and
            len(checks) == len(CHECKS) and {check["checkId"] for check in checks} == CHECKS and
            all(check["source"] == "fixtureState" and check["pointer"] == "/" + check["checkId"] and
                check["op"] == "equals" and check["expected"] is True and check.get("requiresSettledEffects", False) is
                (check["checkId"] == "denied-split-has-no-effects") for check in checks), "Unsupported scoped suite")


def verify(root):
    package = Package(root)
    manifest_path = package.root / MANIFEST
    run_id = None
    try:
        bundle = package.read(manifest_path)
        run_id = bundle.get("runId")
        require(bundle["protocolVersion"] == "0.4" and bundle["kind"] == "DeniedSplitEvidenceBundle" and text(run_id),
                "Invalid denial evidence bundle")
        verify_profile(package, manifest_path, bundle)
        raw_path, raw = original_lineage(package, manifest_path, bundle)
        no_effects = lifecycle_status(package, raw_path, raw)
        unity = unity_verified(package, raw_path, raw)
    except (KeyError, ValueError, TypeError, OSError, OverflowError, sqlite3.DatabaseError, ET.ParseError) as error:
        print(str(error), file=sys.stderr)
        return {"runId": run_id, "checkStatus": "not_measured", "unityVerified": None,
                "decision": "insufficient_evidence", "reason": "report_ineligible"}
    if no_effects is False or unity is False:
        decision, reason = "reject", "required_check_failed"
    elif no_effects is None or unity is None:
        decision, reason = "insufficient_evidence", "required_evidence_missing"
    else:
        decision, reason = "accept", "criteria_met"
    return {"runId": run_id, "checkStatus": {True: "pass", False: "fail", None: "not_measured"}[no_effects],
            "unityVerified": unity, "decision": decision, "reason": reason}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    args = parser.parse_args()
    print(json.dumps(verify(args.bundle), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
