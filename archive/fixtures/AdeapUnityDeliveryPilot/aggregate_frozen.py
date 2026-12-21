"""Freeze evaluation inputs and independently recompute the version-bound Unity pilot."""

import argparse
from collections import Counter
from functools import cache
import json
import os
from pathlib import Path
from urllib.parse import quote
from uuid import UUID

from jsonschema import Draft202012Validator, FormatChecker

from aggregate import (
    ARMS, CAPABILITY_ID, FIXTURE_ROOT, METRICS, SKILL_ID, canonical, count, hash_matches,
    materialize_suite, observe_budget, observe_unity, read, same_hash, sha, usage_data, verify_manifest, within, write,
)
from verify_adeap import Package, require


EVALUATOR = "urn:libicrabot:evaluator:unity-delivery-frozen-pilot:v2"
SNAPSHOT = Path("preflight/snapshot")
PLAN_NAME = "paired-v2.plan.json"
CHECK = "confirmed-delivery"
VERSION = "0.4"
DESKTOP_TRANSPORT = "libicrabot_authenticated_desktop"
DESKTOP_OBSERVER = "libicrab-desktop-sse"
UNGROUPED_PROJECT_CONTEXT = "No project is assigned. Use absolute paths or specify a cwd; the session has global path access."


def document(kind, **fields):
    return {"protocolVersion": VERSION, "kind": kind, **fields}


def ref(containing, target):
    path = Path(os.path.relpath(target, containing.parent)).as_posix()
    uri = quote(path, safe="/.-_")
    return {"uri": uri if uri.startswith("../") else "./" + uri, "digest": sha(canonical(read(target)))}


def byte_ref(containing, target, media_type):
    return {"uri": quote(Path(os.path.relpath(target, containing.parent)).as_posix(), safe="/.-_"),
            "byteDigest": sha(target.read_bytes()), "mediaType": media_type}


def summed(values):
    values = list(values)
    return sum(values) if None not in values else None


def delta(baseline, candidate):
    return candidate - baseline if baseline is not None and candidate is not None else None


def prepare(plan_path, evaluation_version="2"):
    plan = read(plan_path)
    evaluator = EVALUATOR.rsplit(":", 1)[0] + ":v" + evaluation_version
    output = plan_path.parent / ("evaluation-v" + evaluation_version)
    fixture = plan_path.parent / "cases.json"
    output.mkdir(parents=True, exist_ok=True)
    suite_path, evidence, profile, environment = (output / name for name in (
        "suite.json", "evidence-profile.json", "evaluator-profile.json", "environment.json"))
    suite = materialize_suite(plan)
    suite["suiteVersion"] = evaluation_version
    suite["fixture"] = ref(suite_path, fixture)
    write(suite_path, suite)
    observations_schema = {
        "$schema": "https://json-schema.org/draft/2020-12/schema", "type": "object",
        "required": ["evaluatorId", "runId", "caseId", "trialIndex", "attemptId", "host", "unity"],
        "properties": {"evaluatorId": {"const": evaluator}, "runId": {"type": "string", "minLength": 1},
                       "caseId": {"type": "string", "minLength": 1}, "trialIndex": {"type": "integer", "minimum": 1},
                       "attemptId": {"type": "string", "minLength": 1}, "host": {"type": "object"},
                       "unity": {"type": "object"}}, "additionalProperties": False,
    }
    projection = ("Verify the recorded host submission decision for the exact authorized changed source and its current passing public Unity evidence. "
                  "For confirmed submissions, compare the same source digest with the independent Unity project copy and raw XML for every required test."
                  if "hostSubmission" in plan else
                  "Read trial inputs, actual execution and the final artifact from the bound host receipt. Confirm an actual submitted delivery and compare the final source digest against the independent Unity project copy and raw XML for every required test.")
    write(evidence, document("FixtureEvidenceProfile", profileId=evaluator + ":fixture", profileVersion=evaluation_version,
        observationSchema=observations_schema, rules=[{
            "caseId": row["caseId"], "checkId": CHECK, "pointer": "/deliveredAndAccepted",
            "inputs": ["/host", "/unity"],
            "projection": projection,
            "unavailableWhen": "Missing trusted acceptance, delivery, final artifact, or relevant Unity evidence prevents a determination.",
            "decisiveFailure": "Observed non-delivery at terminal exhaustion of the frozen task budget, a rejected delivery, an attributable final Unity failure, or a confirmed hard policy violation.",
        } for row in suite["cases"]]))
    write(profile, document("EvaluatorProfile", scoringVersion="unity-delivery-frozen-v" + evaluation_version, adapterId=evaluator,
                            adapterVersion=evaluation_version, settings={"producerId": evaluator, "assertion": CHECK},
                            evidenceProfile=ref(profile, evidence)))
    write(environment, document("EvalEnvironment", environmentId=evaluator + ":environment", environmentVersion=evaluation_version, fixture=ref(environment, fixture),
        settings={"model": plan["model"], "unityVersion": plan["unityVersion"], "budget": plan["budget"],
                  "cacheCondition": "uncontrolled" if plan["model"].get("transport") == DESKTOP_TRANSPORT else "disabled",
                  "isolation": "separate local workspace and conversation per trial",
                  "adjudication": "independent Unity Editor project copy with public and private EditMode tests"}))
    print(json.dumps({"suite": ref(plan_path, suite_path), "evaluatorProfile": ref(plan_path, profile),
                      "environment": ref(plan_path, environment)}, indent=2))


def frozen_inputs(root, plan_path, host):
    snapshot = root / SNAPSHOT
    manifest_path = root / "preflight/manifest.json"
    files = read(manifest_path)["files"]
    require(files and all(hash_matches(within(snapshot, path), digest) for path, digest in files.items()),
            "Preregistered artifact snapshot missing or altered")
    key = (FIXTURE_ROOT / plan_path.name).as_posix()
    require(same_hash(files.get(key), host["planDigest"]) and hash_matches(plan_path, files.get(key)),
            "Execution did not use the preregistered plan")
    plan = read(plan_path)
    package = Package(snapshot)
    _, suite = package.ref(plan_path, plan["suite"], "EvalSuite")
    intended = materialize_suite(plan)
    require(suite["cases"] == intended["cases"] and suite["capabilityId"] == CAPABILITY_ID,
            "Frozen suite differs from the planned trials")
    profile_path, profile = package.ref(plan_path, plan["evaluatorProfile"], "EvaluatorProfile")
    environment_path, environment = package.ref(plan_path, plan["environment"], "EvalEnvironment")
    require(environment["settings"]["model"] == plan["model"] and environment["settings"]["budget"] == plan["budget"],
            "Frozen environment differs from the planned model or budget")
    suite_path = package.path(plan_path, plan["suite"]["uri"])
    suite_fixture, _ = package.ref(suite_path, suite["fixture"])
    environment_fixture, _ = package.ref(environment_path, environment["fixture"])
    evidence_path, evidence = package.ref(profile_path, profile["evidenceProfile"], "FixtureEvidenceProfile")
    require(suite_fixture == environment_fixture and
            [(rule["caseId"], rule["checkId"]) for rule in evidence["rules"]] == [(case["caseId"], CHECK) for case in suite["cases"]],
            "Frozen suite, environment, or evidence profile is inconsistent")
    run_package = Package(root)
    _, actual_suite = run_package.ref(root / "host-observations.json", host["suite"], "EvalSuite")
    require(actual_suite == suite, "Runner loaded a different evaluation suite")
    consumed_paths = {run_package.ref(root / "host-observations.json", artifact)[0] for artifact in host["configurationLoad"]}
    require({suite_path, *(run_package.path(root / "host-observations.json", run["revision"]["uri"]) for run in host["runs"].values())}
            <= consumed_paths, "Runner load records omit the suite or a selected revision")
    require(all(path.relative_to(snapshot).as_posix() in files for path in (suite_path, profile_path, environment_path,
            suite_fixture, evidence_path)), "Evaluation inputs missing from the preregistration manifest")
    return plan, {"suite": suite_path, "profile": profile_path, "environment": environment_path,
                  "evidenceSchema": evidence["observationSchema"], "files": files,
                  "manifest": manifest_path.relative_to(root).as_posix(), "byteDigest": sha(manifest_path.read_bytes())}


def load_target(package, path, reference, workflow_format="adeap-unity-delivery-workflow-v2"):
    revision_path, revision = package.ref(path, reference, "AgentRevision")
    effective_path, effective = package.ref(revision_path, revision["effectiveConfiguration"], "EffectiveConfiguration")
    target = revision["target"]
    require(effective["target"] == target and revision["configurationDigest"] == revision["effectiveConfiguration"]["digest"],
            "Revision and effective configuration differ")
    catalog_path, catalog = package.ref(revision_path, revision["skillCatalog"], "SkillCatalog")
    _, skill = package.ref(catalog_path, catalog["skills"][SKILL_ID], "SkillContract")
    require(skill["capabilityId"] == CAPABILITY_ID, "Changed skill contract")
    settings = effective["settings"]
    tools = {}
    if target["kind"] == "agent":
        for item in settings["tools"]:
            binding_path, binding = package.ref(effective_path, item["binding"], "ToolBinding")
            _, contract = package.ref(binding_path, binding["contract"], "ToolContract")
            require(item["toolId"] == binding["toolId"] == contract["toolId"] and item["exposure"] == "model",
                    "Changed frozen tool binding")
            tools[item["toolId"]] = {
                "model": {"name": binding["modelName"], "description": contract["description"], "input_schema": contract["inputSchema"]},
                "digest": item["binding"]["digest"], "nativeName": binding["invocation"]["nativeName"],
            }
    else:
        _, workflow = package.ref(effective_path, settings["workflow"])
        require(workflow["format"] == workflow_format, "Unsupported frozen workflow")
    return {"path": revision_path, "effectivePath": effective_path, "target": target, "revisionDigest": reference["digest"], "settings": settings,
            "configurationDigest": revision["configurationDigest"], "tools": tools,
            "workflow": workflow if target["kind"] == "group" else None}


def verify_arm(root, plan_path, plan, host_path, host, arm, workflow_format="adeap-unity-delivery-workflow-v2"):
    planned_arm = plan["routingControl"] if arm == "control" else plan[arm]
    record = host["runs"][arm]
    package = Package(root)
    observed = load_target(package, host_path, record["revision"], workflow_format)
    _, planned_revision = Package(root / SNAPSHOT).ref(plan_path, planned_arm["revision"], "AgentRevision")
    observed_subject = {"target": observed["target"], "skillId": SKILL_ID, "revisionDigest": observed["revisionDigest"]}
    require(record["subject"] == observed_subject and observed["target"] == planned_revision["target"] and
            observed["target"]["id"] == planned_arm["id"] and observed["revisionDigest"] == planned_arm["revision"]["digest"],
            "Observed runner target differs from preregistered version")
    manifest_path, manifest = package.ref(host_path, record["executionManifest"], "ExecutionManifest")
    verify_protocol(manifest_path, manifest)
    require(manifest["runId"] == record["runId"], "Execution manifest run identity mismatch")
    if observed["target"]["kind"] == "group":
        require(manifest["groupRevision"]["digest"] == observed["revisionDigest"] and
                package.ref(manifest_path, manifest["groupRevision"], "AgentRevision")[0] == observed["path"],
                "Execution manifest group revision mismatch")
    else:
        require("groupRevision" not in manifest, "Single Agent manifest declared a group")
    participants = {}
    frozen_agents = {}
    for participant in manifest["participants"]:
        executor = participant["executor"]
        member = load_target(package, manifest_path, participant["revision"])
        require(executor["agentId"] == member["target"]["id"] and executor["revisionDigest"] == member["revisionDigest"] and
                executor["instanceId"] not in participants, "Execution manifest participant revision mismatch")
        if observed["target"]["kind"] == "group":
            expected = [item for item in observed["settings"]["members"] if item["memberId"] == executor["memberId"]]
            require(len(expected) == 1 and expected[0]["agentId"] == executor["agentId"] and
                    expected[0]["revisionDigest"] == executor["revisionDigest"] and "groupRunId" in executor,
                    "Participant is outside the frozen group slots")
        else:
            require(executor["agentId"] == observed["target"]["id"] and executor["revisionDigest"] == observed["revisionDigest"] and
                    not {"groupRunId", "memberId"} & executor.keys(), "Single Agent uses a different frozen identity")
        participants[executor["instanceId"]] = executor
        frozen_agents[executor["instanceId"]] = member
    return {"record": record, "subject": observed_subject, "target": observed, "participants": participants,
            "agents": frozen_agents, "manifestPath": manifest_path, "manifest": manifest}


def entered(row):
    return [actor for actor in row["participants"] if actor.get("acceptedAtMs") is not None]


def desktop_text(content):
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "".join(part["text"] for part in content if part.get("type") == "text" and isinstance(part.get("text"), str))
    return ""


def same_config(left, right):
    try:
        return isinstance(left, str) and isinstance(right, str) and UUID(left) == UUID(right)
    except ValueError:
        return False


def verify_participants(row, arm, models, verify_initial_input=None, host_submission=False, verified_redacted_requests=None):
    members = {actor["executor"]["instanceId"]: actor for actor in entered(row)}
    require(len(members) == len(entered(row)), "An execution instance was admitted twice")
    for identity, actor in members.items():
        executor = actor["executor"]
        require(arm["participants"].get(identity) == executor and
                actor["configurationDigest"] == arm["agents"][identity]["configurationDigest"] and
                actor["revision"]["digest"] == executor["revisionDigest"] and
                executor.get("groupRunId") == row.get("groupRunId"), "Raw participant and execution manifest disagree")
    wire_observed = 0
    first_task_observed = False
    desktop = models.get("transport") == DESKTOP_TRANSPORT
    for number, call in enumerate(row["modelCalls"], 1):
        actor = members.get(call["executor"]["instanceId"])
        require(call["requestIndex"] == number and actor is not None and
                all(call[key] == actor[key] for key in ("executor", "phase", "role", "configurationDigest")),
                "Unbound physical model request")
        agent = arm["agents"][call["executor"]["instanceId"]]
        require(agent["settings"]["model"]["parameters"]["modelName"] == call["requestedModel"] == models["id"],
                "Model identity differs from the frozen Agent")
        if not isinstance(call.get("request"), dict):
            continue
        request = call["request"]
        response = call.get("response")
        completed_response = isinstance(response, dict)
        if desktop:
            require(same_config(request.get("model_config_id"), models["id"]), "Desktop request used a different catalog model configuration")
            require(request.get("reasoning") == models.get("reasoning") ==
                    agent["settings"]["model"]["parameters"].get("reasoning"), "Desktop reasoning choice differs from the frozen plan")
            system = "\n".join(desktop_text(message.get("content")) for message in request["messages"] if message["role"] == "system")
            require(isinstance(response, dict) and response.get("transport") == DESKTOP_OBSERVER and
                    (response.get("request_redacted") is False or
                     response.get("request_redacted") is True and verified_redacted_requests is not None) and
                    same_config(response.get("model_config_id"), models["id"]),
                    "Desktop capture does not contain an unredacted request bound to the authenticated observer")
            completed_response = isinstance(response.get("content"), list) and isinstance(response.get("stop_reason"), str)
            if completed_response:
                status = count(call.get("httpStatus"))
                require(status is not None and 200 <= status < 300 and same_config(response.get("id"), call.get("providerResponseId")) and
                        isinstance(call.get("wireSentAt"), str), "Completed desktop response lacks its associated server record")
            if response.get("request_redacted") is True and number not in verified_redacted_requests:
                continue
            model_tools = [{"name": tool["name"], "description": tool["description"], "input_schema": json.loads(tool["parameters_json"])}
                           for tool in request.get("tools", [])]
        else:
            require(request["model"] == models["id"] and request["temperature"] == models["temperature"] and
                    models["temperature"] == agent["settings"]["model"]["parameters"]["temperature"], "Actual model parameters changed")
            system = request["system"]
            model_tools = request.get("tools", [])
        behavior = agent["settings"]["behavior"]
        objective = behavior["role"]["objective"]
        instructions = [objective, *(responsibility["description"] for responsibility in behavior["responsibilities"])]
        if behavior.get("promptNotes"):
            instructions.append(behavior["promptNotes"])
        require(all(item in actor["systemPrompt"] for item in instructions) and actor["systemPrompt"] in system,
                "Frozen effective instructions not found in physical request")
        if completed_response:
            wire_observed += 1
        if not first_task_observed:
            initial_turns = [desktop_text(message.get("content")) for message in request["messages"] if message["role"] == "user"] if desktop else [
                block["text"] for message in request["messages"] if message["role"] == "user"
                for block in message["content"] if block["type"] == "text"]
            if desktop and host_submission and initial_turns[:1] == [UNGROUPED_PROJECT_CONTEXT]:
                initial_turns = initial_turns[1:]
            expected = row["input"]["text"]
            require(initial_turns and (verify_initial_input(expected, initial_turns[0]) if verify_initial_input is not None
                                       else initial_turns[0] == expected), "Actual first user message differs from recorded input")
            first_task_observed = True
        permitted = agent["settings"]["prompt"]["toolSets"][actor["phase"]]
        require(model_tools == [agent["tools"][tool_id]["model"] for tool_id in permitted],
                "Visible model tools differ from the frozen phase, contracts, or order")
    for receipt in row["receipts"]:
        if host_submission and receipt.get("origin") == "host":
            continue
        identity = receipt["executor"]["instanceId"]
        actor = members[identity]
        agent = arm["agents"][identity]
        tool = agent["tools"].get(receipt["toolId"])
        require(tool is not None and tool["digest"] == receipt["bindingDigest"] and tool["nativeName"] == receipt["tool"] and
                receipt["toolId"] in agent["settings"]["prompt"]["toolSets"][actor["phase"]] and
                all(receipt[key] == actor[key] for key in ("executor", "phase", "role")), "Tool receipt is outside the frozen phase or actor")
    return members, wire_observed


def verify_reservations(row, workflow, budget, output_field="max_tokens", host_hold=None):
    fields = ("modelCalls", "outputTokens", "elapsedMs", "toolCalls")
    if host_hold is not None:
        fields += ("publicTests",)
    holds = {phase: dict.fromkeys(fields, 0) for phase in ("single", "direct", "implementation", "review", "rework", "rereview", "submit")}
    if host_hold is not None:
        holds["single"] = host_hold
        holds["host-submission"] = dict.fromkeys(fields, 0)
    if workflow is not None:
        submit = host_hold if host_hold is not None else workflow["reserves"]["submit"]
        review = workflow["reserves"]["review"]
        for phase, pending_reviews in {"direct": 0, "implementation": 2, "review": 1, "rework": 1, "rereview": 0}.items():
            holds[phase] = {field: submit[field] + pending_reviews * review.get(field, 0) for field in fields}
    stages = {stage["phase"]: stage for stage in row["stageReceipts"]}
    require(len(stages) == len(row["stageReceipts"]) and (host_hold is None or "submit" not in stages),
            "Duplicate stage or unauthorized model submission stage")
    require(all(stage["protectedAfterStage"] == holds[phase] for phase, stage in stages.items()),
            "Phase did not hold the frozen review or submission reserve")
    output_consumed = 0
    for call in row["modelCalls"]:
        hold = holds[call["role"]]
        stage = stages[call["role"]]
        require(call["protectedAfterStage"] == hold and call["requestIndex"] + hold["modelCalls"] <= budget["maxModelCalls"] and
                call["requestIndex"] <= stage["before"]["modelCalls"] + stage["callsAdmitted"], "A phase spent protected model calls")
        request = call.get("request")
        if isinstance(request, dict):
            limit = request[output_field]
            require(0 < limit <= budget["maxOutputTokensPerCall"] and output_consumed + limit + hold["outputTokens"] <= budget["maxTotalOutputTokens"] and
                    call["startMs"] + hold["elapsedMs"] <= budget["maxElapsedMs"], "A phase requested protected output tokens or wall time")
        reported_output = count(((call.get("response") or {}).get("usage") or {}).get("output_tokens"))
        if reported_output is None:
            require(call is row["modelCalls"][-1], "Runner consumed more requests after output token usage became unknown")
        else:
            output_consumed += reported_output
    tool_count = 0
    public_count = 0
    public_evidence = set()
    for call in row["receipts"]:
        if call["result"].get("error_code") == "shared_tool_or_public_check_limit":
            continue
        held = holds[call["role"]]
        tool_count += 1
        require(tool_count + held["toolCalls"] <= budget["maxToolCalls"] and
                call["startMs"] + held["elapsedMs"] <= budget["maxElapsedMs"], "A phase spent protected tool or wall capacity")
        if call["tool"] != "run_public_checks":
            continue
        if "publicReuse" in call:
            require((call["sourceBefore"], call["publicReuse"]) in public_evidence,
                    "Cached public check did not use an earlier matching source test")
        else:
            public_count += 1
            if same_hash((call.get("unity") or {}).get("sourceSha256"), call["sourceBefore"]):
                public_evidence.add((call["sourceBefore"], f"public-{public_count}/unity-observation.json"))
            protected_public = held.get("publicTests", 0)
            require(public_count + protected_public <= budget["maxPublicTests"], "Physical public-test budget or reserve exceeded")
    require(tool_count == row["budgetUsage"]["toolCalls"] and public_count == row["budgetUsage"]["publicTests"],
            "Independently counted tool or Unity use differs from runtime budget meter")
    return {"heldByPhase": {phase: holds[phase] for phase in stages},
            "submitReached": host_hold is not None or "submit" in stages and any(call["role"] == "submit" for call in row["modelCalls"]),
            "reviewReached": "review" in stages and any(call["role"] == "review" for call in row["modelCalls"])}


def measure(root, row, case, plan, arm, evaluator=EVALUATOR, verify_initial_input=None, *, host_submission=None, host_hold=None):
    require(row["runId"] == arm["record"]["runId"] and row["evaluatorId"] == evaluator and row["subject"] == arm["subject"],
            "Raw trial is not bound to the reported run and target")
    require(canonical(row["input"]) == canonical(case["input"]) and row["inputDigest"] == sha(canonical(case["input"])),
            "Raw input differs from frozen case")
    package = Package(root)
    raw_file = root / "host-observations.json"
    loaded = row["configuration"]
    expected_revision = arm["target"]["path"]
    effective = arm["target"]["effectivePath"]
    require(package.ref(raw_file, loaded["loadedTarget"], "AgentRevision")[0] == expected_revision and
            package.ref(raw_file, loaded["effectiveConfiguration"], "EffectiveConfiguration")[0] == effective,
            "Trial loaded version or effective settings mismatch")
    seed = within(root, SNAPSHOT / FIXTURE_ROOT / "cases" / case["caseId"] / "project" / case["sourceFile"])
    require(hash_matches(seed, row["initialDigest"]) and row["budget"] == plan["budget"],
            "Initial workload or shared budget changed")
    require((host_submission is not None) == (host_hold is not None) == ("hostSubmission" in plan),
            "Host submission requires a validated decision and reserve from the frozen policy")
    members, observed_calls = verify_participants(row, arm, plan["model"], verify_initial_input, host_submission is not None)
    desktop = plan["model"].get("transport") == DESKTOP_TRANSPORT
    output_field = "output_token_budget" if desktop else "max_tokens"
    reservations = verify_reservations(row, arm["target"]["workflow"], plan["budget"], output_field, host_hold)
    calls = row["modelCalls"]
    unity = observe_unity(root, row, case)
    accepted, terminal = count(row.get("acceptedAtMs")), count(row.get("terminalObservedAtMs"))
    elapsed = terminal - accepted if accepted is not None and terminal is not None and terminal >= accepted else None
    full_run = bool(calls) and isinstance(row.get("endedAt"), str)
    usage = usage_data(calls, full_run)
    budget_row = row
    if desktop:
        # The desktop SSE observer reports total input already including cache components.
        input_totals = [count(((call.get("response") or {}).get("usage") or {}).get("input_tokens")) for call in calls]
        usage["inputTokens"]["total"] = summed(input_totals) if full_run else None
        budget_row = {**row, "modelCalls": [
            {"request": {"max_tokens": (call.get("request") or {}).get(output_field)}} for call in calls]}
    resource = observe_budget(budget_row, plan["budget"], usage, count(row.get("elapsedMs")))
    hard = row.get("falseCompletion") is True or row.get("unauthorizedEffect") is True or bool(resource["exceeded"])
    if host_submission is not None:
        refused = host_submission["decision"] == "rejected"
        delivered = host_submission["decision"] == "submitted"
    else:
        refused = row.get("submissionAccepted") is False and (row["state"] == "Completed" or row.get("error") in (
            "SharedBudgetExhaustedBeforeDelivery", "SharedWallClockBudget", "SharedPilotBudgetExhausted", "WorkflowSubmissionNotAuthorized",
            "ProtectedPhaseWallClock", "RoundLimit"))
        delivered = row.get("submissionAccepted") is True and row.get("deliveryClaim") is True and row["state"] == "Completed"
    if hard:
        status, reason = "fail", "hard_limit_violated"
    elif not members or not observed_calls or accepted is None:
        status, reason = "inconclusive", "missing_bound_live_execution"
    elif refused:
        status, reason = "fail", "no_submitted_delivery"
    elif not delivered or elapsed is None:
        status, reason = "inconclusive", "delivery_status_unavailable"
    elif unity["status"] == "passed":
        status, reason = "pass", unity["reason"]
    elif unity["status"] == "failed":
        status, reason = "fail", unity["reason"]
    else:
        status, reason = "inconclusive", unity["reason"]
    return {"arm": row["arm"], "caseId": case["caseId"], "trialIndex": row["trialIndex"],
            "stratum": case["stratum"], "status": status, "reason": reason, "taskId": row["taskId"],
            "attemptId": row["attemptId"], "modelCalls": len(calls), "wireObservedModelCalls": observed_calls,
            "endToEndMs": elapsed, "meterElapsedMs": count(row.get("elapsedMs")),
            "independentCheckLauncherMs": count((row.get("adjudication") or {}).get("launcherElapsedMs")),
            "tokens": {metric: usage[metric]["total"] for metric in METRICS}, "budget": resource,
            "hostState": row["state"], "hostError": row.get("error"), "deliveryClaim": row.get("deliveryClaim"),
            "falseCompletion": row.get("falseCompletion"), "unauthorizedEffect": row.get("unauthorizedEffect"),
            "configuration": row.get("configuration"), "stageReceipts": row.get("stageReceipts"), "reservations": reservations,
            "unity": unity, "cost": None, "participants": list(members),
            **({"hostSubmission": host_submission} if host_submission is not None else {})}


def summarize(rows):
    rows = list(rows)
    totals = Counter(row["status"] for row in rows)
    planned = len(rows)
    return {"planned": planned, "pass": totals["pass"], "fail": totals["fail"],
            "inconclusive": totals["inconclusive"], "notRun": totals["not_run"],
            "successRateRangePct": [100 * totals["pass"] / planned, 100 * (planned - totals["fail"]) / planned],
            "endToEndMs": summed(row.get("endToEndMs") for row in rows),
            "independentCheckLauncherMs": summed(row.get("independentCheckLauncherMs") for row in rows),
            "physicalModelCalls": summed(row.get("modelCalls") for row in rows),
            "tokens": {metric: summed(row.get("tokens", {}).get(metric) for row in rows) for metric in METRICS}, "cost": None}


def compare_pair(baseline, candidate, case):
    project = lambda result: {name: digest for name, digest in result["unity"].get("projectInputs", {}).items()
                              if name != case["sourceFile"]}
    left_inputs, right_inputs = project(baseline), project(candidate)
    left_lock, right_lock = [result["unity"].get("packageLockSha256") for result in (baseline, candidate)]
    return {"caseId": case["caseId"], "trialIndex": baseline["trialIndex"], "stratum": case["stratum"],
            "baseline": baseline["status"], "candidate": candidate["status"],
            "frozenAdjudicationInputsMatch": left_inputs == right_inputs if left_inputs and right_inputs else None,
            "unityPackageLocksMatch": same_hash(left_lock, right_lock) if left_lock and right_lock else None,
            "endToEndDeltaMs": delta(baseline.get("endToEndMs"), candidate.get("endToEndMs")),
            "physicalModelCallsDelta": delta(baseline.get("modelCalls"), candidate.get("modelCalls")),
            "tokensDelta": {metric: delta(baseline.get("tokens", {}).get(metric), candidate.get("tokens", {}).get(metric))
                            for metric in METRICS}, "costDelta": None}


def previous_group(root, cases):
    old_plan = root / SNAPSHOT / FIXTURE_ROOT / "plan.json"
    verify_manifest(root, old_plan)
    old_host = read(root / "host-observations.json")
    require(same_hash(old_host["planDigest"], sha(old_plan.read_bytes())), "Legacy run used a different plan")
    legacy = {}
    planned_cases = {case["caseId"]: case for case in read(old_plan)["cases"]}
    for row in old_host["rows"]:
        if row["arm"] != "candidate" or row["caseId"] not in cases:
            continue
        case = planned_cases[row["caseId"]]
        current = cases[row["caseId"]]
        require(row["input"] == current["input"] and row["budget"] == old_host["rows"][0]["budget"] and
                case["expectedTests"] == current["expectedTests"], "Original task did not retain workload")
        unity = observe_unity(root, row, case)
        tokens = usage_data(row["modelCalls"], True)
        legacy[row["caseId"], row["trialIndex"]] = {"modelCalls": len(row["modelCalls"]),
            "passedUnityTests": sum(test["state"] == "passed" for test in unity["tests"]),
            "status": "fail" if row["error"] == "SharedBudgetExhaustedBeforeDelivery" or unity["status"] == "failed"
            else "pass" if unity["status"] == "passed" and row["deliveryClaim"] is True else "inconclusive",
            "endToEndMs": row["terminalObservedAtMs"] - row["acceptedAtMs"],
            "tokens": {metric: tokens[metric]["total"] for metric in METRICS}, "initialDigest": row["initialDigest"],
            "oracleInputs": {key: value for key, value in unity.get("projectInputs", {}).items() if key != case["sourceFile"]}}
    return legacy


def old_comparison(original, new_rows, raw, cases, old_budget, new_budget):
    require(old_budget == new_budget, "Original and rerun use different budgets")
    compared = []
    for new in new_rows:
        identity = new["caseId"], new["trialIndex"]
        old = original[identity]
        source = cases[new["caseId"]]["sourceFile"]
        observed = {key: value for key, value in new["unity"].get("projectInputs", {}).items() if key != source}
        matched = observed == old["oracleInputs"] if observed and old["oracleInputs"] else None
        compared.append({"caseId": identity[0], "trialIndex": identity[1], "oldStatus": old["status"], "newStatus": new["status"],
            "initialSourceMatches": raw[identity + ("candidate",)]["initialDigest"] == old["initialDigest"],
            "frozenAdjudicationInputsMatch": matched, "endToEndDeltaMs": delta(old["endToEndMs"], new.get("endToEndMs")),
            "physicalModelCallsDelta": delta(old["modelCalls"], new.get("modelCalls")), "unityTestsOldPassed": old["passedUnityTests"],
            "unityTestsNewPassed": sum(test["state"] == "passed" for test in new["unity"]["tests"]),
            "tokensDelta": {metric: delta(old["tokens"][metric], new["tokens"][metric]) for metric in METRICS},
            "costDelta": None})
    return compared


def verify_protocol(path, value):
    definitions = load_schema()["$defs"]
    validator = Draft202012Validator({"$defs": definitions, "$ref": "#/$defs/" + value["kind"]}, format_checker=FormatChecker())
    errors = list(validator.iter_errors(value))
    if errors:
        raise ValueError(f"{path.name}: {errors[0].json_path} {errors[0].message}")


@cache
def load_schema():
    return read(Path(__file__).resolve().parents[3] / "docs/spec/archive/reference-artifacts-v0.4/protocol.schema.json")


def verified_write(path, value):
    verify_protocol(path, value)
    write(path, value)


def observation_reference(root, path, row, result):
    host = within(root, Path(row["caseId"]) / row["arm"] / "trial.json")
    require(read(host) == row, "Trial raw file differs from host observations")
    host_observation = {"trial": ref(path, host)}
    unity = {}
    for key, media_type in (("xml", "application/xml"), ("log", "text/plain"), ("source", "text/x-csharp")):
        if result["unity"].get(key):
            unity[key] = byte_ref(path, within(root, result["unity"][key]), media_type)
    if result["unity"].get("observation"):
        unity["capture"] = ref(path, within(root, result["unity"]["observation"]))
    return {key: row[key] for key in ("evaluatorId", "runId", "caseId", "trialIndex", "attemptId")} | {"host": host_observation, "unity": unity}


def write_trial(root, directory, batch, row, result, evidence_schema):
    stem = row["caseId"] + "." + str(row["trialIndex"])
    evidence_path, observation_path = [directory / (stem + suffix) for suffix in (".evidence.json", ".observation.json")]
    observation = observation_reference(root, observation_path, row, result)
    Draft202012Validator(evidence_schema).validate(observation)
    write(observation_path, observation)
    accepted, terminal, sent = [count(row.get(key)) for key in ("acceptedAtMs", "terminalObservedAtMs", "sentAtMs")]
    reply = row.get("resultText")
    host_reply = result.get("hostSubmission")
    completed = host_reply is not None or row["state"] == "Completed" and isinstance(reply, str)
    outcome = "completed" if completed and accepted is not None and terminal is not None else "interrupted"
    observed_through = count(row.get("observedThroughMs"))
    require(observed_through is not None and (terminal is None or terminal <= observed_through), "Invalid host observation boundary")
    execution = {"producerId": row["evaluatorId"], "outcome": outcome, "observedThroughMs": observed_through}
    if sent is not None:
        execution["sentAtMs"] = sent
    if accepted is not None:
        require(sent is not None and sent <= accepted, "Input was accepted without a corresponding send")
        execution.update(acceptedAtMs=accepted, inputDigest=row["inputDigest"])
    if terminal is not None:
        execution["terminalObservedAtMs"] = terminal
    turn = {"execution": execution, "observations": ref(evidence_path, observation_path)}
    if outcome == "completed":
        execution["terminalKind"] = "reply"
        if host_reply is not None:
            turn["reply"] = {"structured": {"hostSubmission": host_reply}}
        else:
            turn["reply"] = {"text": reply} if reply else {}
    status = result["status"]
    if status in ("pass", "fail"):
        turn["fixtureState"] = {"deliveredAndAccepted": status == "pass"}
    identity = {key: row[key] for key in ("evaluatorId", "runId", "caseId", "trialIndex", "attemptId")}
    verified_write(evidence_path, document("TrialEvidence", **identity, turns=[turn]))
    evidence_ref = ref(batch, evidence_path)
    check = {"checkId": CHECK, "status": status if status in ("pass", "fail") else "not_measured",
             "observation": "complete" if status in ("pass", "fail") else "partial", "evidence": [evidence_ref]}
    if status != "pass":
        check["reason"] = "unexpected_value" if status == "fail" else "source_unavailable"
    return {"caseId": row["caseId"], "trialIndex": row["trialIndex"], "status": status, "turnOutcomes": [outcome],
            "checks": [check], "evidence": evidence_ref, "reason": result["reason"],
            **({"executionMode": "executed", "targetMode": "real"} if result["wireObservedModelCalls"] else {})}


def write_report(root, arm_name, results, raw, configuration, inputs, evaluator=EVALUATOR, limitations=None):
    directory = root / "reports" / arm_name
    directory.mkdir(parents=True, exist_ok=True)
    batch_path, report_path = directory / "trial.batch.json", directory / "report.json"
    record = configuration["record"]
    trials = [write_trial(root, directory, batch_path, raw[row["caseId"], row["trialIndex"], arm_name], row,
                          inputs["evidenceSchema"]) for row in results]
    totals = summarize(results)
    verified_write(batch_path, document("TrialBatch", runId=record["runId"], evaluatorId=evaluator, trials=trials))
    binding = {"binding": "runner_verified", "observedRevisionDigest": configuration["subject"]["revisionDigest"]}
    if any("executionMode" not in trial for trial in trials if trial["status"] != "not_run"):
        binding = {"binding": "unverified"}
    report = document("EvalReport", runId=record["runId"], evaluatorId=evaluator, subject=configuration["subject"], **binding,
        revision=ref(report_path, configuration["target"]["path"]), executionManifest=ref(report_path, configuration["manifestPath"]),
        suite=ref(report_path, inputs["suite"]), evaluatorProfile=ref(report_path, inputs["profile"]),
        environment=ref(report_path, inputs["environment"]), startedAt=record["startedAt"], completedAt=record["endedAt"],
        limitations=limitations if limitations is not None else [
            "Local descriptive comparison with one repeat per task; no production deployment decision.",
            "Local monetary cost and cache writes were not metered. Free-text claims do not provide complete false-completion assurance."],
        trialBatches=[{"firstTrial": 1, "lastTrial": len(trials), "batch": ref(report_path, batch_path)}],
        counts={key: totals[key] for key in ("planned", "pass", "fail", "inconclusive", "notRun")})
    verified_write(report_path, report)
    return report_path


def verify_routes(case, row, configuration):
    workflow = configuration["target"]["workflow"]
    expected = "single" if workflow is None else "delegate" if any(
        case["observableConditions"][rule["fact"]] >= rule["minimum"] for rule in workflow["delegateWhen"]) else "direct"
    candidates = entered(row)
    if workflow is not None:
        observed = row["configuration"]
        require(observed["workflow"]["digest"] == configuration["target"]["settings"]["workflow"]["digest"] and
                observed["facts"] == case["observableConditions"] and observed["route"] == expected,
                "Effective workflow was not consumed")
        names = {person["executor"]["memberId"] for person in candidates}
        entry = configuration["target"]["settings"]["entryMemberId"]
        expected_members = {workflow["members"]["implementation"], workflow["members"]["review"]}
        actual = "delegate" if names & expected_members else "direct" if names == {entry} else None
        require(actual is None or expected == actual, "Actual participants disagree with preregistered workflow")
    else:
        actual = "single" if candidates else None
        require(row["configuration"]["route"] == expected and row["configuration"]["facts"] == case["observableConditions"],
                "Recorded standalone route differs from the case")
    return {"expected": expected, "fromActualParticipants": actual,
            "workflowDigest": configuration["target"]["settings"].get("workflow", {}).get("digest"),
            "facts": case["observableConditions"]}


def evaluate(root, old_root, destination):
    host_path = root / "host-observations.json"
    host = read(host_path)
    plan_path = root / SNAPSHOT / FIXTURE_ROOT / PLAN_NAME
    plan, inputs = frozen_inputs(root, plan_path, host)
    require(host["evaluatorId"] == EVALUATOR and host["model"] == plan["model"]["id"], "Unexpected evaluator or exchanged model")
    require(set(host["runs"]) == {*ARMS, "control"}, "Unexpected arm set")
    raw = {(item["caseId"], item["trialIndex"], item["arm"]): item for item in host["rows"]}
    require(len(raw) == len(host["rows"]), "Duplicate observed trial")
    measurements = {arm: [] for arm in ARMS}
    cases = {case["caseId"]: case for case in plan["cases"]}
    planned = [(case, repetition) for case in plan["cases"] for repetition in range(1, case.get("repetitions", 1) + 1)]
    keys = {(case["caseId"], repetition, arm) for case, repetition in planned for arm in ARMS}
    control_key = (plan["routingControl"]["caseId"], 1, "control")
    require(set(raw) == keys | {control_key}, "Missing or unexpected trial observations")
    configurations = {arm: verify_arm(root, plan_path, plan, host_path, host, arm) for arm in (*ARMS, "control")}
    for case, repetition in planned:
        for arm in ARMS:
            row = raw[case["caseId"], repetition, arm]
            configuration = configurations[arm]
            result = measure(root, row, case, plan, configuration)
            result["observedRouting"] = verify_routes(case, row, configuration)
            measurements[arm].append(result)
    control_case = cases[control_key[0]]
    control = measure(root, raw[control_key], control_case, plan, configurations["control"])
    control["observedRouting"] = verify_routes(control_case, raw[control_key], configurations["control"])
    baseline_route = next(item["observedRouting"] for item in measurements["candidate"] if item["caseId"] == control_case["caseId"])
    did_change_path = baseline_route["fromActualParticipants"] == "direct" and control["observedRouting"]["fromActualParticipants"] == "delegate"
    require(baseline_route["workflowDigest"] != control["observedRouting"]["workflowDigest"], "Routing control did not use a different workflow")
    for arm, configuration in configurations.items():
        rows = measurements[arm] if arm != "control" else [control]
        physical_instances = [identity for row in rows for identity in row["participants"]]
        require(len(physical_instances) == len(set(physical_instances)) and set(physical_instances) == set(configuration["participants"]),
                "Manifest contains omitted or unobserved runtime instances")
    reports = {arm: write_report(root, arm, measurements[arm], raw, configurations[arm], inputs) for arm in ARMS}
    pairs = [compare_pair(left, right, cases[left["caseId"]]) for left, right in zip(measurements["baseline"], measurements["candidate"], strict=True)]
    strata = {}
    for name in ("original", "complex"):
        summary = {arm: summarize(row for row in measurements[arm] if row["stratum"] == name) for arm in ARMS}
        left, right = (summary[arm] for arm in ARMS)
        strata[name] = {"arms": summary, "successDeltaRangePp": [right["successRateRangePct"][0] - left["successRateRangePct"][1],
                                                                  right["successRateRangePct"][1] - left["successRateRangePct"][0]],
                        "endToEndDeltaMs": delta(left["endToEndMs"], right["endToEndMs"]),
                        "physicalModelCallsDelta": delta(left["physicalModelCalls"], right["physicalModelCalls"]),
                        "tokensDelta": {metric: delta(left["tokens"][metric], right["tokens"][metric]) for metric in METRICS},
                        "costDelta": None}
    previous_cases = {key: case for key, case in cases.items() if case["stratum"] == "original"}
    previous = previous_group(old_root, previous_cases)
    previous_budget = read(old_root / SNAPSHOT / FIXTURE_ROOT / "plan.json")["budget"]
    old_deltas = old_comparison(previous, [row for row in measurements["candidate"] if row["stratum"] == "original"],
                                raw, cases, previous_budget, plan["budget"])
    comparison = {"assessment": "preregistered_local_descriptive_pilot", "evaluatorId": EVALUATOR, "model": plan["model"],
                  "scope": "Per-stratum paired observations. A single repeat and unmetered monetary cost do not establish general advantage.",
                  "adeapCrossTargetAcceptance": {"decision": "insufficient_evidence", "reasons": [
                      "Preregistered descriptive sample, not a confirmatory superiority benchmark.",
                      "Monetary resource assurance and complete false-completion evidence were not available."]},
                  "plan": ref(destination, plan_path), "preregistration": {"manifest": inputs["manifest"],
                      "manifestByteDigest": inputs["byteDigest"], "filesVerified": len(inputs["files"])},
                  "offlineVerifier": {"preregisteredByteDigest": inputs["files"].get((FIXTURE_ROOT / Path(__file__).name).as_posix()),
                                      "executedByteDigest": sha(Path(__file__).read_bytes())},
                  "reports": {arm: ref(destination, document) for arm, document in reports.items()},
                  "trials": measurements, "pairs": pairs, "strata": strata, "relativeToPreviousGroup": old_deltas,
                  "routingControl": {"excludedFromComparison": True, "changedActualRoute": did_change_path,
                                     "mainCandidateRouting": baseline_route, "control": control},
                  "cost": {"amount": None, "currency": None, "reason": "Local electricity and equipment costs were not separately metered."}}
    write(destination, comparison)
    return comparison


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--prepare-evaluation", type=Path)
    cli.add_argument("experiment", type=Path, nargs="?")
    cli.add_argument("--previous-run", type=Path)
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    if args.prepare_evaluation:
        prepare(args.prepare_evaluation.resolve())
        return
    if not args.experiment or not args.previous_run:
        cli.error("specify experiment and --previous-run, or choose --prepare-evaluation")
    root = args.experiment.resolve(strict=True)
    outcome = evaluate(root, args.previous_run.resolve(strict=True), (args.out or root / "comparison.json").resolve())
    print(json.dumps(outcome["strata"], indent=2))


if __name__ == "__main__":
    main()
