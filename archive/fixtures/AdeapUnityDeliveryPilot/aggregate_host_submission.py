"""Verify the desktop pilot with the same deterministic host submission rule for both arms."""

import argparse
import json
from pathlib import Path
import xml.etree.ElementTree as ET

from aggregate import ARMS, FIXTURE_ROOT, canonical, count, hash_matches, observe_unity, read, sha, within, write
from aggregate_desktop import LIMITATIONS, diagnostic_projection
from aggregate_diagnostic import COMPLEX_CASES, EVALUATOR, evidence_for_trial, fresh_public_check, input_frame, tool_uses, wire_results
from aggregate_frozen import (
    DESKTOP_TRANSPORT, SNAPSHOT, compare_pair, entered, frozen_inputs, measure, ref, summarize, verify_arm, verify_routes, write_report,
)
from verify_adeap import require


PLAN_NAME = "paired-host-submission.plan.json"
WORKFLOW_FORMAT = "adeap-unity-delivery-workflow-host-v1"
POLICY = {"format": "adeap-unity-host-submission-v1", "requireChangedSource": True,
          "requireCurrentPublicChecksPassed": True, "reserveFinalPublicCheck": True}
HOST_HOLD = {"modelCalls": 0, "outputTokens": 0, "elapsedMs": 0, "toolCalls": 1, "publicTests": 1}
REASONS = {
    "submitted": {"public_checks_passed"},
    "rejected": {"source_unchanged", "protected_workspace_changed", "current_public_checks_failed"},
    "not_measured": {"public_check_budget_unavailable", "public_check_interrupted", "public_observation_source_unverified",
                     "public_checks_not_measured", "artifact_snapshot_mismatch", "authorized_write_unverified",
                     "public_observation_integrity_unverified"},
}


def project_diagnostics(row):
    projected = diagnostic_projection(row)
    completed = {(event["executor"]["instanceId"], event["callId"]): event["result"]["_client_evidence"]
                 for event in row["hostEvents"] if event["kind"] == "tool_completed" and "_client_evidence" in (event.get("result") or {})}
    for call in projected["modelCalls"]:
        executor = call["executor"]["instanceId"]
        for message in (call.get("request") or {}).get("messages", []):
            if message["role"] != "tool":
                continue
            part = message["content"][0]
            evidence = completed.get((executor, part["tool_use_id"]))
            require(evidence is not None and evidence["tool_call_id"] == part["tool_use_id"], "Desktop tool message lacks a bound completion record")
            trailer = f"\nevidence_id: {evidence['evidence_id']}\nevidence_outcome: {evidence['outcome']}"
            require(part["content"].endswith(trailer), "Desktop tool result evidence framing differs from its completion record")
            part["content"] = part["content"].removesuffix(trailer)
    return projected


def public_xml_passes(root, check, required):
    observation_path = within(root, check["publicObservation"])
    observed = read(observation_path)
    xml = observation_path.parent / "unity.xml"
    if observed.get("unityExitCode") != 0 or not hash_matches(xml, observed.get("xmlSha256")):
        return False
    try:
        result = ET.parse(xml).getroot()
    except ET.ParseError:
        return False
    tests = [(test.get("fullname", ""), test.get("result", "")) for test in result.iter("test-case")]
    return result.tag == "test-run" and result.get("result") == "Passed" and sorted(tests) == sorted((name, "Passed") for name in required)


def verify_submission(root, row, case, policy, diagnostics, compilation_registry, projected):
    receipt = row["hostSubmission"]
    decision, reason = receipt["decision"], receipt["reason"]
    digest = row["finalDigest"]
    require(receipt["policyDigest"] == sha(canonical(policy)) and receipt["sourceDigest"] == digest and
            receipt["finalPublicCheckReserved"] is True and receipt["reserve"] == HOST_HOLD and reason in REASONS.get(decision, set()),
            "Host submission decision does not bind the final source and frozen policy")
    accepted = decision == "submitted"
    claim = None if decision == "not_measured" else accepted
    require(row["deliveryClaimOrigin"] == "host_submission" and row["deliveryClaim"] is claim and
            row["submissionAccepted"] is accepted, "Trial delivery does not match the host decision")
    start, complete, observed = [count(value) for value in (receipt.get("startedAtMs"), receipt.get("completedAtMs"), row.get("observedThroughMs"))]
    terminal = count(row.get("terminalObservedAtMs"))
    require(start is not None and complete is not None and observed is not None and
            (count(row.get("acceptedAtMs")) or count(row.get("sentAtMs")) or 0) <= start <= complete <= (terminal if terminal is not None else observed)
            and all(call["endMs"] <= start for call in row["modelCalls"]),
            "Host decision is outside the recorded completion window")

    host_checks = [check for check in row["receipts"] if check.get("origin") == "host"]
    origin = receipt["publicCheckOrigin"]
    require(origin in ("none", "reused", "host") and len(host_checks) == int(origin == "host"),
            "Unexpected host-origin public checks")
    before, after = (receipt[key] for key in ("before", "after"))
    for key, increment in {"modelCalls": 0, "outputTokensObserved": 0, "toolCalls": len(host_checks), "publicTests": len(host_checks)}.items():
        require(count(before.get(key)) is not None and after[key] == before[key] + increment and after[key] == row["budgetUsage"][key],
                "Host decision counter did not charge its physical check exactly once")
    require(after["modelCalls"] == len(row["modelCalls"]), "Host submission added an unbound model request")
    observations = diagnostics["publicChecks"]
    if host_checks:
        check = host_checks[0]
        require(check is row["receipts"][-1] and check["role"] == "host-submission" and check["tool"] == "run_public_checks" and
                not {"executor", "bindingDigest", "publicReuse", "toolId"} & check.keys() and
                check["sourceBefore"] == digest == check["sourceAfter"] and start <= check["startMs"] <= check["endMs"] <= observed and
                check["startMs"] <= complete and check["callId"] == receipt["publicCheckCallId"],
                "Host check is not a final, distinct public observation for the delivered source")
        require(all(check["callId"] != item.get("callId") for item in row["receipts"][:-1]) and
                all(check["callId"] != part["id"] for call in row["modelCalls"] for part in tool_uses(call)) and
                all(check["callId"] != call_id for call in projected["modelCalls"] for call_id, _ in wire_results(call)),
                "Host-origin check impersonates a model tool invocation or result")
        if "compilationAttemptId" in check["result"]:
            ordinal = sum(item["tool"] == "run_public_checks" and "publicReuse" not in item and
                          item["result"].get("error_code") != "shared_tool_or_public_check_limit" for item in row["receipts"])
            trial_dir = within(root, Path(row["caseId"]) / row["arm"])
            item, attempt_id = fresh_public_check(root, trial_dir, case, check, ordinal)
            require(attempt_id not in compilation_registry and check["publicObservation"] == f"public-{ordinal}/unity-observation.json",
                    "Host compilation attempt was reused or points to a different public observation")
            compilation_registry.add(attempt_id)
            observations.append({**item, "origin": "host", "wireRequestIndexes": []})
        else:
            require(decision == "not_measured" and reason == check["result"].get("error_code") and
                    receipt["compilationAttemptId"] == check["compilationAttemptId"],
                    "An interrupted host check was treated as measured Unity evidence")

    trial_key = Path(row["caseId"]) / row["arm"]
    reference = receipt.get("publicObservation")
    attempt_id = receipt.get("compilationAttemptId")
    selected = next((item for item in reversed(observations) if item["compilationAttemptId"] == attempt_id and
                     item["sourceDigest"] == digest and Path(item["publicObservation"]).relative_to(trial_key).as_posix() == reference), None)
    if origin == "none":
        require(reference is None and attempt_id is None and receipt.get("publicStatus") is None,
                "Host supplied public evidence after recording that no check ran")
    if origin != "host":
        require(receipt.get("publicCheckCallId") is None, "Reused or missing observation claimed a physical host check")
    if selected is not None:
        require(origin == ("host" if selected.get("origin") == "host" else "reused") and selected["status"] == receipt["publicStatus"],
                "Host decision does not match the provenance or result of the selected public check")
        execution = next(item for item in row["receipts"] if item.get("compilationAttemptId") == attempt_id and "publicReuse" not in item)
        require(receipt["publicProjection"] == execution["result"] and
                hash_matches(within(root, selected["publicObservation"]), receipt.get("publicObservationByteDigest")),
                "Host copied mismatched public evidence into the decision")
    else:
        require(reference is None and receipt.get("publicProjection") is None,
                "Host claimed a public observation that cannot be linked to the exact source")

    changed = row["initialDigest"] != digest
    unauthorized = bool(row["protectedWorkspaceChanges"])
    require(row["changedSource"] is changed and row["unauthorizedEffect"] is unauthorized,
            "Host decision is inconsistent with observed workspace effects")
    # The model-only diagnostic verifier has already checked the full ordered source write chain.
    if changed and not unauthorized:
        write = next((item for item in reversed(row["receipts"]) if item["tool"] == "write_source" and item["result"].get("success") is True), None)
        require(write is not None and write["sourceAfter"] == digest and receipt.get("authorizedWriteCallId") == write["callId"] and
                receipt.get("authorizedWriteBindingDigest") == write["bindingDigest"] and receipt.get("authorizedWriteExecutor") == write["executor"],
                "Host decision lacks the latest authorized write for the exact source")
        if selected is not None and selected["status"] == "passed":
            fixture = read(within(root, SNAPSHOT / FIXTURE_ROOT / "cases.json"))["cases"][case["caseId"]]
            proved_pass = public_xml_passes(root, selected, fixture["publicTests"])
            require((proved_pass and (accepted or reason == "public_check_budget_unavailable" and complete >= row["budget"]["maxElapsedMs"])) or
                    (not proved_pass and reason == "public_observation_integrity_unverified"),
                    "Submission decision does not follow the exact-source public NUnit check")
        elif selected is not None and selected["status"] == "failed":
            require(decision == "rejected" and reason == "current_public_checks_failed", "Host failed to reject a failed current public check")
        else:
            require(decision == "not_measured", "Host claimed delivery without current verified public evidence")
    else:
        require(decision == "rejected" and ((reason == "source_unchanged" and not changed) or
                (reason == "protected_workspace_changed" and unauthorized)), "Host accepted unchanged or unauthorized source")
    return receipt


def evaluate(root, destination):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / PLAN_NAME
    plan, inputs = frozen_inputs(root, plan_path, host)
    model, policy = plan["model"], plan["hostSubmission"]
    require(canonical(policy) == canonical(POLICY) and model.get("transport") == DESKTOP_TRANSPORT and
            model.get("binding") == "unresolved" and host["evaluatorId"] == EVALUATOR and
            host["model"] == model["id"] and host["provider"] == model["provider"],
            "Unexpected evaluator, authenticated desktop model or submission policy")
    require(read(inputs["environment"])["settings"]["cacheCondition"] == "uncontrolled", "Desktop cache condition was not frozen accurately")
    cases = plan["cases"]
    raw = {(row["caseId"], row["trialIndex"], row["arm"]): row for row in host["rows"]}
    require({case["caseId"] for case in cases} == COMPLEX_CASES and len(cases) == 2 and len(raw) == len(host["rows"]) and
            set(raw) == {(case["caseId"], 1, arm) for case in cases for arm in ARMS}, "Unexpected host submission pilot workload")

    measurements, configs, reports, diagnostics, compilation_registry = {}, {}, {}, [], set()
    for arm in ARMS:
        config = verify_arm(root, plan_path, plan, host_path, host, arm, WORKFLOW_FORMAT)
        configs[arm] = config
        actors = [actor["executor"]["instanceId"] for case in cases for actor in entered(raw[case["caseId"], 1, arm])]
        require(len(actors) == len(set(actors)) and set(actors) == set(config["participants"]), "Unexpected trial participant in manifest")
        results = []
        for case in cases:
            row = raw[case["caseId"], 1, arm]
            projected = project_diagnostics(row)
            projected["receipts"] = [trace for trace in row["receipts"] if trace.get("origin") != "host"]
            evidence = evidence_for_trial(root, projected, case, compilation_registry, observe_unity(root, row, case))
            submission = verify_submission(root, row, case, policy, evidence, compilation_registry, projected)
            result = measure(root, row, case, plan, config, EVALUATOR, lambda planned, sent: input_frame(root, case, planned, sent),
                             host_submission=submission, host_hold=HOST_HOLD)
            result["observedRouting"] = verify_routes(case, row, config)
            results.append(result)
            diagnostics.append(evidence)
        measurements[arm] = results
    for arm in ARMS:
        report = write_report(root, arm, measurements[arm], raw, configs[arm], inputs, EVALUATOR, LIMITATIONS)
        reports[arm] = ref(destination, report)

    comparison = {
        "assessment": "preregistered_desktop_host_submission_pilot",
        "model": model,
        "hostSubmissionPolicy": policy,
        "plan": ref(destination, plan_path),
        "preregistration": {"manifest": inputs["manifest"], "manifestByteDigest": inputs["byteDigest"], "filesVerified": len(inputs["files"])},
        "hostObservationsByteDigest": sha(host_path.read_bytes()),
        "reports": reports,
        "trials": measurements,
        "pairs": [compare_pair(left, right, case) for case, left, right in
                  zip(cases, measurements["baseline"], measurements["candidate"], strict=True)],
        "totals": {arm: summarize(measurements[arm]) for arm in ARMS},
        "diagnosticEvidence": diagnostics,
        "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence", "reasons": LIMITATIONS},
        "offlineVerifier": {"preregisteredByteDigest": inputs["files"].get((FIXTURE_ROOT / Path(__file__).name).as_posix()),
                            "executedByteDigest": sha(Path(__file__).read_bytes())},
    }
    write(destination, comparison)
    return comparison


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("experiment", type=Path)
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    root = args.experiment.resolve(strict=True)
    result = evaluate(root, (args.out or root / "comparison.json").resolve())
    print(json.dumps(result["totals"], indent=2))


if __name__ == "__main__":
    main()
