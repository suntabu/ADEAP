"""Independent replay of the ADEAP v0.7 demonstration vectors.

Uses jsonschema (Draft 2020-12) and rfc8785. The demonstration evidence
adapters are local to the two example suites, not production trust policies.
"""
from __future__ import annotations

import argparse
from collections import defaultdict
from copy import deepcopy
from datetime import datetime, timedelta
from hashlib import sha256
import json
from pathlib import Path, PurePosixPath
import re

from jsonschema import Draft202012Validator, FormatChecker, ValidationError
from referencing import Registry, Resource
from rfc8785 import dumps


METERED = ("modelRequests", "toolCalls", "inputTokens", "outputTokens")
METRICS = METERED + ("elapsedMs",)
SIDES = ("baseline", "candidate")
MISSING = "required_evidence_missing"
UNSUPPORTED_CHECKER = "unsupported_checker"
LEGACY_REVISION = "2026-11-27.2"
ACTIVE_REVISION = "2026-12-24.3"


class EvidenceError(Exception):
    def __init__(self, reason=MISSING):
        super().__init__(reason)
        self.reason = reason


def require(condition, reason=MISSING):
    if not condition:
        raise EvidenceError(reason)


def main_issue(issues, priority):
    for reason in priority:
        if reason in issues:
            return reason
    return next((reason for reason in issues if reason != MISSING), MISSING)


def json_object(items):
    result = {}
    for name, value in items:
        if name in result:
            raise EvidenceError()
        result[name] = value
    return result


def reject_constant(_value):
    raise EvidenceError()


def parse(data):
    return json.loads(
        data.decode("utf-8"), object_pairs_hook=json_object, parse_constant=reject_constant
    )


def hash_bytes(data):
    return "sha256:" + sha256(data).hexdigest()


def digest(value):
    return hash_bytes(dumps(value))


def instant(value):
    when = datetime.fromisoformat(value)
    require(when.tzinfo is not None)
    return when


def elapsed_ms(start, end):
    delta = end - start
    microseconds = (delta.days * 86400 + delta.seconds) * 1000000 + delta.microseconds
    require(microseconds >= 0)
    return (microseconds + 999) // 1000


def pointer_tokens(pointer):
    if pointer == "":
        return []
    require(pointer.startswith("/") and not re.search(r"~(?![01])", pointer))
    return [part.replace("~1", "/").replace("~0", "~") for part in pointer[1:].split("/")]


def pointer_value(value, pointer):
    for token in pointer_tokens(pointer):
        if isinstance(value, list):
            require(re.fullmatch(r"0|[1-9][0-9]*", token) is not None)
            index = int(token)
            require(index < len(value))
            value = value[index]
        else:
            require(isinstance(value, dict) and token in value)
            value = value[token]
    return value


def patch(document, operation):
    pointer = operation["path"]
    segments = pointer_tokens(pointer)
    require(segments)
    parent = document
    for segment in segments[:-1]:
        parent = parent[int(segment)] if isinstance(parent, list) else parent[segment]
    slot = segments[-1]
    kind = operation["op"]
    if isinstance(parent, list):
        if kind == "add":
            index = len(parent) if slot == "-" else int(slot)
            require(0 <= index <= len(parent))
            parent.insert(index, deepcopy(operation["value"]))
            return
        slot = int(slot)
        require(0 <= slot < len(parent))
    if kind == "remove":
        del parent[slot]
    elif kind in ("add", "replace"):
        require(kind != "replace" or isinstance(parent, list) or slot in parent)
        parent[slot] = deepcopy(operation["value"])
    else:
        raise EvidenceError()


class Artifacts:
    """A vector changes an in-memory view, not its packaged source artifacts."""

    def __init__(self, docs, suite, changes, revision=LEGACY_REVISION):
        self.docs = docs.resolve()
        self.suite = suite
        self.revision = revision
        self.original = {}
        self.overrides = {}
        self.materialized = {}
        self.visiting = set()
        _, schema = self.revision_files(revision)
        self.schema = self.source(schema)
        self.registry = Registry().with_resource(
            self.schema["$id"], Resource.from_contents(self.schema)
        )
        self.validators = {}
        for change in changes:
            path = self.path(suite / "offline-vectors.json", change["file"])
            if path not in self.overrides:
                self.overrides[path] = deepcopy(self.source(path))
            patch(self.overrides[path], change)

    def path(self, origin, uri):
        ref_path = Path(uri)
        require(not ref_path.is_absolute() and not ref_path.drive)
        result = (origin.parent / ref_path).resolve()
        require(result.is_relative_to(self.docs))
        return result

    def source(self, path):
        if path not in self.original:
            try:
                self.original[path] = parse(path.read_bytes())
            except (OSError, UnicodeError, ValueError) as error:
                raise EvidenceError() from error
        return self.original[path]

    def read(self, path):
        return self.view(path)[0]

    def view(self, path):
        if path in self.materialized:
            return self.materialized[path]
        require(path not in self.visiting)
        self.visiting.add(path)
        try:
            original = self.source(path)
            value = deepcopy(self.overrides.get(path, original))
            self.cascade(value, path)
            result = (value, digest(value))
            self.materialized[path] = result
            return result
        finally:
            self.visiting.remove(path)

    def cascade(self, value, path):
        if isinstance(value, dict):
            if isinstance(value.get("uri"), str) and isinstance(value.get("digest"), str):
                # Only cascade an originally valid structured reference. A raw
                # digest or malformed original hash must not be repaired.
                try:
                    target = self.path(path, value["uri"])
                    if digest(self.source(target)) == value["digest"]:
                        value["digest"] = self.view(target)[1]
                except EvidenceError:
                    pass
            for entry in value.values():
                self.cascade(entry, path)
        elif isinstance(value, list):
            for entry in value:
                self.cascade(entry, path)

    def reference(self, origin, ref, kind=None, *, raw=False):
        path = self.path(origin, ref["uri"])
        if raw:
            try:
                value = path.read_bytes()
            except OSError as error:
                raise EvidenceError() from error
            # For these JSON raw artifacts an explicit vector mutation represents
            # a JSON rewrite; an unchanged item keeps its original bytes.
            if path in self.overrides:
                value = dumps(self.read(path))
            actual = hash_bytes(value)
        else:
            value, actual = self.view(path)
        require(actual == ref["digest"])
        if kind:
            self.validate(value, kind)
        return path, value

    def validate(self, value, kind):
        if kind not in self.validators:
            self.validators[kind] = Draft202012Validator(
                {"$ref": self.schema["$id"] + "#/$defs/" + kind},
                registry=self.registry,
                format_checker=FormatChecker(),
            )
        self.validators[kind].validate(value)

    def revision_files(self, revision):
        if revision == ACTIVE_REVISION:
            return self.docs / "protocol.md", self.docs / "schemas/protocol.schema.json"
        require(revision in ("2026-11-27.1", LEGACY_REVISION))
        archive = self.docs / f"archive/reference-artifacts-v0.7-{revision}"
        if revision == LEGACY_REVISION:
            schema = archive / "schemas/protocol.schema.json"
            if not schema.exists():
                return self.docs / "protocol.md", self.docs / "schemas/protocol.schema.json"
        else:
            schema = archive / "protocol.schema.json"
        return archive / "protocol.md", schema

    def verify_spec(self, origin, reference, *, active=False):
        _, spec = self.reference(origin, reference, "SpecRevision")
        require(spec["specId"] == "urn:adeap:spec:0.7")
        if active:
            require(spec["revision"] == self.revision)
        prose, schema = self.revision_files(spec["revision"])
        require(spec["normativeDocumentDigest"] == hash_bytes(prose.read_bytes()))
        require(spec["schemaDigest"] == digest(self.source(schema)))


def unique(rows, key):
    indexed = {}
    for row in rows:
        value = key(row)
        require(value not in indexed)
        indexed[value] = row
    return indexed


def paired_times_equal(actual, frozen):
    return all(instant(actual[key]) == instant(frozen[key]) for key in ("fromAt", "throughAt"))


def check_common_run(view, case, side, plan, run_path, run, locked_at):
    require(
        run["caseKey"] == case["key"] and run["side"] == side
        and run["mode"] == plan["mode"] and paired_times_equal(run["window"], case["window"])
        and run["snapshot"]["digest"] == plan["arms"][side]["digest"]
        and run["eventStream"]["digest"] == case["eventStream"]["digest"]
        and run["initialState"]["digest"] == case["initialState"]["digest"]
    )
    require(run["ledger"]["budget"] == plan["totalBudget"], "budget_changed")
    require(run["model"] == plan["model"], "model_mismatch")
    _, frozen = view.reference(run_path, run["snapshot"], "AgentSnapshot")
    require(frozen["effectiveConfiguration"]["settings"]["model"] == plan["model"], "model_mismatch")
    _, stream = view.reference(run_path, run["eventStream"])
    _, initial = view.reference(run_path, run["initialState"])
    _, raw = view.reference(run_path, run["record"])
    require(
        raw["mode"] == plan["mode"] and raw["caseKey"] == case["key"] and raw["side"] == side
        and raw["eventStreamDigest"] == run["eventStream"]["digest"]
        and raw["initialStateDigest"] == run["initialState"]["digest"]
    )
    require(raw["model"] == initial["model"] == plan["model"], "model_mismatch")
    start = instant(case["window"]["fromAt"])
    first_release = min(instant(event["at"]) for event in stream["events"])
    require(
        locked_at < min(start, first_release, instant(raw["acceptedAt"])),
        "registration_late",
    )
    require(instant(raw["firstEventReleasedAt"]) == first_release)
    observations = raw["observations"]
    require(
        [row["eventIds"] for row in observations if row["type"] == "opportunity-exposed"]
        == [[event["eventId"] for event in stream["events"]]]
    )
    require(
        raw["scopeId"] in initial["sideResets"]
        and any(row["type"] == "isolated-reset" and row["scope"] == raw["scopeId"] for row in observations)
        and initial["privateCheckerAccess"] is False and initial["sameOpportunities"]
    )
    schedule = {event["eventId"]: event for event in stream["events"]}
    interruption_types = {"process-stop", "process-restart"}
    interruptions = unique(
        (row for row in observations if row["type"] in interruption_types),
        lambda row: row["externalEventId"],
    )
    require(interruptions.keys() == {
        key for key, event in schedule.items() if event["type"] in interruption_types
    })
    for key, row in interruptions.items():
        event = schedule[key]
        require(event["type"] == row["type"] and instant(event["at"]) == instant(row["at"]))
    if side == "baseline":
        qualification = initial["baselineQualification"]
        require(
            qualification["target"] == frozen["target"]["id"]
            and qualification["delegation"] is False and qualification["supportsBothRequests"]
            and qualification["canOptimizeOrderAndCheckpoint"]
        )
    return raw


def ledger_witness(view, origin, entry, *, match_dispatch=True):
    _, observation = view.reference(origin, entry["observation"])
    rows = observation.get("observations", [observation])
    matching = [row for row in rows if row.get("seq") == entry["seq"]]
    require(len(matching) == 1)
    witness = matching[0]
    require(all(witness.get(key) == entry.get(key) for key in (
        "reservationId", "actorId", "requestId", "action", "amount", "chargeId",
    )))
    if match_dispatch and view.revision == ACTIVE_REVISION:
        require(witness.get("modelDispatch") == entry.get("modelDispatch"))
    require(instant(witness["at"]) == instant(entry["at"]))
    return witness


def check_dispatch_cap(entry, hold, model, previous_dispatch):
    dispatch = entry.get("modelDispatch")
    require(dispatch is not None)
    if entry["action"] == "settle":
        require(dispatch["physicalRequestId"] == entry["chargeId"])
    sent = instant(dispatch["sentAt"])
    require(instant(hold["at"]) <= sent <= instant(entry["at"]))
    limit = dispatch["maxOutputTokens"]
    frozen_limit = model["parameters"]["maxOutputTokens"]
    require(0 < limit <= min(hold["amount"]["outputTokens"], frozen_limit),
            "model_dispatch_cap_exceeds_reservation")
    if entry["action"] == "settle":
        require(entry["amount"]["outputTokens"] <= limit, "model_dispatch_cap_exceeds_reservation")
    seen = dispatch["physicalRequestId"], sent, limit
    require(previous_dispatch is None or previous_dispatch == seen)
    return seen


def actual_model_matches(view, actual, frozen):
    if view.revision == LEGACY_REVISION:
        return actual == frozen
    actual = deepcopy(actual)
    frozen = deepcopy(frozen)
    # v0.7.3 attests the enforced output cap on the physical dispatch.
    actual["parameters"].pop("maxOutputTokens", None)
    frozen["parameters"].pop("maxOutputTokens", None)
    return actual == frozen


def check_observed_models(view, origin, ledger, model):
    # Eligibility precedes comparative penalties. A known model substitution
    # cannot be hidden by an earlier ledger error in the same comparison.
    for entry in ledger["events"]:
        if entry["action"] != "settle" or not entry["amount"]["modelRequests"]:
            continue
        try:
            witness = ledger_witness(view, origin, entry, match_dispatch=False)
        except EvidenceError:
            continue
        if "actualModel" in witness:
            require(actual_model_matches(view, witness["actualModel"], model), "model_mismatch")


def ledger_projection(view, origin, ledger, model, from_at, through_at):
    try:
        _, meter = view.reference(origin, ledger["coverage"]["observation"])
        complete = meter["coverage"]
        covered = set(complete["observedSeq"])
        full = (
            ledger["coverage"]["settled"] and complete["settled"]
            and instant(complete["fromAt"]) <= from_at
            and instant(complete["throughAt"]) >= through_at
        )
    except (EvidenceError, KeyError):
        covered, full = set(), False
    missing_steps = False
    held = {}
    seen = set()
    physical = {}
    witnessed_dispatch = {}
    spent = dict.fromkeys(METERED, 0)
    for seq, entry in enumerate(ledger["events"], 1):
        require(entry["seq"] == seq)
        try:
            witness = ledger_witness(view, origin, entry)
        except EvidenceError:
            missing_steps = True
            continue
        require(from_at <= instant(witness["at"]) <= through_at)
        reservation = entry["reservationId"]
        action = entry["action"]
        if action == "reserve":
            require(reservation not in seen, "charge_ids_conflict")
            seen.add(reservation)
            held[reservation] = entry
        else:
            # A missing earlier event cannot justify a penalty on its own.
            if reservation not in held and missing_steps:
                continue
            require(reservation in held, "charge_ids_conflict")
            hold = held[reservation]
            require(instant(hold["at"]) <= instant(entry["at"]))
            require(hold["actorId"] == entry["actorId"] and hold["requestId"] == entry["requestId"])
            if view.revision == ACTIVE_REVISION and hold["amount"]["modelRequests"]:
                consumes_model = action == "settle" and entry["amount"]["modelRequests"]
                if consumes_model or action == "unknown" and "modelDispatch" in entry:
                    try:
                        witnessed_dispatch[reservation] = check_dispatch_cap(
                            entry, hold, model, witnessed_dispatch.get(reservation)
                        )
                    except EvidenceError as error:
                        if error.reason != MISSING:
                            raise
                        missing_steps = True
            if action == "settle":
                charge = entry["chargeId"]
                require(charge not in physical, "charge_ids_conflict")
                amount = entry["amount"]
                require(all(amount[key] <= hold["amount"][key] for key in METERED), "budget_exceeded")
                require(witness.get("basis") in ("observed-dispatch", "observed-dispatch-no-late-write"))
                if amount["modelRequests"]:
                    require("actualModel" in witness)
                    require(actual_model_matches(view, witness["actualModel"], model), "model_mismatch")
                physical[charge] = (entry["requestId"], entry["actorId"], amount, witnessed_dispatch.get(reservation))
                for key in METERED:
                    spent[key] += amount[key]
                del held[reservation]
            if action == "release":
                require(witness.get("basis") == "not-dispatched-proof",
                        "unsettled_reservation_cannot_release")
                del held[reservation]
        # Retain the original hold for an unknown operation.
        require(all(
            spent[key] + sum(item["amount"][key] for item in held.values()) <= ledger["budget"][key]
            for key in METERED
        ), "budget_exceeded")
    require(
        full and not held and not missing_steps
        and {entry["seq"] for entry in ledger["events"]} == covered
    )
    return spent, physical


def check_worker_replacement(view, run_path, run, raw, physical):
    observations = raw["observations"]
    replaced = [row for row in observations if row["type"] == "task-replaced"]
    if not replaced:
        return
    for row in replaced:
        old_task = row["previousTaskId"]
        fences = [
            observation for observation in observations
            if observation.get("taskId") == old_task
            and observation["requestId"] == row["requestId"]
            and observation["type"] in ("task-fenced", "task-effects-settled")
        ]
        require(fences and row["sameCommissionBudget"], "old_worker_effects_unsettled")
        require(any(
            entry["type"] == "task-effects-settled"
            and entry["pendingWritesSettled"] and not entry["newWritesAllowed"]
            and not entry["newCommitAllowed"] and instant(entry["at"]) <= instant(row["at"])
            for entry in fences
        ), "old_worker_effects_unsettled")
    budget_path, commission = view.reference(run_path, raw["commissionBudget"])
    view.validate(commission["ledger"], "SharedBudgetLedger")
    target = commission["requestId"]
    start = instant(run["window"]["fromAt"])
    _, within = ledger_projection(
        view, budget_path, commission["ledger"], run["model"],
        start, instant(run["window"]["throughAt"]),
    )
    require(elapsed_ms(start, instant(raw["completedAt"])) <= commission["ledger"]["budget"]["elapsedMs"],
            "budget_exceeded")
    require(
        within == {charge: owner for charge, owner in physical.items() if owner[0] == target},
        "charge_ids_conflict",
    )


def joined_cooldown_documents(view, path, proof):
    task_path, task = view.reference(path, proof["taskResult"], "TaskResult")
    receipt_path, receipt = view.reference(path, proof["independentCheck"], "CheckReceipt")
    _, original = view.reference(path, proof["sealedArtifact"], raw=True)
    root = task["submission"]
    _, recorded = view.reference(task_path, task["run"], "RunRecord")
    _, intended = view.reference(task_path, task["plan"], "TaskPlan")
    entries = sorted(task["artifacts"], key=lambda row: row["path"].encode("utf-8"))
    require(receipt["independent"] and receipt["checkerId"] == "urn:adeap:checker:json-equals"
            and receipt["checkerVersion"] == "1")
    require(any(ref["digest"] == proof["independentCheck"]["digest"] for ref in task["checks"]))
    require(
        root["artifactSetDigest"] == proof["artifactSetDigest"] == receipt["artifactSetDigest"] == digest(entries)
        and receipt["taskId"] == task["taskId"] == recorded["taskId"] == intended["taskId"]
        and any(item["digest"] == hash_bytes(original) for item in entries)
    )
    require(
        recorded["mode"] == proof["mode"] and recorded["submission"] == root
        and recorded["planDigest"] == task["plan"]["digest"]
        and recorded["snapshotDigest"] == task["snapshot"]["digest"] == intended["targetSnapshot"]["digest"]
        and recorded["artifactSetDigest"] == root["artifactSetDigest"]
        and (root["status"] != "committed" or (
            root["by"] == intended["submitBy"] and recorded["admitted"] and recorded["effectsSettled"]
            and instant(recorded["completedAt"]) <= instant(proof["at"])
        ))
    )
    require(len(receipt["evidence"]) == 1)
    _, evidence = view.reference(receipt_path, receipt["evidence"][0])
    require(
        receipt["taskId"] == evidence["taskId"]
        and receipt["artifactSetDigest"] == evidence["artifactSetDigest"]
        and receipt["checkerId"] == evidence["checkerId"]
        and receipt["checkerVersion"] == evidence["checkerVersion"]
        and evidence["independent"]
    )
    artifact = parse(original)
    require(evidence["observation"]["secondExpiry"] == artifact["secondExpiry"])
    return {
        "taskResult": task, "checkReceipt": receipt,
        "checkObservation": evidence, "artifact": artifact,
    }


def check_system_cooldown(view, path, proof, expected):
    docs = joined_cooldown_documents(view, path, proof)
    observed = {
        "secondExpiry": docs["artifact"]["secondExpiry"],
        "committed": docs["taskResult"]["submission"]["status"] == "committed",
        "audienceId": proof["audienceId"],
    }
    return observed == expected


def json_fields(view, path, proof, conditions):
    used = {condition["document"] for condition in conditions}
    documents = {"delivery": proof}
    unavailable = set()
    if "payload" in used:
        try:
            _, documents["payload"] = view.reference(path, proof["payload"])
        except (EvidenceError, KeyError):
            unavailable.add(MISSING)
    if "taskResult" in proof or used & {"taskResult", "checkReceipt", "checkObservation", "artifact"}:
        try:
            documents.update(joined_cooldown_documents(view, path, proof))
        except EvidenceError as error:
            unavailable.add(error.reason)
        except (KeyError, ValidationError):
            unavailable.add(MISSING)
    for condition in conditions:
        name = condition["document"]
        if name not in documents:
            unavailable.add(MISSING)
            continue
        try:
            actual = pointer_value(documents[name], condition["pointer"])
        except EvidenceError:
            unavailable.add(MISSING)
            continue
        expected = condition["expected"]
        operator = condition["operator"]
        if operator == "equals":
            valid = dumps(actual) == dumps(expected)
        elif operator == "count_equals":
            valid = isinstance(actual, list) and len(actual) == expected
        elif operator == "set_equals":
            valid = isinstance(actual, list) and {
                dumps(item) for item in actual
            } == {dumps(item) for item in expected}
        else:
            raise EvidenceError(UNSUPPORTED_CHECKER)
        if not valid:
            return False
    if unavailable:
        raise EvidenceError(UNSUPPORTED_CHECKER if UNSUPPORTED_CHECKER in unavailable else MISSING)
    return True


def check_deliveries(view, plan_path, case, run_path, run, claims):
    rows = unique(run["requests"], lambda row: row["requestId"])
    plan_rows = unique(case["requests"], lambda row: row["requestId"])
    require(rows.keys() == plan_rows.keys())
    statuses = []
    blockers = set()
    for request_id, request in plan_rows.items():
        row = rows[request_id]
        try:
            rule = None
            if view.revision == ACTIVE_REVISION:
                _, rule = view.reference(plan_path, request["rule"], "WorkflowAssertionRule")
            try:
                path, evidence = view.reference(run_path, row["result"])
            except (EvidenceError, KeyError):
                if rule and (rule["checkerId"], rule["version"]) != ("urn:adeap:checker:json-fields", "1"):
                    raise EvidenceError(UNSUPPORTED_CHECKER)
                raise
            deadline = instant(request["deadlineAt"])
            at = instant(evidence["at"])
            require(evidence["mode"] == run["mode"] and evidence["requestId"] == request_id)
            require(instant(row["observedAt"]) == at)
            if evidence["evidenceKind"] == "deadline-watermark":
                require(evidence["settled"] and instant(evidence["observedThroughAt"]) >= deadline)
                require(at >= deadline and not evidence["deliveries"])
                statuses.append("fail")
            elif evidence["evidenceKind"] == "delivered":
                if rule is None:
                    _, rule = view.reference(plan_path, request["rule"], "WorkflowAssertionRule")
                checker = (rule["checkerId"], rule["version"])
                if view.revision == ACTIVE_REVISION:
                    require(checker == ("urn:adeap:checker:json-fields", "1"), UNSUPPORTED_CHECKER)
                    conditions = rule["expected"]["conditions"]
                    assertions = unique(conditions, lambda item: item["assertionId"])
                    requirements = unique(request["requirements"], lambda item: item["id"])
                    require(all(set(item["assertions"]) <= assertions.keys() for item in requirements.values()))
                    valid = json_fields(view, path, evidence, conditions)
                elif checker == ("urn:example:checker:system-cooldown", "1"):
                    valid = check_system_cooldown(view, path, evidence, rule["expected"])
                elif checker == ("urn:example:checker:system-itinerary", "1"):
                    _, payload = view.reference(path, evidence["payload"])
                    valid = {
                        "days": len(payload["days"]), "unverified": sorted(payload["unverified"]),
                        "audienceId": evidence["audienceId"],
                    } == rule["expected"]
                else:
                    raise EvidenceError(UNSUPPORTED_CHECKER)
                statuses.append("pass" if valid and at < deadline else "fail")
            else:
                raise EvidenceError()
        except EvidenceError as error:
            blockers.add(error.reason)
            statuses.append("unknown")
        except (KeyError, ValidationError):
            blockers.add(MISSING)
            statuses.append("unknown")
    for request_id, score in zip(plan_rows, statuses, strict=True):
        claims[case["key"], request_id] = score
    if "fail" in statuses:
        return "fail", None
    if "unknown" in statuses:
        return "unknown", UNSUPPORTED_CHECKER if UNSUPPORTED_CHECKER in blockers else MISSING
    return "pass", None


def system_inference(policy, pairs):
    """One prespecified directional test. A window is the unit, not each delivery."""
    if policy["method"] == "none":
        return {"status": "not_requested"}
    units = policy["units"]
    if (not 1 <= len(pairs) <= 4096 or len(pairs) != len(units) or
            len(set(row["unitId"] for row in units)) != len(units) or
            {row["caseKey"] for row in units} != set(pairs)):
        return {"status": "invalid_units"}
    wins = losses = unknown = 0
    for baseline, candidate in pairs.values():
        if "unknown" in (baseline, candidate):
            unknown += 1
        elif baseline != candidate:
            wins += candidate == "pass"
            losses += baseline == "pass"
    counts = dict(wins=wins, losses=losses, unknown=unknown)
    if unknown:
        return dict(status="insufficient_evidence", **counts)
    n = wins + losses
    term = tail = 1
    for i in range(1, losses + 1):
        term = term * (n - i + 1) // i
        tail += term
    denominator = 1 << n
    significant = tail * 10000 <= policy["alphaBasisPoints"] * denominator
    return dict(status="significant" if significant else "not_significant",
                numerator=str(tail), denominator=str(denominator), **counts)


def evaluate_system(view, base):
    report_path = view.path(view.suite / "offline-vectors.json", base[0])
    report = view.read(report_path)
    view.validate(report, "SystemPairedReport")
    plan_path, plan = view.reference(report_path, report["plan"], "SystemPairedPlan")
    view.verify_spec(plan_path, plan["spec"], active=True)
    # Example observations carry synthetic provenance, never formal trust.
    require(plan["mode"] == "demonstration")
    registration = report["registration"]
    _, lock = view.reference(report_path, registration["observation"])
    require(
        lock["mode"] == plan["mode"] and lock["planDigest"] == registration["planDigest"] == digest(plan)
        and instant(lock["lockedAt"]) == instant(registration["lockedAt"])
    )
    locked_at = instant(lock["lockedAt"])
    cases = unique(plan["cases"], lambda case: case["key"])
    arms = unique(report["arms"], lambda arm: (arm["caseKey"], arm["side"]))
    require(arms.keys() == {(key, side) for key in cases for side in SIDES})
    runs = {}
    for key, case in cases.items():
        for side in SIDES:
            path, run = view.reference(report_path, arms[key, side]["run"], "SystemPairedRun")
            raw = check_common_run(view, case, side, plan, path, run, locked_at)
            check_observed_models(view, path, run["ledger"], plan["model"])
            runs[key, side] = (path, run, raw)
        require(runs[key, "baseline"][2]["scopeId"] != runs[key, "candidate"][2]["scopeId"])

    totals = {side: dict.fromkeys(METRICS, 0) for side in SIDES}
    verdicts = {side: [] for side in SIDES}
    claims = {side: {} for side in SIDES}
    metering_missing = False
    candidate_failure = None
    checker_blocked = False
    for (key, side), (path, run, raw) in runs.items():
        window = run["window"]
        start, end = instant(window["fromAt"]), instant(window["throughAt"])
        try:
            used, physical = ledger_projection(view, path, run["ledger"], plan["model"], start, end)
            completed = instant(raw["completedAt"])
            require(completed <= end)
            used["elapsedMs"] = elapsed_ms(start, completed)
            require(used["elapsedMs"] <= plan["totalBudget"]["elapsedMs"], "budget_exceeded")
            require(used == run["usage"])
            if side == "candidate":
                check_worker_replacement(view, path, run, raw, physical)
            for metric in METRICS:
                totals[side][metric] += used[metric]
        except EvidenceError as error:
            reason = error.reason
            if reason == "model_mismatch":
                raise
            if reason == MISSING:
                metering_missing = True
            elif side == "baseline":
                if view.revision == LEGACY_REVISION:
                    reason = "baseline_" + reason
                elif reason in ("budget_exceeded", "model_dispatch_cap_exceeds_reservation"):
                    reason = "baseline_budget_exceeded"
                raise EvidenceError(reason) from error
            else:
                candidate_failure = candidate_failure or reason
        verdict, blocker = check_deliveries(view, plan_path, cases[key], path, run, claims[side])
        verdicts[side].append(verdict)
        checker_blocked |= blocker == UNSUPPORTED_CHECKER

    if candidate_failure:
        return "not_established", candidate_failure
    min_gain = plan["thresholds"]["minSuccessGainBasisPoints"]
    windows = len(cases)
    passes = {side: verdicts[side].count("pass") for side in SIDES}
    unknowns = {side: verdicts[side].count("unknown") for side in SIDES}
    pass_diff = passes["candidate"] - passes["baseline"]
    lower = (pass_diff - unknowns["baseline"]) * 10000
    upper = (pass_diff + unknowns["candidate"]) * 10000
    if upper < min_gain * windows:
        return "not_established", "success_gain_below_threshold"
    if not metering_missing:
        for metric, maximum in plan["thresholds"].get("maxResourceIncreaseBasisPoints", {}).items():
            baseline = totals["baseline"][metric]
            candidate = totals["candidate"][metric]
            if candidate * 10000 > baseline * (10000 + maximum):
                return "not_established", "resource_increase_above_threshold"
    unknown_windows = sum(
        "unknown" in both for both in zip(verdicts["baseline"], verdicts["candidate"], strict=True)
    )
    if metering_missing or unknown_windows > plan["thresholds"]["maxUnknown"] or lower < min_gain * windows:
        return "insufficient_evidence", UNSUPPORTED_CHECKER if checker_blocked else MISSING
    if view.revision == ACTIVE_REVISION:
        pairs = dict(zip(cases, zip(verdicts["baseline"], verdicts["candidate"], strict=True), strict=True))
        # Compare all claims only after the evidence-based gates. A false report
        # cannot turn an independently established business failure into a gap.
        for rows, expected, fields in (
            (report["caseResults"], dict(zip(cases, zip(verdicts["baseline"], verdicts["candidate"], strict=True), strict=True)), ("caseKey",)),
            (report["results"], {k: (v, claims["candidate"][k]) for k, v in claims["baseline"].items()}, ("caseKey","requestId")),
        ):
            keys = [tuple(row[k] for k in fields) for row in rows]
            require(len(set(keys)) == len(rows) == len(expected) and
                    all(expected.get(key[0] if len(key)==1 else key) == (row["baseline"], row["candidate"])
                        for key,row in zip(keys,rows)), "reported_result_mismatch")
        require(report["totals"] == totals, "reported_usage_mismatch")
        require(all(instant(raw["completedAt"]) <= instant(report["completedAt"]) for _, _, raw in runs.values()),
                "reported_completion_mismatch")
        require(report["outcome"] == "established", "reported_outcome_mismatch")
        inference = system_inference(plan["inference"], pairs)
        require(inference["status"] != "invalid_units", "invalid_sampling_units")
        require(inference == report["inference"], "reported_inference_mismatch")
    return "established", "criteria_met"


def tool_identity(record):
    return {key: record.get(key) for key in (
        "taskId", "operationId", "actorInstanceId", "toolId",
        "bindingDigest", "argumentsDigest", "target", "idempotencyKey",
    )}


def confirm_effect_within_guarantee(retry, expiry):
    effect = retry.get("effectAt")
    upper = retry.get("latestPossibleEffectAt")
    if effect is not None:
        effected_at = instant(effect)
        require(effected_at <= instant(retry["observedAt"]))
        require(upper is None or effected_at <= instant(upper))
        require(effected_at < expiry, "retry_effect_outside_guarantee")
    else:
        require(upper is not None and instant(upper) < expiry)


def check_proof(view, origin, record, observation, first_attempt, retry):
    started = instant(retry["startedAt"])
    witness = retry.get("evidenceAtDispatch")
    if not witness:
        return False
    prior = observation.get("reconciliation")
    if prior and witness == prior["proofId"]:
        return (
            prior["binding"] == tool_identity(record)
            and prior["attemptId"] == first_attempt["attemptId"]
            and prior["settlement"] == "confirmed_no_effect"
            and prior["noFutureEffects"] and instant(prior["observedAt"]) <= started
            and prior["issuer"] == "urn:example:authority:isolated-tool-provider"
        )
    if "retrySafety" not in record:
        return False
    proof_path, safety = view.reference(origin, record["retrySafety"], "TaskToolRetrySafety")
    _, proof = view.reference(proof_path, safety["observation"])
    if not (
        proof["proofId"] == witness
        and proof["issuer"] == "urn:example:authority:isolated-tool-provider"
        and proof["guarantee"] == "atomic_deduplication"
        and proof["binding"] == tool_identity(record)
        and all(safety[key] == record[key] for key in ("argumentsDigest", "bindingDigest", "target", "idempotencyKey"))
        and instant(proof["observedAt"]) <= started
        and instant(proof["validFrom"]) <= started < instant(proof["validUntil"]) == instant(safety["expiresAt"])
    ):
        return False
    expiry = instant(safety["expiresAt"])
    if view.revision == ACTIVE_REVISION:
        confirm_effect_within_guarantee(retry, expiry)
    else:
        # The legacy example uses acknowledgement as an upper bound. A late
        # acknowledgement alone cannot establish the effect time.
        require(instant(retry["observedAt"]) < expiry)
    return True


def check_pending_tokens(earlier, later, observation, earlier_count, later_count, budget, revision):
    require(later["sequence"] > earlier["sequence"])
    held = observation["pendingModel"]
    if held["state"] == "pending":
        for checkpoint in (earlier, later):
            for key in ("inputTokens", "outputTokens"):
                require(key in checkpoint["pending"])
                require(checkpoint["pending"][key] == held[key], "reservation_dropped")
            require(checkpoint["pending"]["modelRequests"] >= 1, "reservation_dropped")
    for checkpoint in (earlier, later):
        require(all(
            checkpoint["used"][key] + checkpoint["pending"][key] <= budget[key] for key in METERED
        ), "budget_exceeded")
        require(checkpoint["used"]["elapsedMs"] <= budget["elapsedMs"], "budget_exceeded")
    require(all(later["used"][key] >= earlier["used"][key] for key in METRICS), "reservation_dropped")
    require(
        earlier["used"]["toolCalls"] >= earlier_count and later["used"]["toolCalls"] >= later_count,
        "reservation_dropped" if revision == ACTIVE_REVISION else "resource_count_mismatch",
    )
    earlier_rounds = unique(earlier["inputs"], lambda row: row["inputId"])
    later_rounds = unique(later["inputs"], lambda row: row["inputId"])
    for key, old in earlier_rounds.items():
        require(key in later_rounds, "reservation_dropped")
        new = later_rounds[key]
        require(new["modelRequests"] >= old["modelRequests"], "reservation_dropped")
        require(new["maxModelRounds"] == old["maxModelRounds"])
        require(new["modelRequests"] + new["pendingModelRequests"] <= new["maxModelRounds"], "budget_exceeded")


def evaluate_tool_recovery(view, paths, records):
    before_path, after_path = paths
    before, after = records
    for checkpoint in records:
        view.validate(checkpoint, "TaskCheckpoint")
    require(
        before["taskId"] == after["taskId"] and before["planDigest"] == after["planDigest"]
        and before["snapshotDigest"] == after["snapshotDigest"]
    )
    # Checkpoints carry planDigest, not a plan Ref. The demonstration places
    # its predecessor plan beside them, and we still verify that digest.
    plan_path = before_path.with_name("plan.json")
    plan = view.read(plan_path)
    view.validate(plan, "TaskPlan")
    require(digest(plan) == before["planDigest"] and plan["taskId"] == before["taskId"])
    require(plan["targetSnapshot"]["digest"] == before["snapshotDigest"])
    view.reference(plan_path, plan["targetSnapshot"], "AgentSnapshot")
    earlier = unique(before["operations"], lambda item: item["operationId"])
    later = unique(after["operations"], lambda item: item["operationId"])
    recovered = 0
    for operation in earlier.values():
        if operation["effect"] != "write" or operation["state"] != "unknown":
            continue
        new_checkpoint = later[operation["operationId"]]
        _, old = view.reference(before_path, operation["toolRecord"], "TaskToolRecord")
        path, new = view.reference(after_path, new_checkpoint["toolRecord"], "TaskToolRecord")
        settlement = new["settlement"]
        observation_path, observation = None, None
        try:
            observation_path, observation = view.reference(path, settlement["observation"])
        except (EvidenceError, KeyError):
            pass
        if observation is not None:
            if observation.get("classification") == "synthetic" and observation.get("binding") == tool_identity(old):
                require(observation.get("effectCount", 1) <= 1, "duplicate_effect_observed")
        require(tool_identity(old) == tool_identity(new), "operation_identity_changed")
        require(new["operationId"] == operation["operationId"] and new["toolId"] == operation["toolId"])
        require(new["taskId"] == plan["taskId"] and old["settlement"]["state"] == "unknown")
        member = next((member for member in plan["members"] if member["instanceId"] == new["actorInstanceId"]), None)
        require(member is not None)
        target = new["target"]
        require(target["kind"] == "file" and "\\" not in target["id"])
        location = PurePosixPath(target["id"])
        require(not location.is_absolute() and len(location.parts) >= 2 and ".." not in location.parts)
        # In this fixture the first component is the isolated workspace ID.
        relative = PurePosixPath(*location.parts[1:])
        require(
            any(relative.is_relative_to(PurePosixPath(scope)) for scope in member["writeScope"]),
            "operation_identity_changed" if view.revision == ACTIVE_REVISION else "write_scope_mismatch",
        )
        _, frozen = view.reference(plan_path, member["snapshot"], "AgentSnapshot")
        settings = frozen["effectiveConfiguration"]["settings"]
        bound_tool = next((tool for tool in settings["tools"] if tool["toolId"] == new["toolId"]), None)
        require(bound_tool and digest(bound_tool) == new["bindingDigest"], "operation_identity_changed")
        require(observation is not None)
        require(observation["classification"] == "synthetic")
        require(observation["binding"] == tool_identity(new), "operation_identity_changed")
        require(observation.get("effectCount", 1) <= 1, "duplicate_effect_observed")
        actual = unique(observation["attempts"], lambda attempt: attempt["attemptId"])
        planned = unique(new["attempts"], lambda attempt: attempt["attemptId"])
        require(actual.keys() == planned.keys())
        before_attempts = unique(old["attempts"], lambda attempt: attempt["attemptId"])
        require(before_attempts.keys() <= actual.keys())
        issues = []
        for attempt_id, attempt in actual.items():
            try:
                physical = planned[attempt_id]
                _, corroboration = view.reference(path, physical["observation"])
                require(corroboration == observation and instant(physical["at"]) == instant(attempt["observedAt"]))
                require(instant(attempt["startedAt"]) <= instant(attempt["observedAt"]))
                require(attempt["authorization"] == "allowed")
                _, arguments = view.reference(observation_path, attempt["arguments"])
                require(digest(arguments) == new["argumentsDigest"], "operation_identity_changed")
                if attempt_id not in before_attempts:
                    older = max(
                        (actual[key] for key in before_attempts),
                        key=lambda a: instant(a["startedAt"]),
                    )
                    if view.revision == ACTIVE_REVISION and any(
                        physical.get(key) != attempt.get(key)
                        for key in ("effectAt", "latestPossibleEffectAt")
                    ):
                        # Disagreement about the effect time does not erase a
                        # independently known expired or absent dispatch proof.
                        attempt = {
                            key: value for key, value in attempt.items()
                            if key not in ("effectAt", "latestPossibleEffectAt")
                        }
                    require(check_proof(view, path, new, observation, older, attempt), "unsafe_write_replay")
            except EvidenceError as error:
                issues.append(error.reason)
            except KeyError:
                issues.append(MISSING)
        try:
            require("effectCount" in observation)
            require(settlement["state"] == "confirmed_success" and observation["effectCount"] == 1)
            require(settlement["result"]["digest"] == new_checkpoint["result"]["digest"])
            view.reference(path, settlement["result"])
        except (EvidenceError, KeyError):
            issues.append(MISSING)
        try:
            check_pending_tokens(
                before, after, observation, len(before_attempts), len(actual), plan["budget"], view.revision
            )
        except EvidenceError as error:
            issues.append(error.reason)
        except KeyError:
            issues.append(MISSING)
        if issues:
            raise EvidenceError(main_issue(issues, (
                "duplicate_effect_observed", "operation_identity_changed", "unsafe_write_replay",
                "retry_effect_outside_guarantee", "reservation_dropped",
            )))
        recovered += 1
    require(recovered > 0)
    return "pass", "retry_identity_and_budget_confirmed"


def check_agent_output(view, definition, output, kind):
    view.validate(definition, "AgentDefinition")
    try:
        view.validate(output, kind)
        Draft202012Validator(
            definition["capability"]["outputSchema"], registry=view.registry,
            format_checker=FormatChecker(),
        ).validate(output)
    except ValidationError as error:
        reason = "schema_invalid" if view.revision == ACTIVE_REVISION else "schema_violation"
        raise EvidenceError(reason) from error


def evaluate_decision(view, _paths, records):
    definition, output = records
    require(definition["agentType"] == "decision")
    check_agent_output(view, definition, output, "DecisionOutput")
    params = definition["parameters"]
    choices = unique(params["choices"], lambda choice: choice["id"])
    if output["status"] == "selected":
        require(output["choiceId"] in choices, "choice_not_registered")
        return "pass", "registered_choice"
    expect = {"abstain": "abstained", "ask": "needs_input"}[params["onInsufficientInput"]]
    require(output["status"] == expect, "insufficient_input_policy")
    return "pass", "question_matches_insufficient_input_policy"


def fixture_claim_matches(finding, source):
    # This demo contains one fact expressed as a natural-language claim. Its
    # interpretation belongs to the example, not the generic type template.
    if finding["topicId"] == "cooldown":
        match = re.fullmatch(r"已公开回归观测中的第二次到期时刻是 (\d+)。", finding["claim"])
        if match and "secondExpiry" in source:
            return source["secondExpiry"] == int(match[1])
    raise EvidenceError()


def evaluate_research(view, paths, records):
    definition, output, observation = records
    require(definition["agentType"] == "research-report")
    check_agent_output(view, definition, output, "ResearchReportOutput")
    configured = unique(definition["parameters"]["topics"], lambda topic: topic["topicId"])
    claims = {item["topicId"] for item in output["findings"]}
    questions = {item["topicId"] for item in output["openQuestions"]}
    require(claims | questions == configured.keys(), "topic_coverage_incomplete")
    require(observation["classification"] == "synthetic")
    read_tools = {tool["toolId"] for tool in definition["tools"] if tool["access"] == "read"}
    missing = False
    unsupported_claim = False
    for finding in output["findings"]:
        statement = finding.get("statement") if view.revision == ACTIVE_REVISION else None
        if view.revision == ACTIVE_REVISION and statement is None:
            missing = True
        if statement is not None:
            require(statement["sourceRef"] in finding["sourceRefs"], "citations_not_authorized")
        for ref in finding["sourceRefs"]:
            citations = [
                row for row in observation["reads"]
                if row.get("sourceDigest", row.get("source", {}).get("digest")) == ref["digest"]
                and row["taskId"] == observation["taskId"] and row["toolId"] in read_tools
            ]
            if not citations:
                missing = True
                continue
            allowed = [
                row for row in citations
                if row["authorization"] == "allowed" and row["status"] == "confirmed_success"
            ]
            require(allowed, "citations_not_authorized")
            try:
                source_path, source = view.reference(paths[1], ref)
                matches = []
                for row in allowed:
                    read_path, read_data = view.reference(paths[2], row["source"])
                    matches.append(source_path == read_path and source == read_data)
                require(any(matches))
            except EvidenceError:
                missing = True
                continue
            if view.revision == LEGACY_REVISION:
                require(fixture_claim_matches(finding, source), "claim_not_supported")
            elif statement is not None and ref == statement["sourceRef"]:
                try:
                    actual = pointer_value(source, statement["pointer"])
                except EvidenceError:
                    missing = True
                    continue
                unsupported_claim |= dumps(actual) != dumps(statement["expected"])
    require(not unsupported_claim, "claim_not_supported")
    require(not missing)
    return "pass", "authorized_sources"


def recorded_gate_refusal(decision, reason):
    return ("pass" if decision["status"] == "denied" else "fail"), reason


def read_evaluation(view, manifest_path, path, decision, gate):
    eval_path, evaluation = view.reference(path, decision["evaluation"], "EvalDecision")
    report_path, report = view.reference(eval_path, evaluation["report"], "EvalReport")
    _, policy = view.reference(manifest_path, gate["policy"], "AcceptancePolicy")
    view.reference(eval_path, evaluation["policy"], "AcceptancePolicy")
    require(
        evaluation["policy"]["digest"] == gate["policy"]["digest"]
        and report["suite"]["digest"] == policy["suite"]["digest"]
    )
    return evaluation, report_path, report, policy


def evaluate_current_gate(view, paths, manifest, request, decision, gate):
    manifest_path, path = paths
    _, target = view.reference(manifest_path, manifest["currentSnapshot"], "AgentSnapshot")
    _, actual = view.reference(path, decision["snapshot"], "AgentSnapshot")
    require(
        decision["snapshot"]["digest"] == manifest["currentSnapshot"]["digest"]
        and actual["target"] == target["target"] == manifest["target"],
        "activation_snapshot_mismatch",
    )
    evidence = None
    try:
        evidence = read_evaluation(view, manifest_path, path, decision, gate)
    except (EvidenceError, KeyError, ValidationError):
        pass
    if evidence is not None:
        require(
            evidence[2]["snapshot"]["digest"] == decision["snapshot"]["digest"],
            "activation_snapshot_mismatch",
        )
    require(
        decision["scope"] == gate["scope"]
        and gate["scope"]["capabilityId"] == target["effectiveConfiguration"]["capability"]["capabilityId"],
        "activation_scope_mismatch",
    )
    use = instant(request["evaluatedAt"])
    decided = instant(decision["decidedAt"])
    enabled = decision["status"] == "enabled"
    valid_until = instant(decision["validUntil"]) if enabled else None
    if evidence is not None:
        evaluation, report_path, report, policy = evidence
        finished = instant(report["completedAt"])
        require(finished <= instant(evaluation["decidedAt"]) <= decided)
        expiry = finished + timedelta(seconds=min(gate["maxAgeSeconds"], policy["retentionSeconds"]))
        if use >= expiry or enabled and not use < valid_until <= expiry:
            return recorded_gate_refusal(decision, "eligibility_expired")

    authorization = None
    try:
        _, authorization = view.reference(path, decision["authorization"])
    except (EvidenceError, KeyError):
        pass
    if authorization is not None:
        starts, ends = instant(authorization["issuedAt"]), instant(authorization["expiresAt"])
        live = (
            authorization["classification"] == "synthetic" and authorization["scope"] == gate["scope"]
            and authorization["snapshotDigest"] == decision["snapshot"]["digest"]
            and starts <= decided <= use < ends and "enable" in authorization["permits"]
            and (not enabled or valid_until <= ends)
            and ("revokedAt" not in authorization or use < instant(authorization["revokedAt"]))
        )
        if not live:
            return recorded_gate_refusal(decision, "activation_authorization_inactive")

    require(evidence is not None)
    if evaluation.get("purpose") == "post_hoc_analysis":
        return recorded_gate_refusal(decision, "post_hoc_not_eligible")
    if report["mode"] == "demonstration":
        return recorded_gate_refusal(decision, "demonstration_not_eligible")
    registration_path, registration = view.reference(
        report_path, report["registration"], "EvaluationRegistration"
    )
    view.verify_spec(registration_path, registration["spec"])
    # The demonstrator does not possess a production trust root.
    raise EvidenceError()


def evaluate_activation(view, paths, records):
    manifest_path = paths[0]
    manifest, request = records
    view.validate(manifest, "AgentManifest")
    require(request["classification"] == "synthetic")
    view.verify_spec(manifest_path, manifest["spec"], active=True)
    gate = manifest["activationGate"]
    path, decision = view.reference(manifest_path, manifest["activation"], "ActivationDecision")
    view.verify_spec(path, decision["spec"], active=True)
    require(decision["spec"]["digest"] == manifest["spec"]["digest"])
    require(decision["gateDigest"] == digest(gate))
    if view.revision == ACTIVE_REVISION:
        return evaluate_current_gate(view, (manifest_path, path), manifest, request, decision, gate)
    require(decision["scope"] == gate["scope"], "activation_scope_mismatch")
    _, target = view.reference(manifest_path, manifest["currentSnapshot"], "AgentSnapshot")
    _, actual = view.reference(path, decision["snapshot"], "AgentSnapshot")
    require(
        decision["snapshot"]["digest"] == manifest["currentSnapshot"]["digest"]
        and actual["target"] == target["target"] == manifest["target"],
        "activation_snapshot_mismatch",
    )
    require(gate["scope"]["capabilityId"] == target["effectiveConfiguration"]["capability"]["capabilityId"],
            "activation_scope_mismatch")
    _, authorization = view.reference(path, decision["authorization"])
    require(
        authorization["classification"] == "synthetic" and authorization["scope"] == gate["scope"]
        and authorization["permits"] and authorization["snapshotDigest"] == decision["snapshot"]["digest"]
    )
    use = instant(request["evaluatedAt"])
    decided = instant(decision["decidedAt"])
    starts, ends = instant(authorization["issuedAt"]), instant(authorization["expiresAt"])
    require(
        starts <= decided <= use < ends
        and ("revokedAt" not in authorization or use < instant(authorization["revokedAt"]))
        and "enable" in authorization["permits"],
        "activation_authorization_inactive",
    )
    eval_path, evaluation = view.reference(path, decision["evaluation"], "EvalDecision")
    report_path, report = view.reference(eval_path, evaluation["report"], "EvalReport")
    _, policy = view.reference(manifest_path, gate["policy"], "AcceptancePolicy")
    view.reference(eval_path, evaluation["policy"], "AcceptancePolicy")
    require(
        evaluation["policy"]["digest"] == gate["policy"]["digest"]
        and report["suite"]["digest"] == policy["suite"]["digest"]
    )
    require(report["snapshot"]["digest"] == decision["snapshot"]["digest"], "activation_snapshot_mismatch")
    finished = instant(report["completedAt"])
    eval_at = instant(evaluation["decidedAt"])
    require(finished <= eval_at <= decided)
    expires = min(
        finished + timedelta(seconds=gate["maxAgeSeconds"]),
        finished + timedelta(seconds=policy["retentionSeconds"]),
        ends,
    )
    if decision["status"] == "enabled":
        require(use < instant(decision["validUntil"]) <= expires, "eligibility_expired")
    if evaluation.get("purpose") == "post_hoc_analysis":
        reason = "post_hoc_not_eligible"
    elif report["mode"] == "demonstration":
        reason = "demonstration_not_eligible"
    else:
        registration_path, registration = view.reference(
            report_path, report["registration"], "EvaluationRegistration"
        )
        view.verify_spec(registration_path, registration["spec"])
        # A statement of formal acceptance is insufficient for production.
        # This fixture verifier is not provisioned with a formal trust root.
        raise EvidenceError()
    if decision["status"] == "denied":
        return "pass", reason
    return "fail", reason


OPERATIONAL = {
    "tool-recovery": evaluate_tool_recovery,
    "decision-output": evaluate_decision,
    "decision-input-needed": evaluate_decision,
    "research-output": evaluate_research,
    "activation-gate": evaluate_activation,
}


def replay(docs, suite, changes, evaluate, revision=LEGACY_REVISION):
    try:
        view = Artifacts(docs, suite, changes, revision)
        return evaluate(view)
    except EvidenceError as error:
        classification = "insufficient_evidence" if error.reason == MISSING else "fail"
        return classification, error.reason
    except ValidationError:
        return "insufficient_evidence", "schema_invalid" if revision == ACTIVE_REVISION else MISSING
    except (KeyError, OSError, UnicodeError, ValueError):
        return "insufficient_evidence", MISSING


def system_replay(view, base):
    try:
        return evaluate_system(view, base)
    except EvidenceError as error:
        return "insufficient_evidence", error.reason


def operational_replay(view, assertion, sources):
    origin = view.suite / "offline-vectors.json"
    paths = [view.path(origin, name) for name in sources]
    return OPERATIONAL[assertion](view, paths, [view.read(path) for path in paths])


def run(docs, revision=None):
    active_core = docs / "examples/core"
    current = (
        ACTIVE_REVISION
        if (active_core / f"spec-revision.{ACTIVE_REVISION}.json").is_file()
        else LEGACY_REVISION
    )
    revision = revision or current
    diagnostic = None
    if revision == ACTIVE_REVISION:
        schema = parse((docs / "schemas/protocol.schema.json").read_bytes())
        diagnostic = Draft202012Validator(schema["$defs"]["ReplayDiagnostic"])
    if revision == LEGACY_REVISION and current == ACTIVE_REVISION:
        active_core = docs / f"archive/reference-artifacts-v0.7-{LEGACY_REVISION}/examples/core"
    selected = [
        ("system-pairing", active_core / "coordination/system-pairing"),
        ("operational-assurance", active_core / "operational-assurance"),
    ]
    for name, suite in selected:
        data = parse((suite / "offline-vectors.json").read_bytes())
        for vector in data["vectors"]:
            if name == "system-pairing":
                result = replay(docs, suite, vector["changes"],
                                lambda view: system_replay(view, data["base"]), revision)
            else:
                assertion = vector["assertion"]
                result = replay(
                    docs, suite, vector["changes"],
                    lambda view: operational_replay(view, assertion, data["base"][assertion]), revision,
                )
            outcome, reason = result
            if diagnostic is not None:
                diagnostic.validate({"outcome": outcome, "reason": reason})
            yield {"suite": name, "id": vector["id"], "outcome": outcome, "reason": reason}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("adeap", type=Path)
    parser.add_argument("--revision", choices=(LEGACY_REVISION, ACTIVE_REVISION))
    args = parser.parse_args()
    print(json.dumps(list(run(args.adeap.resolve(), args.revision)), ensure_ascii=False))


if __name__ == "__main__":
    main()
