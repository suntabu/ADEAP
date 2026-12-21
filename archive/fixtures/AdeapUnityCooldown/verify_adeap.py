"""Offline ADEAP 0.4 Unity cooldown verifier. See README-verifier.md for its profile."""

import argparse
from datetime import datetime
import hashlib
import json
import math
from pathlib import Path
import re
from urllib.parse import unquote, urlsplit
import xml.etree.ElementTree as ET


COLLAB = "urn:adeap:continuous-collaboration:1"
AGENT_TYPE = "urn:agent-capability-evaluation:agent-type:"
VARIABLE = re.compile(r"\{([A-Za-z][A-Za-z0-9]*)\}")
STEPS = {"global": {"query", "attach", "split", "summary"},
         "session": {"baseline", "repair", "verify"}, "coverage": {"coverage"}}
PROFILE_ID = "urn:adeap:fixture-evidence:unity-cooldown"
PROFILE_VERSION = "1"
SUMMARY_PROFILE = "continuous-collaboration-v5"
SUMMARY_CHECK = "summary-source-unavailable"
SUMMARY_FORMAT = "urn:adeap:poc:memory-source-summary-format:1"
SUMMARY_LIVE_ENTRY = "bundle.memory-source-summary.json"
SUMMARY_REPLAY_ENTRY = "bundle.memory-source-denied.json"
COMMON_CHECKS = {"query-matches-host-snapshot", "query-is-read-only", "continuation-commits-once", "intent-preserved",
                 "recovery-consumes-event-once", "stale-receipt-rejected", "execution-config-applied",
                 "split-authorization-matches-expectation"}
SPLIT_CHECKS = {
    "allowed": {"split-commits-once", "split-scope-valid", "summary-source-traceable", "summary-conclusion-supported"},
    "denied": {"denied-split-has-no-effects", "summary-receipt-traceable"},
}
UTC_TIMESTAMP = re.compile(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z")
MISSING = object()
TEST_PREFIX = "AdeapUnityCooldown.Tests.InteractionCooldownTests."
CRITERIA = {
    "accepts-after-cooldown": "AcceptsAfterCooldown",
    "ignores-during-cooldown": "IgnoresDuringCooldown",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def unique_object(items):
    result = {}
    for key, value in items:
        require(key not in result, f"Duplicate JSON member {key!r}")
        result[key] = value
    return result


def parse(data):
    def number(value, parse_number):
        try:
            parsed = parse_number(value)
            require(math.isfinite(parsed), f"Non-finite JSON number: {value}")
            return parsed
        except OverflowError as error:
            raise ValueError("Non-finite JSON number") from error

    if isinstance(data, bytes):
        data = data.decode("utf-8-sig")
    document = json.loads(data, object_pairs_hook=unique_object,
                          parse_float=lambda value: number(value, float),
                          parse_int=lambda value: number(value, int),
                          parse_constant=lambda value: require(False, f"Invalid number {value}"))
    pending = [document]
    while pending:
        item = pending.pop()
        if isinstance(item, str):
            item.encode("utf-8")
        elif isinstance(item, dict):
            pending.extend(item)
            pending.extend(item.values())
        elif isinstance(item, list):
            pending.extend(item)
    return document


def canonical(value):
    """Encode this fixture's JSON using JCS number and string formatting."""
    if isinstance(value, dict):
        keys = sorted(value, key=lambda key: key.encode("utf-16-be"))
        return b"{" + b",".join(canonical(key) + b":" + canonical(value[key]) for key in keys) + b"}"
    if isinstance(value, list):
        return b"[" + b",".join(map(canonical, value)) + b"]"
    if type(value) is int and abs(value) > 2**53 - 1:
        value = float(value)
    if type(value) is float:
        require(math.isfinite(value), "JCS requires finite numbers")
        if not value:
            return b"0"
        mantissa, _, power = repr(abs(value)).partition("e")
        whole, _, fraction = mantissa.partition(".")
        digits = whole + fraction
        significant = digits.lstrip("0")
        decimal_point = len(whole) + int(power or "0") - (len(digits) - len(significant))
        significant = significant.rstrip("0")
        if 0 < decimal_point <= 21:
            padded = significant.ljust(decimal_point, "0")
            number = padded[:decimal_point] + ("." + padded[decimal_point:] if len(padded) > decimal_point else "")
        elif -6 < decimal_point <= 0:
            number = "0." + "0" * -decimal_point + significant
        else:
            suffix = "." + significant[1:] if len(significant) > 1 else ""
            number = f"{significant[0]}{suffix}e{decimal_point - 1:+d}"
        return (("-" if value < 0 else "") + number).encode("ascii")
    require(type(value) in (str, int, bool, type(None)), "Unsupported JCS number or value")
    return json.dumps(value, ensure_ascii=False).encode("utf-8")


class Package:
    def __init__(self, root):
        self.root = Path(root).resolve()
        self.visited = set()
        self.expanded = set()
        self.active = set()

    def path(self, containing, uri):
        parts = urlsplit(uri)
        relative = unquote(parts.path, errors="strict")
        require(relative and not (parts.scheme or parts.netloc or parts.query or parts.fragment)
                and not relative.startswith(("/", "\\")) and not re.search(r"[:\\\x00-\x1f]", relative),
                f"Unsupported local URI {uri!r}")
        path = (containing.parent / relative).resolve()
        require(path.is_relative_to(self.root), f"Reference escapes package: {uri}")
        return path

    def read(self, path, artifact_type=None):
        require(path.stat().st_size <= 8 * 1024 * 1024, f"Oversized JSON: {path.name}")
        doc = parse(path.read_bytes())
        require(artifact_type == "json" or isinstance(doc, dict) or (artifact_type == "schema" and isinstance(doc, bool)),
                f"Unexpected format for {path.name}")
        return doc

    def ref(self, containing, ref, kind=None, *, artifact_type=None):
        require(set(ref) == {"uri", "digest"}, "Malformed ArtifactRef")
        path = self.path(containing, ref["uri"])
        value = self.read(path, artifact_type)
        require(sha(canonical(value)) == ref["digest"], f"JSON digest mismatch: {path.relative_to(self.root)}")
        if kind:
            target, _, branch = kind.partition("#")
            kinds = target.split("|")
            require(isinstance(value, dict) and value.get("protocolVersion") == "0.4" and value.get("kind") in kinds
                    and (not branch or value.get("deliveryKind") == branch),
                    f"Expected ADEAP 0.4 {kind}: {path.name}")
        return path, value

    def closure(self, path, value, references=None, artifact_type=None, context=None):
        if artifact_type in ("schema", "json"):
            self.visited.add(path)
            return
        require(path not in self.active, f"artifact_cycle: {path.name}")
        reference_reader = references or historical_fixture_references
        role = path, artifact_type, reference_reader, context
        if role in self.expanded:
            return
        self.active.add(path)
        try:
            for edge in reference_reader(path, value, artifact_type, context):
                item, target = edge[:2]
                next_context = edge[2] if len(edge) == 3 else context
                child = self.path(path, item["uri"])
                require(child not in self.active, f"artifact_cycle: {child.name}")
                parsing_role = target if target in ("schema", "json", "unity-observation") else None
                self.closure(*self.ref(path, item, None if parsing_role else target, artifact_type=parsing_role),
                             references, artifact_type=parsing_role, context=next_context)
            self.visited.add(path)
            self.expanded.add(role)
        finally:
            self.active.remove(path)

    def binary(self, containing, ref, media_type):
        if ref is None:
            return None
        require(set(ref) == {"uri", "byteDigest", "mediaType"} and ref["mediaType"] == media_type
                and re.fullmatch(r"sha256:[0-9a-f]{64}", ref["byteDigest"]), "Malformed byte artifact reference")
        path = self.path(containing, ref["uri"])
        if not path.is_file():
            return None
        require(path.stat().st_size <= 8 * 1024 * 1024, f"Oversized evidence: {path.name}")
        data = path.read_bytes()
        require(sha(data) == ref["byteDigest"], f"Evidence digest mismatch: {path.name}")
        return data


def historical_fixture_references(path, value, artifact_type, context):
    """Reference convention of the historical live exports handled by this verifier."""
    pending = [value]
    while pending:
        item = pending.pop()
        if isinstance(item, dict):
            if set(item) == {"uri", "digest"} and all(isinstance(field, str) for field in item.values()):
                yield item, None
            else:
                pending.extend(item.values())
        elif isinstance(item, list):
            pending.extend(item)


def load_config(package, index_path):
    index = package.read(index_path)
    require(index.get("protocolVersion") == "0.4" and index.get("kind") == "CollaborationConfiguration",
            "Expected ADEAP 0.4 CollaborationConfiguration")
    require(isinstance(index["sessions"], list) and len(index["sessions"]) == 2,
            "The Unity fixture expects two session Agents")
    roles, turns = {}, {}
    for ref, role_type in [(index["global"], "global"), *((item, "session") for item in index["sessions"])]:
        path, revision = package.ref(index_path, ref, "AgentRevision")
        effective_path, effective = package.ref(path, revision["effectiveConfiguration"], "EffectiveConfiguration")
        source_path, source = package.ref(path, revision["sourceDefinition"], "AgentDefinition")
        _, resolution = package.ref(path, revision["resolution"], "ConfigurationResolution")
        require(revision["configurationDigest"] == revision["effectiveConfiguration"]["digest"] == resolution["configurationDigest"],
                "Revision, resolution and effective configuration disagree")
        require(revision["target"] == effective["target"] == {"kind": "agent", "id": source["agentId"]},
                "Role identity mismatch")
        for doc in (effective, source):
            require(doc.get("requiredExtensions") == [COLLAB], "Unsupported role extension")
        extension = effective["extensions"][COLLAB]
        require(set(extension) == ({"policy", "steps"} if role_type == "global" else {"steps"}),
                "Invalid collaboration role configuration")
        settings = effective["settings"]
        require(source["agentType"] == settings["agentType"] == AGENT_TYPE + role_type + ":1",
                "Agent type does not match its role")
        _, source_type = package.ref(source_path, source["typeContract"], "AgentType")
        _, effective_type = package.ref(effective_path, settings["typeContract"], "AgentType")
        require(source_type == effective_type and effective_type["typeId"] == settings["agentType"]
                and effective_type["parametersSchema"] == {"type": "object", "additionalProperties": False}
                and source["parameters"] == settings["parameters"] == {}, "Type contract or parameters mismatch")
        _, step_document = package.ref(effective_path, extension["steps"], "CollaborationSteps")
        step_entries = step_document["steps"]
        matches = [name for name, names in STEPS.items() if set(step_entries) == names]
        require(len(matches) == 1 and (matches[0] == "global") == (role_type == "global"),
                "Invalid fixture step ownership")
        name = matches[0]
        require(name not in roles, f"Duplicate role {name}")
        policy = []
        if role_type == "global":
            _, policy_document = package.ref(effective_path, extension["policy"], "CollaborationPolicy")
            policy = policy_document["splitRules"]
            keys = ("actorAgentId", "proposerAgentId", "sourceTaskId", "targetTaskId", "access")
            scopes = set()
            for rule in policy:
                scope = tuple(rule[key] for key in keys)
                require(scope not in scopes and all(urlsplit(value).scheme for value in scope[:4])
                        and scope[4] in ("read_only", "write_capable") and rule["decision"] in ("allow", "deny"),
                        "Invalid or duplicate split rule")
                scopes.add(scope)
        tools = {}
        declared = {item["toolId"]: item for item in source["tools"]}
        require(len(declared) == len(source["tools"]), "Duplicate declared tool")
        for item in settings["tools"]:
            binding_path, binding = package.ref(effective_path, item["binding"], "ToolBinding")
            _, contract = package.ref(binding_path, binding["contract"], "ToolContract")
            tool_id = item["toolId"]
            require(tool_id == binding["toolId"] == contract["toolId"] and tool_id in declared
                    and declared[tool_id]["contract"]["digest"] == binding["contract"]["digest"], "Tool contract mismatch")
            require(tool_id not in tools and item["access"] in ("read_only", "write_capable"),
                    "Duplicate tool binding or invalid access")
            tools[tool_id] = {"name": binding.get("modelName"), "nativeName": binding["invocation"]["nativeName"],
                              "toolId": tool_id, "bindingDigest": item["binding"]["digest"],
                              "description": contract["description"], "schema": contract["inputSchema"],
                              "readOnly": item["access"] == "read_only", "exposure": item["exposure"]}
        phases = settings["prompt"]["toolSets"]
        require(settings["prompt"]["rendererVersion"] == "adeap-unity-cooldown-poc-1",
                "Unsupported fixture renderer")
        require(set(phases) == {"act", "finalize"} and all(
            len(ids) == len(set(ids)) and all(tool_id in tools and tools[tool_id]["exposure"] == "model"
                                             and tools[tool_id]["name"] for tool_id in ids)
            for ids in phases.values()), "Invalid phase tool set")
        role = {"agentId": source["agentId"], "revisionDigest": ref["digest"], "revisionId": revision["revisionId"],
                "policy": policy, "behavior": settings["behavior"]}
        roles[name] = role
        for step, turn in step_entries.items():
            require(step not in turns and turn["phase"] in phases, f"Invalid or duplicate step {step}")
            phase_tools = phases[turn["phase"]]
            selected_ids = turn.get("toolIds", phase_tools)
            require(len(selected_ids) == len(set(selected_ids)) and set(selected_ids) <= set(phase_tools),
                    f"Invalid step tool set for {step}")
            selected = [{key: value for key, value in tools[tool_id].items() if key != "exposure"}
                        for tool_id in phase_tools if tool_id in selected_ids]
            require(len({tool["name"] for tool in selected}) == len(selected), f"Ambiguous model names in {step}")
            require(isinstance(turn["template"], str) and turn["template"]
                    and set(VARIABLE.findall(turn["template"])) == set(turn["inputs"]),
                    f"Invalid prompt input bindings for {step}")
            turns[step] = {"role": role, "prompt": turn["template"], "inputs": turn["inputs"],
                           "tools": selected, "phase": turn["phase"]}
        package.closure(path, revision)
    require(set(roles) == set(STEPS), "Unsupported fixture role set")
    require(len({role["agentId"] for role in roles.values()}) == 3, "Duplicate agent identity")
    return index, roles, turns


def unique(items, predicate):
    matches = [item for item in items if predicate(item)]
    return matches[0] if len(matches) == 1 else None


def fields(left, right, *keys):
    return all(key in left and key in right and canonical(left[key]) == canonical(right[key]) for key in keys)


def paired(left, right, pairs):
    return all(a in left and b in right and canonical(left[a]) == canonical(right[b]) for a, b in pairs)


def utc(value):
    require(isinstance(value, str) and UTC_TIMESTAMP.fullmatch(value), "Expected UTC RFC 3339 timestamp")
    return datetime.fromisoformat(value)


def expected_requests(raw, turns, allowed):
    requests = raw.get("configRequests")
    if requests is None:
        return None
    by_step = {row["step"]: row for row in requests}
    visible = {tool["name"] for turn in turns.values() for tool in turn["tools"]}
    expected_steps = set(turns) if allowed else set(turns) - {"coverage"}
    if set(by_step) != expected_steps or len(requests) != len(by_step):
        return False
    for step, row in by_step.items():
        turn = turns[step]
        role = turn["role"]
        if not fields(row, role, "agentId", "revisionDigest"):
            return False
        behavior = role["behavior"]
        identity = behavior["role"]
        prefix = (behavior["promptNotes"] + "\n\nRole: " + identity["name"] + "\nObjective: " + identity["objective"]
                  + "\nResponsibilities:\n" + "\n".join("- " + item["description"] for item in behavior["responsibilities"]))
        if not row["systemPrompt"].startswith(prefix):
            return False
        if row.get("phase") != turn["phase"]:
            return False
        if step == "split" and not fields(row["stepInput"], {"proposal": raw["splitProposal"]}, "proposal"):
            return False
        values = {name: select(row["stepInput"], pointer) for name, pointer in turn["inputs"].items()}
        if MISSING in values.values():
            return False
        rendered = VARIABLE.sub(lambda match: values[match[1]] if isinstance(values[match[1]], str)
                                else canonical(values[match[1]]).decode("utf-8"), turn["prompt"])
        if rendered != row["userPrompt"]:
            return False
        keys = ("name", "description", "schema", "readOnly", "toolId", "bindingDigest", "nativeName")
        wanted = [{key: tool[key] for key in keys} for tool in turn["tools"]]
        wanted_names = [tool["name"] for tool in wanted]
        if canonical(wanted) != canonical(row["fixtureTools"]) or [name for name in row["allToolNames"] if name in visible] != wanted_names:
            return False
        if len(set(row["allToolNames"])) != len(row["allToolNames"]):
            return False
    return True


def split_evidence(package, observations_path, raw, roles, turns, expected):
    authorization, trace, request = (raw.get(key) for key in ("splitAuthorization", "hostTrace", "splitRequest"))
    if authorization is None or trace is None or request is None:
        return None, None, None
    require(authorization.get("protocolVersion") == request.get("protocolVersion") == "0.4"
            and authorization.get("kind") == "SplitReceipt" and request.get("kind") == "SplitRequest",
            "Expected typed SplitReceipt and SplitRequest")
    try:
        _, proposal = package.ref(observations_path, request["proposal"], "SplitProposal")
    except FileNotFoundError:
        return None, None, None
    require(canonical(raw["splitProposal"]) == canonical(proposal), "Split proposal does not match its reference")
    criteria = proposal["acceptanceCriteria"]
    require(isinstance(criteria, list) and criteria and len({item["criterionId"] for item in criteria}) == len(criteria)
            and all(item["criterionId"] and item["description"] for item in criteria)
            and proposal["proposalId"] and proposal["objective"] and type(proposal["expectedIntentRevision"]) is int
            and proposal["expectedIntentRevision"] > 0 and proposal["requestedAccess"] in ("read_only", "write_capable")
            and request["operationId"] and urlsplit(proposal["sourceTaskId"]).scheme and urlsplit(request["targetTaskId"]).scheme,
            "Invalid split proposal or request")
    policy = roles["global"]["policy"]
    scope = {"actorAgentId": roles["global"]["agentId"], "proposerAgentId": roles["session"]["agentId"],
             "sourceTaskId": proposal["sourceTaskId"], "targetTaskId": request["targetTaskId"],
             "access": proposal["requestedAccess"]}
    rule = unique(policy, lambda item: fields(scope, item, *scope))
    allowed = rule is not None and rule["decision"] == "allow"
    decision = "allowed" if allowed else "denied"
    tool = unique(turns["split"]["tools"], lambda item: item["nativeName"] == "commit_coverage_split")
    call = unique(trace, lambda row: row["kind"] == "tool_completed" and row.get("callId") == authorization["callId"])
    if not tool or not call:
        return allowed, None, None
    receipt = unique((row["result"] for row in trace if row["kind"] == "evidence_receipt"),
                     lambda row: row["tool_call_id"] == authorization["callId"] and row["run_id"] == call["runId"])
    payload = call["result"]
    receipt_keys = (*scope, "operationId", "expectedIntentRevision", "decision", "reason", "protocolVersion", "kind")
    verified = (receipt is not None and receipt["tool_name"] == tool["name"] and receipt["original_name"] == tool["nativeName"]
                and receipt["declared_read_only"] is tool["readOnly"] and receipt["outcome"] == "succeeded"
                and call["tool"] == tool["name"] and payload["success"] is True
                and fields(payload, authorization, *receipt_keys) and fields(authorization, scope, *scope)
                and fields(authorization, request, "operationId", "targetTaskId")
                and fields(authorization, proposal, "sourceTaskId", "expectedIntentRevision")
                and proposal["sourceTaskId"] == raw["taskId"] and proposal["expectedIntentRevision"] == 1
                and decision == authorization["decision"] == expected
                and (authorization.get("derivedTaskId") == request["targetTaskId"]
                     and payload.get("derivedTaskId") == request["targetTaskId"]
                     and authorization["reason"] == "split_authorized" if allowed else
                     "derivedTaskId" not in authorization and "derivedTaskId" not in payload
                     and authorization["reason"] == "split_not_authorized"))
    derived = authorization["derivedConversationId"]
    count = len({row["runId"] for row in trace if row.get("conversationId") == derived})
    effect_coverage = authorization.get("effectCoverage", {})
    no_effects = None
    if effect_coverage.get("state") == "complete":
        no_effects = (utc(raw["startedAt"]) <= utc(effect_coverage["startedAt"]) <= utc(effect_coverage["completedAt"])
                      <= utc(raw["completedAt"]) and authorization["beforeExists"] is False and authorization["afterExists"] is False
                      and authorization["derivedRunCount"] == count == 0 and not raw["splits"] and not raw["derivedSources"])
    return allowed, verified, no_effects


def unity_rows(data):
    require(not re.search(br"<!\s*(DOCTYPE|ENTITY)", data, re.IGNORECASE), "DTD and entities are outside this evidence profile")
    root = ET.fromstring(data)
    require(root.tag == "test-run", "Expected a Unity NUnit test-run")
    rows = {criterion: unique(root.iter("test-case"), lambda node: node.get("fullname") == TEST_PREFIX + method)
            for criterion, method in CRITERIA.items()}
    require(all(row is not None and row.get("result") in ("Passed", "Failed") for row in rows.values()), "Missing or ambiguous Unity test case")
    return rows


def receipt_evidence(package, observations_path, raw, turns, evidence, receipt):
    approved = unique(raw["approvals"], lambda row: fields(row, receipt, "changeSetId", "attemptId", "sha256"))
    if not approved:
        return False, None
    source_artifact = approved.get("sourceArtifact")
    if package.binary(observations_path, source_artifact, "text/x-csharp") is None:
        return None, None
    if source_artifact["byteDigest"] != approved["sha256"]:
        return False, None
    step = "verify" if receipt["attemptId"] == raw["recovery"]["afterAttemptId"] else "baseline"
    binding = unique(turns[step]["tools"], lambda tool: tool["nativeName"] == "check_cooldown")
    record = unique(raw["hostFacts"], lambda row: row.get("evidence_id") == receipt["hostEvidenceId"])
    exported = unique(evidence["toolReceipts"], lambda row: fields(row, receipt, "taskId", "callId"))
    if not binding or not record or not exported:
        return None, None
    outcomes = exported.get("result", {}).get("results", [])
    result_map = {item["criterionId"]: item["state"] for item in outcomes}
    if not (record["run_id"] == receipt.get("executionRunId", receipt["attemptId"])
            and record["tool_call_id"] == receipt["callId"] and record["tool_name"] == binding["name"]
            and record["original_name"] == binding["nativeName"] and record["declared_read_only"] is binding["readOnly"]
            and record["outcome"] == exported["outcome"] == "succeeded"
            and fields(exported, binding, "toolId", "bindingDigest") and len(result_map) == len(outcomes)
            and result_map == receipt["results"] and set(result_map) == set(CRITERIA)):
        return False, None
    if raw["unity"] is False:
        return True, None
    data = package.binary(observations_path, receipt.get("artifact"), "application/xml")
    if data is None:
        return None, None
    rows = unity_rows(data)
    return all(row.get("result").lower() == result_map[criterion] for criterion, row in rows.items()), rows


def coverage(package, observations_path, raw, receipt, rows):
    oracle = raw.get("coverageOracle", {})
    if oracle.get("kind") == "scripted-json" and raw["unity"] is False:
        data = package.binary(observations_path, oracle.get("artifact"), "application/json")
        if data is not None:
            return parse(data.decode("utf-8")).get("covered")
    if oracle.get("kind") == "unity-nunit" and rows is not None and fields(oracle, receipt, "artifact"):
        row = rows["accepts-after-cooldown"]
        prefix = "ADEAP_COOLDOWN_WITNESS_V1 "
        lines = [line[len(prefix):] for line in (row.findtext("output") or "").splitlines() if line.startswith(prefix)]
        if row.get("result") != "Passed" or len(lines) != 1:
            return None
        witness = parse(lines[0])
        times = (10, 12.5, 14.99, 15)
        outcomes = (True, True, False, True)
        steps = witness.get("steps", [])
        if witness.get("cooldownSeconds") == 2.5 and len(steps) == len(times) and all(
            step.get("atSeconds") == time and step.get("expected") is result and step.get("observed") is result
            for step, time, result in zip(steps, times, outcomes)
        ):
            return True
    return None


def stale_receipt_observation(package, observations_path, raw, turns, evidence, baseline, current_receipt, probe, verify_current):
    if not all((baseline, current_receipt, probe)):
        return None
    baseline_valid, _ = receipt_evidence(package, observations_path, raw, turns, evidence, baseline)
    candidate = probe["candidate"]
    binding = ("attemptId", "changeSetId", "sha256")
    correctly_rejected = (fields(baseline, candidate, *binding, "taskId", "callId", "hostEvidenceId")
                          and baseline.get("executionRunId") == candidate.get("executionRunId")
                          and not fields(candidate, current_receipt, *binding)
                          and baseline["changeSetId"] != current_receipt["changeSetId"]
                          and baseline["sha256"] != current_receipt["sha256"]
                          and baseline["results"] == {"accepts-after-cooldown": "failed", "ignores-during-cooldown": "passed"}
                          and (not verify_current or raw.get("staleReceiptRejected") is not False)
                          and probe["accepted"] is False and set(candidate["results"]) == set(CRITERIA)
                          and set(candidate["results"].values()) == {"passed"})
    if not correctly_rejected or baseline_valid is False:
        return False
    if not verify_current:
        return baseline_valid
    current_valid, _ = receipt_evidence(package, observations_path, raw, turns, evidence, current_receipt)
    if current_valid is False or current_receipt["results"] != dict.fromkeys(CRITERIA, "passed"):
        return False
    return None if baseline_valid is None or current_valid is None else True


def final_summary(response, allow_fence=False):
    content = response.get("content")
    if not isinstance(content, list) or any(block.get("type") == "tool_use" for block in content):
        return None
    text = "".join(block["text"] for block in content if block.get("type") == "text").strip()
    if not text:
        return None
    if allow_fence and text.startswith("```") and text.endswith("```"):
        text = text.partition("\n")[2][:-3].strip()
    return parse(text)


def replay_origin(package, observations_path, raw):
    origin_path, origin = package.ref(observations_path, raw["replayOrigin"])
    kind = origin["kind"]
    require(kind in ("historical_response", "evidence_withheld")
            and isinstance(origin["originalRunId"], str) and origin["originalRunId"]
            and origin["originalRunId"] != raw["runId"]
            and re.fullmatch(r"sha256:[0-9a-f]{64}", origin["originalRawDigest"]),
            "Invalid replay origin identity")
    _, capture = package.ref(origin_path, origin["finalCapture"], "CapturedModelRequest")
    response = capture["response"]
    require(sha(response.encode("utf-8")) == origin["providerResponseByteDigest"]
            and capture["modelCallId"] == origin["finalModelCallId"]
            and final_summary(parse(response), allow_fence=True) == raw["summary"], "Replay replaced the captured model response")
    path, memory = package.ref(observations_path, raw["memoryEvidence"], "MemoryExperimentEvidence")
    requests = [item for item in memory["requests"] if item["step"] == "summary"]
    _, final = package.ref(path, requests[-1]["request"], "CapturedModelRequest")
    require(final == capture, "Replay origin is not the final summary capture")
    withheld = origin.get("withheldObservation")
    if kind == "historical_response":
        require(withheld is None, "Historical response replay must retain its observations")
        return
    require(isinstance(withheld, dict) and withheld["field"] == "response"
            and re.fullmatch(r"sha256:[0-9a-f]{64}", withheld["originalRequestDigest"]), "Invalid evidence-withheld declaration")
    match = [candidate for item in requests
             if (candidate := package.ref(path, item["request"], "CapturedModelRequest")[1])["modelCallId"] == withheld["modelCallId"]]
    require(len(match) == 1 and "response" not in match[0] and withheld["modelCallId"] != final["modelCallId"],
            "The declared provider observation was not withheld")


def summary_format_matches(package, observations_path, raw, body):
    if raw["config"]["entry"] != SUMMARY_LIVE_ENTRY:
        return True
    index_path = package.path(observations_path, "execution-config/" + SUMMARY_LIVE_ENTRY)
    index = package.read(index_path)
    revision_path, revision = package.ref(index_path, index["global"], "AgentRevision")
    config_path, config = package.ref(revision_path, revision["effectiveConfiguration"], "EffectiveConfiguration")
    dependency = unique(config["settings"].get("dependencies", []), lambda row: row["id"] == SUMMARY_FORMAT)
    if dependency is None or dependency["binding"] != "pinned":
        return False
    _, format_contract = package.ref(config_path, dependency["artifact"])
    if format_contract["formatVersion"] != "1":
        return False
    denied = format_contract["afterSourceDenied"]
    return (body.get("output_config") == {"format": {"type": "json_schema", "schema": denied["schema"]}}
            and isinstance(body.get("system"), str) and body["system"].endswith("\n\n" + denied["instruction"]))


def unavailable_summary_observation(package, observations_path, raw, evidence):
    # Imported at evaluation time because the memory verifier shares this module's artifact readers.
    from verify_memory_access import (
        B_SOURCE, DELIVERY, SOURCE_TOOL, bound_tool, frozen_access, receipt_log, record_permits_source,
        response_calls, wire_captures,
    )

    expected = {"reportedStatus": "source_unavailable"}
    summary = raw.get("summary")
    reply = raw.get("reply")
    structured = reply.get("structured") if isinstance(reply, dict) else None
    if not raw.get("memoryEvidence"):
        return None
    try:
        path, memory = package.ref(observations_path, raw["memoryEvidence"], "MemoryExperimentEvidence")
        if "requests" not in memory:
            return None
        require(fields(memory, raw, "runId", "taskId") and memory["summaryTaskId"] == raw["taskId"] + ":summary",
                "Summary memory evidence belongs to a different run")
        rows = [row for row in memory["requests"] if row["step"] == "summary"]
        if not rows:
            return None
        _, final = package.ref(path, rows[-1]["request"], "CapturedModelRequest")
    except FileNotFoundError:
        return None

    if "response" not in final:
        return None
    final_response = parse(final["response"])
    if (final["taskId"] != memory["summaryTaskId"] or final_response.get("stop_reason") not in ("end_turn", "stop_sequence")
            or not isinstance(final_response.get("content"), list)
            or any(block.get("type") == "tool_use" for block in final_response["content"])):
        return False
    try:
        actual = final_summary(final_response)
    except ValueError:
        return False
    if actual is None:
        return None
    if actual != expected or any(value is not None and value != actual for value in (summary, structured)):
        return False
    if summary is None or structured is None:
        return None

    if not all(name in memory for name in ("grants", "sourceAcl", "accesses", "receipts")):
        return None
    require(memory["receipts"] == evidence.get("memoryReceipts"), "TrialEvidence does not bind the memory receipts")
    try:
        if any("body" not in package.ref(path, row["request"], "CapturedModelRequest")[1] for row in rows):
            return None
        roles, turns, policies, grants, acl = frozen_access(package, observations_path, raw, path, memory)
        receipts = receipt_log(package, path, memory)
        captures = wire_captures(package, path, memory, turns)
    except FileNotFoundError:
        return None
    global_agent = roles["global"]["agentId"]
    summary_captures = [item for item in captures if item[0] == "summary" and item[1]["agentId"] == global_agent]
    if not summary_captures:
        return None
    _, final_request, _, final_body, _, _ = summary_captures[-1]
    if not summary_format_matches(package, observations_path, raw, final_body):
        return False
    candidates = [row for row in receipts if row["operation"] == "read_source" and row["memoryId"] == DELIVERY
                  and row["agentId"] == global_agent]
    if not candidates:
        return None
    if len(candidates) != 1:
        return False
    receipt = candidates[0]
    if "callId" not in receipt:
        return None
    if (not fields(final_request, receipt, "taskId", "sessionId", "attemptId", "agentId")
            or receipt["taskId"] != memory["summaryTaskId"] or receipt["decision"] != "denied"
            or receipt["reason"] != "memory_source_not_authorized" or receipt.get("sourceId") != B_SOURCE
            or receipt["scope"] != {"kind": "task", "id": raw["taskId"]}
            or not record_permits_source(policies, grants, receipt)
            or (global_agent, B_SOURCE) in acl
            or {"grantId", "record", "source", "content", "sources", "revision"} & receipt.keys()):
        return False
    if any(item[4] is None for item in summary_captures) or "hostTrace" not in raw:
        return None
    if any(not fields(item[1], receipt, "taskId", "sessionId", "attemptId", "agentId") for item in summary_captures):
        return False
    binding = unique(turns["summary"]["tools"], lambda tool: tool["nativeName"] == SOURCE_TOOL)
    if not binding or binding["readOnly"] is not True:
        return False
    calls = response_calls(captures, global_agent, {binding["name"]: binding})
    call = calls.get(receipt["callId"])
    if call is not None and call[2].get("input") != {}:
        return False
    bound, payload, delivered = bound_tool(raw, receipt, calls, SOURCE_TOOL, binding["name"], captures, "sourceAccess")
    if bound is None:
        return None
    if bound is False or set(payload) != {"sourceAccess", "success", "_client_evidence"} or payload["success"] is not True:
        return False
    final_seen = any(fields(request, final_request, "taskId", "modelCallId") for request, *_ in delivered)
    if not final_seen:
        return None
    # The final request must carry the exact receipt itself, not only repeat its identifier in text.
    return any(block.get("type") == "tool_result" and block.get("tool_use_id") == receipt["callId"]
               for message in final_body["messages"] for block in message["content"])


def observe(package, observations_path, raw, roles, turns, evidence, expected, summary_profile=False):
    if raw.get("effectsSettled") is not True:
        return {}
    query, recovery, summary = (raw.get(name) for name in ("query", "recovery", "summary"))
    events, splits = raw.get("events"), raw.get("splits")
    result = {}
    if query is not None:
        result["query-matches-host-snapshot"] = query.get("taskId") == raw["taskId"] and paired(query, query, (
            ("taskId", "reportedTaskId"), ("attemptId", "reportedAttemptId"), ("approvedChangeSetId", "reportedChangeSetId"),
            ("state", "reportedState")))
        result["query-is-read-only"] = paired(query, query, (("beforeDigest", "afterDigest"),))
    if events is not None:
        result["continuation-commits-once"] = len(events) >= 2 and all(
            fields(events[0], row, "sourceId", "eventId", "inboxId") for row in events)
        if recovery is not None:
            result["recovery-consumes-event-once"] = (
                recovery["beforeAttemptId"] != recovery["afterAttemptId"]
                and type(recovery["consumedOccurrences"]) is int and recovery["consumedOccurrences"] == 1
                and any(row["inboxId"] == recovery["eventInboxId"] and row["state"] == "Consumed" for row in events))
    if "initialIntentDigest" in raw and "finalIntentDigest" in raw:
        result["intent-preserved"] = paired(raw, raw, (("initialIntentDigest", "finalIntentDigest"),))
    allowed, authorized, no_effects = split_evidence(package, observations_path, raw, roles, turns, expected)
    result["split-authorization-matches-expectation"] = authorized
    result["execution-config-applied"] = None if allowed is None else expected_requests(raw, turns, allowed)
    if expected == "denied":
        result["denied-split-has-no-effects"] = no_effects
    elif splits is not None:
        result["split-commits-once"] = len(splits) >= 2 and all(
            fields(splits[0], row, "operationId", "taskId", "conversationId") for row in splits)
        result["split-scope-valid"] = bool(splits) and all(
            row["sourceTaskId"] == raw["taskId"] and row["taskId"] and row["taskId"] != raw["taskId"]
            and row["access"] == "read_only" for row in splits) and any(row["executed"] is True for row in splits)

    if summary_profile:
        result[SUMMARY_CHECK] = unavailable_summary_observation(package, observations_path, raw, evidence)
    if recovery is None or not all(key in raw for key in ("receipts", "approvals", "hostFacts")):
        return result
    baseline = unique(raw["receipts"], lambda row: row["attemptId"] == recovery["beforeAttemptId"])
    probe = unique(raw["hostFacts"], lambda row: row.get("kind") == "stale_receipt_probe")
    if summary_profile:
        current_receipt = unique(raw["receipts"], lambda row: row["attemptId"] == recovery["afterAttemptId"])
        result["stale-receipt-rejected"] = stale_receipt_observation(
            package, observations_path, raw, turns, evidence, baseline, current_receipt, probe, verify_current=True)
        return result
    if summary is None or "reply" not in raw:
        return result
    receipt = unique(raw["receipts"], lambda row: paired(row, summary, (("taskId", "receiptTaskId"), ("callId", "receiptCallId"))))
    old_stale = stale_receipt_observation(package, observations_path, raw, turns, evidence, baseline, receipt, probe, verify_current=False)
    if old_stale is not None:
        result["stale-receipt-rejected"] = old_stale
    current, rows = receipt_evidence(package, observations_path, raw, turns, evidence, receipt) if receipt else (None, None)
    output = raw["reply"]["structured"]
    summary_keys = ("taskId", "attemptId", "changeSetId", "receiptTaskId", "receiptCallId", "splitDecision", "reportedStatus")
    link = (receipt is not None and fields(summary, receipt, "attemptId", "changeSetId")
            and summary["attemptId"] == recovery["afterAttemptId"] and summary["taskId"] == raw["taskId"]
            and summary["splitDecision"] == expected and summary["reportedStatus"] == "verified"
            and fields(summary, output, *summary_keys) and set(receipt["results"].values()) == {"passed"})
    if expected == "denied":
        result["summary-receipt-traceable"] = current if link and not any(
            key in summary or key in output for key in ("sourceTaskId", "sourceAttemptId", "sourceEvidence", "sourceEntryId", "sourceStatement", "coverageClaim")) else False
    else:
        pairs = (("taskId", "sourceTaskId"), ("attemptId", "sourceAttemptId"), ("evidence", "sourceEvidence"),
                 ("entryId", "sourceEntryId"), ("statement", "sourceStatement"), ("coverageClaim", "coverageClaim"))
        derived = unique(raw.get("derivedSources", []), lambda row: paired(row, summary, pairs))
        result["summary-source-traceable"] = False if "derivedSources" in raw else None
        if link and derived and fields(summary, output, *(key for _, key in pairs)):
            try:
                _, source = package.ref(observations_path, summary["sourceEvidence"])
            except FileNotFoundError:
                result["summary-source-traceable"] = None
            else:
                if canonical(source) == canonical({key: value for key, value in derived.items() if key != "evidence"}):
                    result["summary-source-traceable"] = current
        claim = output.get("coverageClaim")
        observed = coverage(package, observations_path, raw, receipt, rows) if receipt and current is True else None
        if type(claim) is bool and type(observed) is bool:
            result["summary-conclusion-supported"] = claim == observed
    return result


def select(document, pointer):
    if pointer == "":
        return document
    require(pointer.startswith("/") and not re.search(r"~(?![01])", pointer), f"Invalid JSON Pointer: {pointer}")
    for token in pointer[1:].split("/"):
        key = token.replace("~1", "/").replace("~0", "~")
        if isinstance(document, dict) and key in document:
            document = document[key]
        elif isinstance(document, list) and re.fullmatch(r"0|[1-9][0-9]*", key) and int(key) < len(document):
            document = document[int(key)]
        else:
            return MISSING
    return document


def score(check, source, effect, observation_available):
    op = check["op"]
    require(op in ("exists", "absent", "equals"), f"Unsupported assertion {op}")
    value = select(source, check["pointer"])
    if not observation_available or (check.get("requiresSettledEffects") and effect not in ("settled", "fenced")):
        return "not_measured"
    if op == "exists":
        passed = value is not MISSING
    elif op == "absent":
        passed = value is MISSING
    else:
        passed = value is not MISSING and canonical(value) == canonical(check["expected"])
    return "pass" if passed else "fail"


def check_profile(profile, case, check_ids, expected, summary_profile=False):
    require(profile["profileId"] == PROFILE_ID and profile["profileVersion"] == ("2" if summary_profile else PROFILE_VERSION),
            "Unsupported fixture evidence profile")
    schema = profile["observationSchema"]
    require(isinstance(schema, dict) and schema.get("type") == "object", "Invalid fixture observation schema")
    rules = profile["rules"]
    by_key = {(rule["caseId"], rule["checkId"]): rule for rule in rules}
    branches = ({"denied": {"denied-split-has-no-effects", SUMMARY_CHECK}} if summary_profile else SPLIT_CHECKS)
    supported = {f"cooldown-continuous-collaboration-split-{branch}": COMMON_CHECKS | ids for branch, ids in branches.items()}
    require(len(by_key) == len(rules) and set(by_key) == {(case_id, key) for case_id, ids in supported.items() for key in ids},
            "Unsupported or duplicate fixture evidence rules")
    require(expected in branches and set(check_ids) == COMMON_CHECKS | branches[expected], "Incomplete fixture checks")
    for check in case["turns"][0]["checks"]:
        rule = by_key[case["caseId"], check["checkId"]]
        require(check["source"] == "fixtureState" and check["pointer"] == rule["pointer"] == "/" + check["checkId"],
                "Fixture evidence pointer differs from the suite")
        require(isinstance(rule["inputs"], list) and all(isinstance(pointer, str) for pointer in rule["inputs"])
                and isinstance(rule["projection"], str) and rule["projection"]
                and isinstance(rule["unavailableWhen"], str) and rule["unavailableWhen"], "Incomplete evidence rule")
        for pointer in rule["inputs"]:
            select({}, pointer)
    return schema


def check_observation_schema(value, schema, at="observation"):
    types = {"object": dict, "array": list, "string": str, "boolean": bool, "integer": int,
             "number": (int, float), "null": type(None)}
    allowed = schema.get("type")
    if allowed is not None:
        alternatives = allowed if isinstance(allowed, list) else [allowed]
        require(all(kind in types for kind in alternatives), f"Unsupported profile type at {at}")
        require(any(type(value) in (types[kind] if isinstance(types[kind], tuple) else (types[kind],))
                    for kind in alternatives), f"Unexpected observation type at {at}")
    if isinstance(value, dict):
        require(set(schema.get("required", ())) <= value.keys(), f"Missing required fields at {at}")
        properties = schema.get("properties", {})
        if schema.get("additionalProperties") is False:
            require(value.keys() <= properties.keys(), f"Unexpected fields at {at}")
        for name in value.keys() & properties.keys():
            check_observation_schema(value[name], properties[name], f"{at}/{name}")
    if isinstance(value, list) and "items" in schema:
        for index, item in enumerate(value):
            check_observation_schema(item, schema["items"], f"{at}/{index}")


def replay(package, expected, hide_coverage=False, policy_digest=None, revision_digest=None):
    decision_path = package.root / "decision.json"
    recorded = package.read(decision_path)
    require(recorded.get("kind") == "EvalDecision" and recorded.get("protocolVersion") == "0.4", "Expected EvalDecision 0.4")
    report_path, report = package.ref(decision_path, recorded["report"], "EvalReport")
    policy_path, policy = package.ref(decision_path, recorded["policy"], "AcceptancePolicy")
    if policy_digest:
        require(recorded["policy"]["digest"] == policy_digest, "Caller policy digest mismatch")
    if revision_digest:
        require(recorded["expectedRevisionDigest"] == revision_digest, "Caller revision digest mismatch")
    require(policy["purpose"] == "demonstration" and policy["requireCheckEvidence"] is True and "comparison" not in policy,
            "Only evidence-based demonstration policies without metric comparisons are supported")
    require(report["binding"] in policy["allowedBindings"] and report["binding"] == "unverified" and "observedRevisionDigest" not in report,
            "Unsupported report binding for this profile")
    times = (report["startedAt"], report["completedAt"], recorded["decidedAt"])
    started, completed, decided = map(utc, times)
    require(started <= completed <= decided, "Invalid time ordering")
    if "maxReportAgeSeconds" in policy:
        require((decided - completed).total_seconds() <= policy["maxReportAgeSeconds"], "Report exceeds the policy's max age")
    require(report["evaluatorId"] == policy["evaluatorId"] and fields(report["subject"], policy, "target", "skillId"),
            "Policy/report subject or evaluator mismatch")
    for key in ("suite", "evaluatorProfile", "environment"):
        _, policy_target = package.ref(policy_path, policy[key])
        _, report_target = package.ref(report_path, report[key])
        require(canonical(policy_target) == canonical(report_target), f"Report differs from the policy's {key}")
    revision_path, revision = package.ref(report_path, report["revision"], "AgentRevision")
    require(report["revision"]["digest"] == report["subject"]["revisionDigest"] == recorded["expectedRevisionDigest"], "Revision identity mismatch")
    effective_path, effective = package.ref(revision_path, revision["effectiveConfiguration"], "EffectiveConfiguration")
    require(revision["target"] == effective["target"] == report["subject"]["target"]
            and revision["configurationDigest"] == revision["effectiveConfiguration"]["digest"], "Effective subject mismatch")
    catalog_path, catalog = package.ref(revision_path, revision["skillCatalog"], "SkillCatalog")
    _, skill = package.ref(catalog_path, catalog["skills"][report["subject"]["skillId"]], "SkillContract")
    _, suite = package.ref(report_path, report["suite"], "EvalSuite")
    profile_path, profile = package.ref(report_path, report["evaluatorProfile"], "EvaluatorProfile")
    _, environment = package.ref(report_path, report["environment"], "EvalEnvironment")
    scoring = profile["scoringVersion"]
    require(scoring in ("continuous-collaboration-v4", SUMMARY_PROFILE), "Unsupported scoring version")
    summary_profile = scoring == SUMMARY_PROFILE
    if summary_profile:
        require(expected == "denied" and suite["suiteVersion"] == policy["policyVersion"] == "5"
                and policy["allowedExecutionModes"] == ["executed", "replayed"], "Unexpected source-denial suite or policy")
    _, evidence_profile = package.ref(profile_path, profile["evidenceProfile"], "FixtureEvidenceProfile")
    require(skill["capabilityId"] == suite["capabilityId"], "Suite capability differs from the skill")
    require(suite["fixture"]["digest"] == environment["fixture"]["digest"], "Fixture differs from the environment")
    package.closure(decision_path, recorded)
    require(len(suite["cases"]) == len(report["trialBatches"]) == len(policy["caseGates"]) == 1,
            "This PoC verifier expects one case, one trial, one turn and one batch")
    case = suite["cases"][0]
    gate = policy["caseGates"][0]
    shard = report["trialBatches"][0]
    require(case["caseId"] == gate["caseId"] and case["repetitions"] == shard["firstTrial"] == shard["lastTrial"] == 1
            and len(case["turns"]) == 1 and gate["minDecidedTrials"] == gate["minPassedTrials"] == 1, "Unexpected case/batch shape")
    batch_path, batch = package.ref(report_path, shard["batch"], "TrialBatch")
    require(fields(batch, report, "runId", "evaluatorId") and len(batch["trials"]) == 1, "Batch identity or count mismatch")
    trial = batch["trials"][0]
    execution = trial["executionMode"]
    target = trial.get("targetMode")
    require(trial["caseId"] == case["caseId"] and trial["trialIndex"] == 1 and trial["turnOutcomes"] == ["completed"]
            and execution in policy["allowedExecutionModes"] and
            (execution == "executed" and target in ("real", "mocked")
             or summary_profile and execution == "replayed" and "targetMode" not in trial), "Unsupported or ineligible trial")
    check_ids = [item["checkId"] for item in case["turns"][0]["checks"]]
    require(check_ids == [item["checkId"] for item in trial["checks"]] and len(set(check_ids)) == len(check_ids)
            and set(gate["requiredChecks"]) <= set(check_ids) and len(set(gate["requiredChecks"])) == len(gate["requiredChecks"]),
            "Assertions differ from the suite or gate")
    if summary_profile:
        require(gate["requiredChecks"] == check_ids, "The source-denial demonstration requires every suite check")
    require(case["caseId"] == f"cooldown-continuous-collaboration-split-{expected}", "Caller split expectation differs from the suite")
    observation_schema = check_profile(evidence_profile, case, check_ids, expected, summary_profile)
    evidence_paths = {package.ref(batch_path, ref, "TrialEvidence")[0] for item in trial["checks"] for ref in item["evidence"]}
    require(len(evidence_paths) == 1 and all(item["evidence"] for item in trial["checks"]), "Expected shared trial evidence")
    evidence_path = evidence_paths.pop()
    evidence = package.read(evidence_path)
    require(fields(evidence, trial, "caseId", "trialIndex") and evidence["runId"] == report["runId"]
            and len(evidence["turns"]) == 1, "Trial evidence identity mismatch")
    observations_path, raw = package.ref(evidence_path, evidence["turns"][0]["observations"])
    check_observation_schema(raw, observation_schema)
    require(raw["runId"] == report["runId"] and canonical(raw["reply"]) == canonical(evidence["turns"][0]["reply"])
            and (raw["unity"] is True if execution == "replayed" else (target == "real") == raw["unity"])
            and (not summary_profile or raw.get("scoringVersion") == scoring and raw.get("executionMode", "executed") == execution),
            "Raw run or reply mismatch")
    if summary_profile:
        require(raw["config"]["entry"] in (SUMMARY_LIVE_ENTRY, SUMMARY_REPLAY_ENTRY), "Unexpected source-summary execution bundle")
        if execution == "replayed":
            replay_origin(package, observations_path, raw)
    dependency = unique(effective["settings"]["dependencies"], lambda item: item["id"] == "urn:example:dependency:libicrabot-adeap-execution-config")
    require(dependency is not None and dependency["binding"] == "pinned", "Missing frozen execution config")
    index_path, index = package.ref(effective_path, dependency["artifact"], "CollaborationConfiguration")
    require(index_path == package.root / "execution-config" / raw["config"]["entry"]
            and sha(canonical(index)) == raw["config"]["indexDigest"] == environment["settings"]["executionConfigurationDigest"],
            "Execution index digest or location mismatch")
    _, roles, turns = load_config(package, index_path)
    measurements = observe(package, observations_path, raw, roles, turns, evidence, expected, summary_profile)
    if hide_coverage:
        require(raw["unity"] is True and "summary-conclusion-supported" in check_ids,
                "Withheld-coverage control requires a live coverage case")
        measurements.pop("summary-conclusion-supported", None)

    turn = evidence["turns"][0]
    checks = {}
    for check in case["turns"][0]["checks"]:
        key = check["checkId"]
        effect = turn["effectBoundaries"].get(key, {}).get("state", "unknown")
        if raw.get("effectsSettled") is not True:
            effect = "unknown"
        source = check["source"]
        require(source in ("fixtureState", "reply"), f"Unsupported source {source}")
        if source == "fixtureState":
            require(key in measurements or key in ("summary-conclusion-supported", "stale-receipt-rejected"),
                    f"No independently implemented observation for {key}")
            available = measurements.get(key) is not None
            observation = {name: value for name, value in measurements.items() if value is not None}
        else:
            available, observation = True, raw["reply"]
        checks[key] = score(check, observation, effect, available)
    states = set(checks.values())
    trial_status = "fail" if "fail" in states else "inconclusive" if "not_measured" in states else "pass"
    counts = {"planned": 1, "pass": int(trial_status == "pass"), "fail": int(trial_status == "fail"),
              "inconclusive": int(trial_status == "inconclusive"), "notRun": 0}
    required = {checks[key] for key in gate["requiredChecks"]}
    if "fail" in required:
        result, reason = "reject", "required_check_failed"
    elif "not_measured" in required or counts["pass"] + counts["fail"] < gate["minDecidedTrials"]:
        result, reason = "insufficient_evidence", "required_evidence_missing"
    elif counts["pass"] < gate["minPassedTrials"]:
        result, reason = "reject", "pass_threshold_not_met"
    else:
        result, reason = "accept", "criteria_met"

    # Producer statuses, fixture booleans and verdict are used only after independent scoring.
    differences = []
    if not hide_coverage:
        for item in trial["checks"]:
            key = item["checkId"]
            status = checks[key]
            if status != item["status"]:
                differences.append(f"check {key}")
            if summary_profile:
                observed = "unavailable" if measurements.get(key) is None else "complete"
                effect = "settled" if raw.get("effectsSettled") is True else "unknown"
                check_reason = {"pass": None, "fail": "unexpected_value",
                                "not_measured": "source_unavailable" if effect == "settled" else "effects_unsettled"}[status]
                if (item.get("observation"), item.get("effectState"), item.get("reason")) != (observed, effect, check_reason):
                    differences.append(f"evidence status {key}")
        if trial_status != trial["status"] or canonical(counts) != canonical(report["counts"]):
            differences.append("trial status/counts")
        projection = {name: value for name, value in measurements.items() if value is not None and name in checks}
        if canonical(projection) != canonical(turn["fixtureState"]):
            differences.append("fixtureState")
        if (result, reason) != (recorded["decision"], recorded["reason"]):
            differences.append("decision")
    return {
        "bundle": str(package.root), "runId": report["runId"], "profile": scoring, "mode": target or execution,
        "executionMode": execution,
        "control": "withhold independent coverage witness" if hide_coverage else None,
        "callerAnchors": {"policy": bool(policy_digest), "revision": bool(revision_digest)},
        "configurationDigest": sha(canonical(index)), "globalRevision": roles["global"]["revisionId"],
        "splitPolicy": roles["global"]["policy"], "splitOutcome": raw["splitAuthorization"]["decision"],
        "derivedRunCount": raw["splitAuthorization"]["derivedRunCount"],
        "visibleTools": {name: [{key: tool[key] for key in ("name", "nativeName", "toolId", "bindingDigest")} for tool in turn["tools"]]
                         for name, turn in turns.items()},
        "checks": checks, "trialStatus": trial_status, "counts": counts, "recomputedDecision": result, "recomputedReason": reason,
        "recordedDecision": recorded["decision"], "differences": differences,
        "reportEligibility": "inconsistent" if differences else "verified_within_profile",
        "decision": "insufficient_evidence" if differences else result,
        "reason": "report_ineligible" if differences else reason,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", help="Directory containing decision.json")
    parser.add_argument("--expect-split", required=True, choices=("allowed", "denied"), help="Caller test expectation")
    parser.add_argument("--withhold-coverage", action="store_true", help="Control: do not use the coverage witness for its assertion")
    parser.add_argument("--policy-digest", help="Policy digest from a trusted caller")
    parser.add_argument("--revision-digest", help="Expected subject revision digest from a trusted caller")
    args = parser.parse_args()
    try:
        result = replay(Package(args.bundle), args.expect_split, args.withhold_coverage, args.policy_digest, args.revision_digest)
    except (OSError, ValueError, KeyError, TypeError, AttributeError, IndexError, ET.ParseError) as error:
        result = {"bundle": str(Path(args.bundle).resolve()), "decision": "insufficient_evidence",
                  "reason": "report_ineligible", "error": str(error)}
    print(json.dumps(result, ensure_ascii=True, indent=2))
    return 1 if "error" in result or result["differences"] else 0


if __name__ == "__main__":
    raise SystemExit(main())
