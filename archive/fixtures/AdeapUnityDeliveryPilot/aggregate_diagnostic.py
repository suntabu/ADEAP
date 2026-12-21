"""Independently recompute the diagnostic-feedback pilot and compare the same complex tasks with v2."""

import argparse
import difflib
import json
from pathlib import Path
import re
import unicodedata

from aggregate import ARMS, FIXTURE_ROOT, METRICS, canonical, hash_matches, read, same_hash, sha, within, write
from aggregate_frozen import (EVALUATOR as PREVIOUS_EVALUATOR, PLAN_NAME as PREVIOUS_PLAN, SNAPSHOT,
                              compare_pair, delta, entered, frozen_inputs, measure, prepare, ref, summarize,
                              verify_arm, verify_routes, write_report)
from verify_adeap import require


EVALUATOR = "urn:libicrabot:evaluator:unity-delivery-frozen-pilot:v3"
PLAN_NAME = "paired-v3.plan.json"
COMPLEX_CASES = {"checkpoint-restore", "round-handoff"}
REVIEWS = {"review", "rereview"}
ERROR = re.compile(r"^(?P<file>[^:(\r\n]+?)(?:\((?P<line>[0-9]+)(?:,(?P<column>[0-9]+))?\))?: error (?P<code>CS[0-9]+): (?P<message>.+)$")
ABSOLUTE_PATH = re.compile(r"(?i)(?:[A-Z]:[\\/]|\\\\|(?<![A-Za-z0-9_.\\/])[/\\][A-Za-z0-9_.~])")


def text_blocks(request):
    return [block["text"] for message in request.get("messages", []) for block in message.get("content", [])
            if block.get("type") == "text" and isinstance(block.get("text"), str)]


def tool_uses(call):
    return [part for part in (call.get("response") or {}).get("content", []) if part.get("type") == "tool_use"]


def wire_results(call):
    for message in (call.get("request") or {}).get("messages", []):
        for part in message.get("content", []):
            if part.get("type") == "tool_result" and isinstance(part.get("content"), str):
                yield part["tool_use_id"], json.loads(part["content"])


def receipt_result(value):
    return {key: field for key, field in value.items() if key != "_client_evidence"}


def previous_diagnosis(previous_root):
    raw_path = previous_root / "host-observations.json"
    host = read(raw_path)
    rows = []
    for row in host["rows"]:
        if row["caseId"] not in COMPLEX_CASES or row["arm"] not in ARMS:
            continue
        public = []
        for tool in row["receipts"]:
            if tool["tool"] != "run_public_checks":
                continue
            wire = [{"requestIndex": call["requestIndex"], "result": receipt_result(result)} for call in row["modelCalls"]
                    for call_id, result in wire_results(call) if tool["callId"] == call_id]
            public.append({"callId": tool["callId"], "role": tool["role"], "sourceDigest": tool["sourceBefore"],
                           "rawCompilerErrors": (tool.get("unity") or {}).get("compilerErrors", []), "wire": wire,
                           "publicReuse": tool.get("publicReuse")})
        stages = []
        for stage in row["stageReceipts"]:
            phase = stage["phase"]
            calls = [call for call in row["modelCalls"] if call["role"] == phase]
            if not calls:
                continue
            system = calls[0].get("request", {}).get("system", "")
            prompt = "\n".join(text_blocks(calls[0].get("request", {})))
            actions = [{"requestIndex": call["requestIndex"], "stopReason": (call.get("response") or {}).get("stop_reason"),
                        "tools": [{"name": tool["name"], "path": tool.get("input", {}).get("path")} for tool in tool_uses(call)]}
                       for call in calls]
            stages.append({"phase": phase, "state": stage["state"], "error": stage.get("error"),
                           "sourceBefore": stage["sourceBefore"], "sourceAfter": stage["sourceAfter"],
                           "trigger": stage.get("trigger"), "actions": actions,
                           "sourceAlreadyInline": "Review this exact current source (" in prompt,
                           "dependencyAlreadyInline": "Read-only dependency " in prompt,
                           "toldToReadSource": "Read the current source once" in system,
                           "deliveryMarkersInSystem": all(mark in system for mark in ("SUBMITTED", "NOT_SUBMITTED")),
                           "reviewMarkersInSystem": all(mark in system for mark in ("APPROVED", "CHANGES_REQUESTED")),
                           "compilerDetailInFirstPrompt": any(code in prompt for code in ("CS0200", "CS1061"))})
        rows.append({"caseId": row["caseId"], "arm": row["arm"], "stages": stages, "publicChecks": public})
    require(len(rows) == 4, "Expected four v2 complex-trial records")
    return {"previousHostByteDigest": sha(raw_path.read_bytes()), "trials": rows}


def diagnostic_records(log, allowed_files, capture):
    if capture.get("unityExitCode") != 1:
        return []
    lines = set(log.read_text(encoding="utf-8-sig", errors="replace").splitlines())
    records = []
    for line in capture.get("compilerErrors", []):
        if line not in lines:
            continue
        match = ERROR.fullmatch(line)
        if not match:
            continue
        file = match["file"].strip().replace("\\", "/")
        message = match["message"]
        if file not in allowed_files or ABSOLUTE_PATH.search(message) or any(unicodedata.category(char) == "Cc" for char in message):
            continue
        diagnostic = {"file": file, "code": match["code"], "message": message}
        for field in ("line", "column"):
            if match[field] is not None:
                value = int(match[field])
                if value > 0:
                    diagnostic[field] = value
        if diagnostic not in records:
            records.append(diagnostic)
    return records


def fresh_public_check(root, trial_dir, case, tool, ordinal):
    check_dir = trial_dir / f"public-{ordinal}"
    archived = check_dir / "unity-observation.json"
    log = check_dir / "unity.log"
    observation = read(archived)
    unity = tool["unity"]
    result = tool["result"]
    attempts = result["compilationAttemptId"]
    require(observation["scope"] == "public" and observation["caseId"] == case["caseId"] and
            observation["sourceFile"].replace("\\", "/") == case["sourceFile"] and
            observation["unityVersion"] == unity["unityVersion"] and observation["status"] == unity["status"] == result["status"],
            "Public diagnostics are not attributable to the planned Unity check")
    require(isinstance(attempts, str) and attempts.startswith("urn:adeap-pilot:unity-compile:") and
            tool["compilationAttemptId"] == attempts,
            "Compilation attempt ID does not bind to the real public tool receipt")
    digest = tool["sourceBefore"]
    captured_source = check_dir / "inputs" / case["sourceFile"]
    require(same_hash(observation["sourceSha256"], digest) and same_hash(unity["sourceSha256"], digest) and
            result["sourceDigest"] == digest == tool["sourceAfter"] and hash_matches(captured_source, digest) and
            hash_matches(log, observation["logSha256"]) and unity["logSha256"] == observation["logSha256"],
            "Public diagnostic log or source bytes do not match the attempt")
    fixture_root = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project")
    frozen = {path.relative_to(fixture_root).as_posix(): path for path in fixture_root.rglob("*") if path.is_file()}
    recorded = {item["path"]: item["sha256"] for item in observation["projectInputs"]}
    require(frozen.keys() == recorded.keys() and len(recorded) == len(observation["projectInputs"]) and
            all(hash_matches(within(check_dir / "inputs", path), value) for path, value in recorded.items()) and
            all(hash_matches(path, recorded[key]) for key, path in frozen.items() if key != case["sourceFile"]),
            "Public Unity inputs include unregistered or modified fixture data")
    allowed = {case["sourceFile"], *case.get("readOnlySources", [])}
    diagnostics = diagnostic_records(log, allowed, observation)
    require(result["compilerDiagnostics"] == diagnostics, "Model-facing diagnostics differ from attributed public Unity log errors")
    public_xml = check_dir / "unity.xml"
    compiled = observation.get("unityExitCode") in (0, 2) and hash_matches(public_xml, observation.get("xmlSha256"))
    return {"role": tool["role"], "callId": tool["callId"], "compilationAttemptId": attempts, "sourceDigest": digest,
            "source": captured_source.relative_to(root).as_posix(), "publicObservation": archived.relative_to(root).as_posix(),
            "log": log.relative_to(root).as_posix(), "status": result["status"], "diagnostics": diagnostics,
            "compiled": compiled if compiled or diagnostics else None}, attempts


def source_writes(row):
    writes = []
    source = row["initialDigest"]
    for tool in row["receipts"]:
        require(tool["sourceBefore"] == source, "Workspace source mutated outside the ordered tool receipts")
        new_source = tool["sourceAfter"]
        if tool["tool"] == "write_source" and tool["result"].get("success") is True:
            content = tool["arguments"]["content"].encode("utf-8")
            require(sha(content) == new_source and tool["result"]["sourceDigest"] == new_source,
                    "Write receipt bytes do not match the before/after source chain")
            writes.append({"role": tool["role"], "callId": tool["callId"], "beforeDigest": source,
                           "afterDigest": new_source, "changed": source != new_source})
        else:
            require(source == new_source, "Non-write tool changed source")
        source = new_source
    require(source == row["finalDigest"], "Final source is not reached by observed writes")
    return writes


def seed_path(root, case):
    return within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project")


def dependency_packets(root, case):
    project = seed_path(root, case)
    packets = []
    for name in case["readOnlySources"]:
        data = within(project, name).read_bytes()
        packets.append({"path": name, "sourceDigest": sha(data), "content": data.decode("utf-8")})
    return packets


def input_frame(root, case, planned, sent, additional=None):
    prefix = planned + "\n\nAuthorized read-only source interfaces:\n"
    if not sent.startswith(prefix):
        return False
    try:
        actual, end = json.JSONDecoder().raw_decode(sent[len(prefix):])
    except json.JSONDecodeError:
        return False
    suffix = sent[len(prefix) + end:]
    return actual == dependency_packets(root, case) and (suffix == "" if additional is None else suffix.startswith(additional))


def prompt_packet(first_request, marker):
    frames = [body.split(marker, 1)[1] for body in text_blocks(first_request) if marker in body]
    require(len(frames) == 1, "Expected exactly one declared packet in the actual request")
    return json.JSONDecoder().raw_decode(frames[0])[0]


def verify_review_and_repair(root, row, case, public, writes):
    calls = row["modelCalls"]
    stages = {stage["phase"]: stage for stage in row["stageReceipts"]}
    dependency_digests = [{"path": part["path"], "sourceDigest": part["sourceDigest"]}
                          for part in dependency_packets(root, case)]
    attempt_checks = {item["compilationAttemptId"]: item for item in public}
    prompts = []
    for phase in ("review", "rereview", "rework"):
        stage = stages.get(phase)
        if stage is None:
            continue
        physical = [call for call in calls if call["role"] == phase and isinstance(call.get("request"), dict)]
        field = "repairBasis" if phase == "rework" else "sharedReview"
        packet = stage[field]
        require(stage["sourceBefore"] == packet["sourceDigest"], "Phase consumes a stale source packet")
        selected = packet.get("publicEvidence")
        if selected is not None:
            source = attempt_checks[selected["compilationAttemptId"]]
            require(selected["sourceDigest"] == source["sourceDigest"] == packet["sourceDigest"] and
                    selected["compilerDiagnostics"] == source["diagnostics"] and selected["status"] == source["status"],
                    "Phase carried a public result for the wrong compilation attempt or source")
        if not physical:
            prompts.append({"phase": phase, "observed": False, "sourceDigest": packet["sourceDigest"]})
            continue
        first = physical[0]["request"]
        marker = "\n\nRepair basis for the current source:\n" if phase == "rework" else "\n\nShared evidence for this digest:\n"
        require(prompt_packet(first, marker) == packet, "Frozen phase packet was not sent to the model")
        if phase in REVIEWS:
            snapshot = prompt_packet(first, "\n\nExact current source snapshot:\n")
            require(snapshot["path"] == case["sourceFile"] == packet["sourceFile"] and snapshot["sourceDigest"] == packet["sourceDigest"] and
                    sha(snapshot["content"].encode("utf-8")) == packet["sourceDigest"] == stage["sourceAfter"] and
                    packet["dependencyDigests"] == dependency_digests, "Review did not receive the exact frozen dependency and source snapshot")
        prompts.append({"phase": phase, "observed": True, "firstRequestIndex": physical[0]["requestIndex"],
                        "sourceDigest": packet["sourceDigest"], "publicEvidence": selected,
                        "decision": stage.get("reviewDecision"), "trigger": stage["trigger"]})
    if "rereview" in stages:
        require("review" in stages and stages["review"]["sourceBefore"] != stages["rereview"]["sourceBefore"],
                "Source digest did not change before re-review")
    transition = row.get("repairTransition")
    if transition and "rework" in stages:
        work = stages["rework"]
        require((work["sourceBefore"], work["sourceAfter"]) == (transition["beforeDigest"], transition["afterDigest"]),
                "Repair transition is not tied to its actual execution boundaries")
        for id_key, source_key in (("beforeCompilationAttemptId", "beforeDigest"), ("afterCompilationAttemptId", "afterDigest")):
            if transition.get(id_key):
                require(attempt_checks[transition[id_key]]["sourceDigest"] == transition[source_key],
                        "Repair transition names a compilation of a different source digest")
        if transition["disposition"] == "changed_rereview":
            require(any(item["role"] == "rework" and item["changed"] and item["afterDigest"] == transition["afterDigest"]
                        for item in writes), "Claimed repair has no corresponding write")
        else:
            require(transition["beforeDigest"] == transition["afterDigest"] and "rereview" not in stages,
                    "No-op repair did not stop before a duplicate review")
    return prompts


def source_diff(old, new, before, after):
    return list(difflib.unified_diff(old.decode("utf-8-sig").splitlines(), new.decode("utf-8-sig").splitlines(),
                                     fromfile=before, tofile=after, lineterm=""))


def evidence_for_trial(root, row, case, compilation_registry, independent=None):
    trial_dir = within(root, Path(row["caseId"]) / row["arm"])
    receipts = row["receipts"]
    calls = row["modelCalls"]
    fixture = read(within(root, SNAPSHOT / FIXTURE_ROOT / "cases.json"))["cases"][case["caseId"]]
    private_identifiers = {fixture["hiddenFile"], fixture["hiddenTarget"], *fixture["hiddenTests"]}
    require(all(not any(private in json.dumps(call.get("request")) for private in private_identifiers) for call in calls),
            "A physical model request exposes unapproved private fixture identifiers")
    tools_in_reviews = [tool for call in calls if call["role"] in REVIEWS for tool in tool_uses(call)]
    require(not any((call.get("request") or {}).get("tools") for call in calls if call["role"] in REVIEWS) and
            not any(tool["role"] in REVIEWS for tool in receipts), "Shared-source review exposed or executed tools")
    attempt_checks = {}
    public = []
    fresh_ordinal = 0
    for tool in receipts:
        if tool["tool"] != "run_public_checks":
            continue
        result = tool["result"]
        if "compilationAttemptId" in tool and "publicReuse" not in tool:
            fresh_ordinal += 1
        if "compilationAttemptId" not in result:
            require(result.get("success") is False, "Public check success did not produce diagnostic binding")
            continue
        attempt_id = result["compilationAttemptId"]
        if "publicReuse" in tool:
            prior = attempt_checks.get(attempt_id)
            require(prior is not None and result["sourceDigest"] == tool["sourceBefore"] == tool["sourceAfter"] == prior["sourceDigest"] and
                    result["compilerDiagnostics"] == prior["diagnostics"] and result["status"] == prior["status"],
                    "Cached diagnostic was substituted or replayed against a different source")
            item = {**prior, "role": tool["role"], "callId": tool["callId"], "reused": True}
        else:
            item, attempt_id = fresh_public_check(root, trial_dir, case, tool, fresh_ordinal)
            require(attempt_id not in compilation_registry, "Compilation attempt ID was used for more than one actual invocation")
            compilation_registry.add(attempt_id)
            attempt_checks[attempt_id] = item
        owners = [call for call in calls if any(part["id"] == tool["callId"] and part["name"] == "run_public_checks"
                                                for part in tool_uses(call))]
        require(len(owners) == 1, "Public tool result cannot be bound to its initiating model request")
        delivery = []
        for call in calls:
            if call["requestIndex"] <= owners[0]["requestIndex"]:
                continue
            for call_id, observed in wire_results(call):
                if call_id != tool["callId"]:
                    continue
                require(receipt_result(observed) == result and call["executor"] == owners[0]["executor"],
                        "Actual model-facing diagnostic result differs from its receipt or recipient")
                delivery.append(call["requestIndex"])
        public.append({**item, "wireRequestIndexes": delivery})
    writes = source_writes(row)
    phase_evidence = verify_review_and_repair(root, row, case, public, writes)
    base = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project" / case["sourceFile"])
    final = within(root, row["finalArtifact"])
    require(hash_matches(base, row["initialDigest"]) and hash_matches(final, row["finalDigest"]), "Source comparison digest mismatch")
    initial, terminal = base.read_bytes(), final.read_bytes()
    content = {row["initialDigest"]: initial, row["finalDigest"]: terminal}
    content.update({tool["sourceAfter"]: tool["arguments"]["content"].encode("utf-8")
                    for tool in receipts if tool["tool"] == "write_source" and tool["result"].get("success") is True})
    transition = row.get("repairTransition")
    repair_diff = source_diff(content[transition["beforeDigest"]], content[transition["afterDigest"]],
                              transition["beforeDigest"], transition["afterDigest"]) if transition else None
    diff = source_diff(initial, terminal, "frozen initial", "terminal artifact")
    shared_attempts = {packet["publicEvidence"]["compilationAttemptId"] for packet in phase_evidence
                       if packet.get("observed") and packet.get("publicEvidence")}
    observed_errors = [check for check in public if check["diagnostics"] and
                       (check["wireRequestIndexes"] or check["compilationAttemptId"] in shared_attempts)]
    compiler_recovery = None
    if observed_errors:
        old = observed_errors[0]
        after = next((check for check in public if check["sourceDigest"] != old["sourceDigest"] and
                      check["compiled"] is True and check["compilationAttemptId"] != old["compilationAttemptId"]), None)
        independent_compile = (independent is not None and independent.get("xml") is not None and
                               old["sourceDigest"] != row["finalDigest"])
        if after or independent_compile:
            compiler_recovery = {"compilationAttemptId": old["compilationAttemptId"], "beforeDigest": old["sourceDigest"],
                "afterDigest": after["sourceDigest"] if after else row["finalDigest"],
                "laterPublicCompilationAttemptId": after["compilationAttemptId"] if after else None,
                "laterIndependentNUnit": independent["xml"] if independent_compile else None}
    return {"caseId": case["caseId"], "arm": row["arm"], "initialDigest": row["initialDigest"],
            "finalDigest": row["finalDigest"], "publicChecks": public, "writes": writes,
            "reviewModelCalls": sum(call["role"] in REVIEWS for call in calls), "reviewToolRequests": tools_in_reviews,
            "phasePackets": phase_evidence,
            "repairTransition": transition, "repairDiff": repair_diff, "compilerRecovery": compiler_recovery,
            "initialToFinalDiff": diff}


def prepared_measurements(root, name, evaluator, workflow_format, cases_selected=None):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / name
    plan, inputs = frozen_inputs(root, plan_path, host)
    require(host["evaluatorId"] == evaluator and host["model"] == plan["model"]["id"], "Unexpected actual evaluator or model")
    cases = [case for case in plan["cases"] if cases_selected is None or case["caseId"] in cases_selected]
    raw = {(row["caseId"], row["trialIndex"], row["arm"]): row for row in host["rows"]}
    require(len(raw) == len(host["rows"]), "Duplicate trial")
    configurations = {arm: verify_arm(root, plan_path, plan, host_path, host, arm, workflow_format) for arm in ARMS}
    results = {arm: [] for arm in ARMS}
    for case in cases:
        for arm in ARMS:
            row = raw[case["caseId"], 1, arm]
            check_input = (lambda planned, sent: input_frame(root, case, planned, sent)) if evaluator == EVALUATOR else None
            result = measure(root, row, case, plan, configurations[arm], evaluator, check_input)
            result["observedRouting"] = verify_routes(case, row, configurations[arm])
            results[arm].append(result)
    return plan_path, plan, inputs, raw, configurations, cases, results


def compare_with_v2(old_root, new_root, old, new, prior, current):
    require(old["budget"] == new["budget"] and old["model"] == new["model"] and old["unityVersion"] == new["unityVersion"],
            "v3 changed v2's frozen model, Unity, or trial-level resource envelope")
    comparisons = {}
    for arm in ARMS:
        results = []
        for before, after in zip(prior[arm], current[arm], strict=True):
            require(before["caseId"] == after["caseId"], "v2 and v3 case pairing changed")
            case_id = before["caseId"]
            original_case = next(case for case in old["cases"] if case["caseId"] == case_id)
            rerun_case = next(case for case in new["cases"] if case["caseId"] == case_id)
            require(all(original_case[key] == rerun_case[key] for key in ("input", "sourceFile", "expectedTests", "readOnlySources")),
                    "v3 changed v2's evaluated input, source, or independent check list")
            source = original_case["sourceFile"]
            require((seed_path(old_root, original_case) / source).read_bytes() == (seed_path(new_root, rerun_case) / source).read_bytes(),
                    "v3 changed the initial source bytes")
            old_files, new_files = ({key: value for key, value in candidate["unity"].get("projectInputs", {}).items() if key != source}
                                    for candidate in (before, after))
            results.append({"caseId": case_id, "v2Status": before["status"], "v3Status": after["status"],
                            "nonEditableAdjudicationInputsMatch": bool(old_files) and old_files == new_files,
                            "v2Unity": {"status": before["unity"]["status"], "reason": before["unity"]["reason"],
                                        "tests": before["unity"]["tests"]},
                            "v3Unity": {"status": after["unity"]["status"], "reason": after["unity"]["reason"],
                                        "tests": after["unity"]["tests"]},
                            "endToEndDeltaMs": delta(before["endToEndMs"], after["endToEndMs"]),
                            "modelCallsDelta": delta(before["modelCalls"], after["modelCalls"]),
                            "tokensDelta": {key: delta(before["tokens"][key], after["tokens"][key]) for key in METRICS}})
        comparisons[arm] = results
    return comparisons


def evaluate(root, previous, destination):
    plan_path, plan, inputs, raw, configs, cases, measurements = prepared_measurements(
        root, PLAN_NAME, EVALUATOR, "adeap-unity-delivery-workflow-v3")
    old = prepared_measurements(previous, PREVIOUS_PLAN, PREVIOUS_EVALUATOR, "adeap-unity-delivery-workflow-v2", COMPLEX_CASES)
    require({case["caseId"] for case in cases} == COMPLEX_CASES and len(cases) == 2 and
            set(raw) == {(case["caseId"], 1, arm) for case in cases for arm in ARMS}, "Unexpected pilot workload")
    diagnostics, compilation_registry = [], set()
    for arm in ARMS:
        instances = [actor["executor"]["instanceId"] for case in cases for actor in entered(raw[case["caseId"], 1, arm])]
        require(len(instances) == len(set(instances)) and set(instances) == set(configs[arm]["participants"]),
                "An actual participant is missing from the execution manifest, or the manifest has unused instances")
        diagnostics.extend(evidence_for_trial(root, raw[case["caseId"], 1, arm], case, compilation_registry,
                                             measured["unity"])
                           for case, measured in zip(cases, measurements[arm], strict=True))
    reports = {arm: write_report(root, arm, measurements[arm], raw, configs[arm], inputs, EVALUATOR) for arm in ARMS}
    pairs = [compare_pair(left, right, case) for case, left, right in zip(cases, measurements["baseline"], measurements["candidate"], strict=True)]
    totals = {arm: summarize(measurements[arm]) for arm in ARMS}
    left, right = (totals[arm] for arm in ARMS)
    comparison = {"assessment": "preregistered_local_descriptive_diagnostic_pilot", "model": plan["model"],
                  "plan": ref(destination, plan_path), "preregistration": {"manifest": inputs["manifest"],
                      "manifestByteDigest": inputs["byteDigest"], "filesVerified": len(inputs["files"])},
                  "reports": {arm: ref(destination, report) for arm, report in reports.items()},
                  "trials": measurements, "pairs": pairs, "totals": totals,
                  "deltaGroupMinusSingle": {"successDeltaRangePp": [right["successRateRangePct"][0] - left["successRateRangePct"][1],
                                                                     right["successRateRangePct"][1] - left["successRateRangePct"][0]],
                      "endToEndDeltaMs": delta(left["endToEndMs"], right["endToEndMs"]),
                      "physicalModelCallsDelta": delta(left["physicalModelCalls"], right["physicalModelCalls"]),
                      "tokensDelta": {metric: delta(left["tokens"][metric], right["tokens"][metric]) for metric in METRICS}},
                  "versusV2": compare_with_v2(previous, root, old[1], plan, old[-1], measurements), "diagnosticEvidence": diagnostics,
                  "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence", "reasons": [
                      "Two individual trials per arm are descriptive and do not establish general superiority.",
                      "Monetary resource assurance and complete false-completion evidence were not available."]},
                  "offlineVerifier": {"preregisteredByteDigest": inputs["files"].get((FIXTURE_ROOT / Path(__file__).name).as_posix()),
                                      "executedByteDigest": sha(Path(__file__).read_bytes())},
                  "scope": "Two paired tasks with one repeat each. Local monetary cost was not metered. Results are descriptive."}
    write(destination, comparison)
    return comparison


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--prepare-evaluation", type=Path)
    cli.add_argument("--diagnose-previous", type=Path)
    cli.add_argument("experiment", type=Path, nargs="?")
    cli.add_argument("--previous-run", type=Path)
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    if args.prepare_evaluation:
        prepare(args.prepare_evaluation.resolve(), "3")
    elif args.diagnose_previous:
        value = previous_diagnosis(args.diagnose_previous.resolve(strict=True))
        if args.out:
            write(args.out, value)
        else:
            print(json.dumps(value, indent=2))
    else:
        if not args.experiment or not args.previous_run:
            cli.error("specify experiment and --previous-run, or choose --prepare-evaluation or --diagnose-previous")
        root = args.experiment.resolve(strict=True)
        result = evaluate(root, args.previous_run.resolve(strict=True), (args.out or root / "comparison.json").resolve())
        print(json.dumps(result["totals"], indent=2))


if __name__ == "__main__":
    main()
