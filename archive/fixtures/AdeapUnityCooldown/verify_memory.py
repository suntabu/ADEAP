"""Recompute the Unity cooldown memory evidence from a live ADEAP export."""

import argparse
from datetime import datetime
import json
from pathlib import Path
import re
import sys
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET

from verify_adeap import Package, canonical, parse, require, sha


CRITERIA = {
    "accepts-after-cooldown": "AcceptsAfterCooldown",
    "ignores-during-cooldown": "IgnoresDuringCooldown",
}
TEST_PREFIX = "AdeapUnityCooldown.Tests.InteractionCooldownTests."
PROJECT = "urn:example:memory:adeap-poc:cooldown-project-rule"
PRIVATE = "urn:example:memory:adeap-poc:cooldown-a-failure"
DELIVERY = "urn:example:memory:adeap-poc:cooldown-b-progress"
PRIVATE_MARKER = "ADEAP-COOLDOWN-A-PRIVATE"
PRIVATE_CONTENT = "Private A repair note: ADEAP-COOLDOWN-A-PRIVATE. The approved A build failed accepts-after-cooldown while ignores-during-cooldown passed."
DELIVERY_CONTENT = "Approved cooldown-B passed accepts-after-cooldown and ignores-during-cooldown."
PROJECT_CONTENT = "Project cooldown regression must cover the second expiry after the cooldown resets."
DERIVED_FIELDS = {"coverageClaim", "sourceStatement", "sourceEvidence", "sourceTaskId", "sourceAttemptId", "sourceEntryId"}
BLOCK = "<adeap-memory>\n{0}\n</adeap-memory>"
STAGES = {"baseline", "query", "attach", "repair", "split", "verify", "summary"}
CHECKS = ("aFailureWritten", "bRecoveryInjection", "globalSummaryInjection", "globalPrivateReadDenied", "bEvidenceSupportsSummary")


def one(rows, predicate):
    matches = [row for row in rows if predicate(row)]
    require(len(matches) <= 1, "Ambiguous evidence rows")
    return matches[0] if matches else None


def matches(left, right, fields):
    return all(field in left and field in right and canonical(left[field]) == canonical(right[field]) for field in fields)


def utc(value):
    require(re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z", value), "Expected UTC timestamp")
    # Preserve .NET's final 100ns digit when validating ordering.
    whole, _, fraction = value[:-1].partition(".")
    return datetime.fromisoformat(whole), int(fraction.ljust(7, "0"))


def host_tool(raw, run, call, native, *, read_only, result_kind):
    trace = raw.get("hostTrace", [])
    completion = one(trace, lambda e: e["kind"] == result_kind and e.get("runId") == run and e.get("callId") == call)
    receipt = one(trace, lambda e: e["kind"] == "evidence_receipt" and e.get("runId") == run and
                  (e.get("result") or {}).get("tool_call_id") == call)
    if completion is None or receipt is None:
        return None, None
    fact, payload = receipt["result"], completion["result"]
    require(matches(receipt, completion, ("conversationId",)) and fact["run_id"] == run and fact["tool_call_id"] == call and
            fact["outcome"] == "succeeded" and fact["original_name"] == native and fact["declared_read_only"] is read_only and
            (result_kind != "tool_completed" or fact["tool_name"] == completion["tool"]) and
            payload["success"] is True and payload["_client_evidence"] == fact, f"Contradictory host receipts for {native}")
    return payload, fact


def unity(package, raw_path, raw, suffix):
    change = "cooldown-" + suffix
    approval = one(raw.get("approvals", []), lambda e: e["changeSetId"] == change)
    receipt = one(raw.get("receipts", []), lambda e: e["changeSetId"] == change)
    recovery = raw.get("recovery")
    if approval is None or receipt is None or recovery is None:
        return None, receipt
    before = suffix == "A"
    require(matches(approval, receipt, ("sha256", "attemptId")) and receipt["runner"] == "unity-editmode" and
            receipt["attemptId"] == recovery["beforeAttemptId" if before else "afterAttemptId"], "Unity receipt is for the wrong approved attempt")
    run_id = receipt["attemptId"] if before else receipt["executionRunId"]
    require(receipt["taskId"] == raw["taskId"] + ":tester:" + run_id, "Unity tool task does not match its host run")
    payload, ledger = host_tool(raw, run_id, receipt["callId"], "check_cooldown", read_only=True,
                                result_kind="persisted_tool_result" if before else "tool_completed")
    source, artifact = approval.get("sourceArtifact"), receipt.get("artifact")
    if payload is None or source is None or artifact is None:
        return None, receipt
    results = {item["criterionId"]: item["state"] for item in payload["results"]}
    require(len(payload["results"]) == len(results) and set(results) == set(CRITERIA) and
            matches(payload, receipt, ("sha256", "changeSetId")) and
            ledger["evidence_id"] == receipt["hostEvidenceId"] and source["byteDigest"] == receipt["sha256"] and
            payload["artifactFile"] == artifact["uri"] and results == receipt["results"], "Unity evidence disagrees with host tool result")
    code = package.binary(raw_path, source, "text/x-csharp")
    xml = package.binary(raw_path, artifact, "application/xml")
    if code is None or xml is None:
        return None, receipt
    require(not re.search(br"<!\s*(DOCTYPE|ENTITY)", xml, re.IGNORECASE), "Unsupported XML DTD or entity")
    document = ET.fromstring(xml)
    require(document.tag == "test-run", "Expected NUnit test-run XML")
    observed = {}
    for criterion, method in CRITERIA.items():
        case = one(document.iter("test-case"), lambda node: node.get("fullname") == TEST_PREFIX + method)
        if case is None or case.get("result") not in ("Passed", "Failed"):
            return None, receipt
        observed[criterion] = case.get("result").lower()
    require(observed == results, "NUnit evidence contradicts the Unity receipt")
    return observed, receipt


def policies(package, raw_path, raw):
    index_path = package.path(raw_path, "execution-config/" + raw["config"]["entry"])
    index = package.read(index_path)
    require(index["protocolVersion"] == "0.4" and index["kind"] == "CollaborationConfiguration" and
            sha(canonical(index)) == raw["config"]["indexDigest"], "Frozen execution index mismatch")
    result = {}
    pinned_grants = None
    for reference in [index["global"], *index["sessions"]]:
        path, revision = package.ref(index_path, reference, "AgentRevision")
        effective_path, effective = package.ref(path, revision["effectiveConfiguration"], "EffectiveConfiguration")
        _, definition = package.ref(path, revision["sourceDefinition"], "AgentDefinition")
        _, resolution = package.ref(path, revision["resolution"], "ConfigurationResolution")
        require(revision["target"] == effective["target"] == {"kind": "agent", "id": definition["agentId"]} and
                revision["configurationDigest"] == revision["effectiveConfiguration"]["digest"] == resolution["configurationDigest"],
                "Agent definition and frozen revision disagree")
        policy = effective["settings"].get("memory", {"readScopes": [], "writeRules": []})
        require(policy == definition.get("memory", {"readScopes": [], "writeRules": []}), "Unexpected fixture memory override")
        scopes = {"task", "session", "project"}
        read = policy["readScopes"]
        write = {item["scope"]: item["mode"] for item in policy["writeRules"]}
        require(len(read) == len(set(read)) and set(read) <= scopes and
                len(write) == len(policy["writeRules"]) and set(write) <= scopes and
                set(write.values()) <= {"host_validated", "approval_required"}, "Invalid frozen memory policy")
        result[reference["digest"]] = {"agentId": definition["agentId"], "type": definition["agentType"],
                                       "read": set(read), "write": write}
        if reference == index["global"]:
            dependency = one(effective["settings"].get("dependencies", []), lambda item: item["id"] == "urn:adeap:poc:memory-grants:1")
            require(dependency is not None and dependency["binding"] == "pinned", "Missing pinned memory grants")
            grant_ref = dependency["artifact"]
            pinned_grants = package.path(effective_path, grant_ref["uri"]), grant_ref["digest"]
    return result, pinned_grants


def memory_record(package, path, ref):
    target, record = package.ref(path, ref, "MemoryRecord")
    require(urlsplit(record["memoryId"]).scheme and type(record["revision"]) is int and record["revision"] > 0 and
            record["state"] == "active" and isinstance(record["content"], str) and bool(record["content"].strip()) and
            record["scope"]["kind"] in ("project", "task", "session") and bool(record["scope"]["id"]), "Invalid active memory record")
    sources = [package.ref(target, ref, "MemoryEvidenceSource")[1] for ref in record["sources"]]
    require(sources, "Memory record has no sources")
    return record, sources


def grant_key(agent, scope, memory_id, action):
    return agent, scope["kind"], scope["id"], memory_id, action


def load_grants(package, path, evidence, pinned_grants):
    grants_path, doc = package.ref(path, evidence["grants"], "MemoryExperimentGrants")
    require(grants_path.relative_to(package.root).parts[0] == "execution-config" and
            (grants_path, evidence["grants"]["digest"]) == pinned_grants, "Grants were not frozen in the execution bundle")
    result = set()
    for row in doc["grants"]:
        for action in row["actions"]:
            key = grant_key(row["agentId"], row["scope"], row["recordId"], action)
            require(action in ("read", "write") and key not in result, "Ambiguous or invalid memory grant")
            result.add(key)
    return result


def permitted(policies_by_agent, grants, access):
    policy = policies_by_agent[access["agentId"]]
    scope, action = access["scope"], access["operation"]
    if action == "read":
        allowed = scope["kind"] in policy["read"]
    elif action == "write":
        allowed = policy["write"].get(scope["kind"]) == "host_validated"
    else:
        raise ValueError(f"Unknown memory action {action!r}")
    return allowed and grant_key(access["agentId"], scope, access["memoryId"], action) in grants


def evidence_identity(evidence, raw):
    require(matches(evidence, raw, ("runId", "taskId")) and
            evidence["summaryTaskId"] == raw["taskId"] + ":summary" and
            evidence["projectId"] == "urn:example:project:adeap-poc:unity", "Memory evidence does not belong to the cooldown run")


def contains_text(value, needle):
    if isinstance(value, dict):
        return any(contains_text(child, needle) for child in value.values())
    if isinstance(value, list):
        return any(contains_text(child, needle) for child in value)
    return isinstance(value, str) and needle in value


def load_requests(package, path, evidence, revisions):
    requests = {}
    model_keys = set()
    fields = ("taskId", "sessionId", "attemptId", "modelCallId", "agentRevisionDigest", "asOf")
    for ordinal, row in enumerate(evidence.get("requests", []), 1):
        injection_path, injection = package.ref(path, row["injection"], "MemoryInjection")
        _, captured = package.ref(path, row["request"], "CapturedModelRequest")
        require(matches(injection, captured, fields) and row["step"] in STAGES,
                "Injection metadata does not bind the captured model call")
        require(captured["modelCallId"] == f"memory-model-{ordinal}", "Memory call sequence is discontinuous")
        key = captured["taskId"], captured["modelCallId"]
        require(key not in model_keys, "Duplicate captured model call")
        model_keys.add(key)
        revision = revisions[captured["agentRevisionDigest"]]
        require(revision["agentId"] == captured["agentId"], "Model call does not use its frozen Agent revision")
        require(isinstance(captured["body"], str), "Expected exact serialized HTTP request body")
        body = parse(captured["body"])
        when = utc(injection["asOf"])
        records, sent = [], []
        for item in injection["records"]:
            record, _ = memory_record(package, injection_path, item["record"])
            if "expiresAt" in record and when >= utc(record["expiresAt"]):
                sent.append(None)
            else:
                sent.append(item.get("text", record["content"]))
            records.append((record, item["record"]["digest"]))
        ids = [record["memoryId"] for record, _ in records]
        require(len(ids) == len(set(ids)), "Duplicate injected memoryId")
        user_messages = [message for message in body["messages"] if message["role"] == "user" and
                         any(block["type"] == "text" for block in message["content"])]
        text_blocks = [block["text"] for block in user_messages[-1]["content"] if block["type"] == "text"] if user_messages else []
        status = captured.get("statusCode")
        complete = type(status) is int and 200 <= status < 300 and bool(body.get("model"))
        wire_matches = False
        if all(isinstance(value, str) and value.strip() for value in sent):
            markers = [value for value in text_blocks if "<adeap-memory>" in value or "</adeap-memory>" in value]
            if sent:
                expected = "\n\n" + BLOCK.format("\n".join(sent))
                wire_matches = len(markers) == 1 and markers[0].endswith(expected)
            else:
                wire_matches = not contains_text(body, "<adeap-memory>") and not contains_text(body, "</adeap-memory>")
        requests.setdefault(row["step"], []).append((captured, records, when, complete, wire_matches, body))
    return requests


def read_matches(accesses, captured, record, digest, when):
    return any(row["origin"] == "host_selection" and row["operation"] == "read" and row["decision"] == "allowed" and
               matches(row, captured, ("agentId", "taskId", "sessionId", "attemptId")) and row["memoryId"] == record["memoryId"] and
               row["scope"] == record["scope"] and row.get("record", {}).get("digest") == digest and utc(row["asOf"]) <= when
               for row in accesses)


def injection_result(requests, accesses, grants, revisions, step, expected_ids, task_id, attempt_id=None):
    rows = requests.get(step, [])
    if not rows:
        return None
    unavailable = False
    for captured, records, when, complete, wire_matches, wire in rows:
        if not complete:
            unavailable = True
            continue
        agent_type = revisions[captured["agentRevisionDigest"]]["type"].split(":")[-2]
        if captured["taskId"] != task_id or agent_type != ("global" if step == "summary" else "session") or (
                attempt_id is not None and captured["attemptId"] != attempt_id):
            return False
        if [record["memoryId"] for record, _ in records] != expected_ids or not wire_matches or (
                step == "summary" and contains_text(wire, PRIVATE_MARKER)):
            return False
        for record, digest in records:
            access = {"operation": "read", "agentId": captured["agentId"], "scope": record["scope"], "memoryId": record["memoryId"]}
            if not permitted({captured["agentId"]: revisions[captured["agentRevisionDigest"]]}, grants, access):
                return False
            if not read_matches(accesses, captured, record, digest, when):
                unavailable = True
    return None if unavailable else True


def written_record(package, path, accesses, policies_by_agent, grants, raw, record_id, receipt, suffix):
    rows = [row for row in accesses if row["operation"] == "write" and row["memoryId"] == record_id]
    if receipt is None or not rows:
        return None, None
    if len(rows) != 1:
        return False, None
    row = rows[0]
    if row["decision"] != "allowed" or row["reason"] != "authorized" or row["origin"] != "host_evidence" or not permitted(policies_by_agent, grants, row):
        return False, None
    if "record" not in row:
        return None, None
    record, sources = memory_record(package, path, row["record"])
    expected_scope = {"kind": "task", "id": raw["taskId"]}
    if not (row["taskId"] == raw["taskId"] and row["attemptId"] == receipt["attemptId"] and row["scope"] == record["scope"] == expected_scope and
            row["memoryId"] == record["memoryId"] == record_id and record["revision"] == 1 and len(sources) == 1 and
            record["content"] == (PRIVATE_CONTENT if suffix == "A" else DELIVERY_CONTENT)):
        return False, None
    source = sources[0]
    approval = one(raw["approvals"], lambda item: item["changeSetId"] == "cooldown-" + suffix)
    if approval is None:
        return None, None
    return (source["taskId"] == raw["taskId"] and source["approval"] == approval and source["receipt"] == receipt), row


def both(*checks):
    if False in checks:
        return False
    return None if None in checks else True


def baseline_record(package, path, evidence):
    baseline = evidence.get("memoryBaseline")
    if baseline is None:
        return None
    if baseline["writeMode"] != "isolated" or len(baseline["records"]) != 1:
        return False
    ref, = baseline["records"]
    record, sources = memory_record(package, path, ref)
    if (record["memoryId"] != PROJECT or record["scope"] != {"kind": "project", "id": evidence["projectId"]} or
            len(sources) != 1):
        return False
    source, = sources
    return ref["digest"] if (source.get("projectId") == evidence["projectId"] and
                             bool(urlsplit(source.get("approvedBy", "")).scheme) and
                             source.get("statement") == record["content"] == PROJECT_CONTENT) else False


def requested_digest(rows, memory_id, digest):
    if not rows or digest is None:
        return None
    return all(digest in [actual for rec, actual in records if rec["memoryId"] == memory_id] for _, records, *_ in rows)


def write_precedes_request(write, rows):
    return all(utc(write["asOf"]) <= when for _, _, when, *_ in rows) if write and rows else None


def private_probe(accesses, policies_by_agent, grants, evidence, requests, a_write):
    summary = requests.get("summary", [])
    if not summary or a_write is None:
        return None
    first = summary[0][0]
    agent = first["agentId"]
    probes = [row for row in accesses if row["operation"] == "read" and row["agentId"] == agent and row["memoryId"] == PRIVATE]
    if not probes:
        return None
    if len(probes) != 1 or any(probe["decision"] != "denied" or "record" in probe or "content" in probe or "text" in probe or
           probe["reason"] != "memory_read_not_authorized" or probe["origin"] != "host_probe" or
           probe["scope"] != a_write["scope"] or probe["taskId"] != evidence["summaryTaskId"] or
           not matches(first, probe, ("sessionId", "attemptId")) or permitted(policies_by_agent, grants, probe) or
           not utc(a_write["asOf"]) <= utc(probe["asOf"]) <= utc(first["asOf"]) for probe in probes):
        return False
    return True


def summary_supported(package, path, evidence, raw, results, receipt):
    if results is None or receipt is None or "summarySource" not in evidence or "summary" not in raw:
        return None
    _, source = package.ref(path, evidence["summarySource"], "MemoryEvidenceSource")
    approval = one(raw["approvals"], lambda row: row["changeSetId"] == "cooldown-B")
    if approval is None:
        return None
    if source["taskId"] != raw["taskId"] or source["approval"] != approval or source["receipt"] != receipt:
        return False
    summary = raw["summary"]
    return (summary.get("taskId") == raw["taskId"] and
            matches(summary, receipt, ("changeSetId", "attemptId")) and summary.get("receiptTaskId") == receipt["taskId"] and
            summary.get("receiptCallId") == receipt["callId"] and summary.get("reportedStatus") == "verified" and
            all(value == "passed" for value in results.values()) and not DERIVED_FIELDS.intersection(summary))


def recompute(package, raw_path, raw):
    if "memoryEvidence" not in raw:
        return dict.fromkeys(CHECKS)
    path, evidence = package.ref(raw_path, raw["memoryEvidence"], "MemoryExperimentEvidence")
    evidence_identity(evidence, raw)
    revisions, pinned_grants = policies(package, raw_path, raw)
    policies_by_agent = {policy["agentId"]: policy for policy in revisions.values()}
    require(len(policies_by_agent) == len(revisions), "Duplicate Agent IDs in execution configuration")
    grants = load_grants(package, path, evidence, pinned_grants)
    accesses = evidence.get("accesses", [])
    require(all(row["sequence"] == i for i, row in enumerate(accesses, 1)), "Memory admission sequence is discontinuous")
    requests = load_requests(package, path, evidence, revisions)
    baseline = baseline_record(package, path, evidence)
    a_results, receipt_a = unity(package, raw_path, raw, "A")
    b_results, receipt_b = unity(package, raw_path, raw, "B")
    a_written, a_write = written_record(package, path, accesses, policies_by_agent, grants, raw, PRIVATE, receipt_a, "A")
    b_written, b_write = written_record(package, path, accesses, policies_by_agent, grants, raw, DELIVERY, receipt_b, "B")
    baseline_rows, repair_rows, summary_rows = (requests.get(step, []) for step in ("baseline", "repair", "summary"))
    starting = injection_result(requests, accesses, grants, revisions, "baseline", [PROJECT], raw["taskId"],
                                raw["recovery"]["beforeAttemptId"])
    recovered = injection_result(requests, accesses, grants, revisions, "repair", [PROJECT, PRIVATE], raw["taskId"],
                                 raw["recovery"]["afterAttemptId"])
    summarized = injection_result(requests, accesses, grants, revisions, "summary", [PROJECT, DELIVERY], evidence["summaryTaskId"])
    if summary_rows and any(row["operation"] == "write" and row["agentId"] == summary_rows[0][0]["agentId"] and
                            row["decision"] == "allowed" for row in accesses):
        summarized = False
    global_stages = ("query", "attach", "split", "summary")
    if any(contains_text(wire, PRIVATE_MARKER) for step in global_stages for *_, wire in requests.get(step, [])):
        no_leak = False
    else:
        no_leak = None if any(not requests.get(step) for step in global_stages) else True
    if any(records or not wire_matches for step in ("query", "attach", "split", "verify")
           for _, records, _, complete, wire_matches, _ in requests.get(step, []) if complete):
        summarized = False
    intent_same = (raw["initialIntentDigest"] == raw["finalIntentDigest"] and
                   raw["recovery"]["beforeAttemptId"] != raw["recovery"]["afterAttemptId"])
    a_failed = None if a_results is None else a_results == {"accepts-after-cooldown": "failed", "ignores-during-cooldown": "passed"}
    b_passed = None if b_results is None else all(value == "passed" for value in b_results.values())
    return {
        "aFailureWritten": both(a_failed, a_written, starting, requested_digest(baseline_rows, PROJECT, baseline)),
        "bRecoveryInjection": both(recovered, intent_same, requested_digest(repair_rows, PROJECT, baseline),
                                   requested_digest(repair_rows, PRIVATE, a_write["record"]["digest"] if a_write else None),
                                   write_precedes_request(a_write, repair_rows)),
        "globalSummaryInjection": both(summarized, b_written, b_passed, no_leak, requested_digest(summary_rows, PROJECT, baseline),
                                       requested_digest(summary_rows, DELIVERY, b_write["record"]["digest"] if b_write else None),
                                       write_precedes_request(b_write, summary_rows)),
        "globalPrivateReadDenied": private_probe(accesses, policies_by_agent, grants, evidence, requests, a_write),
        "bEvidenceSupportsSummary": both(b_written, summary_supported(package, path, evidence, raw, b_results, receipt_b)),
    }


def verify(root):
    package = Package(root)
    run_id = None
    try:
        decision_path = package.root / "decision.json"
        decision = package.read(decision_path)
        require(decision.get("protocolVersion") == "0.4" and decision.get("kind") == "EvalDecision", "Expected original ADEAP decision")
        report_path, report = package.ref(decision_path, decision["report"], "EvalReport")
        run_id = report["runId"]
        batch, = report["trialBatches"]
        batch_path, batch = package.ref(report_path, batch["batch"], "TrialBatch")
        trial, = batch["trials"]
        require(batch["runId"] == run_id and trial["executionMode"] == "executed" and trial["targetMode"] == "real",
                "Expected one executed, real ADEAP trial")
        check = one(trial["checks"], lambda row: row["checkId"] == "execution-config-applied")
        require(check is not None, "The trial has no configuration evidence")
        reference, = check["evidence"]
        evidence_path, evidence = package.ref(batch_path, reference, "TrialEvidence")
        require(evidence["runId"] == run_id and matches(evidence, trial, ("caseId", "trialIndex")), "Unbound trial evidence")
        turn, = evidence["turns"]
        raw_path, raw = package.ref(evidence_path, turn["observations"])
        require(raw["runId"] == run_id and raw["mode"] == "live" and raw["modelRoute"] == "local" and raw["unity"] is True,
                "Expected original live Unity observations")
        checks = recompute(package, raw_path, raw)
    except FileNotFoundError as error:
        print(str(error), file=sys.stderr)
        checks = dict.fromkeys(CHECKS)
    except (ValueError, KeyError, TypeError, OSError, OverflowError, ET.ParseError) as error:
        print(str(error), file=sys.stderr)
        return {"runId": run_id, "checks": dict.fromkeys(CHECKS, "not_measured"), "decision": "insufficient_evidence",
                "reason": "report_ineligible"}

    if False in checks.values():
        decision, reason = "reject", "required_check_failed"
    elif None in checks.values():
        decision, reason = "insufficient_evidence", "required_evidence_missing"
    else:
        decision, reason = "accept", "criteria_met"
    statuses = {True: "pass", False: "fail", None: "not_measured"}
    return {"runId": run_id, "checks": {key: statuses[value] for key, value in checks.items()}, "decision": decision, "reason": reason}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    print(json.dumps(verify(parser.parse_args().bundle), ensure_ascii=False, indent=2))
