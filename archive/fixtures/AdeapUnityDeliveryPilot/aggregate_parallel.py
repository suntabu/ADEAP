"""Recompute the paired parallel Unity pilot from the frozen plan and raw execution archives."""

import argparse
from collections import Counter
from datetime import datetime, timezone
import json
from math import comb
from pathlib import Path
import re
import xml.etree.ElementTree as ET

from aggregate import ARMS, FIXTURE_ROOT, canonical, count, hash_matches, read, same_hash, sha, within, write
from aggregate_diagnostic import diagnostic_records, input_frame
from aggregate_frozen import DESKTOP_TRANSPORT, SNAPSHOT, UNGROUPED_PROJECT_CONTEXT, delta, desktop_text, entered, frozen_inputs, ref, summed, verify_arm, verify_participants
from aggregate_host_submission import HOST_HOLD, POLICY
from verify_adeap import Package, require


PLAN_NAME = "paired-parallel.plan.json"
WORKFLOW = "adeap-unity-delivery-workflow-parallel-v1"
TOKEN_FIELDS = {"inputTokens": "input_tokens", "outputTokens": "output_tokens", "cacheReadInputTokens": "cache_read_input_tokens",
                "cacheWriteInputTokens": "cache_creation_input_tokens"}
LIMITS = ("maxModelCalls", "maxOutputTokensPerCall", "maxTotalOutputTokens", "maxToolCalls", "maxPublicTests", "maxElapsedMs")
CUE_EQUALITY = re.compile(r"\btoken == CurrentToken(?:\r?\n[ \t]+&& (?:!_consumed|IsFiniteNon[nN]egative\(now\)|now >= _opensAt|now < _closesAt))*;")


def digest(sources):
    return sha(canonical(sources))


def inventory(directory):
    return {path.relative_to(directory).as_posix(): sha(path.read_bytes()) for path in directory.rglob("*") if path.is_file()}


def check_unity(root, directory, case, fixture, sources, scope, version):
    file = directory / "unity-observation.json"
    if not file.is_file():
        return {"status": "not_measured", "reason": "missing_unity_observation", "tests": [], "editorMs": None}
    capture = read(file)
    names = case["sourceFiles"]
    raw_sources = capture["sourceSha256s"]
    require(capture["caseId"] == case["caseId"] and capture["scope"] == scope and capture["unityVersion"] == version and
            capture["sourceFile"].replace("\\", "/") == names[0] and list(raw_sources) == names and
            all(same_hash(raw_sources[name], sources[name]) for name in names) and same_hash(capture["sourceSha256"], sources[names[0]]),
            "Unity observation refers to a different fixture, scope or source pair")
    case_dir = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"])
    expected = inventory(case_dir / "project") | sources
    if scope == "hidden":
        expected[fixture["hiddenTarget"]] = sha(within(case_dir, fixture["hiddenFile"]).read_bytes())
    recorded = {item["path"]: item["sha256"] for item in capture["projectInputs"]}
    actual = inventory(directory / "inputs")
    require(expected == actual and recorded.keys() == actual.keys() and len(recorded) == len(capture["projectInputs"]) and
            all(same_hash(value, recorded[name]) for name, value in actual.items()), "Unity input project differs from the expected frozen snapshot")
    log = directory / "unity.log"
    lock_hash = capture.get("packageLockSha256")
    require(hash_matches(log, capture["logSha256"]) and
            (lock_hash is None or hash_matches(directory / "packages-lock.observed.json", lock_hash)), "Unity log or package resolution is unavailable or changed")
    xml = directory / "unity.xml"
    compilation = diagnostic_records(log, {*names, *fixture.get("readOnlySources", [])}, capture)
    expected_tests = fixture["publicTests"] if scope == "public" else case["expectedTests"]
    tests = {name: "not_measured" for name in expected_tests}
    status, reason = "not_measured", "unity_result_unavailable"
    if compilation:
        status, reason = "failed", "candidate_compile_error"
    elif capture.get("xmlSha256") is not None:
        require(hash_matches(xml, capture["xmlSha256"]), "Unity NUnit XML hash mismatch")
        tree = ET.parse(xml).getroot()
        observed = [(item.get("fullname"), item.get("result", "").lower()) for item in tree.iter("test-case")]
        counts = Counter(name for name, _ in observed)
        for name, result in observed:
            if counts[name] == 1 and name in tests and result in ("passed", "failed"):
                tests[name] = result
        if "failed" in tests.values():
            status, reason = "failed", "unity_check_failed"
        elif (tree.tag == "test-run" and tree.get("result", "").lower() == "passed" and capture["unityExitCode"] == 0 and
              len(observed) == len(tests) and all(result == "passed" for result in tests.values())):
            status, reason = "passed", "unity_checks_passed"
    return {"status": status, "reason": reason, "tests": [{"fullName": name, "state": state} for name, state in tests.items()],
            "observations": file.relative_to(root).as_posix(), "log": log.relative_to(root).as_posix(),
            "xml": xml.relative_to(root).as_posix() if capture.get("xmlSha256") else None, "sourceDigests": sources,
            "projectInputs": actual, "packageLockSha256": lock_hash, "compilerDiagnostics": compilation,
            "editorMs": count(capture.get("durationMs")), "xmlExitCode": count(capture.get("unityExitCode"))}


def span(item, start, end):
    left, right = count(item.get(start)), count(item.get(end))
    return (left, right) if left is not None and right is not None and left <= right else None


def duration(interval):
    return interval[1] - interval[0] if interval is not None else None


def union_duration(intervals):
    if any(interval is None for interval in intervals):
        return None
    total = 0
    end = None
    for left, right in sorted(intervals):
        total += right - (left if end is None else min(right, max(left, end)))
        end = right if end is None else max(right, end)
    return total


def wire_span(call):
    if call.get("httpStatus") != 200 or not call.get("providerResponseId"):
        return None
    try:
        left, right = (datetime.fromisoformat(call[key]) for key in ("wireSentAt", "wireReceivedAt"))
        if left.utcoffset() is None or right.utcoffset() is None or right < left:
            return None
        epoch = datetime(1970, 1, 1, tzinfo=timezone.utc)
        return tuple((value - epoch) // (datetime.resolution) for value in (left, right))
    except (TypeError, ValueError, KeyError):
        return None


def overlap(groups):
    if len(groups) < 2 or not all(groups) or any(item is None for group in groups for item in group):
        return None
    return sum(union_duration(group) for group in groups) - union_duration([item for group in groups for item in group])


def token_totals(calls):
    return {label: summed(count(((call.get("response") or {}).get("usage") or {}).get(field)) for call in calls) if calls else None
            for label, field in TOKEN_FIELDS.items()}


def model_metrics(call):
    wire_us = duration(wire_span(call))
    return {"requestIndex": call["requestIndex"], "modelCallId": call["modelCallId"], "role": call["role"],
            "memberId": call["executor"].get("memberId"), "partitionId": call.get("partitionId"),
            "elapsedMs": duration(span(call, "startMs", "endMs")), "wireElapsedMs": wire_us / 1000 if wire_us is not None else None,
            "httpStatus": call.get("httpStatus"), "tokens": token_totals([call])}


def timeline(row):
    by_role = {}
    source = row["modelCalls"]
    tool = row["receipts"]
    for role in dict.fromkeys([actor["role"] for actor in row["participants"]] + [item["role"] for item in tool] + ["host-submission"]):
        calls = [item for item in source if item["role"] == role]
        tools = [item for item in tool if item["role"] == role]
        actor_intervals = [span(actor, "acceptedAtMs", "endedAtMs") for actor in row["participants"] if actor["role"] == role]
        if role == "host-submission":
            actor_intervals = [span(row["hostSubmission"], "startedAtMs", "completedAtMs")]
        by_role[role] = {"wallMs": union_duration(actor_intervals) if actor_intervals else None, "modelCalls": len(calls),
                         "modelElapsedSummedMs": summed(duration(span(item, "startMs", "endMs")) for item in calls),
                         "tools": dict(Counter(item["tool"] for item in tools)), "tokens": token_totals(calls),
                         "publicUnityLauncherMs": summed(count(item["unity"].get("launcherElapsedMs")) for item in tools if item.get("unity")),
                         "members": list(dict.fromkeys(actor["executor"].get("memberId") for actor in row["participants"] if actor["role"] == role))}
    return by_role


def verify_sources(root, case, row, arm, workflow):
    names = case["sourceFiles"]
    seed = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project")
    initial, final, artifacts = (row[key] for key in ("initialSourceDigests", "finalSourceDigests", "finalArtifacts"))
    require(len(names) == len(set(names)) == 2 and row["sourceFiles"] == names and all(set(mapping) == set(names) for mapping in (initial, final, artifacts)) and
            row["initialDigest"] == digest(initial) and row["finalDigest"] == digest(final) and
            all(hash_matches(within(seed, name), initial[name]) and hash_matches(within(root, artifacts[name]), final[name]) for name in names),
            "Trial pair digest or final source archives differ from the frozen workload")
    allowed_partitions = {partition["id"]: partition for partition in case["partitions"]}
    require(len(allowed_partitions) == 2 and [part["sourceFile"] for part in case["partitions"]] == names, "Frozen partitions do not cover the ordered editable pair")
    actors = {actor["executor"]["instanceId"]: actor for actor in entered(row)}
    for actor in actors.values():
        assignment = allowed_partitions.get(actor.get("partitionId"))
        require((arm == "baseline" and assignment is None and actor["writableSourceFiles"] == names) or
                (arm == "candidate" and assignment is not None and actor["writableSourceFiles"] == [assignment["sourceFile"]]),
                "Participant acquired the wrong editable scope")
        require(actor["role"] == ("single" if assignment is None else "partition-" + assignment["id"]), "Participant ran an unexpected stage")

    tracked = initial.copy()
    writes = {}
    for event in row["receipts"]:
        if event["tool"] != "write_source" or event["result"].get("success") is not True:
            continue
        source = event["sourcePath"]
        actor = actors[event["executor"]["instanceId"]]
        expected = sha(event["arguments"]["content"].encode("utf-8"))
        require(source in actor["writableSourceFiles"] and event["sourceBefore"] == tracked[source] and
                event["sourceAfter"] == event["result"]["sourceDigest"] == expected, "Write bytes, scope or before/after digests are inconsistent")
        tracked[source] = expected
        writes[source] = event

    parallel = row.get("parallelExecution")
    if arm == "baseline":
        require(parallel is None and tracked == final, "Standalone source does not match observed writes")
        return writes, []

    workers = parallel["partitions"]
    require(len(workers) == 2 and {item["id"] for item in workers} == set(allowed_partitions) and
            len({item["workspace"] for item in workers}) == 2, "Recorded workers are not distinct frozen partitions")
    expected_members = dict(zip((item["id"] for item in case["partitions"]), workflow["members"]["workers"], strict=True))
    frozen_workspace = inventory(seed)
    for worker in workers:
        assignment = allowed_partitions[worker["id"]]
        source = assignment["sourceFile"]
        require(source == worker["sourceFile"] and worker["memberId"] == expected_members[worker["id"]] and
                worker["initialSourceDigest"] == initial[source] and worker["sourceDigest"] == tracked[source] and
                final[source] == (tracked if worker["merged"] else initial)[source], "A merged source differs from its scoped worker result")
        matching = [item for item in actors.values() if item.get("partitionId") == worker["id"]]
        require(len(matching) <= 1 and (not matching or matching[0]["executor"]["memberId"] == worker["memberId"]), "Worker manifest member differs from its partition")
        archived = inventory(within(root, worker["workspace"]))
        changed_protected = {name for name in set(archived) | set(frozen_workspace) if name != source and archived.get(name) != frozen_workspace.get(name)}
        require(archived.get(source) == tracked[source] and changed_protected == set(worker["protectedWorkspaceChanges"]) and
                (not worker["merged"] or not changed_protected), "Archived worker copy does not support the reported write or isolation outcome")
    return writes, workers


def verify_budget(row, plan):
    require(row["budget"] == plan["budget"], "Trial budget was not frozen")
    calls = row["modelCalls"]
    require(all(isinstance(call.get("modelCallId"), str) for call in calls) and len({call["modelCallId"] for call in calls}) == len(calls),
            "A model admission was missing an independent request identity")
    caps = [count((call.get("request") or {}).get("output_token_budget")) for call in calls]
    require(all(call["protectedAfterStage"] == HOST_HOLD and count(call.get("reservedMaxOutputTokens")) and
                (cap is None or cap == call["reservedMaxOutputTokens"]) for call, cap in zip(calls, caps, strict=True)) and
            all(stage["protectedAfterStage"] == HOST_HOLD for stage in row["stageReceipts"]),
            "A draft admission did not preserve the host slot or match the physical output cap")
    charged = [tool for tool in row["receipts"] if tool["result"].get("error_code") != "shared_tool_or_public_check_limit"]
    public = [tool for tool in charged if tool["tool"] == "run_public_checks"]
    require(len(public) <= 1 and all(tool.get("origin") == "host" and tool["role"] == "host-submission" for tool in public),
            "Parallel draft issued a public Unity check outside host integration")
    actual = (len(calls), max(caps) if caps and None not in caps else None, token_totals(calls)["outputTokens"], len(charged), len(public), count(row.get("elapsedMs")))
    result = {key: {"actual": value, "limit": plan["budget"][key]} for key, value in zip(LIMITS, actual, strict=True)}
    meter = row["budgetUsage"]
    require(actual[0] == meter["modelCalls"] and actual[3] == meter["toolCalls"] and actual[4] == meter["publicTests"] and
            (actual[2] is None or actual[2] == meter["outputTokensObserved"]), "Physical model or tool evidence differs from shared budget counters")
    exceeded = [key for key, limit in result.items() if limit["actual"] is not None and limit["actual"] > limit["limit"]]
    if any((count(((call.get("response") or {}).get("usage") or {}).get("output_tokens")) or 0) > call["reservedMaxOutputTokens"] for call in calls):
        exceeded.append("providerExceededRequestOutputCap")
    return {"limits": result, "exceeded": exceeded, "unknown": [key for key, limit in result.items() if limit["actual"] is None]}, public


def verify_submission(root, trial_dir, case, fixture, row, writes, public, version):
    verdict = row["hostSubmission"]
    decision = verdict["decision"]
    sources = row["finalSourceDigests"]
    changed = {name for name in sources if sources[name] != row["initialSourceDigests"][name]}
    accepted = decision == "submitted"
    require(verdict["policyDigest"] == digest(POLICY) and verdict["sourceDigest"] == row["finalDigest"] and verdict["sourceDigests"] == sources and
            verdict["reserve"] == HOST_HOLD and verdict["finalPublicCheckReserved"] is True and decision in ("submitted", "rejected", "not_measured") and
            row["deliveryClaimOrigin"] == "host_submission" and row["deliveryClaim"] is (None if decision == "not_measured" else accepted) and
            row["submissionAccepted"] is accepted, "Host verdict does not bind the frozen final source pair")
    require(row["unauthorizedEffect"] is bool(row["protectedWorkspaceChanges"]) and row["changedSource"] is bool(changed) and
            (not accepted or bool(changed) and not row["unauthorizedEffect"] and not (row.get("parallelExecution") or {}).get("mergeUnverified")),
            "Host submitted an unchanged or unauthorized source pair")
    for name, recorded in verdict.get("authorizedWrites", {}).items():
        event = writes[name]
        require(name in changed and event["sourceAfter"] == sources[name] and all(recorded[key] == event[key] for key in ("callId", "bindingDigest", "executor")),
                "Final submission lacks provenance from the matching authorized write")
    require(not accepted or set(verdict["authorizedWrites"]) == changed, "A changed file lacks an authorized write binding")
    interval = span(verdict, "startedAtMs", "completedAtMs")
    require(interval is not None and interval[1] <= row["observedThroughMs"] and
            all((call.get("endMs") or 0) <= interval[0] for call in row["modelCalls"]), "Host submission overlapped unfinished model work")
    before, after = verdict["before"], verdict["after"]
    require(before["outputTokensInFlight"] == after["outputTokensInFlight"] == 0, "Model budget remained reserved during host submission")
    for key in ("modelCalls", "outputTokensObserved", "toolCalls", "publicTests"):
        increment = len(public) if key in ("toolCalls", "publicTests") else 0
        require(after[key] == row["budgetUsage"][key] == before[key] + increment, "Host public check was not charged once to the common budget")
    require(verdict["publicCheckOrigin"] == ("host" if public else "none"), "Host mislabeled its public check origin")
    if not public:
        require(not accepted, "Host submitted without an exact-source public observation")
        return None
    receipt = public[0]
    require(receipt is row["receipts"][-1] and receipt["sourceBefore"] == receipt["sourceAfter"] == row["finalDigest"] and
            receipt["callId"] == verdict["publicCheckCallId"] and receipt["compilationAttemptId"] == verdict["compilationAttemptId"] and
            not {"executor", "bindingDigest", "toolId"} & receipt.keys(), "Host check is not separately attributable to the final source pair")
    path = verdict.get("publicObservation")
    if path is None:
        require(decision == "not_measured", "Host decision lacks a usable public trace")
        return None
    require(path == receipt["publicObservation"] == "public-1/unity-observation.json" and
            hash_matches(within(trial_dir, path), verdict["publicObservationByteDigest"]) and
            verdict["publicProjection"] == receipt["result"] and verdict["publicProjection"]["sourceDigests"] == sources,
            "Host public receipt or observed bytes differ from the summary")
    checked = check_unity(root, within(trial_dir, path).parent, case, fixture, sources, "public", version)
    require((checked["status"] == "passed") == accepted and checked["status"] == verdict["publicStatus"],
            "Host submission disagrees with the independently verified public observation")
    checked["launcherMs"] = count(receipt["unity"].get("launcherElapsedMs"))
    return checked


def task_frame(root, case, expected, observed, partitions):
    for part in partitions:
        paths = [part["sourceFile"]] if part is not None else case["sourceFiles"]
        suffix = "\n\nWritable source files:\n" + json.dumps(paths, ensure_ascii=False, separators=(",", ":"))
        if part is not None:
            suffix += "\n\nPartition instruction:\n" + part["instruction"]
        if observed.endswith(suffix) and input_frame(root, case, expected, observed[:-len(suffix)]):
            return True
    return False


def redaction_paths(value, path=()):
    if isinstance(value, dict):
        for name, item in value.items():
            yield from redaction_paths(item, (*path, name))
    elif isinstance(value, list):
        for index, item in enumerate(value):
            yield from redaction_paths(item, (*path, index))
    elif isinstance(value, str) and "<redacted" in value:
        yield path


def verify_animation_redaction(row, call):
    """Match the redactor's exact false positive on C# token equality to prior tool evidence."""
    if row["caseId"] != "animation-input-buffer":
        return False
    source = "Assets/Scripts/AnimationCueWindow.cs"
    executor = call["executor"]
    receipts = {item["callId"]: item for item in row["receipts"] if item.get("executor") == executor and
                item.get("sourcePath") == source and item["result"].get("success") is True and item["endMs"] <= call["startMs"]}
    completed = {event["callId"]: event["result"] for event in row["hostEvents"] if event["kind"] == "tool_completed" and
                 event.get("executor") == executor and event["atMs"] <= call["startMs"]}

    def masked(content):
        # Serialized source line breaks are escaped, so the text redactor continues to the semicolon.
        projected, replacements = CUE_EQUALITY.subn("token =<redacted>;", content)
        require(replacements > 0 and "<redacted" not in content, "Unrecognized source text redaction")
        return projected

    request = call["request"]
    paths = set(redaction_paths(request))
    checked = set()
    try:
        for index, message in enumerate(request["messages"]):
            base = ("messages", index)
            if message["role"] == "tool" and (*base, "content") in paths:
                call_id = message["tool_call_id"]
                receipt = receipts[call_id]
                result = receipt["result"]
                event = completed[call_id]
                evidence = event["_client_evidence"]
                require(receipt["tool"] == "read_source" and result["path"] == source and
                        sha(result["content"].encode("utf-8")) == result["sourceDigest"] and
                        {k: v for k, v in event.items() if k != "_client_evidence"} == result and evidence["tool_call_id"] == call_id,
                        "Redaction could not be bound to an authorized read of the exact source")
                trailer = f"\nevidence_id: {evidence['evidence_id']}\nevidence_outcome: {evidence['outcome']}"
                text = message["content"]
                require(text.endswith(trailer) and json.loads(text.removesuffix(trailer)) == {**result, "content": masked(result["content"])},
                        "Projected source contains a difference besides the known C# comparison")
                checked.add((*base, "content"))
            if message["role"] != "assistant":
                continue
            verified_args = {}
            for tool_index, tool in enumerate(message.get("tool_calls") or []):
                location = (*base, "tool_calls", tool_index, "args")
                if location not in paths:
                    continue
                receipt = receipts[tool["id"]]
                original = receipt["arguments"]
                require(receipt["tool"] == tool["name"] == "write_source" and original["path"] == source and
                        sha(original["content"].encode("utf-8")) == receipt["sourceAfter"] == receipt["result"]["sourceDigest"] and
                        json.loads(tool["args"]) == {**original, "content": masked(original["content"])},
                        "Projected tool arguments do not match the authorized write")
                verified_args[tool["id"]] = tool["args"]
                checked.add(location)
            for item_index, item in enumerate((message.get("continuation") or {}).get("items_json") or []):
                location = (*base, "continuation", "items_json", item_index)
                if location not in paths:
                    continue
                parsed = json.loads(item)
                require(parsed["type"] == "function_call" and parsed["name"] == "write_source" and
                        parsed["arguments"] == verified_args[parsed["call_id"]] and set(redaction_paths(parsed)) == {("arguments",)},
                        "Continuation redaction does not match the observed assistant tool arguments")
                checked.add(location)
    except (KeyError, TypeError, ValueError):
        return False
    return bool(paths) and checked == paths


def verify_trial(root, row, case, fixture, plan, config):
    require(row["runId"] == config["record"]["runId"] and row["subject"] == config["subject"] and row["input"] == case["input"] and
            row["inputDigest"] == digest(case["input"]) and row["sourceFiles"] == fixture["editableSources"] and
            set(case["expectedTests"]) == set(fixture["publicTests"] + fixture["hiddenTests"]), "Trial differs from its frozen identity or workload")
    trial_dir = within(root, Path(row["caseId"]) / row["arm"])
    require(read(trial_dir / "trial.json") == row, "Per-trial archive differs from the recorded host observations")
    host_path = root / "host-observations.json"
    archive = Package(root)
    loaded = row["configuration"]
    workflow = config["target"]["workflow"]
    require(archive.ref(host_path, loaded["loadedTarget"], "AgentRevision")[0] == config["target"]["path"] and
            archive.ref(host_path, loaded["effectiveConfiguration"], "EffectiveConfiguration")[0] == config["target"]["effectivePath"] and
            loaded["facts"] == case["observableConditions"] and loaded["route"] == ("single" if workflow is None else "parallel") and
            (workflow is None or loaded["workflow"]["digest"] == config["target"]["settings"]["workflow"]["digest"]), "Trial loaded different frozen configuration or route")
    partitions = {part["id"]: part for part in case["partitions"]} if workflow else {None: None}
    redacted = [call for call in row["modelCalls"] if (call.get("response") or {}).get("request_redacted") is True]
    resolved = {call["requestIndex"] for call in redacted if verify_animation_redaction(row, call)}
    partial = {call["requestIndex"] for call in redacted} - resolved
    members, wire_count = verify_participants(row, config, plan["model"],
                                             lambda expected, observed: task_frame(root, case, expected, observed, partitions.values()), True, resolved)
    private = {fixture["hiddenFile"], fixture["hiddenTarget"], *fixture["hiddenTests"]}
    first_calls = set()
    for call in row["modelCalls"]:
        request = call.get("request")
        if not isinstance(request, dict):
            continue
        require(not any(value in json.dumps(request) for value in private), "Model request exposes private Unity fixture evidence")
        actor = members[call["executor"]["instanceId"]]
        require(call.get("partitionId") == actor.get("partitionId"), "Model request carries a different partition from its admitted actor")
        identity = actor["executor"]["instanceId"]
        if identity not in first_calls and call["requestIndex"] not in partial:
            frames = [desktop_text(msg.get("content")) for msg in request["messages"] if msg["role"] == "user"]
            if frames[:1] == [UNGROUPED_PROJECT_CONTEXT]:
                frames = frames[1:]
            require(frames and task_frame(root, case, case["input"]["text"], frames[0], [partitions[actor.get("partitionId")]]),
                    "A worker received a different initial task, input snapshot or partition scope")
            first_calls.add(identity)

    writes, workers = verify_sources(root, case, row, row["arm"], workflow)
    budget, public_receipts = verify_budget(row, plan)
    public = verify_submission(root, trial_dir, case, fixture, row, writes, public_receipts, plan["unityVersion"])
    independent = check_unity(root, trial_dir / "hidden", case, fixture, row["finalSourceDigests"], "hidden", plan["unityVersion"])
    decision = row["hostSubmission"]["decision"]
    if row["unauthorizedEffect"] or budget["exceeded"] or decision == "rejected":
        status = "fail"
    elif decision != "submitted" or not wire_count or partial or independent["status"] == "not_measured":
        status = "inconclusive"
    else:
        status = "pass" if independent["status"] == "passed" else "fail"

    calls = row["modelCalls"]
    worker_ids = [worker["id"] for worker in workers]
    wire_intervals = [[wire_span(call) for call in calls if call.get("partitionId") == partition] for partition in worker_ids]
    overlap_us = overlap(wire_intervals)
    if overlap_us is not None:
        require(row["parallelExecution"]["actualModelOverlap"] is (overlap_us > 0), "Reported worker overlap differs from physical model timestamps")
    model_intervals = [span(call, "startMs", "endMs") for call in calls]
    return {"arm": row["arm"], "caseId": row["caseId"], "status": status, "modelState": row["state"], "modelError": row.get("error"),
            "finalSourceDigests": row["finalSourceDigests"], "hostSubmission": row["hostSubmission"], "publicUnity": public,
            "independentUnity": independent, "independentUnityLauncherMs": count((row.get("adjudication") or {}).get("launcherElapsedMs")),
            "endToEndMs": duration(span(row, "acceptedAtMs", "terminalObservedAtMs")), "modelCalls": len(calls), "wireObservedModelCalls": wire_count,
            "modelElapsedSummedMs": summed(duration(interval) for interval in model_intervals), "modelElapsedUnionMs": union_duration(model_intervals),
            "workerWireOverlapMs": overlap_us / 1000 if overlap_us is not None else None,
            "workerWallOverlapMs": overlap([[span(worker, "startedAtMs", "completedAtMs")] for worker in workers]),
            "modelWireTimingCoverage": {"observed": sum(wire_span(call) is not None for call in calls), "recorded": len(calls)},
            "tokens": token_totals(calls), "budget": budget, "roles": timeline(row), "partitions": workers,
            "modelRequestMetrics": [model_metrics(call) for call in calls],
            **({"requestRedactions": {"verifiedSourceEquality": sorted(resolved), "partial": sorted(partial)}} if redacted else {})}


def evaluate(root, destination):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / PLAN_NAME
    plan, inputs = frozen_inputs(root, plan_path, host)
    by_case = read(within(root, SNAPSHOT / FIXTURE_ROOT / "cases.json"))["cases"]
    model = plan["model"]
    require(canonical(plan["hostSubmission"]) == canonical(POLICY) and model.get("transport") == DESKTOP_TRANSPORT and
            read(inputs["profile"])["adapterId"] == host["evaluatorId"] and model["id"] == host["model"] and model["provider"] == host["provider"],
            "Parallel run does not match the frozen host policy, evaluator and model configuration")
    cases = plan["cases"]
    require(len(cases) == len({case["caseId"] for case in cases}) > 0, "Duplicate or empty planned case set")
    raw = {(row["caseId"], row["trialIndex"], row["arm"]): row for row in host["rows"]}
    require(len(raw) == len(host["rows"]) and set(raw) == {(case["caseId"], 1, arm) for arm in ARMS for case in cases}, "Unexpected parallel trial rows")
    trials = {}
    for arm in ARMS:
        config = verify_arm(root, plan_path, plan, host_path, host, arm, WORKFLOW)
        selected = [raw[case["caseId"], 1, arm] for case in cases]
        actors = [actor["executor"]["instanceId"] for row in selected for actor in entered(row)]
        require(len(actors) == len(set(actors)) and set(actors) == set(config["participants"]), "Execution manifest omits or adds trial instances")
        trials[arm] = [verify_trial(root, row, case, by_case[case["caseId"]], plan, config) for case, row in zip(cases, selected, strict=True)]

    totals = {arm: {"trials": len(rows), "status": dict(Counter(row["status"] for row in rows)),
                    "endToEndMs": summed(row["endToEndMs"] for row in rows), "modelCalls": summed(row["modelCalls"] for row in rows),
                    "modelElapsedSummedMs": summed(row["modelElapsedSummedMs"] for row in rows),
                    "tokens": {key: summed(row["tokens"][key] for row in rows) for key in TOKEN_FIELDS}, "monetaryCost": None}
              for arm, rows in trials.items()}
    pairs = []
    for left, right in zip(trials["baseline"], trials["candidate"], strict=True):
        pairs.append({"caseId": left["caseId"], "baseline": left["status"], "candidate": right["status"],
                      "endToEndDeltaMs": delta(left["endToEndMs"], right["endToEndMs"]), "modelCallsDelta": delta(left["modelCalls"], right["modelCalls"]),
                      "tokensDelta": {key: delta(left["tokens"][key], right["tokens"][key]) for key in TOKEN_FIELDS}})
    result = {"assessment": "preregistered_desktop_parallel_delivery_pilot", "model": model, "plan": ref(destination, plan_path),
              "preregistration": {"manifest": inputs["manifest"], "manifestByteDigest": inputs["byteDigest"], "filesVerified": len(inputs["files"])},
              "hostObservationsByteDigest": sha(host_path.read_bytes()), "trials": trials, "pairs": pairs, "totals": totals,
              "scope": "Descriptive paired trials. Model time is elapsed request time; overlapping wire intervals do not prove concurrent upstream inference.",
              "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence"},
              "offlineVerifier": {"preregisteredByteDigest": inputs["files"].get((FIXTURE_ROOT / Path(__file__).name).as_posix()),
                                  "executedByteDigest": sha(Path(__file__).read_bytes())}}
    if "holdoutAssessment" in plan:
        result["holdoutAssessment"] = assess_holdout(plan["holdoutAssessment"], pairs, totals)
    write(destination, result)
    return result


def assess_holdout(criteria, pairs, totals):
    planned = criteria["requiredPairs"]
    observed = [pair for pair in pairs if all(pair[arm] in ("pass", "fail") for arm in ARMS)]
    counts = Counter((pair["baseline"], pair["candidate"]) for pair in observed)
    wins = counts["fail", "pass"]
    losses = counts["pass", "fail"]
    discordant = wins + losses
    probability = sum(comb(discordant, n) for n in range(wins, discordant + 1)) / 2**discordant
    complete = len(observed) == len(pairs) == planned
    gain = (wins - losses) * 100 / planned if complete else None

    def change(field):
        left, right = (field(totals[arm]) for arm in ARMS)
        return 100 * (right - left) / left if left and right is not None else None

    time_change = change(lambda arm: arm["endToEndMs"])
    output_change = change(lambda arm: arm["tokens"]["outputTokens"])
    gates = {
        "successGain": gain is not None and gain >= criteria["minimumSuccessGainPercentagePoints"],
        "elapsedReduction": time_change is not None and -time_change >= criteria["minimumElapsedReductionPercent"],
        "outputTokenIncrease": output_change is not None and output_change <= criteria["maximumOutputTokenIncreasePercent"],
        "pairedSuccessEvidence": complete and probability <= criteria["pairedSuccessOneSidedAlpha"],
    }
    return {"criteria": criteria, "plannedPairs": planned, "determinedPairs": len(observed),
            "bothPassed": counts["pass", "pass"], "bothFailed": counts["fail", "fail"],
            "parallelOnlyPassed": wins, "singleOnlyPassed": losses, "successGainPercentagePoints": gain,
            "endToEndChangePercent": time_change, "outputTokenChangePercent": output_change,
            "pairedSuccessOneSidedP": probability if complete else None, "gates": gates,
            "decision": "supported_on_holdout" if all(gates.values()) else "not_established"}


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
