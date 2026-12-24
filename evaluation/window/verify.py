"""Independently replay a real local Unity window from frozen files."""

import argparse
from datetime import datetime, timedelta
from hashlib import sha256
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

import rfc8785


PROFILE = "urn:adeap:live-window:2"
STAGES = ("worker-a", "itinerary", "worker-b")
METRIC_NAMES = ("modelRequests", "toolCalls", "inputTokens", "outputTokens")
SOURCE_SEPARATOR = "\n\nCURRENT SOURCE (read only):\n"
SYSTEM_PROMPT = "Follow the user's format exactly."


class KnownFailure(Exception):
    pass


def expect(predicate, reason):
    if not predicate:
        raise KnownFailure(reason)


def checksum(data):
    return "sha256:" + sha256(data).hexdigest()


def timestamp(value):
    time = datetime.fromisoformat(value)
    if time.utcoffset() != timedelta(0):
        raise ValueError("Expected UTC observation")
    return time


def read_ref(run, reference):
    uri = Path(reference["uri"])
    resolved = (run / uri).resolve()
    expect(not uri.is_absolute() and not uri.drive and resolved.is_relative_to(run), "evidence_digest_mismatch")
    data = resolved.read_bytes()
    expect(checksum(data) == reference["digest"], "evidence_digest_mismatch")
    return data


def parse_model_output(response):
    text = "".join(part["text"] for part in response["content"] if part["type"] == "text").strip()
    fenced = re.fullmatch(r"```(?:json)?\s*\n(.*?)\n```", text, re.S | re.I)
    try:
        return json.loads(fenced.group(1) if fenced else text)
    except json.JSONDecodeError as error:
        raise KnownFailure("model_output_invalid") from error


def index_unique(rows, key):
    entries = {item[key]: item for item in rows}
    expect(len(entries) == len(rows), "evidence_identity_conflict")
    return entries


def user_prompt(request):
    messages = request["messages"]
    expect(len(messages) == 1 and messages[0]["role"] == "user"
           and request["system"] == SYSTEM_PROMPT and not request.get("tools"), "model_input_binding_mismatch")
    content = messages[0]["content"]
    if isinstance(content, str):
        return content
    expect(all(part["type"] == "text" for part in content), "model_input_binding_mismatch")
    return "".join(part["text"] for part in content)


def inspect_unity(run, record, names):
    process_file = read_ref(run, record["process"])
    phases = index_unique([json.loads(line) for line in process_file.splitlines()], "phase")
    start, end = phases["started"], phases["completed"]
    expect(start["pid"] == end["pid"] == record["pid"] and end["exitCode"] == record["exitCode"], "unity_process_mismatch")
    started, completed = timestamp(record["startedAt"]), timestamp(record["completedAt"])
    expect(started == timestamp(start["startedAt"]) == timestamp(end["startedAt"])
           and completed == timestamp(end["completedAt"]) and started < completed, "unity_process_mismatch")
    if end["timedOut"]:
        raise ValueError("Unity test process did not complete")
    if record["id"] == "B" and record["exitCode"] == 2:
        raise KnownFailure("unity_tests_failed")
    study = read_ref(run, record["xml"])
    read_ref(run, record["log"])
    source = read_ref(run, record["input"])
    if b"<!DOCTYPE" in study.upper():
        raise ValueError("Unexpected XML document type")
    nunit = ET.fromstring(study)
    if nunit.tag != "test-run":
        raise ValueError("Unexpected test result format")
    nodes = nunit.findall(".//test-case")
    cases = {name: [case for case in nodes if case.get("fullname") == name] for name in names}
    if any(len(found) != 1 for found in cases.values()):
        raise ValueError("Missing or ambiguous Unity test")
    states = {name: found[0].get("result") for name, found in cases.items()}
    if not all(result in ("Passed", "Failed") for result in states.values()):
        raise ValueError("Unity did not finish the declared tests")
    if record["id"] == "B":
        if nunit.get("result") == "Failed" or "Failed" in states.values():
            raise KnownFailure("unity_tests_failed")
        if record["exitCode"] != 0:
            raise ValueError("Unity completion is not established")
        expect(nunit.get("result") == "Passed" and "Failed" not in {suite.get("result") for suite in nunit.findall(".//test-suite")},
               "unity_tests_failed")
    return {"started": started, "completed": completed, "source": source, "states": states}


def event_times(evidence):
    ordered = evidence["events"]
    expect([item["seq"] for item in ordered] == list(range(1, len(ordered) + 1)), "event_order_invalid")
    result = {key: timestamp(row["at"]) for key, row in index_unique(ordered, "id").items()}
    expect(list(result.values()) == sorted(result.values()), "event_order_invalid")
    return result


def verify_itinerary(run, plan, calls, evidence):
    rule = plan["trip"]
    reply = parse_model_output(json.loads(read_ref(run, calls["itinerary"]["response"])))
    expect(set(reply) == {"city", "bookings", "days", "unverified"}
           and all(reply[k] == rule[k] for k in ("city", "bookings", "unverified"))
           and isinstance(reply["days"], list) and len(reply["days"]) == rule["days"], "model_output_invalid")
    chosen = []
    for number, day in enumerate(reply["days"], 1):
        expect(isinstance(day, dict) and set(day) == {"day", "morning", "afternoon"}
               and type(day["day"]) is int and day["day"] == number
               and day["afternoon"] == rule["afternoons"][number - 1]
               and isinstance(day["morning"], list) and len(day["morning"]) == 1
               and day["morning"][0] in rule["places"] and day["morning"][0] not in chosen, "model_output_invalid")
        chosen.extend(day["morning"])
    receipt = index_unique(evidence["deliveries"], "requestId")["itinerary"]
    expect(rfc8785.dumps(reply) == rfc8785.dumps(json.loads(read_ref(run, receipt["payload"]))), "model_output_invalid")


def verify(run, locked_digest):
    plan_bytes = (run / "plan.json").read_bytes()
    expect(checksum(plan_bytes) == locked_digest, "evidence_digest_mismatch")
    plan = json.loads(plan_bytes)
    registration = json.loads((run / "registration.json").read_bytes())
    evidence = json.loads((run / "evidence.json").read_bytes())
    expect(plan["profile"] == evidence["profile"] == PROFILE and plan["windowId"] == evidence["windowId"]
           and registration["planDigest"] == evidence["planDigest"] == locked_digest, "evidence_digest_mismatch")
    spec = plan["spec"]
    expect(spec["revision"] == "2026-12-23.6"
           and spec["normativeDocumentDigest"] == "sha256:f9d0e6823b634122b432b84322cc1aae1af2a82e052a34d1b62d650b93518fe1"
           and spec["schemaDigest"] == "sha256:2f2958e1ad2101f3fad49dd524a8e87aea5d1c5b3011a62c56dbdf1900ae9047"
           and checksum((run / "spec/protocol.md").read_bytes()) == spec["normativeDocumentDigest"]
           and checksum(rfc8785.dumps(json.loads((run / "spec/protocol.schema.json").read_bytes()))) == spec["schemaDigest"],
           "evidence_digest_mismatch")
    for retained in plan["frozenInputs"]:
        read_ref(run, retained)
    source = previous_source = read_ref(run, plan["initialSource"])
    when = event_times(evidence)
    closed = timestamp(evidence["closedAt"])
    expect(timestamp(registration["registeredAt"]) < when["window-open"] <= max(when.values()) <= closed,
           "event_order_invalid")

    raw_calls = index_unique(evidence["models"], "stage")
    index_unique(evidence["models"], "physicalRequestId")
    # Defer missing observations until all independently provable failures have been checked.
    unity = index_unique(evidence["unity"], "id")
    pending = []
    requests = {}
    for stage in STAGES:
        try:
            row = raw_calls[stage]
            requests[stage] = json.loads(read_ref(run, row["request"]))
            cap = requests[stage]["max_tokens"]
            expect(type(cap) is int and type(row["reservedOutputTokens"]) is int and cap > 0
                   and cap == row["reservedOutputTokens"] == plan["model"]["stages"][stage],
                   "model_dispatch_cap_exceeds_reservation")
        except (OSError, KeyError, ValueError, TypeError) as error:
            pending.append(error)
    try:
        final = inspect_unity(run, unity["B"], plan["unity"]["tests"])
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError) as error:
        pending.append(error)
    try:
        verify_itinerary(run, plan, raw_calls, evidence)
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        pending.append(error)
    if pending:
        raise pending[0]
    usage = dict.fromkeys(METRIC_NAMES, 0)
    prompts, replies = {}, {}
    reserved = 0
    for stage in STAGES:
        call = raw_calls[stage]
        request = requests[stage]
        response = json.loads(read_ref(run, call["response"]))
        transport = json.loads(read_ref(run, call["transport"]))
        sent, completed = timestamp(call["sentAt"]), timestamp(call["completedAt"])
        limit = call["reservedOutputTokens"]
        expect(request["model"] == plan["model"]["alias"] == response["model"]
               and request["temperature"] == plan["model"]["temperature"], "model_mismatch")
        expect(response["id"] == call["physicalRequestId"], "evidence_identity_conflict")
        expect(all(part["type"] != "tool_use" for part in response["content"]), "model_output_invalid")
        expect(when[f"{stage}-started"] <= sent < completed <= closed and transport["status"] == 200
               and timestamp(transport["sentAt"]) == sent and timestamp(transport["receivedAt"]) == completed,
               "event_order_invalid")
        amounts = response["usage"]
        input_amounts = [amounts["input_tokens"], amounts.get("cache_creation_input_tokens", 0),
                         amounts.get("cache_read_input_tokens", 0)]
        output_amount = amounts["output_tokens"]
        expect(all(type(value) is int and value >= 0 for value in (*input_amounts, output_amount)), "usage_invalid")
        expect(output_amount <= limit, "model_dispatch_cap_exceeds_reservation")
        usage["modelRequests"] += 1
        usage["inputTokens"] += sum(input_amounts)
        usage["outputTokens"] += output_amount
        reserved += limit
        prompts[stage] = user_prompt(request)
        replies[stage] = parse_model_output(response)
    expect(len(raw_calls) == len(STAGES) and reserved <= plan["budget"]["outputTokens"], "budget_exceeded")

    writes = index_unique(evidence["writes"], "stage")
    for stage in ("worker-a", "worker-b"):
        prompt = plan["prompts"][stage] + SOURCE_SEPARATOR + source.decode("utf-8")
        expect(prompt == prompts[stage], "model_input_binding_mismatch")
        candidate = replies[stage]["code"].encode("utf-8")
        if stage in writes:
            entry = writes[stage]
            expect(entry["path"] == plan["unity"]["sourceFile"] == plan["scope"]["allowedWrite"], "write_binding_mismatch")
            expect(timestamp(raw_calls[stage]["completedAt"]) <= timestamp(entry["startedAt"])
                   <= timestamp(entry["latestPossibleEffectAt"]) <= timestamp(entry["observedAt"]) <= closed, "write_binding_mismatch")
            expect(source == read_ref(run, entry["before"]) and candidate == read_ref(run, entry["after"]), "write_binding_mismatch")
            usage["toolCalls"] += 1
        else:
            expect(candidate == source, "write_binding_mismatch")
        source = candidate
        if stage == "worker-a":
            recovered = source

    interrupted = evidence["interrupt"]
    checkpoint = json.loads(read_ref(run, interrupted["checkpoint"]))
    expect(when["worker-a-interrupt-requested"] == timestamp(interrupted["requestedAt"])
           < when["worker-a-exited"] == timestamp(interrupted["exitedAt"])
           <= when["worker-a-settled"] == timestamp(interrupted["settledAt"]) < when["worker-b-started"], "old_worker_effects_unsettled")
    expect(interrupted["exitCode"] != 0 and checkpoint["pid"] == interrupted["pid"] and checkpoint["stage"] == "worker-a"
           and checkpoint["sourceDigest"] == checksum(recovered) and checkpoint["beforeDigest"] == checksum(previous_source)
           and checkpoint["path"] == plan["unity"]["sourceFile"]
           and checkpoint["physicalRequestId"] == raw_calls["worker-a"]["physicalRequestId"]
           and all(checkpoint["pending"][name] == 0 for name in METRIC_NAMES)
           and read_ref(run, interrupted["settledSource"]) == recovered, "old_worker_effects_unsettled")
    if "worker-a" in writes:
        expect(checkpoint["operationId"] == writes["worker-a"]["operationId"]
               and timestamp(checkpoint["latestPossibleEffectAt"]) == timestamp(writes["worker-a"]["latestPossibleEffectAt"])
               and timestamp(checkpoint["observedAt"]) == timestamp(writes["worker-a"]["observedAt"]) <= when["worker-a-interrupt-requested"],
               "old_worker_effects_unsettled")

    first = inspect_unity(run, unity["A"], plan["unity"]["tests"])
    expect(first["started"] == when["unity-a-started"] and final["started"] == when["unity-b-started"]
           and first["source"] == previous_source and final["source"] == source, "unity_artifact_mismatch")
    expect(timestamp(raw_calls["worker-b"]["completedAt"]) <= final["started"], "unity_artifact_mismatch")
    if "worker-b" in writes:
        expect(timestamp(writes["worker-b"]["observedAt"]) <= final["started"], "unity_artifact_mismatch")
    usage["toolCalls"] += len(unity)

    delivered = index_unique(evidence["deliveries"], "requestId")
    expect(plan["prompts"]["itinerary"] == prompts["itinerary"], "model_input_binding_mismatch")
    expect(first["started"] <= when["itinerary-started"] <= timestamp(raw_calls["itinerary"]["completedAt"])
           <= timestamp(delivered["itinerary"]["at"]) == when["itinerary-delivered"] < first["completed"], "itinerary_outside_unity_window")
    proof = json.loads(read_ref(run, delivered["unity"]["payload"]))
    expect(proof["sourceDigest"] == checksum(final["source"]) and proof["unityXmlDigest"] == unity["B"]["xml"]["digest"]
           and final["completed"] <= timestamp(delivered["unity"]["at"]) == when["unity-delivered"] <= closed, "unity_artifact_mismatch")
    delta = closed - when["window-open"]
    usage["elapsedMs"] = ((delta.days * 86400 + delta.seconds) * 1_000_000 + delta.microseconds + 999) // 1000
    expect(all(value <= plan["budget"][name] for name, value in usage.items()), "budget_exceeded")
    return {
        "outcome": "pass", "reason": "criteria_met", "usage": usage,
        "unityA": first["states"], "unityB": final["states"],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("locked_plan_sha256")
    args = parser.parse_args()
    try:
        result = verify(args.run.resolve(), args.locked_plan_sha256)
    except KnownFailure as error:
        result = {"outcome": "fail", "reason": str(error)}
    except (OSError, ValueError, KeyError, TypeError, AttributeError, ET.ParseError) as error:
        result = {"outcome": "insufficient_evidence", "reason": "required_evidence_missing", "detail": str(error)}
    print(json.dumps(result, ensure_ascii=True))


if __name__ == "__main__":
    main()
