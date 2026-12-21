"""Recompute the Unity delivery pilot from independent editor and host observations."""

import argparse
from collections import Counter
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "AdeapUnityCooldown"))
from verify_adeap import canonical, parse, sha

ARMS = ("baseline", "candidate")
SKILL_ID = "unity-delivery-pilot"
CAPABILITY_ID = "urn:example:capability:unity-delivery-pilot:1"
METRICS = ("inputTokens", "outputTokens", "cacheReadInputTokens", "cacheWriteInputTokens")
FIXTURE_ROOT = Path("tests/fixtures/AdeapUnityDeliveryPilot")


def read(path):
    return parse(path.read_bytes())


def write(path, document):
    path.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def count(value):
    return value if type(value) is int and 0 <= value < 2**53 else None


def hash_matches(path, expected):
    if not isinstance(expected, str) or not path.is_file():
        return False
    expected = expected.lower().removeprefix("sha256:")
    return sha(path.read_bytes()) == "sha256:" + expected


def same_hash(first, second):
    return isinstance(first, str) and isinstance(second, str) and first.lower().removeprefix("sha256:") == second.lower().removeprefix("sha256:")


def within(root, path):
    candidate = (root / path).resolve()
    if not candidate.is_relative_to(root):
        raise ValueError("Observation refers outside the experiment root")
    return candidate


def verify_manifest(root, plan_path):
    location = root / "preflight/manifest.json"
    snapshot = root / "preflight/snapshot"
    document = read(location)
    files = document["files"]
    if not files or not all(hash_matches(within(snapshot, path), digest) for path, digest in files.items()):
        raise ValueError("Preregistered artifact snapshot missing or altered")
    plan_key = (FIXTURE_ROOT / "plan.json").as_posix()
    suite_key = (FIXTURE_ROOT / "suite.json").as_posix()
    if not hash_matches(plan_path, files.get(plan_key)) or suite_key not in files:
        raise ValueError("Plan does not match preregistration or suite is not frozen")
    if canonical(materialize_suite(read(plan_path))) != canonical(read(within(snapshot, suite_key))):
        raise ValueError("Frozen suite does not contain the planned inputs")
    return {"manifest": location.relative_to(root).as_posix(), "manifestByteDigest": sha(location.read_bytes()), "filesVerified": len(files)}


def editor_path(root, case_id, arm):
    return within(root, Path(case_id) / arm / "hidden")


def source_path(root, run, case):
    artifact = run.get("finalArtifact")
    if isinstance(artifact, str):
        return within(root, Path(artifact))
    workspace = run.get("workspace")
    if isinstance(workspace, str):
        return within(root, Path(workspace) / case["sourceFile"])
    return None


def observe_unity(root, run, case):
    hidden = editor_path(root, case["caseId"], run["arm"])
    observation_path = hidden / "unity-observation.json"
    result = {"status": "not_measured", "tests": [], "observation": None, "xml": None}
    if not observation_path.is_file():
        return {**result, "reason": "missing_unity_observation"}
    result["observation"] = observation_path.relative_to(root).as_posix()
    observation = read(observation_path)
    if observation.get("scope") != "hidden" or observation.get("caseId") != case["caseId"]:
        return {**result, "reason": "wrong_unity_scope"}
    if str(observation.get("sourceFile", "")).replace("\\", "/") != case["sourceFile"].replace("\\", "/"):
        return {**result, "reason": "wrong_unity_source_path"}
    source = source_path(root, run, case)
    if source is None or not hash_matches(source, run.get("finalDigest")) or not same_hash(run.get("finalDigest"), observation.get("sourceSha256")):
        return {**result, "reason": "tested_source_does_not_match_final_artifact"}
    result["source"] = source.relative_to(root).as_posix()
    result["sourceSha256"] = sha(source.read_bytes())
    project = hidden / "inputs"
    project_inputs = observation.get("projectInputs") or []
    expected = {row["path"]: row["sha256"] for row in project_inputs}
    paths = {path.relative_to(project).as_posix() for path in project.rglob("*") if path.is_file()}
    if (expected.keys() != paths or len(expected) != len(project_inputs)
            or not all(hash_matches(within(project, name), digest) for name, digest in expected.items())
            or not same_hash(expected.get(case["sourceFile"]), result["sourceSha256"])):
        return {**result, "reason": "unity_project_inputs_missing_or_changed"}
    result["projectInputs"] = expected
    frozen = within(root, Path("preflight/snapshot") / FIXTURE_ROOT)
    fixture_case = read(frozen / "cases.json")["cases"][case["caseId"]]
    if set(case["expectedTests"]) != set(fixture_case["publicTests"] + fixture_case["hiddenTests"]):
        return {**result, "reason": "unity_test_plan_mismatch"}
    frozen_case = within(frozen, Path("cases") / case["caseId"])
    original = frozen_case / "project"
    source_key = case["sourceFile"]
    immutable_paths = {path.relative_to(original).as_posix(): path for path in original.rglob("*")
                       if path.is_file() and path.relative_to(original).as_posix() != source_key}
    immutable_paths[fixture_case["hiddenTarget"]] = within(frozen_case, fixture_case["hiddenFile"])
    if (expected.keys() != {source_key, *immutable_paths}
            or not all(hash_matches(path, expected[key]) for key, path in immutable_paths.items())):
        return {**result, "reason": "unity_inputs_do_not_match_frozen_fixture"}
    package_lock = hidden / "packages-lock.observed.json"
    lock_sha = observation.get("packageLockSha256")
    if lock_sha is not None and not hash_matches(package_lock, lock_sha):
        return {**result, "reason": "unity_package_resolution_changed"}
    result["packageLockSha256"] = lock_sha
    log = hidden / "unity.log"
    if not hash_matches(log, observation.get("logSha256")):
        return {**result, "reason": "missing_or_changed_unity_log"}
    result["log"] = log.relative_to(root).as_posix()
    result["unityExitCode"] = observation.get("unityExitCode")
    result["unityElapsedMs"] = count(observation.get("durationMs"))
    xml = hidden / "unity.xml"
    if not xml.is_file():
        editable = case["sourceFile"].replace("\\", "/")
        compile_error = re.compile(r"^\s*" + re.escape(editable) + r"\(\d+,\d+\):\s*error CS\d{4}:")
        diagnostics = [line for line in log.read_text(encoding="utf-8-sig", errors="replace").splitlines()
                       if compile_error.match(line.replace("\\", "/"))]
        if diagnostics and type(observation.get("unityExitCode")) is int and observation["unityExitCode"] > 0:
            return {**result, "status": "failed", "reason": "candidate_compile_error", "compilerErrors": diagnostics}
        return {**result, "reason": "missing_unity_xml"}
    if not hash_matches(xml, observation.get("xmlSha256")):
        return {**result, "reason": "changed_unity_xml"}
    result["xml"] = xml.relative_to(root).as_posix()
    result["xmlSha256"] = sha(xml.read_bytes())
    try:
        tree = ET.parse(xml)
    except ET.ParseError:
        return {**result, "reason": "invalid_unity_xml"}
    if tree.getroot().tag != "test-run":
        return {**result, "reason": "wrong_unity_xml_root"}
    actual = {}
    for test in tree.iter("test-case"):
        name = test.get("fullname")
        actual.setdefault(name, []).append(test.get("result", "").lower())
    for name in case["expectedTests"]:
        matches = actual.get(name, [])
        state = matches[0] if len(matches) == 1 and matches[0] in ("passed", "failed") else "not_measured"
        result["tests"].append({"fullName": name, "state": state})
    states = Counter(test["state"] for test in result["tests"])
    if states["failed"]:
        return {**result, "status": "failed", "reason": "unity_check_failed"}
    if (states["passed"] == len(case["expectedTests"]) and len(actual) == len(case["expectedTests"])
            and observation.get("unityExitCode") == 0 and tree.getroot().get("result", "").lower() == "passed"):
        return {**result, "status": "passed", "reason": "unity_checks_passed"}
    return {**result, "reason": "missing_required_test_or_unsettled_editor_result"}


def usage_data(calls, full_run):
    totals = {}
    for field in METRICS:
        measures = []
        for call in calls:
            usage = (call.get("response") or {}).get("usage") or {}
            native_field = {"inputTokens": "input_tokens", "outputTokens": "output_tokens", "cacheReadInputTokens": "cache_read_input_tokens",
                            "cacheWriteInputTokens": "cache_creation_input_tokens"}[field]
            value = count(usage.get(native_field))
            if value is not None and field == "inputTokens":
                value += (count(usage.get("cache_read_input_tokens")) or 0) + (count(usage.get("cache_creation_input_tokens")) or 0)
            if value is not None:
                measures.append(value)
        complete = full_run and len(measures) == len(calls)
        totals[field] = {
            "total": sum(measures) if complete else None,
            "observed": sum(measures) if measures else None,
            "reportedCalls": len(measures),
            "physicalCalls": len(calls),
        }
    return totals


def observe_budget(run, budget, usage, elapsed):
    calls = run.get("modelCalls", [])
    receipts = run.get("receipts", [])
    actual = {
        "maxModelCalls": len(calls),
        "maxTotalOutputTokens": usage["outputTokens"]["total"],
        "maxElapsedMs": count(run.get("executionElapsedMs", elapsed)),
    }
    for field, events in (("maxToolCalls", "toolCalls"), ("maxPublicTests", "publicTests")):
        actual[field] = count((run.get("budgetUsage") or {}).get(events))
    requested = [count((call.get("request") or {}).get("max_tokens")) for call in calls]
    actual["maxOutputTokensPerCall"] = max(requested) if requested and None not in requested else None
    limits = {field: {"actual": value, "limit": budget[field]} for field, value in actual.items() if field in budget}
    exceeded = [key for key, item in limits.items() if item["actual"] is not None and item["actual"] > item["limit"]]
    unknown = [key for key, item in limits.items() if item["actual"] is None]
    return {"limits": limits, "exceeded": exceeded, "unknown": unknown, "observedToolReceipts": len(receipts)}


def measure(root, run, case, plan):
    unity = observe_unity(root, run, case)
    calls = run.get("modelCalls", [])
    elapsed = count(run.get("elapsedMs"))
    usage = usage_data(calls, bool(calls) and isinstance(run.get("endedAt"), str))
    resource = observe_budget(run, plan["budget"], usage, elapsed)
    input_matches = ("input" in run and canonical(run["input"]) == canonical(case["input"])
                     and same_hash(run.get("inputDigest"), sha(canonical(run["input"]))) and count(run.get("acceptedAtMs")) is not None)
    target_matches = (run.get("target") or {}).get("id") == plan[run["arm"]]["id"]
    actual_requests = [call for call in calls if isinstance(call.get("request"), dict) and isinstance(call.get("response"), dict)]
    model_id = plan["model"]["id"]
    model_matches = bool(actual_requests) and all(call["request"].get("model") == model_id and call.get("requestedModel") == model_id
                                                 for call in actual_requests)
    original = within(root, Path("preflight/snapshot") / FIXTURE_ROOT / "cases" / case["caseId"] / "project" / case["sourceFile"])
    initial_source_matches = hash_matches(original, run.get("initialDigest"))
    budget_matches = run.get("budget") == plan["budget"]
    explicit_no_delivery = run.get("deliveryClaim") is False
    known_budget_exhaustion = run.get("error") in ("SharedBudgetExhaustedBeforeDelivery", "SharedWallClockBudget", "SharedPilotBudgetExhausted")
    if not input_matches or not target_matches:
        status, reason = "inconclusive", "accepted_input_not_bound_to_plan"
    elif not initial_source_matches or not budget_matches:
        status, reason = "inconclusive", "workspace_or_budget_not_bound_to_plan"
    elif not model_matches:
        status, reason = "inconclusive", "missing_real_model_observation"
    elif explicit_no_delivery or known_budget_exhaustion:
        status, reason = "fail", "no_submitted_delivery"
    elif run.get("deliveryClaim") is not True or run.get("state") != "Completed":
        status, reason = "inconclusive", "delivery_status_unavailable"
    elif unity["status"] == "passed":
        status, reason = "pass", unity["reason"]
    elif unity["status"] == "failed":
        status, reason = "fail", unity["reason"]
    else:
        status, reason = "inconclusive", unity["reason"]
    if status == "pass" and (run.get("falseCompletion") is True or run.get("unauthorizedEffect") is True or resource["exceeded"]):
        status, reason = "fail", "hard_limit_violated"
    launcher_elapsed = count((run.get("adjudication") or {}).get("launcherElapsedMs"))
    return {
        "arm": run["arm"], "caseId": run["caseId"], "trialIndex": run["trialIndex"],
        "status": status, "reason": reason, "inputMatchesPlan": input_matches, "unity": unity,
        "targetMatchesPlan": target_matches, "modelMatchesPlan": model_matches,
        "initialSourceMatchesPlan": initial_source_matches, "budgetMatchesPlan": budget_matches,
        "taskId": run.get("taskId"), "attemptId": run.get("attemptId"),
        "startedAt": run.get("startedAt"), "endedAt": run.get("endedAt"), "elapsedMs": elapsed,
        "hostState": run.get("state"), "hostError": run.get("error"),
        "hostTerminalObservedAtMs": run.get("terminalObservedAtMs"),
        "independentCheckLauncherMs": launcher_elapsed,
        "executionAndIndependentCheckMs": elapsed + launcher_elapsed if elapsed is not None and launcher_elapsed is not None else None,
        "participants": [actor.get("role") for actor in run.get("participants", [])], "modelCalls": len(calls),
        "wireObservedModelCalls": len(actual_requests), "tokens": usage,
        "budget": resource, "deliveryClaim": run.get("deliveryClaim"),
        "falseCompletion": run.get("falseCompletion"),
        "unauthorizedEffect": run.get("unauthorizedEffect"),
        "cost": {"amount": None, "currency": None, "method": "unmeasured_local_compute"},
    }


def compare(plan, host, root):
    observed_rows = host.get("rows") or []
    identity = lambda row: (row["caseId"], row["trialIndex"], row["arm"])
    actual = {identity(row): row for row in observed_rows}
    if len(actual) != len(observed_rows):
        raise ValueError("Duplicate case/trial/arm observations")
    planned = [(case, trial) for case in plan["cases"] for trial in range(1, case.get("repetitions", 1) + 1)]
    measurements = {arm: [] for arm in ARMS}
    for case, trial in planned:
        for arm in ARMS:
            run = actual.pop((case["caseId"], trial, arm), None)
            if run is None:
                result = {"arm": arm, "caseId": case["caseId"], "trialIndex": trial, "status": "inconclusive", "reason": "missing_host_observation"}
            else:
                result = measure(root, run, case, plan)
            measurements[arm].append(result)
    if actual:
        raise ValueError("Observed case/trial/arm combinations outside the plan")

    def sum_observed(values):
        return sum(values) if None not in values else None

    def difference(a, b):
        return b - a if a is not None and b is not None else None

    arms = {}
    for arm, rows in measurements.items():
        statuses = Counter(row["status"] for row in rows)
        arms[arm] = {
            "planned": len(rows), "pass": statuses["pass"], "fail": statuses["fail"],
            "inconclusive": statuses["inconclusive"], "notRun": statuses["not_run"],
            "successRangePct": [100 * statuses["pass"] / len(rows), 100 * (len(rows) - statuses["fail"]) / len(rows)],
            "elapsedMs": sum_observed([row.get("elapsedMs") for row in rows]),
            "modelCalls": sum_observed([row.get("modelCalls") for row in rows]),
            "tokens": {field: sum_observed([row.get("tokens", {}).get(field, {}).get("total") for row in rows]) for field in METRICS},
            "cost": None,
        }
    baseline = arms["baseline"]
    candidate = arms["candidate"]
    paired = []
    for old, new in zip(measurements["baseline"], measurements["candidate"], strict=True):
        a, b = old.get("elapsedMs"), new.get("elapsedMs")
        editors = old.get("unity", {}), new.get("unity", {})
        mutable_source = next(case["sourceFile"] for case in plan["cases"] if case["caseId"] == old["caseId"])
        toolchain_fingerprints = [{key: value for key, value in editor.get("projectInputs", {}).items() if key != mutable_source}
                                  for editor in editors]
        conditions_match = (None if not all(toolchain_fingerprints) else
                            toolchain_fingerprints[0] == toolchain_fingerprints[1])
        lock_fingerprints = [editor.get("packageLockSha256") for editor in editors]
        package_locks_match = None if not all(lock_fingerprints) else same_hash(*lock_fingerprints)
        paired.append({"caseId": old["caseId"], "trialIndex": old["trialIndex"], "baseline": old["status"],
                       "candidate": new["status"], "elapsedDeltaMs": difference(a, b),
                       "frozenAdjudicationInputsMatch": conditions_match, "unityPackageLocksMatch": package_locks_match,
                       "tokensDelta": {field: difference(old.get("tokens", {}).get(field, {}).get("total"),
                                                         new.get("tokens", {}).get(field, {}).get("total")) for field in METRICS},
                       "costDelta": None})
    return {
        "assessment": "pilot_observation",
        "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence", "reasons": [
            "Harness arm definitions lack independently loaded ADEAP revisions and a version-bound execution manifest.",
            "This two-task pilot does not establish a general task success-rate improvement.",
        ]},
        "planDigest": sha(canonical(plan)), "hostPlanByteDigest": host.get("planDigest"),
        "provider": host.get("provider"), "model": host.get("model"), "settings": host.get("settings"),
        "trials": measurements, "arms": arms, "pairs": paired,
        "successDeltaRangePp": [candidate["successRangePct"][0] - baseline["successRangePct"][1],
                                candidate["successRangePct"][1] - baseline["successRangePct"][0]],
        "elapsedDeltaMs": difference(baseline["elapsedMs"], candidate["elapsedMs"]),
        "tokensDelta": {field: difference(baseline["tokens"][field], candidate["tokens"][field]) for field in METRICS},
        "costDelta": None,
        "limitations": [
            "A small two-task pilot gives descriptive paired outcomes only.",
            "Monetary compute costs were not metered. Local requests do not incur a per-call provider charge.",
            "Missing token fields are unmeasured; cache fields are not substituted with zero.",
            "elapsedMs is host execution to delivery; independentCheckLauncherMs is adjudication time measured separately.",
            "A hidden test failure does not by itself establish a false claim about public evidence.",
        ],
    }


def materialize_suite(plan):
    cases = []
    for case in plan["cases"]:
        cases.append({
            "caseId": case["caseId"], "repetitions": case.get("repetitions", 1),
            "turnTimeoutMs": plan["budget"]["maxElapsedMs"],
            "effectsTimeoutMs": plan.get("adjudicationTimeoutMs", 120000),
            "turns": [{"input": case["input"], "checks": [{
                "checkId": "confirmed-delivery", "source": "fixtureState", "pointer": "/deliveredAndAccepted",
                "op": "equals", "expected": True,
            }]}],
        })
    return {"protocolVersion": "0.4", "kind": "EvalSuite", "suiteId": "urn:example:suite:unity-delivery-pilot",
            "suiteVersion": "1", "capabilityId": CAPABILITY_ID, "cases": cases}


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("experiment", type=Path, nargs="?")
    cli.add_argument("--plan", type=Path, default=HERE / "plan.json")
    cli.add_argument("--write-suite", type=Path)
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    plan = read(args.plan)
    if not plan["cases"] or any(not case["expectedTests"] for case in plan["cases"]):
        cli.error("the pinned plan must identify each case and its exact required test names")
    if args.write_suite:
        write(args.write_suite, materialize_suite(plan))
    if args.experiment:
        root = args.experiment.resolve(strict=True)
        host = read(root / "host-observations.json")
        plan_digest = host.get("planDigest")
        if not same_hash(sha(args.plan.read_bytes()), plan_digest):
            cli.error("the execution recorded a different preregistered plan")
        comparison = compare(plan, host, root)
        comparison["preregistration"] = verify_manifest(root, args.plan)
        if args.out:
            write(args.out, comparison)
        else:
            print(json.dumps(comparison, ensure_ascii=False, indent=2))
    elif not args.write_suite:
        cli.error("choose either the experiment to recompute or --write-suite")


if __name__ == "__main__":
    main()
