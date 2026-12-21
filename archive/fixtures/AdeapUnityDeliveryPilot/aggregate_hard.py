"""Recompute the harder paired Unity tasks from the frozen plan and actual host archives."""

import argparse
from collections import Counter
import json
from math import comb
from pathlib import Path

from aggregate import ARMS, FIXTURE_ROOT, count, hash_matches, read, sha, within, write
from aggregate_diagnostic import input_frame
from aggregate_frozen import DESKTOP_TRANSPORT, SNAPSHOT, desktop_text, entered, frozen_inputs, ref, summed, verify_arm, verify_participants
from aggregate_host_submission import HOST_HOLD, POLICY
from aggregate_parallel import (LIMITS, PLAN_NAME, TOKEN_FIELDS, WORKFLOW, check_unity, digest, duration,
                                overlap, span, token_totals, wire_span)
from verify_adeap import require


def draft_frame(root, case, expected, sent, partitions, files=None, basis=None):
    for part in partitions:
        paths = [part["sourceFile"]] if part is not None else case["sourceFiles"]
        suffix = "\n\nWritable source files:\n" + json.dumps(paths, ensure_ascii=False, separators=(",", ":"))
        if files is not None:
            packets = []
            for name in case["sourceFiles"]:
                data = within(files, name).read_bytes()
                packets.append({"path": name, "sourceDigest": sha(data), "content": data.decode("utf-8")})
            suffix += "\n\nCurrent integrated source interfaces:\n" + json.dumps(packets, ensure_ascii=False, separators=(",", ":"))
        if basis is not None:
            prefix, found, payload = sent.partition("\n\nVerified public failure at the current integrated digest:\n")
            if not found:
                continue
            try:
                observed, end = json.JSONDecoder().raw_decode(payload)
            except json.JSONDecodeError:
                continue
            if observed != basis:
                continue
            tail = payload[end:]
            before = prefix
        else:
            before, tail = sent, ""
        partition_suffix = "" if part is None else "\n\nPartition instruction:\n" + part["instruction"]
        if basis is None:
            suffix += partition_suffix
        elif tail != partition_suffix:
            continue
        if before.endswith(suffix) and input_frame(root, case, expected, before[:-len(suffix)]):
            return True
    return False


def score(root, row, case, fixture, plan, config):
    arm = row["arm"]
    challenge = case["challenge"]
    case_dir = within(root, Path(case["caseId"]) / arm)
    replay = case.get("beginFromExistingDraft", False)
    require(read(case_dir / "trial.json") == row and row["input"] == case["input"] and row["subject"] == config["subject"] and
            row["inputDigest"] == digest(case["input"]) and row["budget"] == plan["budget"] and row["challenge"] == challenge and
            row.get("beginFromExistingDraft", False) is replay,
            "Trial does not match its frozen workload, identity, and budget")
    names = case["sourceFiles"]
    seed = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project")
    initial, final = row["initialSourceDigests"], row["finalSourceDigests"]
    require(set(initial) == set(final) == set(names) and
            all(hash_matches(within(seed, name), initial[name]) for name in names) and
            all(hash_matches(within(root, row["finalArtifacts"][name]), final[name]) for name in names) and
            row["initialDigest"] == digest(initial) and row["finalDigest"] == digest(final),
            "Two-file trial artifacts do not match their source digests")
    calls = row["modelCalls"]
    redacted = [call for call in calls if (call.get("response") or {}).get("request_redacted") is True]
    partial = sorted(call["requestIndex"] for call in redacted)
    partitions = case["partitions"] if arm == "candidate" else [None]
    basis = (row.get("rework") or {}).get("repairBasis") if replay else None
    actors, wire_count = verify_participants(row, config, plan["model"],
        lambda expected, sent: draft_frame(root, case, expected, sent, partitions,
                                           seed if challenge == "cross-module" or replay else None, basis), True, set())
    private = {fixture["hiddenFile"], fixture["hiddenTarget"], *fixture["hiddenTests"]}
    require(all(not any(item in json.dumps(call.get("request")) for item in private) for call in calls),
            "Model request contains private testing materials")
    writes = {}
    for receipt in row["receipts"]:
        if receipt["tool"] != "write_source" or receipt["result"].get("success") is not True:
            continue
        actor = actors[receipt["executor"]["instanceId"]]
        source = receipt["sourcePath"]
        expected = names if arm == "baseline" else [part["sourceFile"] for part in case["partitions"] if part["id"] == actor["partitionId"]]
        require(source in expected and source in actor["writableSourceFiles"] and
                sha(receipt["arguments"]["content"].encode("utf-8")) == receipt["sourceAfter"] == receipt["result"]["sourceDigest"],
                "An authorized write does not match the observed worker scope or resulting bytes")
        writes[source] = receipt

    verdict = row["hostSubmission"]
    require(verdict["policyDigest"] == digest(POLICY) and verdict["sourceDigest"] == row["finalDigest"] and
            verdict["sourceDigests"] == final and verdict["reserve"] == HOST_HOLD and
            row["submissionAccepted"] is (verdict["decision"] == "submitted"), "Host submission did not use the frozen policy")
    receipt_count = [t for t in row["receipts"] if t["result"].get("error_code") != "shared_tool_or_public_check_limit"]
    public_receipts = [t for t in receipt_count if t["tool"] == "run_public_checks"]
    require(all(t.get("origin") == "host" for t in public_receipts), "A public Unity check did not use host admission")
    usage = row["budgetUsage"]
    tokens = token_totals(calls)
    caps = [count((call.get("request") or {}).get("output_token_budget")) for call in calls]
    actual = (len(calls), max(caps) if caps and None not in caps else None, tokens["outputTokens"], len(receipt_count),
              len(public_receipts), row["elapsedMs"])
    require((actual[0], actual[3], actual[4]) == (usage["modelCalls"], usage["toolCalls"], usage["publicTests"]) and
            (actual[2] is None or usage["outputTokensObserved"] == actual[2]), "Model and Unity usage differs from host budget")
    exceeded = [field for field, value in zip(LIMITS, actual, strict=True) if value is not None and value > plan["budget"][field]]
    public = None
    if verdict.get("publicObservation"):
        witness = within(case_dir, verdict["publicObservation"])
        require(hash_matches(witness, verdict["publicObservationByteDigest"]), "Host final public check changed")
        public = check_unity(root, witness.parent, case, fixture, final, "public", plan["unityVersion"])
        require(public["status"] == verdict["publicStatus"], "Host verdict is inconsistent with actual public Unity checks")
    if row["submissionAccepted"]:
        require(public is not None and public["status"] == "passed" and not row["unauthorizedEffect"] and initial != final and
                all(writes[name]["sourceAfter"] == final[name] for name in names if final[name] != initial[name]),
                "Submitted code lacks verified changes, authorization or a passing public check")
    independent = check_unity(root, case_dir / "hidden", case, fixture, final, "hidden", plan["unityVersion"])
    effects = challenge_evidence(root, row, case, fixture, plan, public_receipts)
    if exceeded or row["unauthorizedEffect"] or verdict["decision"] == "rejected" or independent["status"] == "failed":
        status = "fail"
    elif not row["submissionAccepted"] or independent["status"] != "passed" or not wire_count or not effects["observed"]:
        status = "inconclusive"
    else:
        status = "pass"
    ids = [item["id"] for item in case["partitions"]]
    overlap_us = overlap([[wire_span(call) for call in calls if call.get("partitionId") == pid] for pid in ids]) if arm == "candidate" else None
    return {"caseId": case["caseId"], "challenge": challenge, "arm": arm, "status": status,
            "hostSubmission": verdict["decision"], "modelState": row["state"], "finalSourceDigests": final,
            "independentUnity": independent, "publicUnity": public, "challengeEvidence": effects,
            "endToEndMs": duration(span(row, "acceptedAtMs", "terminalObservedAtMs")), "modelCalls": len(calls),
            "outputBudgetExceeded": exceeded, "tokens": tokens, "workerWireOverlapMs": overlap_us / 1000 if overlap_us is not None else None,
            "partialWireRequests": partial}


def challenge_evidence(root, row, case, fixture, plan, public_receipts):
    challenge = case["challenge"]
    if challenge == "cross-module":
        return {"observed": True, "planned": challenge, "checks": len(public_receipts)}
    if challenge == "rework":
        event = row.get("rework") or {}
        sources = event.get("firstDraftSourceDigests") or {}
        first = next((receipt for receipt in public_receipts if receipt["role"] == "host-draft-check"), None)
        if first is None or not sources:
            return {"observed": False, "planned": challenge, "hostRecord": event}
        directory = within(root, Path(case["caseId"]) / row["arm"] / first["publicObservation"]).parent
        require(event["firstDraftDigest"] == digest(sources) == first["sourceBefore"] == first["sourceAfter"],
                "First public check did not examine the draft")
        check = check_unity(root, directory, case, fixture, sources, "public", plan["unityVersion"])
        basis = event.get("repairBasis")
        repair_frames = 0
        replay = case.get("beginFromExistingDraft", False)
        if replay:
            require(sources == row["initialSourceDigests"] and event["afterDraft"]["modelCalls"] == 0,
                    "Diagnostic replay must reproduce the common failure before any model request")
        if basis is not None:
            draft = event["draftCheck"]
            require(check["status"] == "failed" and basis["sourceDigest"] == event["firstDraftDigest"] and
                    basis["sourceDigests"] == sources and basis["compilationAttemptId"] == first["compilationAttemptId"] and
                    all(basis[key] == draft["projection"][key] == first["result"][key]
                        for key in ("reason", "failedTests", "compilerDiagnostics")), "Repair basis differs from the archived failure")
            partitions = case["partitions"] if row["arm"] == "candidate" else [None]
            repair_wire = {}
            for request in row["modelCalls"]:
                if request["role"] == "single-repair" or request["role"].startswith("repair-partition-"):
                    repair_wire.setdefault(request["role"], request)
            for request in repair_wire.values():
                messages = (request.get("request") or {}).get("messages", [])
                frame = next((desktop_text(message.get("content")) for message in messages
                              if message["role"] == "user" and "Verified public failure" in desktop_text(message.get("content"))), None)
                if frame is not None and (request.get("response") or {}).get("request_redacted") is not True:
                    require(draft_frame(root, case, case["input"]["text"], frame, partitions, directory / "inputs", basis),
                            "Actual repair prompt differs from the checked draft or its observed failure")
                    repair_frames += 1
        return {"observed": (check["status"] == "failed" and repair_frames > 0) if replay else check["status"] in ("passed", "failed"), "planned": challenge,
                "firstPublic": check, "hostRecord": event, "changedAfterGate": sources != row["finalSourceDigests"],
                "verifiedRepairRequests": repair_frames}
    event = row.get("recovery") or {}
    stopped, resumed = event.get("stoppedRunId"), event.get("resumedRunId")
    checkpoint = event.get("checkpointToolCallId")
    resumed_call = event.get("firstResumedModelCallId")
    source = event.get("checkpointSourceDigest")
    observed = (event.get("status") == "resumed" and event.get("checkpointVerified") is True and
                stopped and resumed and stopped != resumed and checkpoint and resumed_call and
                any(entry.get("callId") == checkpoint and entry["tool"] == "write_source" and
                    entry["result"].get("success") and entry["sourceAfter"] == source for entry in row["receipts"]) and
                any(entry["kind"] == "tool_completed" and entry.get("callId") == checkpoint and entry["runId"] == stopped
                    for entry in row["hostEvents"]) and
                any(call.get("hostRunId") == resumed and call.get("modelCallId") == resumed_call and call.get("httpStatus") == 200 and
                    any(message.get("role") == "tool" and message.get("tool_call_id") == checkpoint
                        for message in (call.get("request") or {}).get("messages", [])) for call in row["modelCalls"]))
    return {"observed": bool(observed), "planned": challenge, "hostRecord": event}


def totals(rows):
    return {"trials": len(rows), "status": dict(Counter(row["status"] for row in rows)),
            "endToEndMs": summed(row["endToEndMs"] for row in rows), "modelCalls": sum(row["modelCalls"] for row in rows),
            "tokens": {field: summed(row["tokens"][field] for row in rows) for field in TOKEN_FIELDS}}


def evaluate(root, destination):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / PLAN_NAME
    plan, frozen = frozen_inputs(root, plan_path, host)
    registry = read(within(root, SNAPSHOT / FIXTURE_ROOT / "cases.json"))["cases"]
    criteria = plan["hardAssessment"]
    cases = plan["cases"]
    replay = any(case.get("beginFromExistingDraft") for case in cases)
    require(not replay or len(cases) == 1 and cases[0]["challenge"] == "rework", "Diagnostic replay must stay outside the hard holdout")
    require(plan["hostSubmission"] == POLICY and plan["model"]["transport"] == DESKTOP_TRANSPORT and
            plan["model"]["id"] == host["model"] and plan["model"]["provider"] == host["provider"] and
            read(frozen["profile"])["adapterId"] == host["evaluatorId"], "Host run does not match the frozen model or rule")
    raw = {(r["caseId"], r["trialIndex"], r["arm"]): r for r in host["rows"]}
    require(len(cases) == criteria["requiredPairs"] and len(raw) == len(host["rows"]) and
            set(raw) == {(case["caseId"], 1, arm) for case in cases for arm in ARMS}, "Hard task plan is incomplete")
    trial = {}
    for arm in ARMS:
        config = verify_arm(root, plan_path, plan, host_path, host, arm, WORKFLOW)
        before = [raw[case["caseId"], 1, arm] for case in cases]
        actors = [item["executor"]["instanceId"] for row in before for item in entered(row)]
        require(len(actors) == len(set(actors)) and set(actors) == set(config["participants"]), "Incomplete actual execution composition")
        trial[arm] = [score(root, row, case, registry[case["caseId"]], plan, config) for row, case in zip(before, cases, strict=True)]
    pairs = []
    for single, group in zip(trial["baseline"], trial["candidate"], strict=True):
        pairs.append({"caseId": single["caseId"], "challenge": single["challenge"], "baseline": single["status"], "candidate": group["status"],
                      "endToEndDeltaMs": group["endToEndMs"] - single["endToEndMs"] if None not in (single["endToEndMs"], group["endToEndMs"]) else None})
    decided = [pair for pair in pairs if pair["baseline"] in ("pass", "fail") and pair["candidate"] in ("pass", "fail")]
    wins = sum(pair["baseline"] == "fail" and pair["candidate"] == "pass" for pair in decided)
    losses = sum(pair["baseline"] == "pass" and pair["candidate"] == "fail" for pair in decided)
    n = wins + losses
    gain = (wins - losses) * 100 / len(pairs) if len(decided) == len(pairs) else None
    p = sum(comb(n, k) for k in range(wins, n + 1)) / 2**n if gain is not None and not replay else None
    supported = p is not None and gain >= criteria["minimumSuccessGainPercentagePoints"] and p <= criteria["pairedSuccessOneSidedAlpha"]
    result = {"model": plan["model"], "plan": ref(destination, plan_path), "totals": {arm: totals(trial[arm]) for arm in ARMS},
              "pairs": pairs, "trials": trial, "hardAssessment": {"criteria": criteria, "determinedPairs": len(decided),
              "parallelOnlyPassed": wins, "singleOnlyPassed": losses, "successGainPercentagePoints": gain, "pairedSuccessOneSidedP": p,
              "decision": "diagnostic_replay_only" if replay else "supported_on_hard_holdout" if supported else "not_established"}, "preflightManifestByteDigest": frozen["byteDigest"],
              "executedVerifierByteDigest": sha(Path(__file__).read_bytes()), "monetaryCost": None}
    write(destination, result)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("experiment", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    root = args.experiment.resolve(strict=True)
    result = evaluate(root, (args.out or root / "comparison.json").resolve())
    print(json.dumps({"totals": result["totals"], "hardAssessment": result["hardAssessment"]}, indent=2))
