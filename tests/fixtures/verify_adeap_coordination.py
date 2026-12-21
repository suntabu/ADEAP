"""Independently recompute ADEAP's offline Super-agent coordination vectors."""

import argparse
from collections import Counter
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
from urllib.parse import unquote, urlsplit

from jsonschema import Draft202012Validator, FormatChecker, ValidationError

from verify_adeap_documents import digest, parse


ROOT = Path(__file__).resolve().parents[2]
ADEAP = ROOT / "docs" / "spec"
VECTORS = ADEAP / "examples" / "core" / "coordination" / "vectors.json"
TASK_ACTIONS = {"startTask", "deliverEvent", "cancelTask"}
MESSAGE_ACTIONS = {"reply", "ask"}
CHANNELS = {"intake", "dispatch", "worker"}


class Artifacts:
    def __init__(self, root):
        self.root = root.resolve()
        schema = parse((ADEAP / "schemas" / "protocol.schema.json").read_text(encoding="utf-8"))
        self.definitions = schema["$defs"]
        self.validators = {}

    def validate(self, kind, document):
        if kind not in self.validators:
            self.validators[kind] = Draft202012Validator(
                {"$defs": self.definitions, "$ref": f"#/$defs/{kind}"}, format_checker=FormatChecker())
        self.validators[kind].validate(document)

    def path(self, containing, uri):
        parts = urlsplit(uri)
        decoded = unquote(parts.path, errors="strict")
        if (not decoded or parts.scheme or parts.netloc or parts.query or parts.fragment
                or decoded.startswith(("/", "\\")) or re.search(r"[:\\\x00-\x1f]", decoded)):
            raise ValueError("nonlocal_artifact_uri")
        path = Path(os.path.abspath(containing.parent / decoded))
        if not path.is_relative_to(self.root):
            raise ValueError("artifact_outside_examples")
        component = self.root
        for part in path.relative_to(self.root).parts:
            component /= part
            metadata = component.lstat()
            if (stat.S_ISLNK(metadata.st_mode)
                    or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
                raise ValueError("artifact_path_uses_filesystem_link")
        return path

    def ref(self, containing, reference, kind):
        path = self.path(containing, reference["uri"])
        document = parse(path.read_text(encoding="utf-8"))
        if digest(document) != reference["digest"]:
            raise ValueError("artifact_digest_mismatch")
        self.validate(kind, document)
        return path, document


class TraceViolation(Exception):
    """The observed history contradicts the coordination contract."""


def require(condition, reason):
    if not condition:
        raise TraceViolation(reason)


@dataclass
class TaskState:
    start_action: str
    status: str = "running"
    version: int = 1
    start_effect_id: str | None = None
    wait_operation: str | None = None
    wait_seq: int | None = None


@dataclass
class Intent:
    action: dict
    grant_key: tuple
    accepted_at: int
    apply_status: str | None = None


@dataclass(frozen=True)
class WorkerGroup:
    members: dict[str, str]
    coordinator: tuple[str, str] | None
    policy: dict


@dataclass(frozen=True)
class WorkerBinding:
    digest: str
    group: WorkerGroup | None


class Replay:
    def __init__(self, artifacts, record_path, record, overlap, trusted_observations):
        self.artifacts = artifacts
        self.record_path = record_path
        self.overlap = overlap
        self.overlap_candidate = False
        self.progress_evidence_missing = False
        self.trusted_observations = frozenset(trusted_observations)
        self.coordination_id = record["coordinationId"]

        coordinator_path, snapshot = artifacts.ref(record_path, record["snapshot"], "AgentSnapshot")
        config = snapshot["effectiveConfiguration"]
        require(snapshot["target"]["kind"] == "agent" and config.get("agentType") == "super-agent",
                "wrong_coordination_snapshot")
        settings = config["settings"]["parameters"]
        require(settings["scopeId"] == record["scopeId"], "wrong_coordination_scope")
        self.rules = {}
        for rule in settings["eventRules"]:
            key = (rule["sourceId"], rule["eventType"])
            require(key not in self.rules, "duplicate_event_rule")
            self.rules[key] = set(rule["actions"])
        self.max_pending = settings["maxPendingActions"]
        self.max_running = settings["maxRunningTasks"]

        owner_binding, owner_target = None, None
        if owner_reference := record.get("ownerGroupSnapshot"):
            owner_path, owner = artifacts.ref(record_path, owner_reference, "AgentSnapshot")
            owner_target = owner["target"]
            require(owner_target["kind"] == "group", "wrong_owner_group_target")
            owner_group = self._read_worker_group(owner_path, owner)
            require(owner_group.coordinator == (snapshot["target"]["id"], record["snapshot"]["digest"]),
                    "wrong_owner_group_coordinator")
            owner_binding = WorkerBinding(owner_reference["digest"], owner_group)

        workers = {}
        for worker in settings["workers"]:
            worker_id = worker["workerId"]
            require(worker_id not in workers, "duplicate_worker_id")
            if worker.get("binding") == "owner-group":
                require(owner_binding is not None and owner_target == worker["target"], "owner_group_binding_mismatch")
                workers[worker_id] = owner_binding
                continue

            reference = worker["snapshot"]
            worker_path, worker_snapshot = artifacts.ref(coordinator_path, reference, "AgentSnapshot")
            require(worker_snapshot["target"] == worker["target"] and
                    worker_snapshot["effectiveConfiguration"].get("agentType") != "super-agent",
                    "wrong_worker_snapshot")
            group = self._read_worker_group(worker_path, worker_snapshot) if worker["target"]["kind"] == "group" else None
            workers[worker_id] = WorkerBinding(reference["digest"], group)

        self.bindings = {}
        self.plan_digests = {}
        self.input_digests = {}
        self.worker_digests = {worker_id: binding.digest for worker_id, binding in workers.items()}
        for task in record["tasks"]:
            task_id = task["taskId"]
            worker = workers.get(task["workerId"])
            require(task_id not in self.bindings, "duplicate_task_binding")
            plan_path, plan = artifacts.ref(record_path, task["plan"], "TaskPlan")
            artifacts.ref(plan_path, plan["targetSnapshot"], "AgentSnapshot")
            require(worker is not None and plan["taskId"] == task_id and plan["targetSnapshot"]["digest"] == worker.digest,
                    "wrong_task_plan")
            self._check_plan_members(plan_path, plan, worker)
            self.bindings[task_id] = {key: task[key] for key in ("taskId", "workerId", "workspaceId")}
            self.plan_digests[task_id] = task["plan"]["digest"]
            self.input_digests[task_id] = digest(plan["input"])

        self.grants = {}
        self.event_digests = {}
        self.proposed_ids = set()
        self.reserved_tasks = set()
        self.intents = {}
        self.tasks = {}
        self.pending = 0
        self.effect_ids = set()
        self.effects = Counter()

    def _read_worker_group(self, path, snapshot):
        settings = snapshot["effectiveConfiguration"]["settings"]
        members, coordinator, seen = {}, None, set()
        for member in settings["members"]:
            member_id = member["memberId"]
            require(member_id not in seen, "duplicate_worker_group_member")
            seen.add(member_id)
            _, pinned = self.artifacts.ref(path, member["snapshot"], "AgentSnapshot")
            require(pinned["target"] == {"kind": "agent", "id": member["agentId"]}, "wrong_worker_member_snapshot")
            config = pinned["effectiveConfiguration"]
            is_super_agent = config.get("agentType") == "super-agent"
            require(is_super_agent == (member.get("role") == "coordinator"), "wrong_worker_member_role")
            if is_super_agent:
                require(coordinator is None and not member["writeScope"], "invalid_worker_group_coordinator")
                workers = config["settings"]["parameters"]["workers"]
                require(all(worker.get("binding") != "owner-group" or worker["target"] == snapshot["target"]
                            for worker in workers), "wrong_worker_group_coordinator_binding")
                coordinator = (member["agentId"], member["snapshot"]["digest"])
            else:
                members[member_id] = member["snapshot"]["digest"]
        policy = settings["policy"]
        require(members and {policy["submitBy"], *policy["delegateBy"]} <= members.keys(),
                "wrong_worker_group_policy")
        return WorkerGroup(members, coordinator, policy)

    def _check_plan_members(self, path, plan, worker):
        members = {member["memberId"]: member["snapshot"]["digest"] for member in plan["members"]}
        roles = {plan["submitBy"]}
        if "reviewer" in plan:
            roles.add(plan["reviewer"])
        for delegation in plan["delegations"]:
            roles.update((delegation["from"], delegation["to"]))
        require(len(members) == len(plan["members"]) and roles <= members.keys(), "wrong_task_plan_members")
        if worker.group is None:
            require(list(members.values()) == [worker.digest], "wrong_task_plan_members")
        else:
            group = worker.group
            require(all(group.members.get(member_id) == member_digest for member_id, member_digest in members.items())
                    and plan["submitBy"] == group.policy["submitBy"]
                    and (group.policy["selection"] != "all" or members.keys() == group.members.keys())
                    and all(delegation["from"] in group.policy["delegateBy"] for delegation in plan["delegations"]),
                    "wrong_task_plan_members")
        for member in plan["members"]:
            self.artifacts.ref(path, member["snapshot"], "AgentSnapshot")

    def _resource(self, action):
        kind = action["kind"]
        if kind in TASK_ACTIONS:
            target = action.get("target")
            if target is not None and target == self.bindings.get(target["taskId"]):
                return target["workspaceId"] if kind == "startTask" else target["taskId"]
        elif kind in MESSAGE_ACTIONS and "target" not in action:
            return action.get("audienceId")
        return None

    def _decision(self, row):
        event, action = row["event"], row["action"]
        event_key = (event["sourceId"], event["eventId"])
        event_digest = digest(event)
        if event_key in self.event_digests:
            expected = "duplicate" if event_digest == self.event_digests[event_key] else "conflict"
            require(row["status"] == expected, "bad_replay_disposition")
            return

        self.event_digests[event_key] = event_digest
        action_id, kind = action["actionId"], action["kind"]
        require(action_id not in self.proposed_ids, "action_id_reused")
        self.proposed_ids.add(action_id)
        allowed_event = kind in self.rules.get((event["sourceId"], event["eventType"]), ())
        if kind == "deliverEvent":
            allowed_event = allowed_event and event.get("delivery") == {
                "taskId": action["target"]["taskId"],
                "operationId": action["waitOperationId"],
            }
        resource = self._resource(action)
        grant_key = (event["principalId"], kind, resource)

        expected = "denied"
        if allowed_event and kind == "ignore":
            expected = "ignored"
        elif (allowed_event and resource is not None and self.grants.get(grant_key, False)
              and (kind == "cancelTask" or self.pending < self.max_pending)
              and (kind != "startTask" or action["target"]["taskId"] not in self.reserved_tasks)):
            expected = "accepted"
        require(row["status"] == expected, "wrong_admission")
        if expected == "accepted":
            self.intents[action_id] = Intent(action, grant_key, row["seq"])
            self.pending += 1
            if kind == "startTask":
                self.reserved_tasks.add(action["target"]["taskId"])

    def _apply_status(self, intent, row):
        action = intent.action
        if (row.get("target") != action.get("target") or row.get("audienceId") != action.get("audienceId")
                or not self.grants.get(intent.grant_key, False)):
            return "denied"
        kind = action["kind"]
        if kind not in TASK_ACTIONS:
            return "applied"

        task = self.tasks.get(action["target"]["taskId"])
        version = action.get("expectedTaskVersion")
        if kind == "startTask":
            if version != 0 or task is not None:
                return "stale"
        elif (task is None or task.status not in ("running", "waiting") or task.version != version
              or kind == "deliverEvent" and (task.status != "waiting"
                                             or task.wait_operation != action.get("waitOperationId"))):
            return "stale"
        if kind in ("startTask", "deliverEvent"):
            if sum(task.status == "running" for task in self.tasks.values()) >= self.max_running:
                return "denied"
        return "applied"

    def _apply(self, row):
        action_id = row["actionId"]
        intent = self.intents.get(action_id)
        require(intent is not None, "missing_accepted_intent")
        if intent.apply_status is not None:
            require(row["status"] == "stale", "finalized_action_reopened")
            return
        expected = self._apply_status(intent, row)
        require(row["status"] == expected, "wrong_application")
        intent.apply_status = expected
        self.pending -= 1
        kind = intent.action["kind"]
        if expected != "applied" or kind not in TASK_ACTIONS:
            return

        task_id = intent.action["target"]["taskId"]
        if kind == "startTask":
            self.tasks[task_id] = TaskState(action_id)
        else:
            task = self.tasks[task_id]
            task.status = "running" if kind == "deliverEvent" else "cancelled"
            task.version += 1
            task.wait_operation = None
            task.wait_seq = None

    def _wait(self, row):
        task = self.tasks.get(row["taskId"])
        require(task is not None and task.start_effect_id is not None and task.status == "running",
                "wait_without_running_worker")
        task.status = "waiting"
        task.version += 1
        task.wait_operation = row["operationId"]
        task.wait_seq = row["seq"]

    def _finish(self, row):
        result_path, result = self.artifacts.ref(self.record_path, row["result"], "TaskResult")
        self.artifacts.ref(result_path, result["plan"], "TaskPlan")
        self.artifacts.ref(result_path, result["snapshot"], "AgentSnapshot")
        task_id = row["taskId"]
        task = self.tasks.get(task_id)
        require(task is not None and task.start_effect_id is not None and task.status in ("running", "waiting"),
                "finish_without_started_worker")
        worker_digest = self.worker_digests[self.bindings[task_id]["workerId"]]
        require(result["taskId"] == task_id and result["plan"]["digest"] == self.plan_digests[task_id]
                and result["snapshot"]["digest"] == worker_digest, "wrong_task_result")
        task.status = "finished"
        task.version += 1
        task.wait_operation = None
        task.wait_seq = None

    def _check_progress(self, row, task):
        reference = row.get("observation")
        if reference is None or reference["digest"] not in self.trusted_observations:
            return False

        try:
            path, observation = self.artifacts.ref(self.record_path, reference, "CoordinationWorkerObservation")
            task_id = row["taskId"]
            expected = {
                **self.bindings[task_id],
                "coordinationId": self.coordination_id,
                "seq": row["seq"],
                "startEffectId": task.start_effect_id,
                "effectId": row["effectId"],
                "inputDigest": self.input_digests[task_id],
            }
            require(all(observation[key] == value for key, value in expected.items()),
                    "wrong_worker_observation_binding")
            artifact = observation["artifact"]
            require(artifact["digest"] == row["artifactDigest"], "wrong_progress_artifact_claim")
            with self.artifacts.path(path, artifact["uri"]).open("rb") as stream:
                actual_digest = "sha256:" + hashlib.file_digest(stream, "sha256").hexdigest()
            require(actual_digest == artifact["digest"], "wrong_progress_artifact_bytes")
        except OSError:
            return False
        except (ValueError, ValidationError) as error:
            raise TraceViolation("invalid_worker_observation") from error
        return True

    def _observe_overlap(self, progress_task_id, intent):
        if self.overlap is None or progress_task_id != self.overlap["progressTaskId"]:
            return
        waiting_id = self.overlap["waitingTaskId"]
        waiting = self.tasks.get(waiting_id)
        if (waiting is not None and waiting.status == "waiting"
                and waiting.wait_operation == self.overlap["waitOperationId"]
                and intent.accepted_at > waiting.wait_seq
                and self.bindings[waiting_id]["workspaceId"] != self.bindings[progress_task_id]["workspaceId"]):
            self.overlap_candidate = True

    def _effect(self, row):
        action_id, effect_id, kind = row["actionId"], row["effectId"], row["effectKind"]
        intent = self.intents.get(action_id)
        require(intent is not None and intent.apply_status == "applied", "effect_without_applied_intent")
        require(effect_id not in self.effect_ids, "effect_id_reused")
        key = (action_id, kind)
        task_id = row.get("taskId")
        action_kind = intent.action["kind"]
        if action_kind in TASK_ACTIONS:
            require(task_id == intent.action["target"]["taskId"], "effect_on_wrong_task")
        else:
            require(task_id is None, "message_effect_has_task")

        if kind == "started":
            task = self.tasks.get(task_id)
            require(action_kind == "startTask" and task is not None and task.start_effect_id is None
                    and task.status not in ("cancelled", "finished"), "bad_worker_start")
            task.start_effect_id = effect_id
        elif kind == "progress":
            task = self.tasks.get(task_id)
            require(action_kind == "startTask" and task is not None and task.start_effect_id is not None
                    and task.status == "running" and task.start_action == action_id, "progress_without_running_worker")
            verified = self._check_progress(row, task)
            self.progress_evidence_missing |= not verified
            self._observe_overlap(task_id, intent)
        elif kind == "delivered":
            require(action_kind == "deliverEvent" and not self.effects[key], "bad_event_delivery")
        elif kind == "replySent":
            require(action_kind in MESSAGE_ACTIONS and not self.effects[key]
                    and row.get("audienceId") == intent.action["audienceId"]
                    and row.get("messageDigest") == digest(intent.action["message"]), "bad_message_effect")

        self.effect_ids.add(effect_id)
        self.effects[key] += 1

    def run(self, record, expected_effects):
        handlers = {
            "decision": self._decision,
            "apply": self._apply,
            "wait": self._wait,
            "finish": self._finish,
            "effect": self._effect,
        }
        for seq, row in enumerate(record["trace"], 1):
            require(row["seq"] == seq, "noncontiguous_sequence")
            kind = row["kind"]
            if kind == "grant":
                self.grants[(row["principalId"], row["actionKind"], row["resourceId"])] = row["allowed"]
            elif kind != "restart":
                handlers[kind](row)

        coverage = record["coverage"]
        complete = (coverage["throughSeq"] == len(record["trace"]) and set(coverage["channels"]) == CHANNELS
                    and coverage["settled"])
        require(not complete or not self.pending, "settled_trace_has_pending_intents")
        for expected in expected_effects:
            actual = self.effects[(expected["actionId"], expected["effectKind"])]
            require(actual <= expected["count"] and (not complete or actual == expected["count"]),
                    "effect_count_mismatch")
        require(not complete or self.overlap is None or self.overlap_candidate,
                "required_progress_overlap_not_observed")
        if not complete or self.progress_evidence_missing:
            return "insufficient_evidence"
        return "pass"


def evaluate(artifacts, containing, vector):
    path, record = artifacts.ref(containing, vector["record"], "CoordinationRecord")
    try:
        replay = Replay(artifacts, path, record, vector.get("overlap"), vector.get("trustedObservationDigests", ()))
        return replay.run(record, vector.get("effects", []))
    except TraceViolation:
        return "fail"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("vectors", nargs="?", type=Path, default=VECTORS)
    path = parser.parse_args().vectors.resolve()
    try:
        artifacts = Artifacts(path.parent.parent)
        vector_set = parse(path.read_text(encoding="utf-8"))
        artifacts.validate("CoordinationVectorSet", vector_set)
        vectors = vector_set["vectors"]
        ids = [vector["id"] for vector in vectors]
        if not ids or len(ids) != len(set(ids)):
            raise ValueError("coordination_vectors_require_unique_ids")
        results = [{"id": vector["id"], "outcome": evaluate(artifacts, path, vector)} for vector in vectors]
    except (OSError, ValueError, ValidationError, KeyError) as error:
        raise SystemExit(f"Invalid coordination fixture: {error}") from error
    print(json.dumps(results, ensure_ascii=True, separators=(",", ":")))
    mismatches = [result["id"] for vector, result in zip(vectors, results)
                  if vector["expected"] != result["outcome"]]
    if mismatches:
        print("Unexpected coordination outcomes: " + ", ".join(mismatches), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
