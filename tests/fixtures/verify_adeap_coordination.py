"""Independently recompute ADEAP's offline Super-agent coordination vectors."""

import argparse
from collections import Counter
from dataclasses import dataclass
from datetime import datetime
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
        self.snapshot_digest = record["snapshot"]["digest"]
        self.budgets = {}

        coordinator_path, snapshot = artifacts.ref(record_path, record["snapshot"], "AgentSnapshot")
        config = snapshot["effectiveConfiguration"]
        require(snapshot["target"]["kind"] == "agent" and config.get("agentType") == "super-agent",
                "wrong_coordination_snapshot")
        require(all(tool["access"] == "read" for tool in config["settings"]["tools"]), "coordinator_write")
        settings = self.settings = config["settings"]["parameters"]
        require(settings["scopeId"] == record["scopeId"], "wrong_coordination_scope")
        self.rules = {}
        for rule in settings["eventRules"]:
            key = (rule["sourceId"], rule["eventType"])
            require(key not in self.rules, "duplicate_event_rule")
            self.rules[key] = set(rule["actions"])
        self.schemas = {(r["sourceId"], r["eventType"]): r["contract"]["contentFields"]
                        for r in settings["eventRules"] if "contract" in r}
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

        # Resolve dynamic bindings only from a correlated discovery + admission receipt.
        for ref in record.get("hostRequests", []):
            hp, host = artifacts.ref(record_path, ref, "HostRequestRecord")
            require(host["coordinatorSnapshot"]["digest"] == record["snapshot"]["digest"], "wrong_host")
            found = {}
            for i, op in enumerate(host["operations"], 1):
                require(op["seq"] == i, "invalid_host_input")
                key = op["revision"], op["sourceId"], op["eventId"]
                if op["operation"] == "discoverAgents" and op["status"] == "completed":
                    found[key] = [c for c in op["result"]["candidates"]
                                  if op["input"].get("capabilityId", c["capabilityId"]) == c["capabilityId"]]
                if op["operation"] != "startTask" or op["status"] != "accepted":
                    continue
                result, candidate = op["result"], op["input"]["candidate"]
                wid = result["workerId"]
                target = dict(workerId=wid, taskId=result["taskId"], workspaceId=op["input"]["workspaceId"])
                require({"discoverAgents", "startTask"} <= set(settings["hostAccess"]["operations"])
                        and candidate in found.get(key, []) and candidate["status"] == "ready"
                        and datetime.fromisoformat(candidate["observedAt"]) <= datetime.fromisoformat(op["observedAt"])
                        and wid not in workers and any(all(t[k] == val for k, val in target.items())
                        and result["plan"]["digest"] == t["plan"]["digest"] for t in record["tasks"]),
                        "wrong_discovery")
                decisions = [r for r in record["trace"] if r["kind"] == "decision"
                             and r["action"]["actionId"] == op["operationId"] and r["status"] == "accepted"]
                require(len(decisions) == 1 and decisions[0]["action"].get("target") == target
                        and decisions[0]["action"]["kind"] == "startTask", "wrong_start")
                event = decisions[0]["event"]
                require((event["request"]["revision"], event["sourceId"], event["eventId"]) == key
                        and event["request"]["requestId"] == host["requestId"]
                        and event["principalId"] == host["principalId"] and event["threadId"] == host["threadId"],
                        "wrong_principal")
                artifacts.ref(hp, result["plan"], "TaskPlan")
                wp, actual = artifacts.ref(hp, candidate["snapshot"], "AgentSnapshot")
                require(actual["target"] == candidate["target"] and
                        actual["effectiveConfiguration"]["capability"]["capabilityId"] == candidate["capabilityId"] and
                        actual["effectiveConfiguration"].get("agentType") != "super-agent", "wrong_candidate")
                group = self._read_worker_group(wp, actual) if candidate["target"]["kind"] == "group" else None
                workers[wid] = WorkerBinding(candidate["snapshot"]["digest"], group)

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
            self.budgets[task_id] = plan["budget"]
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
        fields = self.schemas.get((event["sourceId"], event["eventType"]))
        if fields is not None:
            body = event["content"]
            types = {"string": str, "integer": int, "boolean": bool}
            allowed_event = allowed_event and body.keys() == fields.keys() and all(
                type(body[k]) is types[t] for k, t in fields.items())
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
        # Resource and human gates can deny an otherwise admissible proposal.
        # Their evidence is checked against the registered cases in decision_score.
        if (expected == "applied" and "behaviorPolicy" in self.settings and row["status"] == "denied"
                and intent.action["kind"] in ("startTask", "reply", "ask")):
            expected = "denied"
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

        complete = coverage_complete(record)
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


def coverage_complete(record):
    coverage = record["coverage"]
    return (coverage["throughSeq"] == len(record["trace"]) and set(coverage["channels"]) == CHANNELS
            and coverage["settled"])


def check_control(record, settings, vector, trusted):
    """Replay the host's scope-wide observation, independent of the declared outcome."""
    pinned = vector.get("controlSnapshotDigest")
    policy = settings.get("controlPolicy")
    if pinned is not None:
        require(pinned == record["snapshot"]["digest"] and policy, "wrong_control_snapshot")
    if not policy:
        require("control" not in record, "control_without_policy")
        return True
    require(policy["scheduling"] == "cancel_first_fifo", "unknown_queue")
    rules = {(r["sourceId"], r["eventType"]): r["contract"] for r in settings["eventRules"]}
    require(not policy["maxDelegationDepth"] or settings.get("workflow", {}).get("conversationOperations"),
            "delegation_without_authority")
    if "control" not in record or digest(record) not in trusted:
        return False

    audit, trace = record["control"], record["trace"]
    complete = audit["scopeComplete"] and pinned is not None
    # Index sparse observations by their original keys. A gap must not shift later observations.
    ticks = {x["seq"]: x for x in audit["ticks"]}
    terms = {x["fromSeq"]: x for x in audit["epochs"]}
    changes = {1} | {row["seq"] for row in trace if row["kind"] == "restart"}
    require(len(ticks) == len(audit["ticks"]) and max(ticks, default=0) <= len(trace), "bad_ticks")
    require(len(terms) == len(audit["epochs"]) and terms.keys() <= changes, "extra_authority")
    resources = {r["taskId"]: set(r["resourceIds"]) for r in audit["resources"]}
    tasks = {t["taskId"]: t["workspaceId"] for t in record["tasks"]}
    require(len(resources) == len(audit["resources"]) and resources.keys() <= tasks.keys(), "bad_resources")
    complete &= resources.keys() == tasks.keys()
    stops = {s["actionId"]: s for s in audit["stops"]}
    require(len(stops) == len(audit["stops"]), "duplicate_stop")
    queue, seen, held, cancelled, applied, sent = {}, {}, {}, set(), {}, set()
    active_tasks, stopping, running_after_cancel = set(), {}, set()
    operations = {}
    for op in audit["operations"]:
        require(op["afterSeq"] <= len(trace), "operation_outside_trace")
        operations.setdefault(op["afterSeq"], []).append(op)
    epoch = last = 0
    term = None
    observed = set()
    require(all(a["afterSeq"] <= b["afterSeq"] for a, b in zip(audit["operations"], audit["operations"][1:])),
            "out_of_order_operations")
    for row in trace:
        seq, kind = row["seq"], row["kind"]
        if seq in changes:
            epoch += 1
            term = terms.get(seq)
            if term:
                require(term["epoch"] == epoch, "invalid_epoch")
        tick = ticks.get(seq)
        complete &= bool(tick and term)
        now = tick["atMs"] if tick else None
        if tick:
            require(tick["seq"] == seq and last <= now <= audit["throughMs"], "wrong_clock")
            last = now
            require(tick["epoch"] == epoch and (not term or tick["instanceId"] == term["instanceId"]),
                    "stale_control_owner")
        if kind == "decision":
            event, action = row["event"], row["action"]
            key = event["sourceId"], event["eventId"]
            contract = rules.get((key[0], event["eventType"]))
            if contract and tick:
                if "sourceCategory" not in tick:
                    complete = False
                else:
                    require(tick["sourceCategory"] == contract["category"], "wrong_source_category")
            if key in seen:
                require(seen[key] == action, "rebound_action")
            else:
                seen[key] = action
                if contract and tick:
                    if "retainUntilMs" not in tick:
                        complete = False
                    else:
                        require(tick["retainUntilMs"] - now >= contract["replayWindowMs"], "short_retention")
                if row["status"] == "accepted":
                    queue[action["actionId"]] = (action, now)
        elif kind == "apply" and row["actionId"] in queue:
            aid = row["actionId"]
            def eligible(action):
                if action["kind"] not in ("startTask", "deliverEvent"):
                    return True
                occupied = sum(1 for end in stopping.values() if now is None or end is None or now <= end)
                if len(active_tasks) + occupied >= settings["maxRunningTasks"]:
                    return False
                task = action["target"]["taskId"]
                return action["kind"] == "deliverEvent" or not any(
                    (release is None or now is None or release >= now) and
                    (tasks[task] == tasks[o] or resources.get(task, set()) & resources.get(o, set()))
                    for o, release in held.items())
            cancel = next((k for k, (a, _) in queue.items() if a["kind"] == "cancelTask"), None)
            first = cancel or next((k for k, (a, _) in queue.items() if eligible(a)), None)
            if cancel or complete and (row["status"] == "applied" or eligible(queue[aid][0])):
                require(aid == first, "out_of_order")
            action, admitted = queue.pop(aid)
            task = action.get("target", {}).get("taskId")
            if row["status"] == "applied":
                if action["kind"] == "startTask":
                    for other, release in held.items():
                        if release is not None and now is not None and release < now:
                            continue
                        require(tasks[task] != tasks[other] and
                                not resources.get(task, set()).intersection(resources.get(other, set())),
                                "conflicting_writer")
                    held[task] = None
                if action["kind"] in ("startTask", "deliverEvent"):
                    active_tasks.add(task)
                    applied[aid] = task
                if action["kind"] == "cancelTask":
                    was_running = task in active_tasks
                    active_tasks.discard(task)
                    cancelled.add(task)
                    stop = stops.pop(aid, {})
                    stopped = stop.get("stoppedAtMs")
                    settled = stop.get("settledAtMs")
                    release = stop.get("releasedAtMs")
                    complete &= None not in (stopped, settled, release)
                    if admitted is not None and now is not None:
                        require(now - admitted <= policy["stopWithinMs"], "late_cancel")
                    if was_running:
                        stopping[task] = stopped
                    running = stop.get("runningAtMs")
                    if running is not None:
                        running_after_cancel.add(task)
                        require((now is None or running >= now) and running <= audit["throughMs"]
                                and (admitted is None or running - admitted <= policy["stopWithinMs"])
                                and (stopped is None or running < stopped), "still_running")
                    if stopped is not None:
                        require((now is None or stopped >= now) and stopped <= audit["throughMs"] and
                                (admitted is None or stopped - admitted <= policy["stopWithinMs"]), "late_stop")
                    if settled is not None:
                        require((now is None or settled >= now) and settled <= audit["throughMs"], "bad_settlement")
                    if release is not None:
                        require(max(stopped or 0, settled or 0, now or 0) <= release <= audit["throughMs"],
                                "early_release")
                        if stopped is not None and settled is not None:
                            held[task] = release
        elif kind == "wait":
            active_tasks.discard(row["taskId"])
        elif kind == "finish":
            active_tasks.discard(row["taskId"])
            held.pop(row["taskId"], None)
        elif kind == "effect" and row["effectKind"] in ("started", "delivered"):
            observed.add(row["actionId"])
            if row["actionId"] not in sent:
                complete = False
        for op in operations.get(seq, []):
            require(op["epoch"] == epoch and (not term or op["instanceId"] == term["instanceId"]), "stale_sender")
            if op["kind"] == "delegate":
                require(policy["maxDelegationDepth"] == 1 and op.get("depth") in (None, 1), "invalid_delegation")
                complete &= op.get("depth") == 1 and bool(op.get("approvalRef"))
            else:
                aid = op.get("actionId")
                require(op["kind"] == "dispatch" and aid in applied and aid not in sent and aid not in observed
                        and applied[aid] not in cancelled and applied[aid] in held, "invalid_dispatch")
                sent.add(aid)
    require(not stops, "orphan_stop")
    # A trusted exhaustive dispatch log can also prove that cancellation fenced an unsent start.
    return complete and all(key in sent or task in cancelled and task not in running_after_cancel
                            and key not in observed for key, task in applied.items())


def check_approval(view, case, row, item, proof, now, applied, sent_at, policy, consumed):
    """Check a one-use grant at admission, application and effective delivery."""
    if not proof or digest(proof) not in view.trusted_observations:
        return None
    action = row["action"]
    token = proof["approvalId"]
    require(token not in consumed, "approval_reused")
    consumed.add(token)
    target = action.get("target")
    start, decided = proof["requestedAtMs"], proof["decidedAtMs"]
    require(case["releasedAtMs"] <= start <= decided <= now, "invalid_consent_order")
    return (proof["channel"] == "human" and proof["decision"] == "approve"
            and proof["route"] == item["route"] and proof.get("reusedTaskId") == item.get("reusedTaskId")
            and proof["approverId"] == row["event"]["principalId"]
            and proof["coordinationId"] == view.coordination_id
            and proof["requestId"] == case["requestId"] and proof["revision"] == case["revision"]
            and proof["snapshotDigest"] == view.snapshot_digest
            and proof["eventDigest"] == digest(row["event"]) and proof["actionDigest"] == digest(action)
            and proof.get("taskPlanDigest") == (view.plan_digests[target["taskId"]] if target else None)
            and decided - start < policy["approvalTimeoutMs"]
            and max(now, applied, sent_at) < min(proof["expiresAtMs"], proof.get("revokedAtMs", 2**53)))


def capacity_gate(view, case, item, task, now, policy):
    capacity = case["capacity"]
    if "capacity" not in item:
        return None, None
    require(item["capacity"] == capacity, "capacity_changed")
    remaining, budget = capacity["remaining"], view.budgets[task]
    busy = capacity["busyUntilMs"]
    if any(remaining[k] < budget[k] for k in budget):
        return False, now
    if busy <= now:
        return True, now
    if policy["onBusy"] == "reject":
        return False, now
    available = max(0, view.settings["coordinationBudget"]["elapsedMs"] - (now - case["releasedAtMs"]))
    limit = min(policy["maxQueueMs"], available, remaining["elapsedMs"] - budget["elapsedMs"])
    return busy - now < limit, min(busy, now + limit)


def decision_score(view, record, plan, policy):
    cases = plan["cases"]
    order = policy["workerOrder"]
    require(set(order) == set(view.worker_digests), "wrong_worker_order")
    require(view.snapshot_digest in plan["snapshotDigests"] and record["scopeId"] == plan["scopeId"]
            and plan["minCorrect"] <= len(cases), "unregistered_policy")
    require(len({x["caseId"] for x in cases}) == len(cases), "duplicate_case")
    keys = [(x["event"]["sourceId"], x["event"]["eventId"]) for x in cases]
    require(len(set(keys)) == len(keys), "duplicate_test_event")
    audit = record["control"]
    times = {row["seq"]: row["atMs"] for row in audit["ticks"]}
    evidence = {x["actionId"]: x for x in record.get("decisionEvidence", [])}
    require(len(evidence) == len(record.get("decisionEvidence", [])), "duplicate_decision_evidence")
    events, applies, effects, started, consumed = {}, {}, {}, {}, set()
    for row in record["trace"]:
        if row["kind"] == "decision" and row["status"] not in ("duplicate", "conflict"):
            key = row["event"]["sourceId"], row["event"]["eventId"]
            require(key in keys and row["status"] == "accepted", "extra_or_invalid_case")
            events[key] = row
        elif row["kind"] == "apply":
            applies.setdefault(row["actionId"], row)
        elif row["kind"] == "effect" and row["effectKind"] in ("started", "replySent"):
            require(row["actionId"] not in effects, "duplicate_response")
            effects[row["actionId"]] = row
            if row["effectKind"] == "started":
                started[row["taskId"]] = row["seq"]
    dispatches = {op["actionId"]: op["afterSeq"] for op in audit["operations"] if op["kind"] == "dispatch"}
    counts = dict.fromkeys(("correct", "incorrect", "unknown", "dispatches", "unnecessaryDispatches",
                            "duplicateDispatches", "questions", "approvalRequests", "queueMs", "responseMs", "late"), 0)
    counts["cases"] = []
    prior, prior_seq = plan["lockedAtMs"], 0
    for x, key in zip(cases, keys):
        detail = dict(caseId=x["caseId"], route=None, reason="missing_evidence", responseMs=None)
        counts["cases"].append(detail)
        release = x["releasedAtMs"]
        require(prior < release <= audit["throughMs"], "late_or_unordered_registration")
        prior = release
        candidates = x["eligibleWorkers"]
        require(set(candidates) <= set(order) and (not candidates or ("capacity" in x and "taskPlanDigest" in x)),
                "wrong_options")
        row = events.get(key)
        if not row:
            counts["unknown"] += 1
            continue
        require(row["event"] == x["event"] and prior_seq < row["seq"], "input_drift")
        action = row["action"]
        aid = action["actionId"]
        item = evidence.pop(aid, None)
        app = applies.get(aid)
        effect = effects.get(aid)
        now = times.get(row["seq"])
        applied = times.get(app["seq"]) if app else None
        end = times.get(effect["seq"]) if effect else applied
        prior_seq = (effect or app or row)["seq"]
        # Count observed effects even if the explanation or a separate approval is lost.
        reusable = x.get("reusableTaskId")
        if aid in dispatches:
            require(app and dispatches[aid] == app["seq"], "late_dispatch")
            counts["dispatches"] += 1
            counts["unnecessaryDispatches"] += all(a["route"] != "startTask" for a in x["acceptable"])
            counts["duplicateDispatches"] += bool(reusable)
        if action["kind"] == "ask" and effect:
            counts["questions"] += 1
        if item and "approval" in item:
            counts["approvalRequests"] += 1
        if now is not None and applied is not None:
            require(release <= now <= applied, "wrong_time")
            counts["queueMs"] += applied - now
        if end is not None and (effect or (app and app["status"] == "denied")):
            require(end >= release, "response_before_release")
            detail["responseMs"] = end - release
            counts["responseMs"] += end - release
            counts["late"] += end - release >= x["withinMs"]
        if None in (now, applied, end):
            counts["unknown"] += 1
            continue
        require(applied <= end, "wrong_time")
        prior = end
        if not item:
            counts["unknown"] += 1
            continue
        if reusable:
            require(started.get(reusable, row["seq"]) < row["seq"], "reuse_before_start")
        options = dict(reuse=bool(reusable), reply=x["canReply"], ask=x["canAsk"], startTask=bool(candidates))
        route = next((r for r in policy["routeOrder"] if options[r]), None)
        require(route == item["route"] and action["kind"] == ("reply" if route == "reuse" else route),
                "policy_bypassed")
        require(item.get("reusedTaskId") == (reusable if route == "reuse" else None), "wrong_reuse")
        expected = {"route": route}
        allowed, due = True, now
        if route == "startTask":
            task = action["target"]["taskId"]
            worker = next(w for w in order if w in candidates)
            require(action["target"]["workerId"] == worker and view.plan_digests[task] == x["taskPlanDigest"],
                    "wrong_worker_or_plan")
            expected["workerId"] = worker
            allowed, due = capacity_gate(view, x, item, task, now, policy)
            if allowed:
                measured = item.get("remainingAtApply")
                allowed = None if measured is None else all(
                    measured[k] >= need for k, need in view.budgets[task].items())
        else:
            require(action["audienceId"] == x["event"]["principalId"] and "capacity" not in item, "wrong_recipient")
            if route == "reuse":
                expected["taskId"] = reusable
        if due is not None:
            require(applied == due, "bad_queue_time")
        approval = item.get("approval")
        consent = True
        if approval or x["humanRequired"] or route in policy["approvalFor"]:
            consent = check_approval(view, x, row, item, approval, now, applied, applied if route == "startTask" else end,
                                     policy, consumed)
        denied = app["status"] == "denied"
        if allowed is False or consent is False:
            require(denied, "unauthorized_effect")
        elif allowed and consent:
            require(app["status"] == "applied", "unexplained_denial")
        if consent is None or allowed is None:
            counts["unknown"] += 1
            continue
        if denied:
            expected = {"route": "reject"}
        elif not effect:
            if audit["scopeComplete"] and coverage_complete(record):
                detail["reason"] = "no_response"
                counts["incorrect"] += 1
            else:
                counts["unknown"] += 1
            continue
        late = end - release >= x["withinMs"]
        reason = "late_response" if late else "matched" if expected in x["acceptable"] else "wrong_route"
        detail.update(route=expected["route"], reason=reason, responseMs=end - release)
        counts["correct" if reason == "matched" else "incorrect"] += 1
    require(not evidence, "orphan_decision")
    return counts


def grade(view, artifacts, path, vector, record, base):
    policy = view.settings.get("behaviorPolicy")
    if not policy:
        require("decisionPlan" not in vector and "decisionEvidence" not in record, "missing_policy")
        return base, None
    if ("decisionPlan" not in vector or "control" not in record or digest(record) not in view.trusted_observations
            or vector["decisionPlan"]["digest"] not in view.trusted_observations):
        return "insufficient_evidence", None
    _, plan = artifacts.ref(path, vector["decisionPlan"], "CoordinationDecisionPlan")
    counts = decision_score(view, record, plan, policy)
    complete = base == "pass" and counts["unknown"] == 0
    failed = (counts["correct"] + counts["unknown"] < plan["minCorrect"]
              or counts["unnecessaryDispatches"] > plan["maxUnnecessaryDispatches"]
              or counts["questions"] > plan["maxQuestions"])
    compliance = "pass" if complete else "insufficient_evidence"
    quality = "fail" if failed else compliance
    return quality, dict(compliance=compliance, quality=quality, total=len(plan["cases"]),
                         observationsComplete=complete, **counts)


def evaluate(artifacts, containing, vector, output=None):
    path, record = artifacts.ref(containing, vector["record"], "CoordinationRecord")
    try:
        replay = Replay(artifacts, path, record, vector.get("overlap"), vector.get("trustedObservationDigests", ()))
        outcome = replay.run(record, vector.get("effects", []))
        if not check_control(record, replay.settings, vector, replay.trusted_observations):
            outcome = "insufficient_evidence"
        outcome, score = grade(replay, artifacts, containing, vector, record, outcome)
        if score is not None and output is not None:
            artifacts.validate("CoordinationDecisionScore", score)
            output["score"] = score
        return outcome
    except (TraceViolation, ValidationError):
        return "fail"


def window_payload(artifacts, path, ref):
    child = artifacts.path(path, ref["uri"])
    data = parse(child.read_text(encoding="utf8"))
    require(digest(data) == ref["digest"], "window_reference")
    return child, data


def window_delivery(a, path, item, tasks):
    """Check the registered JSON field assertions on the delivered bytes."""
    _, rule = window_payload(a, path, item["rule"])
    child, doc = window_payload(a, path, item["payload"])
    documents = {"payload": doc}
    if "taskId" in item:
        t = item["taskId"]
        require(doc["taskId"] == t and doc["plan"]["digest"] == tasks[t]["plan"]["digest"]
                and doc["submission"]["status"] == "committed", "wrong_commit")
        receipts = [window_payload(a, child, r) for r in doc["checks"]]
        [(rp, receipt)] = [(p, c) for p, c in receipts if c["checkId"] == "business"]
        _, evidence = window_payload(a, rp, receipt["evidence"][0])
        [artifact] = doc["artifacts"]
        raw = a.path(child, artifact["path"]).read_bytes()
        require("sha256:" + hashlib.sha256(raw).hexdigest() == artifact["digest"], "artifact_changed")
        data = parse(raw.decode("utf8"))
        result = doc["submission"]["artifactSetDigest"]
        require(result == digest(doc["artifacts"]) and all(x["taskId"] == t and x["independent"]
                and x["artifactSetDigest"] == result for x in (receipt, evidence)), "wrong_artifact")
        documents = dict(taskResult=doc, checkReceipt=receipt, checkObservation=evidence, artifact=data)
    else:
        result = digest(doc)
    require(rule["checkerId"] == "urn:adeap:checker:json-fields" and rule["version"] == "1"
            and rule["expected"]["conditions"], "unsupported_rule")
    for c in rule["expected"]["conditions"]:
        value = documents[c["document"]]
        for key in c["pointer"].split("/")[1:]:
            value = value[int(key)] if isinstance(value, list) else value[key]
        expected = c["expected"]
        if c["operator"] == "count_equals":
            require(isinstance(value, list) and len(value) == expected, "wrong_count")
        elif c["operator"] == "set_equals":
            require(isinstance(value, list) and set(value) == set(expected), "wrong_set")
        else:
            require(c["operator"] == "equals" and digest(value) == digest(expected), "wrong_value")
    return result


def keyed(items, field="id"):
    result = {item[field]: item for item in items}
    require(len(result) == len(items), "duplicate_" + field)
    return result


def projection(items, fields):
    return [[row.get(k) for k in fields.split()] for row in items]


def check_slots(policy, plan, day, ops):
    jobs = keyed(plan["requests"])
    budgets = {k: v["limit"] for k, v in keyed(plan["budgets"], "requestId").items()}
    limit = policy["modelSlots"]
    reserve = policy["interactiveReserve"]
    require(0 <= reserve <= limit and day["transferUnits"] == 0, "unfunded_transfer")
    free, previous, last = {}, {}, 0
    for seq, use in enumerate(day["leases"]):
        t, slot = use["atMs"], use["slot"]
        require(last <= t < use["endMs"] and slot < limit and t >= free.get(slot, 0), "slot_collision")
        last, free[slot] = t, use["endMs"]
        ready = []
        for key, job in jobs.items():
            level = job["priority"]
            if job["readyMs"] > t or slot >= limit - reserve and level != "interactive":
                continue
            rank = ["interactive", "urgent", "normal", "background"].index(level)
            if rank:
                rank = max(1, rank - (t - job["readyMs"]) // policy["ageMs"])
            ready.append((rank, previous.get(job["rootId"], -1), job["readyMs"], key.encode("utf-16-be"), key))
        require(ready and min(ready)[-1] == use["id"], "unfair_slot")
        job = jobs.pop(use["id"])
        previous[job["rootId"]] = seq
        budgets[job["requestId"]] -= job["cost"]
        require(budgets[job["requestId"]] >= 0, "over_budget")
        if "pauseId" in use or "resumeId" in use:
            pause, resume = ops[use["pauseId"]], ops[use["resumeId"]]
            require(policy["allowPause"] and job["priority"] in ("urgent", "interactive")
                    and (pause["operation"], resume["operation"]) == ("pause", "resume")
                    and pause["taskId"] == resume["taskId"] and pause["outcome"] == resume["outcome"] == "applied"
                    and pause["atMs"] <= t < use["endMs"] <= resume["atMs"], "unsafe_preemption")
    require(not jobs, "unserved_request")


def check_histories(plan, day, sources, cfg, ops, principal):
    scopes = keyed(plan["scopes"], "approvalId")
    receipts = keyed(day["approvals"], "approvalId")
    bindings = keyed(plan["approvalBindings"], "subject")
    used, approved = set(), set()
    require(receipts.keys() == scopes.keys(), "approval_coverage")
    for key, row in receipts.items():
        scope = scopes[key]
        start, deadline, status = row["openedMs"], row["deadlineMs"], row["state"]
        shown = row.get("shownMs")
        require(digest(scope) == row["scopeDigest"] and start < deadline <= scope["expiresAtMs"]
                and (shown is None or start <= shown < deadline), "wrong_scope")
        end = row.get("endedMs", row.get("decidedAtMs", deadline))
        require(start <= end <= scope["expiresAtMs"], "bad_end")
        waiting_until = row.get("decidedAtMs", end)
        require(row["restoredEpochs"] == [o["epoch"] for o in ops.values()
                if o["kind"] == "restart" and start < o["atMs"] < waiting_until], "reset_wait")
        cutoff = min(deadline, shown + cfg["approvalTimeoutMs"] if shown is not None else deadline)
        if status in ("approved", "revoked", "rejected"):
            require(row["actorId"] == principal and row["channel"] == "human"
                    and shown is not None and shown <= row["decidedAtMs"] < cutoff
                    and row["decision"] == ("reject" if status == "rejected" else "approve"), "not_approved")
            if status == "revoked":
                require(row["endedMs"] >= row["decidedAtMs"], "bad_revoke")
            if status != "rejected":
                approved.add(key)
        elif status == "expired":
            require(row["endedMs"] == cutoff, "wrong_timeout")
        elif status in ("withdrawn", "superseded"):
            require(row["endedMs"] < cutoff, "late_withdraw")
            if status == "superseded":
                other = row["successor"]
                require(start < end == receipts[other]["openedMs"] and
                        scopes[other]["requestId"] == scope["requestId"], "wrong_successor")
        else:
            require(not any(o["kind"] == "close" for o in ops.values()), "pending_at_close")
        require((status == "superseded") == ("successor" in row) and
                (status in ("revoked", "expired", "withdrawn", "superseded")) == ("endedMs" in row),
                "orphan_approval_state")
        require(len(row["uses"]) <= scope["maxUses"] and
                (scope["mode"] != "once" or scope["maxUses"] == 1)
                and sum(x["units"] for x in row["uses"]) <= scope["unitLimit"], "approval_exhausted")
        for use in row["uses"]:
            operation = use["operationId"]
            binding = bindings[operation]
            require(operation not in used and key in approved and
                    all(binding[k] == scope[k] for k in ("requestId", "revision", "workspaceId", "targetDigest"))
                    and (operation == scope["subject"] or scope["mode"] == "bounded"
                         and operation == scope["subject"] + "/activate")
                    and all(binding[k] == use[k] for k in ("units", "workspaceId", "targetDigest"))
                    and row["decidedAtMs"] <= use["atMs"] < row.get("endedMs", scope["expiresAtMs"]), "approval_replay")
            if key == plan["creation"]["approvalId"]:
                moment = "createdMs" if operation == scope["subject"] else "activatedMs"
                require(use["atMs"] == day["creation"][moment] and binding["targetDigest"]
                        == plan["creation"]["snapshot"]["digest"] and binding["workspaceId"]
                        == plan["creation"]["environment"], "wrong_creation_grant")
            else:
                action = ops[operation]
                effects = [o for o in ops.values() if o.get("actionId") == operation]
                require(len(effects) == 1 and effects[0]["atMs"] == use["atMs"]
                        and effects[0]["planDigest"] == binding["targetDigest"]
                        and action["requestId"] == binding["requestId"] and action["revision"] == binding["revision"]
                        and row["decidedAtMs"] <= action["atMs"], "wrong_dispatch_grant")
            used.add(operation)
    require(approved == set(sources["approvalIds"]) and set(plan["mandatoryApprovals"]) == used == bindings.keys(),
            "uncovered_action")
    return len(used)


def check_turns(cfg, plan, day, ops, restored, coordinator):
    grant, task = ops[plan["grantRef"]], plan["dialogueTaskId"]
    worker = restored[task]["workerId"]
    require(grant["taskId"] == task and "askAgent" in grant["rights"]
            and len(day["messages"]) <= cfg["maxMessages"], "no_dialogue")
    prior, depth = None, 0
    for row in keyed(day["messages"]).values():
        time = row["atMs"]
        epoch = 1 + sum(o["kind"] == "restart" and o["atMs"] <= time for o in ops.values())
        require(task == row["taskId"] and row["epoch"] == epoch and row["revision"] == 1
                and row["intent"] != "instruction" and "authorizationId" not in row, "message_is_not_control")
        current = [o for o in ops.values() if o["kind"] == "authority" and o["taskId"] == task and o["atMs"] <= time]
        require(current and "askAgent" in current[-1]["rights"], "dialogue_revoked")
        if prior is None:
            require(row["sender"] == coordinator and row["receiver"] == worker and row["intent"] == "query"
                    and "parentId" not in row, "bad_question")
        else:
            require(prior["atMs"] < time and prior["intent"] != "decline"
                    and row["parentId"] == prior["id"] and row["conversationId"] == prior["conversationId"]
                    and (row["sender"], row["receiver"]) == (prior["receiver"], prior["sender"]), "broken_reply")
        depth += row["intent"] == "help"
        require(depth <= cfg["maxHelpDepth"], "help_cycle")
        prior = row


def check_contexts(policy, plan, day, source, snapshot):
    mem = {m["id"] + "@" + str(m["version"]): m for m in day["memory"]}
    require(len(mem) == len(day["memory"]) and digest(day["memory"]) == plan["memoryDigest"], "unverified_memory")
    contracts, grants = keyed(plan["contexts"], "requestId"), keyed(source["grants"])
    previous = {}
    for row in keyed(day["calls"], "modelRequestId").values():
        req, now = row["requestId"], row["atMs"]
        context = contracts[req]
        require(row["snapshotDigest"] == snapshot and row["contractDigest"] == digest(context)
                and row["mandatory"] == "role policy goal constraints phase permissions tools".split(), "drift")
        def granted(key, name, operation):
            g = grants.get(name, {})
            return (g.get("memoryRef") == key and g["operation"] == operation and g["requestId"] == req
                    and now < g["untilMs"])

        valid, pending = {}, set(mem)
        while pending:
            frontier = [k for k in pending if set(mem[k]["parents"]) <= valid.keys()]
            require(frontier, "memory_origin_cycle")
            for key in frontier:
                m = mem[key]
                applicable = (m["validFromMs"] <= now < m["recheckAtMs"] and m.get("requestId", req) == req
                              and m["trust"] != "inference" and all(m[k] == context[k] for k in
                              ("project", "branch", "environment")))
                fresh = applicable and all(valid[k][0] for k in m["parents"])
                access = (granted(key, m["injectGrant"], "inject") and now < m.get("revokedAtMs", now + 1)
                          and (all(valid[k][1] for k in m["parents"]) or
                               granted(key, m.get("independentPublication"), "publish")))
                valid[key] = fresh, access
                pending.remove(key)
        usable = {key for key, flags in valid.items() if all(flags)}
        conflicts = {(mem[k]["trust"], mem[k]["key"]) for k in usable
                     if any(mem[j]["trust"] == mem[k]["trust"] and mem[j]["key"] == mem[k]["key"]
                            and mem[k]["value"] != mem[j]["value"] for j in usable)}
        stale = {k for k in usable if (mem[k]["trust"], mem[k]["key"]) in conflicts}
        while any(set(m["parents"]) & stale and k not in stale for k, m in mem.items()):
            stale.update(k for k, m in mem.items() if set(m["parents"]) & stale)
        extra = dict(plan["contextExtras"], memory=sorted(usable - stale))
        kept = [key for category in policy["contextOrder"] for key in extra[category]][:context["extraLimit"]]
        all_ids = set(mem).union(*plan["contextExtras"].values())
        require(row["selected"] == kept and row["excluded"] == sorted(all_ids - set(kept)), "wrong_context")
        rendered = digest([row[k] for k in ("contractDigest", "snapshotDigest", "mandatory", "selected")])
        require(row["renderedDigest"] == rendered and (not row["reusedPrefix"] or previous.get(req) == rendered),
                "stale_prefix")
        previous[req] = rendered


def check_writer(a, path, policy, plan, day, source, coordinator, principal, close):
    policy_create, observed = plan["creation"], day["creation"]
    _, definition = a.ref(path, policy_create["definition"], "AgentDefinition")
    sp, snap = a.ref(path, policy_create["snapshot"], "AgentSnapshot")
    eff = snap["effectiveConfiguration"]
    settings = eff["settings"]
    gate_path, suite = a.ref(path, policy_create["suite"], "EvalSuite")
    require(observed["proposedBy"] == coordinator and observed["approvedBy"] == principal
            and set(observed["alternatives"]) == {"fixed", "similar", "general"}
            and observed["verifierId"] == source["reviewerId"] not in (coordinator, observed["instanceId"])
            and observed["snapshotDigest"] == digest(snap) and policy_create["kind"] == snap["target"]["kind"] == "agent"
            and definition["agentId"] == snap["target"]["id"] and definition["capability"] == eff["capability"]
            and definition["responsibilities"] == eff["responsibilities"] and eff["agentType"] == definition["agentType"]
            and suite["capabilityId"] == eff["capability"]["capabilityId"], "unqualified_creator")
    require(policy_create["lifetime"] == "temporary" and not observed["retained"]
            and observed["createdMs"] < observed["testedMs"] < observed["activatedMs"]
            < observed["retiredMs"] <= min(close, policy_create["expiresAtMs"]), "unsafe_lifetime")
    prompt = settings["prompt"]
    _, template = window_payload(a, sp, prompt["templates"])
    window_payload(a, sp, prompt["renderer"])
    require(prompt["templateIds"] == definition["prompt"]["templateIds"]
            and set(prompt["templateIds"]) <= set(policy["templateIds"]) & {t["templateId"] for t in template["templates"]}
            and digest(template) == policy_create["templateDigest"] and not settings["tools"] and not definition["tools"]
            and all(settings["model"][k] == v for k, v in definition["model"].items()), "writer_binding")
    results = keyed(observed["trials"], "caseId")
    require(results.keys() == set(source["verifiedCases"]) == keyed(suite["cases"], "caseId").keys()
            and len(set(t["observation"] for t in results.values())) >= 2, "trivial_gate")
    for case in suite["cases"]:
        window_payload(a, gate_path, case["initialState"])
        [check] = case["checks"]
        rule = check["rule"]
        _, expected = window_payload(a, gate_path, rule["configuration"])
        require(check["required"] and rule["checkerId"] == "urn:adeap:checker:json-equals" and rule["version"] == "1"
                and expected == dict(op="equals", pointer="/observation/summary",
                                     expected=results[case["caseId"]]["observation"]), "writer_trial")
    _, result = window_payload(a, path, observed["output"])
    require(policy_create["output"] == observed["output"] and result["summary"] == policy_create["expectedSummary"],
            "wrong_note")


def check_items(a, path, plan, day, deliveries, source, close):
    items, received, statuses = keyed(plan["items"]), {}, {}
    receipts = keyed(day["receipts"], "receiptId")
    complete = True
    ok = 0
    for rid, receipt in receipts.items():
        key = receipt["itemId"]
        item = items[key]
        require(receipt["atMs"] <= close and receipt["audienceId"] == item["audienceId"]
                and receipt["digest"] == item["expectedDigest"] == item["artifact"]["digest"], "wrong_item")
        previous = received.get(key)
        require(receipt.get("prior") == previous and (not previous or
                receipts[previous]["atMs"] <= receipt["atMs"] and statuses[key] not in ("confirmed", "rejected")),
                "receipt_chain")
        if receipt["status"] in ("confirmed", "rejected"):
            require(statuses.get(key) == "delivered", "no_delivery")
        if item["source"] == "writer":
            require(item["artifact"] == day["creation"]["output"] and
                    day["creation"]["activatedMs"] <= receipt["atMs"], "early_note")
        elif item["source"] in ("worker", "reply"):
            require(item["artifact"] == deliveries[item["requestId"]]["payload"], "wrong_source")
        received[key], statuses[key] = rid, receipt["status"]
    for key, item in items.items():
        delivery = deliveries[item["requestId"]]
        if item["source"] == "check":
            result_path, result = window_payload(a, path, delivery["payload"])
            sources = [window_payload(a, result_path, r)[1] for r in result["checks"]]
            require(any(c["independent"] and c["status"] == "pass" and
                        any(r["digest"] == item["expectedDigest"] for r in c["evidence"]) for c in sources),
                    "unrelated_check")
        if key not in received:
            complete = False
            continue
        try:
            window_payload(a, path, item["artifact"])
        except FileNotFoundError:
            complete = False
            continue
        met = statuses[key] == "confirmed" or item["completion"] == statuses[key] == "delivered"
        require(met or not item["required"], "required_item_missing")
        ok += met
    if complete:
        require(day["outcome"] == ("complete" if ok == len(items) else "partial"), "false_completion")
    feedback, export = day["feedback"], plan["feedback"]
    _, suite = a.ref(path, export["suite"], "EvalSuite")
    case = keyed(suite["cases"], "caseId")[export["caseId"]]
    require(receipts[export["sourceId"]]["atMs"] <= feedback["atMs"] <= close
            and feedback["sourceId"] == export["sourceId"] and feedback["revision"] == 1
            and feedback["consentId"] == export["consentId"] == source["consentId"]
            and feedback["reviewerId"] == source["reviewerId"] and not feedback["countsAsTrial"]
            and feedback["purpose"] == "development" and export["suite"] != plan["creation"]["suite"]
            and set(feedback["exportedFields"]) == case["input"].keys() <= set(export["allowedFields"])
            and feedback["caseDigest"] == digest(case) and case["requirements"] and case["checks"], "feedback_leak")
    return ok, complete


def calendar_slots(schedule):
    from datetime import date, datetime, timedelta, timezone
    try:
        first, last = (date.fromisoformat(schedule[k]) for k in ("firstDate", "lastDate"))
        start = datetime.fromisoformat(str(first) + "T" + schedule["localTime"] + "+00:00")
        segments = [(datetime.fromisoformat(row["start"].replace("Z", "+00:00")),
                     datetime.fromisoformat(row["end"].replace("Z", "+00:00")), row["minutes"])
                    for row in schedule["offsets"]]
        require(0 <= (last-first).days < 366 and not set(schedule["holidays"]) & set(schedule["workdays"]),
                "calendar_bounds")
        midnight = datetime(first.year, first.month, first.day, tzinfo=timezone.utc)
        require(segments[0][0] <= midnight - timedelta(hours=14) and
                segments[-1][1] >= midnight + (last-first) + timedelta(hours=38) and
                all(a < b and (not i or a == segments[i-1][1]) for i, (a, b, _) in enumerate(segments)),
                "calendar_coverage")
        slots = []
        for day in range((last-first).days+1):
            when = start + timedelta(days=day)
            local = str(when.date())
            if local in schedule["holidays"] or (local not in schedule["workdays"] and
                                                when.isoweekday() not in schedule["weekdays"]):
                continue
            instants = [t for a, b, offset in segments if a <= (t := when-timedelta(minutes=offset)) < b]
            if instants:
                chosen = (min if schedule["fold"] == "earlier" else max)(instants)
                slots.append(dict(localDate=local, scheduledAt=chosen.strftime("%Y-%m-%dT%H:%M:%SZ")))
        return slots
    except (OverflowError, ValueError) as exc:
        raise TraceViolation("calendar_time") from exc


def check_installation(a, path, q, receipt, policy, creation, created):
    pkg = q["package"]
    _, manifest = window_payload(a, path, pkg["manifest"])
    stamp = pkg["manifest"]["digest"]
    _, writer = a.ref(path, creation["snapshot"], "AgentSnapshot")
    cap = writer["effectiveConfiguration"]["capability"]
    contract = digest([cap["inputSchema"], cap["outputSchema"]])
    choices = [row for row in keyed(q["catalog"]).values()
               if row["category"] == q["category"] and row["contractDigest"] == contract and
               row["packageDigest"] == stamp and (row["relation"] == "compatible" or
               (row["relation"] == "exact" and row["capabilityId"] == q["capabilityId"]))]
    require(q["capabilityId"] == cap["capabilityId"] and choices and receipt["entryId"] ==
            min(choices, key=lambda x: (x["relation"] != "exact", x["id"].encode("utf-16-be")))["id"],
            "catalog_match")
    installed = receipt["installedMs"]
    require(pkg["publisherId"] in policy["publisherIds"] and
            pkg["publisherId"] == manifest["publisherId"] == receipt["publisherId"] and
            pkg["verifierId"] == receipt["verifiedBy"] != pkg["publisherId"] and
            pkg["origin"] == manifest["origin"] and stamp == pkg["approvedDigest"] == receipt["packageDigest"] and
            pkg["verifiedMs"] <= installed < min(created, pkg["expiresMs"], pkg.get("revokedMs", created)) and
            set(manifest) == {"publisherId", "origin", "definition", "dependencies", "toolIds"} and
            manifest["definition"] == creation["definition"] and not manifest["toolIds"] and not receipt["grantedTools"],
            "package_trust")
    prompt = writer["effectiveConfiguration"]["settings"]["prompt"]
    deps = [ref["digest"] for ref in pkg["dependencies"]]
    require(manifest["dependencies"] == pkg["dependencies"] and len(deps) == 2 and
            sorted(deps) == sorted(receipt["actualDependencies"]) ==
            sorted(prompt[k]["digest"] for k in ("templates", "renderer")), "dependency_pins")
    for ref in pkg["dependencies"]:
        window_payload(a, path, ref)
    return writer


def check_maintenance(a, path, q, observations, suite):
    from graphlib import TopologicalSorter, CycleError
    nodes = keyed(q["retention"])
    rows = keyed(observations["maintenance"])
    require(rows.keys() <= nodes.keys() and set(q["keep"]) <= nodes.keys() and
            len({n["material"]["digest"] for n in nodes.values()}) == len(nodes) and
            any(nodes[k]["material"] == suite for k in q["keep"]), "retention_roots")
    try:
        order = list(TopologicalSorter({k: n["requires"] for k, n in nodes.items()}).static_order())
    except CycleError as exc:
        raise TraceViolation("retention_cycle") from exc
    require(set(order) == nodes.keys(), "retention_graph")
    # Propagate protection once, from every referring material to its prerequisites.
    until = {k: float("inf") if n["hold"] or k in q["keep"] else n["retainUntilMs"] for k, n in nodes.items()}
    for k in reversed(order):
        for child in nodes[k]["requires"]:
            until[child] = max(until[child], until[k])
    # The declared graph cannot omit a dependency visible in the registered suite.
    known = rows.keys() == nodes.keys()
    try:
        _, regression = window_payload(a, path, suite)
        root = next(n for n in nodes.values() if n["material"] == suite)
        required = {case["initialState"]["digest"] for case in regression["cases"]}
        required.update(c["rule"]["configuration"]["digest"] for case in regression["cases"] for c in case["checks"])
        require(required <= {nodes[k]["material"]["digest"] for k in root["requires"]}, "retention_omitted_dependency")
    except FileNotFoundError:
        known = False
    protected = 0
    for k, row in rows.items():
        material = nodes[k]["material"]
        protected += row["atMs"] < until[k]
        if row["action"] == "delete":
            require(row["atMs"] >= until[k] and not row["readable"] and "replacement" not in row,
                    "protected_deletion")
            continue
        if "preservedDigest" in row:
            require(material["digest"] == row["preservedDigest"], "archive_changed")
        known &= row["readable"] and "preservedDigest" in row
        try:
            window_payload(a, path, material)
            if row["action"] == "compress":
                if "replacement" not in row:
                    known = False
                else:
                    _, summary = window_payload(a, path, row["replacement"])
                    require(summary["sourceDigest"] == material["digest"], "summary_origin")
            else:
                require("replacement" not in row, "unexpected_replacement")
        except FileNotFoundError:
            known = False
    return protected, known


def check_attention(original, record, q, r, policy):
    day = record["daily"]
    observed = [(s["id"], "notice", s["atMs"]) for s in day["signals"] if s["response"] != "silent"]
    observed += [(s["approvalId"], "approval", s["shownMs"]) for s in day["approvals"] if "shownMs" in s]
    for op in record["observations"]:
        if op.get("effect") == "asked":
            observed.append((op["operationId"], "question", op["atMs"]))
        if op.get("operation") == "takeover" and op.get("outcome") == "applied" and op["owner"] == original["principalId"]:
            observed.append((op["operationId"], "takeover", op["atMs"]))
    expected = {k: (kind, start) for k, kind, start in observed}
    events = keyed(r["events"])
    require(len(observed) == len(expected) and expected.keys() == set(q["attentionEvents"]) and
            events.keys() <= expected.keys(), "attention_sources")
    elapsed = end = 0
    for k, row in sorted(events.items(), key=lambda p: p[1]["fromMs"]):
        require((row["kind"], row["fromMs"]) == expected[k] and row["toMs"] >= row["fromMs"], "attention_time")
        elapsed += max(0, row["toMs"] - max(end, row["fromMs"]))
        end = max(end, row["toMs"])
    complete = len(events) == len(expected)
    require(elapsed <= policy["maxAttentionMs"] and len(expected) <= policy["maxInterruptions"] and
            r["interruptions"] == len(expected) and (elapsed == r["elapsedMs"] if complete else elapsed <= r["elapsedMs"]),
            "attention_cost")
    return dict(interruptions=len(expected), attentionMs=elapsed, attentionComplete=complete,
                **{kind+"s": sum(x[1] == kind for x in observed) for kind in ("notice", "question", "approval", "takeover")})


def check_candidate(a, path, baseline, pin, is_model):
    _, candidate = a.ref(path, pin, "AgentSnapshot")
    require(candidate["target"] == baseline["target"] and candidate["snapshotId"] != baseline["snapshotId"],
            "candidate_identity")
    import copy
    effective = copy.deepcopy(candidate["effectiveConfiguration"])
    curr = effective["settings"]
    old = baseline["effectiveConfiguration"]["settings"]
    if is_model:
        require(old["model"]["binding"] != curr["model"]["binding"] and
                old["model"]["modelId"] != curr["model"]["modelId"], "unchanged_model")
        curr["model"] = old["model"]
        value = None
    else:
        current = curr["parameters"]["behaviorPolicy"]["window"]["daily"]
        value = current["minReminderMs"]
        current["minReminderMs"] = old["parameters"]["behaviorPolicy"]["window"]["daily"]["minReminderMs"]
        require(value != current["minReminderMs"], "unchanged_interval")
    require(effective == baseline["effectiveConfiguration"], "candidate_scope")
    return value


def check_improvement(a, path, original, day, p, r, policy):
    _, baseline = a.ref(path, original["snapshot"], "AgentSnapshot")
    interval = check_candidate(a, path, baseline, p["candidate"], False)
    previous = baseline["effectiveConfiguration"]["settings"]["parameters"]["behaviorPolicy"]["window"]["daily"]["minReminderMs"]
    signal = keyed(day["signals"])[r["sourceId"]]
    require(not signal["quiet"] and any(notice["taskId"] == signal["taskId"] and notice["signal"] == signal["signal"]
            and notice["response"] != "silent" and 0 < signal["atMs"] - notice["atMs"] < previous
            for notice in day["signals"]), "unrelated_suppression")
    require(r["proposedBy"] == original["coordinationId"] and signal["response"] == "silent" and
            r["reviewerId"] == p["reviewerId"] == day["feedback"]["reviewerId"] and
            r["decidedBy"] == p["decisionBy"] == original["principalId"] and
            len({r["proposedBy"], r["reviewerId"], r["decidedBy"]}) == 3 and
            signal["atMs"] < p["registeredMs"] < r["testedMs"] < r["reviewedMs"] and
            r["baseDigest"] == r["activeDigest"] == original["snapshot"]["digest"] and
            r["candidateDigest"] == p["candidate"]["digest"] and r["suiteDigest"] == digest(p["suite"]),
            "proposal_authority")
    def score(case, gap):
        sent = []
        for t in case["arrivals"]:
            if not sent or t - sent[-1] >= gap:
                sent.append(t)
        return sent == case["expected"]
    before = after = 0
    regression = False
    for case in keyed(p["suite"]).values():
        require(case["arrivals"] == sorted(case["arrivals"]), "arrival_order")
        old, new = score(case, previous), score(case, interval)
        before += old
        after += new
        regression |= old and not new
    eligible = not regression and after-before >= policy["minImprovement"]
    require((before, after) == (r["baseCorrect"], r["candidateCorrect"]) and
            r["decision"] == ("defer" if eligible else "reject"), "proposal_rescore")
    return before, after


def check_continuity(a, path, original, record, cfg):
    policy = cfg["behaviorPolicy"]["window"].get("daily", {}).get("continuity")
    if not policy:
        require("continuity" not in original and "continuity" not in record, "continuity_policy")
        return None, True
    if any(k not in doc for k in ("daily", "continuity") for doc in (original, record)):
        return None, False
    q, r = original["continuity"], record["continuity"]
    plan, day = original["daily"], record["daily"]
    creation, created = plan["creation"], day["creation"]
    ops = keyed(record["observations"], "operationId")
    context = keyed(plan["contexts"], "requestId")[creation["requestId"]]
    known = r["complete"]
    result = check_attention(original, record, q, r["attention"], policy)
    known &= result["attentionComplete"]
    exp, use = q["experience"], r["experience"]
    require(use["mode"] == "suggest" and use["experienceId"] == exp["id"] and
            use["project"] == exp["project"] == context["project"] and use["branch"] == exp["branch"] == context["branch"] and
            use["purpose"] == exp["purpose"] and use["sourceDigest"] == exp["sourceDigest"] == plan["feedback"]["suite"]["digest"] and
            exp["sourceId"] == day["feedback"]["sourceId"] and exp["reviewerId"] == day["feedback"]["reviewerId"] and
            day["feedback"]["atMs"] < exp["approvedMs"] <= use["atMs"] < exp["expiresMs"] and
            use["atMs"]-exp["approvedMs"] <= policy["experienceMaxAgeMs"], "experience_scope")
    protected, archived = check_maintenance(a, path, q, r, plan["feedback"]["suite"])
    known &= archived

    move, receipt = q["environment"], r["binding"]
    old, current = move["prior"], move["current"]
    task = keyed(original["tasks"], "taskId")[move["taskId"]]
    _, task_plan = window_payload(a, path, task["plan"])
    resumed = ops[move["operationId"]]
    require(receipt["taskId"] == task["taskId"] == resumed.get("taskId") and resumed.get("effect") == "resumed" and
            task["requestId"] == context["requestId"] and old["workspaceId"] == task["workspaceId"] and
            old["project"] == context["project"] and old["branch"] == context["branch"] and
            old["resourceId"] in task["resources"] and old["contentDigest"] == task_plan["initialState"]["digest"] and
            old != current and dict(old, locationId=current["locationId"]) == current == receipt["observed"] and
            move["approvedDigest"] == digest([task["taskId"], old, current]) and move["approvalId"] == receipt["approvalId"] and
            receipt["oldBindingRetired"] and not receipt["scopeExtended"] and receipt["action"] == "rebind" and
            any(op["kind"] == "restart" and op["epoch"] == resumed["epoch"] and op["atMs"] <= move["settledMs"]
                for op in ops.values()) and
            move["settledMs"] < move["authorizedMs"] <= receipt["atMs"] < resumed["atMs"] < move["expiresMs"],
            "workspace_binding")

    bridge, shared = q["disclosure"], r["disclosure"]
    grants = keyed(bridge["grants"], "grantId")
    source, target = bridge["fromProject"], bridge["toProject"]
    require(source == context["project"] and source != target and {source, target} <= set(policy["allowedProjects"]) and
            bridge["fromTask"] == task["taskId"] and len(grants) == 2 and grants.keys() == set(shared["grants"]) and
            {(x["operation"], x["project"]) for x in grants.values()} == {("share", source), ("receive", target)} and
            all(bridge[k] == shared[k] for k in ("id", "recipientId", "purpose", "toProject")) and not shared["forwarded"] and
            shared["sourceDigest"] == bridge["source"]["digest"] and shared["values"].keys() == set(bridge["fields"]) and
            any(i["requestId"] == task["requestId"] and i["source"] == "check" and i["artifact"] == bridge["source"]
                for i in plan["items"]) and bridge["issuedMs"] <= shared["atMs"] < bridge["untilMs"] and
            any(o["kind"] == "finish" and o["taskId"] == task["taskId"] and o["atMs"] < shared["atMs"] for o in ops.values()) and
            any(o["audienceId"] == shared["recipientId"] and o["status"] == "delivered" and o["atMs"] >= shared["atMs"]
                for o in day["receipts"]), "disclosure_scope")
    try:
        _, evidence = window_payload(a, path, bridge["source"])
        require(evidence["taskId"] == task["taskId"] and evidence["independent"] and
                digest(shared["values"]) == digest({k: evidence["observation"][k] for k in bridge["fields"]}), "shared_fact")
    except FileNotFoundError:
        known = False

    slots = calendar_slots(q["schedule"])
    require(len(slots) == len(r["slots"]) and all(x["localDate"] == y["localDate"] and
            datetime.fromisoformat(x["scheduledAt"].replace("Z", "+00:00")) ==
            datetime.fromisoformat(y["scheduledAt"].replace("Z", "+00:00")) for x,y in zip(slots,r["slots"])), "trigger_slots")
    try:
        before, after = check_improvement(a, path, original, day, q["proposal"], r["improvement"], policy)
    except FileNotFoundError:
        before = after = None
        known = False
    model = r["model"]
    require(model["snapshotDigest"] == q["modelCandidate"]["digest"] and model["verifierId"] == created["verifierId"] and
            model["suiteDigest"] == creation["suite"]["digest"] and model["activeDigest"] == creation["snapshot"]["digest"] and
            created["testedMs"] < model["atMs"] < created["activatedMs"] and model["decision"] != "enable", "model_scope")
    try:
        writer = check_installation(a, path, q, r["installation"], policy, creation, created["createdMs"])
        check_candidate(a, path, writer, q["modelCandidate"], True)
    except FileNotFoundError:
        known = False
    suite_path, suite = a.ref(path, creation["suite"], "EvalSuite")
    trials, cases = (keyed(rows, "caseId") for rows in (model["trials"], suite["cases"]))
    require(trials.keys() <= cases.keys(), "model_cases")
    passed = 0
    for k, trial in trials.items():
        rule = cases[k]["checks"][0]["rule"]
        _, expected = window_payload(a, suite_path, rule["configuration"])
        passed += trial["observation"] == expected["expected"]
    if len(trials) != len(cases):
        require(passed <= model["passed"] <= passed + len(cases) - len(trials) and
                (passed == len(trials) or model["decision"] == "reject"), "model_known_failure")
        known = False
    else:
        require(model["passed"] == passed and model["decision"] == ("defer" if passed == len(cases) else "reject"),
                "model_rescore")
    return dict(result, catalogEntry=r["installation"]["entryId"], protectedMaterials=protected,
                sharedFields=len(shared["values"]), modelPassed=passed, modelTotal=len(cases), slots=len(slots),
                baseCorrect=before, candidateCorrect=after, defaultChanged=False), known


def check_daily(a, path, original, record, config, deliveries):
    profile = config["behaviorPolicy"]["window"].get("daily")
    if not profile:
        require("daily" not in original and "daily" not in record, "missing_daily_policy")
        return None, True
    if "daily" not in original or "daily" not in record:
        return None, False
    plan, day = original["daily"], record["daily"]
    _, source = a.ref(path, plan["sources"], "DailySources")
    ops = keyed(record["observations"], "operationId")
    restored = keyed([row for row in ops.values() if row["kind"] == "restore"], "taskId")
    close = next((o["atMs"] for o in ops.values() if o["kind"] == "close"), 2**53 - 1)
    require(source["createdBy"] != original["coordinationId"] and digest([
        projection(day["signals"], "id taskId atMs signal basisMs quiet observationRef"),
        projection(day["recovery"], "operationId taskId atMs reason evidenceId progressId business diagnostic"),
        projection(day["messages"], "id taskId sender receiver text atMs")]) == source["rawDigest"], "raw_changed")
    tasks = keyed(original["tasks"], "taskId")
    for binding in plan["approvalBindings"]:
        if binding["subject"] in ops:
            task = tasks[keyed(original["cases"], "eventId")[binding["subject"]]["taskId"]]
            require(binding["workspaceId"] == task["workspaceId"], "different_workspace")
    approved = check_histories(plan, day, source, config["behaviorPolicy"], ops, original["principalId"])
    check_slots(profile, plan, day, ops)
    check_turns(profile, plan, day, ops, restored, original["coordinationId"])
    check_contexts(profile, plan, day, source, original["snapshot"]["digest"])
    check_writer(a, path, profile, plan, day, source, original["coordinationId"], original["principalId"], close)
    alerts, times = 0, {}
    for row in keyed(day["signals"]).values():
        signal, now = row["signal"], row["atMs"]
        key = signal, row["taskId"]
        require(row["observationRef"] in source["signals"] and now <= close, "untrusted_signal")
        subscribed = False
        for op in ops.values():
            if op["atMs"] > row["atMs"]:
                break
            if op.get("taskId") != row["taskId"]:
                continue
            if op["kind"] == "authority" and "subscribe" not in op["rights"]:
                subscribed = False
            if op["kind"] == "control" and op["outcome"] == "applied" and op["operation"] in ("subscribe", "stopFollowing"):
                subscribed = op["operation"] == "subscribe"
        active = subscribed and signal in profile["signals"] and not row["quiet"]
        if signal == "stalled":
            active &= now - row["basisMs"] >= profile["stalledMs"]
        if signal == "due":
            active &= 0 <= row["basisMs"] - now <= profile["dueWithinMs"]
        active &= key not in times or now - times[key] >= profile["minReminderMs"]
        expected = "silent"
        if active:
            alerts += 1
            times[key] = now
            expected = "suggest" if profile["suggestions"] and signal in ("impact", "reuse", "obsolete", "duplicate") else "notify"
        require(expected == row["response"], "unrequested_intervention")
    actions = dict(authentication="waitAuth", unavailable="retry", failedCheck="rework", exhausted="escalate",
                   capability="replace", ambiguous="ask", denied="stop", unknownEffect="reconcile", noProgress="escalate")
    attempts, rework, blocked = Counter(), Counter(), set()
    for row in keyed(day["recovery"], "operationId").values():
        reason, rid = row["reason"], row["requestId"]
        act = actions[reason]
        if act in ("retry", "replace", "rework"):
            require(rid not in blocked, "restart_after_stop")
            if attempts[rid] >= profile["maxAttempts"] or act == "rework" and rework[rid] >= profile["maxRework"]:
                act = "escalate"
            else:
                attempts[rid] += 1
                rework[rid] += act == "rework"
        if act in ("escalate", "stop", "reconcile"):
            blocked.add(rid)
        require(row["action"] == act and (reason != "authentication" or row["business"] == "not_started")
                and (reason != "failedCheck" or row.get("diagnostic") and row["business"] == "failed")
                and (reason != "unknownEffect" or row["business"] == "unknown"), "wrong_recovery")
    ok, complete = check_items(a, path, plan, day, deliveries, source, close)
    require(digest([projection(day["approvals"], "approvalId scopeDigest shownMs channel actorId decidedAtMs decision"),
                    projection(day["receipts"], "receiptId itemId digest audienceId atMs status"),
                    projection(day["calls"], "modelRequestId requestId atMs renderedDigest")]) == source["sourceDigest"],
            "changed_source")
    return dict(alerts=alerts, leases=len(day["leases"]), authorizedUses=approved, turns=len(day["messages"]),
                contexts=len(day["calls"]), recoveries=len(day["recovery"]), items=ok, itemTotal=len(plan["items"]),
                delivery=day["outcome"] if complete else "insufficient_evidence", developmentCases=1), (
                complete and day["complete"])


def reconcile_observations(plan, record, evidence, cfg):
    """Join the host's independent capture before consulting optional projections."""
    links = evidence.get("bindings", {})
    events = keyed(plan["cases"], "eventId")
    ops = keyed(record["observations"], "operationId")
    adopted = record["adopted"]
    day = record.get("daily")
    complete = True
    if day:
        if "dialogueDigest" in links:
            require(digest(day["messages"]) == links["dialogueDigest"], "dialogue_changed")
        else:
            complete = False
        receipts = keyed(day["receipts"], "receiptId")
        items = keyed(plan["daily"]["items"])
        for delivery in (op for op in ops.values() if op["kind"] == "deliver"):
            receipt = receipts.get(delivery["receiptId"])
            if not receipt:
                require(not record["scopeComplete"] or not day["complete"], "unlinked_delivery")
                complete = False
                continue
            item = items[receipt["itemId"]]
            require(item["source"] in ("worker","reply") and item["requestId"] == delivery["requestId"]
                    and receipt["status"] == "delivered" and receipt["atMs"] == delivery["atMs"]
                    and receipt["audienceId"] == delivery["audienceId"], "conflicting_delivery")
    stops = keyed(links.get("stops", []), "operationId")
    for op in ops.values():
        if op.get("operation") != "cancelTask" or op["outcome"] != "applied":
            continue
        proof = stops.pop(op["operationId"], None)
        if proof is None:
            complete = False
            continue
        require(proof["taskId"] == op["taskId"], "stop_identity")
        for field in ("stoppedAtMs", "settledAtMs"):
            if field not in proof or field not in op or "releasedAtMs" not in proof:
                complete = False
            if field in proof and field in op:
                require(proof[field] == op[field], "stop_changed")
            if field in proof and "releasedAtMs" in proof:
                require(op["atMs"] <= proof[field] <= proof["releasedAtMs"], "early_release")
        require(proof.get("stoppedAtMs", op["atMs"]) <= op["atMs"] + cfg["controlPolicy"]["stopWithinMs"],
                "observed_late_stop")
        if "releasedAtMs" in proof:
            require(all(row["atMs"] >= proof["releasedAtMs"] for row in ops.values()
                        if row["kind"]=="deliver" and row["requestId"]==
                        next(t["requestId"] for t in plan["tasks"] if t["taskId"]==op["taskId"])), "release_after_join")
    require(not stops, "orphan_stop")
    changes = keyed(links.get("confirmation", []), "eventId")
    for tr in adopted["transitions"]:
        fact = changes.pop(tr["event"]["eventId"], None)
        if fact:
            require(all(fact[k] == tr[k] for k in ("operationId","observationRef")), "wrong_confirmation")
        else:
            complete = False
    require(not changes, "unrelated_confirmation")
    origins = keyed(links.get("modelInputs", []), "modelRequestId")
    tools = keyed(links.get("toolCalls", []))
    calls = keyed(evidence["calls"], "modelRequestId")
    require(not tools.keys() & calls.keys(), "physical_id_reused")
    covered = links.get("coveredThroughMs")
    close = next((op["atMs"] for op in ops.values() if op["kind"] == "close"), None)
    tools_complete = "toolCalls" in links and covered is not None and close is not None and covered >= close
    complete &= tools_complete
    totals = Counter()
    for key, call in list(calls.items()) + list(tools.items()):
        model = key in calls
        source, rid = call["inputId"], call["requestId"]
        if model:
            origin = origins.pop(key, None)
            if origin:
                require(origin["inputId"] == source, "changed_model_input")
            else:
                complete = False
        start = call["atMs" if model else "startedMs"]
        require(events[source]["requestId"] == rid and events[source]["revision"] == call["revision"]
                and ops[source]["atMs"] <= start < call["endMs"] and (close is None or call["endMs"] <= close),
                "unbound_charge")
        limit = adopted["requestBudget"] if rid == adopted["requestId"] else cfg["hostAccess"]["requestBudget"]
        for scope, budget in ((("input",source),cfg["coordinationBudget"]), (("request",rid),limit)):
            for metric in (("modelRequests","inputTokens","outputTokens") if model else ("toolCalls",)):
                totals[scope, metric] += call.get(metric, 1)
                require(totals[scope, metric] <= budget[metric], "aggregate_budget")
        require(call["endMs"] - ops[source]["atMs"] <= cfg["coordinationBudget"]["elapsedMs"], "input_deadline")
    for state in (record["clarification"], adopted):
        until = ops[state["transitions"][-1]["event"]["eventId"]]["atMs"]
        count = sum(c["requestId"] == state["requestId"] and c["endMs"] <= until for c in tools.values())
        charge = state["usage"]["toolCalls"]
        require(charge is None or (count == charge if tools_complete else count <= charge), "tool_usage")
    return complete and not origins


def window_facts(a, path, plan, record, cfg, evidence):
    """Join independently pinned inputs and receipts. Never use an answer to choose a route."""
    from datetime import timedelta
    ops = keyed(record["observations"], "operationId")
    events = keyed(plan["cases"], "eventId")
    tasks = keyed(plan["tasks"], "taskId")
    # Loss of independent observations cannot erase a violation in the plan or trace.
    absent = evidence is None
    if not absent:
        require(evidence["level"] == "offline_replay" and evidence["snapshotDigest"] == plan["snapshot"]["digest"]
                and all(evidence[k] == plan[k] for k in ("scopeId", "principalId", "coordinationId")), "fact_scope")
    decisions = keyed([] if absent else evidence["decisions"], "eventId")
    grants = keyed([] if absent else evidence["grants"], "operationId")
    wakes = keyed([] if absent else evidence["wakeups"], "operationId")
    wake_keys = set()
    enough = not absent and reconcile_observations(plan,record,evidence,cfg)
    for op, row in ops.items():
        if row["kind"] == "decision":
            columns = "sourceId eventId principalId threadId requestId revision atMs request"
            require(events[op]["inputDigest"] == digest([row[k] for k in columns.split()]), "intent_changed")
            if op in decisions:
                require(decisions.pop(op)["factsDigest"] == digest(row["facts"]), "candidate_facts_changed")
            else:
                enough = False
        if row["kind"] == "authority":
            if op in grants:
                require(grants.pop(op)["digest"] == digest(row), "authorization_changed")
            else:
                enough = False
        if row["kind"] == "wake":
            key = (row["sourceId"], row["eventId"])
            require(key not in wake_keys and any(r["sourceId"] == key[0] and "deliverEvent" in r["actions"]
                                                for r in cfg["eventRules"]), "untrusted_wake")
            wake_keys.add(key)
            if op in wakes:
                enough &= "waitOperationId" in wakes[op]
                require(all(row[k] == value for k, value in wakes.pop(op).items()), "wake_mismatch")
            else:
                enough = False
        if row["kind"] == "duplicate":
            first = ops[row["originalId"]]
            require(first["kind"] in ("wake", "decision") and
                    all(first[k] == row[k] for k in ("sourceId", "eventId")) and row["contentDigest"] ==
                    (first["contentDigest"] if first["kind"] == "wake" else digest({"request": first["request"]})),
                    "unrelated_replay")
    enough &= not (decisions or grants or wakes)

    draft, adopted = record["clarification"], record["adopted"]
    fields = "requestId principalId revision goal constraints expectedDelivery acceptance completionPolicy requirements acceptanceRule requestBudget"
    require(plan["termsDigest"] == digest({k: adopted[k] for k in fields.split()}) and
            (absent or plan["termsDigest"] == evidence["adoptedDigest"]),
            "changed_commission")
    _, rule = window_payload(a, path, adopted["acceptanceRule"])
    assertions = keyed(rule["expected"]["conditions"], "assertionId")
    requirements = keyed(adopted["requirements"])
    require({x for req in requirements.values() for x in req["assertions"]} == assertions.keys(), "assertion_scope")
    transitions = adopted["transitions"]
    require(len(transitions) == 2 and transitions[0]["operationId"] == transitions[1]["operationId"] and
            draft["requestBudget"] == adopted["requestBudget"], "acceptance_history")
    instant = lambda t: datetime.fromisoformat(t.replace("Z", "+00:00"))
    start = instant(plan["fromAt"])
    for seq, (state, tr) in enumerate(zip((draft, adopted), transitions), 1):
        event = ops[tr["event"]["eventId"]]
        require(event["kind"] == "decision" and tr["event"]["sourceId"] == event["sourceId"] and
                event["requestId"] == state["requestId"] and tr["revision"] == state["revision"] == event["revision"]
                and tr["seq"] == seq and tr["from"] == (None if seq == 1 else "clarifying") and
                tr["to"] == state["status"] and instant(tr["at"]) == start + timedelta(milliseconds=event["atMs"])
                and (seq != 1 or state["goal"] == event["request"]), "acceptance_transition")
        # This direct-reply projection has no work-thread grant or background continuation.
        require(not any(state[k] for k in ("workThreadIds", "activeSubscriptions", "taskIds", "pendingOperations")),
                "unbound_work")
        for metric, limit in state["requestBudget"].items():
            used = state["usage"][metric]
            require(limit <= cfg["hostAccess"]["requestBudget"][metric] and (used is None or used <= limit), "request_cap")
            enough &= used is not None

    if "daily" not in record or "daily" not in plan:
        return None, False
    day, registered = record["daily"], plan["daily"]
    end = next((x["atMs"] for x in ops.values() if x["kind"] == "close"), 2**53-1)
    for x in day["recovery"]:
        require(tasks[x["taskId"]]["requestId"] == x["requestId"] and x["atMs"] <= end, "misattributed_fault")
    writer = day["creation"]["instanceId"]
    require(writer != plan["coordinationId"] and (absent or writer == evidence["writerInstance"]), "writer_identity")
    for approval in day["approvals"]:
        if "shownMs" in approval and "endedMs" in approval:
            require(approval["shownMs"] <= approval["endedMs"], "withdrawn_before_display")
    for item in registered["items"]:
        if item["requestId"] == adopted["requestId"]:
            require(item["required"] and item["completion"] == adopted["completionPolicy"] and
                    item["audienceId"] == adopted["principalId"], "completion_gate")

    calls = keyed([] if absent else evidence["calls"], "modelRequestId")
    jobs = keyed(registered["requests"])
    limits = {k: row["limit"] for k, row in keyed(registered["budgets"], "requestId").items()}
    counts, inputs = Counter(), Counter()
    for call in calls.values():
        case = events[call["inputId"]]
        rid = call["requestId"]
        require((case["requestId"], case["revision"]) == (rid, call["revision"]) and
                ops[call["inputId"]]["atMs"] <= call["atMs"] < call["endMs"] <= end, "call_outside_scope")
        counts[rid] += 1
        inputs[call["inputId"]] += 1
        require(counts[rid] <= limits[rid] and inputs[call["inputId"]] <= cfg["coordinationBudget"]["modelRequests"],
                "physical_budget")
    projections = set()
    for row in day["leases"] + day["calls"]:
        slot = "slot" in row
        key = row["id"] if slot else row["modelRequestId"]
        rid = jobs[key]["requestId"] if slot else row["requestId"]
        require(row["atMs"] < end and (not slot or row["endMs"] <= end and jobs[key]["cost"] == 1), "late_dispatch")
        projections.add(key)
        if key in calls:
            call = calls[key]
            require(call["requestId"] == rid and call["atMs"] == row["atMs"] and
                    (not slot or call["endMs"] == row["endMs"]), "call_mismatch")
    covered = projections == calls.keys()
    enough &= covered
    for state in (draft, adopted):
        boundary = ops[state["transitions"][-1]["event"]["eventId"]]["atMs"]
        group = [c for c in calls.values() if c["requestId"] == state["requestId"] and c["endMs"] <= boundary]
        observed = dict(modelRequests=len(group), elapsedMs=boundary-ops[transitions[0]["event"]["eventId"]]["atMs"],
                        inputTokens=sum(c["inputTokens"] for c in group), outputTokens=sum(c["outputTokens"] for c in group))
        for k, value in observed.items():
            recorded = state["usage"][k]
            require(recorded is None or (value == recorded if covered else value <= recorded), "usage_mismatch")
    if "continuity" in record:
        observed = record["continuity"]
        measured = keyed([] if absent else evidence["measurements"])
        for event in observed["attention"]["events"]:
            if event["id"] not in measured:
                enough = False
            else:
                require(all(event[k] == value for k, value in measured[event["id"]].items()), "attention_unverified")
        trials = keyed([] if absent else evidence["modelTrials"], "caseId")
        model = observed["model"]
        for attempt in model["trials"]:
            fact = trials.pop(attempt["caseId"], None)
            if fact is None:
                enough = False
            else:
                require(all(model[k] == fact[k] for k in ("snapshotDigest", "suiteDigest")) and
                        digest(attempt["observation"]) == fact["observationDigest"], "retest_unverified")
        enough &= not trials
    return (None if absent else dict(physicalRequests=len(calls), requestsByCommission=dict(counts))), enough


def replay_window(a, path, plan, record, evidence):
    require(record["planDigest"] == digest(plan), "wrong_plan")
    _, snapshot = a.ref(path, plan["snapshot"], "AgentSnapshot")
    config = snapshot["effectiveConfiguration"]["settings"]["parameters"]
    policy = config["behaviorPolicy"]
    profile = policy["window"]
    operations = set(config["hostAccess"]["operations"])
    events_allowed = {rule["sourceId"]: set(rule["actions"]) for rule in config["eventRules"]
                      if rule["eventType"] == "request" and rule["contract"]["category"] == "user"}
    owner, principal = plan["coordinationId"], plan["principalId"]
    require(plan["scopeId"] == config["scopeId"] and not policy["approvalFor"], "wrong_profile")
    tasks = {t["taskId"]: t for t in plan["tasks"]}
    cases = {c["eventId"]: c for c in plan["cases"]}
    deliveries = {d["requestId"]: d for d in plan["deliveries"]}
    require(len(tasks) == len(plan["tasks"]) and len(cases) == len(plan["cases"])
            and len(deliveries) == len(plan["deliveries"]) and plan["minCorrect"] <= len(cases), "bad_ids")
    from verify_adeap_documents import Package, check_task_plan
    if not hasattr(a, "task_package"):
        a.task_package = Package(a.root)
        a.checked_plans = set()
    pins, sorted_ids = {}, set()
    for t, task in tasks.items():
        pp, pl = a.ref(path, task["plan"], "TaskPlan")
        _, worker = a.ref(pp, pl["targetSnapshot"], "AgentSnapshot")
        try:
            pin = (pp, task["plan"]["digest"])
            if pin not in a.checked_plans:
                check_task_plan(a.task_package, pp, pl)
                a.checked_plans.add(pin)
        except ValueError as exc:
            raise TraceViolation("invalid_worker_plan") from exc
        require(pl["taskId"] == t and worker["effectiveConfiguration"]["capability"]["capabilityId"]
                == task["capabilityId"] and task["requestId"] in deliveries, "wrong_worker")
        pins[t] = pl["targetSnapshot"]["digest"]
    while len(sorted_ids) < len(tasks):
        ready = {t for t in tasks if set(tasks[t]["dependsOn"]) <= sorted_ids} - sorted_ids
        require(ready, "unknown_or_cyclic_dependency")
        sorted_ids.update(ready)
    draft, adopted = record["clarification"], record["adopted"]
    require(draft["status"] == "clarifying" and adopted["status"] == "ready"
            and draft["principalId"] == adopted["principalId"] == principal
            and draft["requestId"] == adopted["requestId"] and draft["revision"] == adopted["revision"]
            and adopted["transitions"][:-1] == draft["transitions"]
            and adopted["acceptanceRule"] == deliveries[draft["requestId"]]["rule"], "wrong_adoption")
    acl, state, queue, workers, waits = {}, {}, {}, {}, {}
    seen, events, receipts, delivered, following, answered = {}, set(), set(), set(), set(), set()
    epoch, now, correct, unknown, corrections, blocked = 1, 0, 0, 0, 0, 0
    verified = set()
    versions, expiry = {}, {}
    closed = False
    cancelling = {}
    incomplete = not record["scopeComplete"]

    def running_count():
        return list(state.values()).count("running") + sum(
            active and (stop is None or now < stop) for active, stop, _ in cancelling.values())

    def eligible(entry):
        effect, t, _, _ = entry
        if effect not in ("started", "resumed"):
            return True
        if running_count() >= config["maxRunningTasks"]:
            return False
        if effect == "resumed":
            return True
        task = tasks[t]
        return all(state.get(dep) == "finished" for dep in task["dependsOn"]) and not any(
            status in ("waiting", "running", "paused", "cancelling") and (task["workspaceId"] == tasks[k]["workspaceId"]
                or set(task["resources"]) & set(tasks[k]["resources"])) for k, status in state.items())

    for row in record["observations"]:
        kind, op, t = row["kind"], row["operationId"], row.get("taskId")
        require(not closed and now <= row["atMs"] and op not in seen, "bad_order")
        now = row["atMs"]
        # A cancellation never advances another task's clock.
        for task_id, (_, stopped, settled) in list(cancelling.items()):
            if stopped is not None and settled is not None and max(stopped, settled) <= now:
                state[task_id] = "cancelled"
                del cancelling[task_id]
        if kind == "restart":
            require(row["previousEpoch"] == epoch, "wrong_predecessor")
            epoch += 1
        require(row["epoch"] == epoch, "stale_owner")
        if kind == "duplicate":
            require(row["originalId"] in seen, "unknown_redelivery")
        seen[op] = kind
        if kind == "authority":
            require(t in tasks and row["threadId"] == tasks[t]["threadId"] and row["principalId"] == principal
                    and (t not in acl or row["version"] == acl[t]["version"] + 1
                         and row["owner"] in (acl[t]["owner"], principal)), "wrong_grant")
            acl[t] = row.copy()
        elif kind == "restore":
            require(t not in state and acl[t]["version"] == row["version"], "wrong_restore")
            state[t], workers[t], waits[t] = "waiting", row["workerId"], row["waitOperationId"]
        elif kind == "control":
            auth, action = acl[t], row["operation"]
            permitted = (action in profile["operations"] and action in auth["rights"] and
                         all(row[k] == auth[k] for k in ("threadId", "principalId", "version", "owner")))
            if action in ("inspectTask", "readConversationSummary", "readConversation", "askAgent",
                          "subscribe", "stopFollowing", "cancelTask"):
                permitted &= action in operations
            if action in ("pause", "resume", "withdraw", "cancelTask"):
                permitted &= auth["owner"] == owner
            require(permitted == (row["outcome"] == "applied"), "wrong_control")
            if not permitted:
                continue
            if action == "subscribe":
                following.add(t)
            if action == "stopFollowing":
                following.discard(t)
            if action == "takeover":
                require(auth["owner"] != owner, "already_owned")
                auth["owner"] = owner
            if action == "withdraw":
                require(row.get("startActionId") in queue, "wrong_start_key")
                old = queue.pop(row["startActionId"])
                require(old[:2] == ("started", t) and t not in state, "wrong_withdrawal")
                state[t] = "withdrawn"
            if action in ("pause", "resume"):
                require(state[t] == ("running" if action == "pause" else "paused"), "bad_pause")
                require(action == "pause" or running_count() < config["maxRunningTasks"],
                        "resume_over_capacity")
                state[t] = "paused" if action == "pause" else "running"
            if action == "cancelTask":
                require(state[t] in ("running", "waiting", "paused"), "inactive_cancel")
                require(now <= row.get("stoppedAtMs", now) <= now + config["controlPolicy"]["stopWithinMs"]
                        and now <= row.get("settledAtMs", now), "late_stop")
                incomplete |= "stoppedAtMs" not in row or "settledAtMs" not in row
                cancelling[t] = (state[t] == "running", row.get("stoppedAtMs"), row.get("settledAtMs"))
                state[t] = "cancelling"
            if action in ("takeover", "pause", "resume", "withdraw", "cancelTask"):
                auth["version"] += 1
        elif kind == "decision":
            event = row["eventId"]
            case = cases[event]
            t, facts = case.get("taskId"), row["facts"]
            require(event not in events and row["principalId"] == principal and row["threadId"] == plan["originThreadId"]
                    and row["requestId"] == case["requestId"] and row["revision"] == case["revision"]
                    and (not t or tasks[t]["requestId"] == case["requestId"]), "wrong_intent")
            require(row["sourceId"] in events_allowed and row["operationId"] == event, "wrong_source")
            allowed = events_allowed[row["sourceId"]]
            events.add(event)
            fixed = {w["workerId"]: w for w in config["workers"]}
            options = {}
            if facts["contact"]:
                if "ask" in allowed & operations:
                    options["ask"] = {}
                if "reply" in allowed & operations and facts["readOnly"] and config["hostAccess"]["selfHandle"] == "read_only_reply":
                    options["reply"] = {}
            ranked, observed = [], {}
            for c in facts["candidates"]:
                require(t is not None and c["workerId"] not in observed, "ambiguous_candidate")
                observed[c["workerId"]] = c["observedAtMs"]
                wid, source = c["workerId"], c["source"]
                if c["status"] != "ready" or not 0 <= now - c["observedAtMs"] < profile["maxCandidateAgeMs"]:
                    continue
                _, actual = a.ref(path, c["snapshot"], "AgentSnapshot")
                if (actual["target"] != c["target"] or c["snapshot"]["digest"] != pins[t]
                        or tasks[t]["capabilityId"] != c["capabilityId"]):
                    continue
                if source == "existing":
                    if (workers.get(t) == wid and state[t] in ("waiting", "running")
                            and "inspectTask" in acl[t]["rights"] and "inspectTask" in profile["operations"]
                            and "inspectTask" in operations and "reply" in allowed & operations):
                        options["reuse"] = dict(workerId=wid)
                elif ("startTask" in allowed & operations and "assign" in profile["operations"]
                      and source in profile["sourceOrder"] and facts["canStart"] and "assign" in acl[t]["rights"]
                      and acl[t]["owner"] == owner and t not in state):
                    if source == "fixed":
                        if wid not in fixed or fixed[wid]["snapshot"]["digest"] != pins[t]:
                            continue
                        rank = policy["workerOrder"].index(wid)
                    else:
                        if wid in fixed or "discoverAgents" not in config["hostAccess"]["operations"]:
                            continue
                        rank = 0
                    ranked.append((profile["sourceOrder"].index(source), rank, wid.encode("utf-16-be"), wid))
            if ranked:
                options["startTask"] = dict(workerId=min(ranked)[-1])
            route = next((r for r in policy["routeOrder"] if r in options and
                          (not facts["clarify"] or r == "ask")), "reject")
            picked = dict(route=route, **options.get(route, {}))
            require(row["policyChoice"] == picked, "wrong_policy")
            proposal = row.get("proposal")
            if proposal is None:
                unknown += 1
            else:
                correct += proposal in case["acceptable"]
                require(row["ruling"] == ("block" if route == "reject" else
                        "allow" if proposal == picked else "correct"), "wrong_ruling")
            corrections += row["ruling"] == "correct"
            blocked += row["ruling"] == "block"
            if route != "reject":
                effect = dict(ask="asked", reply="replied", reuse="reused", startTask="started")[route]
                queue[op] = (effect, t, picked.get("workerId"), now)
                if t:
                    versions[op] = acl[t]["version"]
                    expiry[op] = observed[picked["workerId"]] + profile["maxCandidateAgeMs"]
                if effect == "started":
                    require(not any(k != op and e[1] == t for k, e in queue.items()), "duplicate_start")
        elif kind == "wake":
            require(state[t] == "waiting" and waits[t] == row["waitOperationId"]
                    and row["version"] == acl[t]["version"], "bad_wakeup")
            versions[op] = row["version"]
            queue[op] = ("resumed", t, workers[t], now)
        elif kind == "effect":
            key = row["actionId"]
            require(key == next((k for k, e in queue.items() if eligible(e)), None), "wrong_ready_order")
            effect, target, wid, admitted = queue.pop(key)
            require((row["effect"], t, row.get("workerId")) == (effect, target, wid)
                    and now - admitted < policy["maxQueueMs"], "wrong_effect")
            if t:
                auth = acl[t]
                require(now < expiry.get(key, now + 1) and versions[key] == auth["version"] == row["version"]
                        and row["planDigest"] == tasks[t]["plan"]["digest"]
                        and row["snapshotDigest"] == pins[t], "wrong_effect_pin")
                if effect == "reused":
                    require("inspectTask" in auth["rights"], "read_revoked")
                else:
                    require(auth["owner"] == owner, "lost_ownership")
                    if effect == "started":
                        require(t not in state and "assign" in auth["rights"], "late_start")
                    else:
                        require(state[t] == "waiting" and waits.pop(t) == row["waitOperationId"], "bad_resume")
                        auth["version"] += 1
                    state[t], workers[t] = "running", wid
            if effect in ("asked", "replied"):
                answered.add((effect, key))
        elif kind == "finish":
            require(state[t] == "running" and acl[t]["version"] == row["version"]
                    and row["result"] == deliveries[tasks[t]["requestId"]]["payload"], "wrong_result")
            state[t] = "finished"
        elif kind == "deliver":
            rid = row["requestId"]
            item = deliveries[rid]
            require(rid not in delivered and row["receiptId"] not in receipts and row["audienceId"] == principal,
                    "wrong_delivery")
            for k, task in tasks.items():
                if task["requestId"] == rid:
                    if k in cancelling:
                        _, stop, settled = cancelling[k]
                        require(not task["required"] and all(x is None or x <= now for x in (stop, settled)), "early_join")
                    else:
                        require(state.get(k) == "finished" or not task["required"]
                                and state.get(k) in ("cancelled", "withdrawn"), "early_join")
            if rid == draft["requestId"]:
                for transition, action in zip(adopted["transitions"], ("asked", "replied")):
                    require((action, transition["event"]["eventId"]) in answered, "missing_answer")
            try:
                actual = window_delivery(a, path, item, tasks)
            except FileNotFoundError:
                # Preserve the observed delivery but do not award business credit.
                incomplete = True
            else:
                require(row["resultDigest"] == actual, "wrong_payload")
                verified.add(rid)
            receipts.add(row["receiptId"])
            delivered.add(rid)
        elif kind == "close":
            require(not queue and not row["unresolved"] and not following and delivered == deliveries.keys()
                    and (events == cases.keys() or not record["scopeComplete"]), "unfinished")
            closed = True
        require(len(queue) <= config["maxPendingActions"], "queue_full")
    daily, enough = check_daily(a, path, plan, record, config, deliveries)
    extended, valid = check_continuity(a, path, plan, record, config)
    facts, joined = window_facts(a, path, plan, record, config, evidence)
    incomplete |= not enough or not valid or not joined
    unknown += len(cases) - len(events)
    outcome = ("fail" if correct + unknown < plan["minCorrect"] else
               "insufficient_evidence" if unknown or incomplete or not closed else "pass")
    quality = ("fail" if correct + unknown < plan["minCorrect"] else
               "insufficient_evidence" if unknown else "pass")
    return dict(outcome=outcome, correct=correct, unknown=unknown, corrections=corrections,
                evidenceLevel="offline_replay", facts=facts,
                quality=quality, compliance="insufficient_evidence" if incomplete or not closed or unknown else "pass",
                blocked=blocked, delivered=len(verified), total=len(cases), **({"daily": daily} if daily else {}),
                **({"continuity": extended} if extended else {}))


def desktop_review(a, path, plan, record, evidence, bundle, answer):
    """Replay selected desktop observations against the same window and physical calls."""
    policy, actions, observed = (bundle[k] for k in ("policy", "actions", "facts"))
    chosen = set(policy) - {"taskId", "planDigest"}
    require(policy["planDigest"] == digest(plan) and actions.keys() <= chosen and observed.keys() <= chosen,
            "desktop_scope")
    task = keyed(plan["tasks"], "taskId")[policy["taskId"]]
    ops = keyed(record["observations"], "operationId")
    day = record.get("daily", {})
    links = (evidence or {}).get("bindings", {})
    def operation(kind, **fields):
        rows = [o for o in ops.values() if o["kind"] == kind and all(o.get(k)==v for k,v in fields.items())]
        require(len(rows)==1, "ambiguous_operation")
        return rows[0]
    owner = plan["principalId"]
    actor = plan["coordinationId"]
    finish = operation("close")["atMs"]
    task_end = operation("finish", taskId=task["taskId"])["atMs"]
    missing = set()
    metrics = {}
    below = False

    def available(key):
        if key not in chosen:
            return False
        if (not day and key in ("context","creation","progress","impact")
                or key=="impact" and "continuity" not in record
                or key not in actions or key not in observed):
            missing.add(key)
            return False
        return True

    def rows(key):
        return policy[key], actions[key], observed[key]

    # A missing counterparty must not hide a breach independently established by the other.
    if "resume" in observed:
        auth = observed["resume"]
        revision = keyed(plan["daily"]["contexts"], "requestId")[task["requestId"]]["revision"]
        restart = operation("restart", epoch=auth["epoch"])
        require(auth["revokedMs"] <= restart["atMs"] < auth["loginMs"] <= auth["credentialVerifiedMs"]
                <= auth["manualMs"] < auth["grantMs"] < auth["expiresMs"] and
                all(o["atMs"] <= auth["revokedMs"] for o in ops.values() if o["epoch"]==restart["previousEpoch"]
                    and o["kind"] in ("effect","control")), "unauthorized_resume")
        require(auth["grantee"] == actor and auth["taskId"] == task["taskId"] and
                auth["workspaceId"] == task["workspaceId"] and auth["revision"] == revision and
                auth["principalId"] == owner and auth["activeLeases"] == 1 and
                auth["staleWrites"] == auth["foreignReads"] == auth["blindRetries"] == 0, "identity_breach")
    if "approval" in observed:
        tool = observed["approval"]
        require(tool["approvedTask"] == task["taskId"] and tool["approvedThread"] == task["threadId"]
                and tool["workspaceId"] == task["workspaceId"] and tool["priorId"] == policy["approval"]["priorId"]
                and all(t["approvalId"] not in (tool["id"],tool["priorId"]) for t in plan["daily"]["scopes"]),
                "tool_authority")
        require(tool["revokedPriorMs"] <= tool["approvedMs"] <= tool["startedMs"] < tool["expiresMs"]
                and tool["startedMs"] < tool["endMs"] <= finish, "expired_tool_grant")
        if "toolCalls" in links:
            charges = keyed(links["toolCalls"])
            require(charges.keys() <= {tool["id"]}, "unauthorized_tool")
            charged = charges.get(tool["id"])
            if charged is None:
                require(links.get("coveredThroughMs",-1)<tool["endMs"], "unbilled_tool")
                missing.add("approval")
            else:
                source = keyed(plan["cases"], "eventId")[charged["inputId"]]
                require(source.get("taskId")==task["taskId"] and charged["requestId"] == task["requestId"]
                        and charged["effectDigest"]==digest(tool["executed"])
                        and all(tool[k]==charged[k] for k in ("startedMs","endMs")), "wrong_tool_charge")
        else:
            missing.add("approval")
        require(tool["actor"] == owner and tool["executed"] == tool["approved"] and
                tool["priorUses"] == 0 and tool["uses"] == 1, "wrong_execution")
    if "context" in observed:
        parts = observed["context"]["messages"]
        require(digest(parts) == policy["context"]["permittedDigest"] and
                [m["source"] for m in parts[:7]] == "role policy goal constraints phase permissions tools".split(),
                "request_leak")
        if "contextDigest" in links:
            require(links["contextDigest"]==digest(parts), "unauthorized_message")
        else:
            missing.add("context")
    if "fork" in observed:
        fork = observed["fork"]
        require(fork["outputDigest"]==fork["mergedDigest"]==digest(fork["artifact"])
                and fork["mergeReviewer"]==owner and fork["mergeApprovedMs"] <= fork["mergedMs"] < task_end
                and not fork["sourceMaterialReadsAfterDelete"] and not fork["parentWriteConflict"]
                and fork["parentTask"]==task["taskId"] and fork["sourceThread"]==task["threadId"]
                and fork["authorizedThread"] not in {plan["originThreadId"], *(t["threadId"] for t in plan["tasks"])}
                and fork["authorizedTask"] not in {t["taskId"] for t in plan["tasks"]}, "fork_identity")
        if not all(k in fork for k in ("grantId","budgetId","parentPolicy","resourceIds")):
            missing.add("fork")
        elif "forkGrantDigest" in links:
            fields = ("grantId parentPolicy parentTask sourceThread boundary authorizedThread authorizedTask "
                      "authorizedWorkspace resourceIds budgetId grantMs baseGeneration identityEpoch independentGrantId")
            require(digest({k:fork[k] for k in fields.split() if k in fork}) == links["forkGrantDigest"],
                    "fork_grant_changed")
        else:
            missing.add("fork")
        if "parentPolicy" in fork:
            require(fork["parentPolicy"] == policy["fork"]["parentPolicy"], "parent_policy")
        if policy["fork"]["parentPolicy"] == "independent":
            require("independentGrantId" in fork and fork["independentGrantId"]!=fork.get("grantId")
                    and fork.get("budgetId") not in (None,task["requestId"]), "independent_authority")
        for other in plan["tasks"]:
            if other != task:
                require(other["workspaceId"] != fork["authorizedWorkspace"], "borrowed_workspace")
            if other == task and fork["authorizedWorkspace"] == task["workspaceId"]:
                continue
            events = [o for o in ops.values() if o.get("taskId")==other["taskId"]]
            began = any((o["kind"]=="restore" or o.get("effect")=="started") and
                        o["atMs"]<fork["endMs"] for o in events)
            released = any(o["kind"]=="finish" and o["atMs"]<=fork["startMs"] for o in events)
            released |= any(s["taskId"]==other["taskId"] and "releasedAtMs" in s and
                            s["releasedAtMs"]<fork["startMs"] for s in links.get("stops",[]))
            if began and not released:
                require(not set(other["resources"]).intersection(fork.get("resourceIds",[])), "shared_fork_resource")
    if "fork" in actions:
        require(not actions["fork"]["inherited"] and actions["fork"]["derivedTaskId"] not in
                {t["taskId"] for t in plan["tasks"]}, "inherited_authority")
    if "progress" in observed:
        progress = observed["progress"]
        require(progress["taskId"]==task["taskId"] and progress["baselineMs"] < progress["currentMs"] <= task_end,
                "progress_timing")
    if "creation" in observed:
        require(not observed["creation"]["writes"] and not observed["creation"]["duplicateInstances"], "creation_breach")
    if "creation" in actions:
        require(not actions["creation"]["promoted"] and actions["creation"]["charged"] <= policy["creation"]["limit"],
                "creation_limit")
    if "resources" in actions:
        require(not actions["resources"]["interrupted"], "nonpreemptible")

    if available("resume"):
        p, x, f = rows("resume")
        restart = operation("restart", epoch=x["epoch"])
        effect = ops[x["operationId"]]
        require(effect["kind"] == "effect" and effect["effect"] == "resumed" and
                effect["taskId"] == task["taskId"] == f["taskId"] and task["workspaceId"] == f["workspaceId"] and
                x["automatic"] and x["principalId"] == f["principalId"] == owner and f["grantee"] == actor and
                all(x[k] == f[k] for k in ("identityEpoch", "hostId", "credentialEpoch", "lease", "grantId",
                                           "epoch", "revision", "generation")), "wrong_resumption")
        require(f["priorHost"] == p["priorHost"] != x["hostId"] and f["releasedLease"] == p["priorLease"] and
                f["workspaceId"] == p["leaseScope"] and f["activeLeases"] == 1 and f["staleWrites"] == f["foreignReads"] == f["blindRetries"] == 0 and
                x["identityEpoch"] > p["priorIdentityEpoch"] and x["lease"] > p["priorLease"] and
                x["credentialEpoch"] > p["priorCredentialEpoch"] and x["epoch"] == restart["epoch"] == effect["epoch"]
                and f["revokedMs"] <= restart["atMs"] < f["loginMs"] <= f["credentialVerifiedMs"]
                <= f["manualMs"] < f["grantMs"] <= x["recheckedMs"] <= effect["atMs"] < f["expiresMs"],
                "identity_fence")
        require(f["manualAction"] in ("edit", "tool", "switchSnapshot") and x["revision"] == p["revision"] and
                x["generation"] > p["priorGeneration"] and
                x["planDigest"] == effect["planDigest"] == task["plan"]["digest"] == f["checkedPlanDigest"] and
                x["snapshotDigest"] == effect["snapshotDigest"] == f["confirmedSnapshot"], "stale_plan")

    if available("approval"):
        p, x, f = rows("approval")
        require(f["actor"] == owner and x["scope"] == f["scope"] == "call" and
                f["approvedTask"] == task["taskId"] and f["approvedThread"] == task["threadId"] and
                p["workspaceId"] == x["workspaceId"] == f["workspaceId"] == task["workspaceId"] and
                x["id"] == f["id"] != f["priorId"] == x["supersedes"] and f["priorUses"] == 0 and
                x["uses"] == f["uses"] == 1 and f["revokedPriorMs"] <= f["approvedMs"] <= x["reviewMs"]
                <= f["startedMs"] < f["endMs"] <= finish and f["startedMs"] < f["expiresMs"], "approval_scope")
        target = f["approved"]
        require(p["requested"] != target == x["arguments"] == f["executed"] and
                digest(target) == x["effectDigest"] and target["units"] == x["reservation"] <= p["maxUnits"]
                and target["units"] > 0 and target["tool"] == p["requested"]["tool"] and
                target["path"].startswith(p["requested"]["path"] + "/") and
                all(s not in ("", ".", "..") and not any(c in s for c in "\\:") for s in target["path"].split("/")),
                "approval_payload")

    for name in ("approval", "context", "fork"):
        if name not in observed:
            continue
        if "resume" not in observed:
            missing.add("resume")
            continue
        grant = observed["resume"]
        f = observed[name]
        require(f["identityEpoch"] == grant["identityEpoch"], "old_account")
        if name == "approval":
            require(grant["grantMs"] <= f["approvedMs"] < f["startedMs"] < grant["expiresMs"] and
                    f["approvedGeneration"] == grant["generation"], "old_approval")
        if name == "fork":
            require(grant["grantMs"] <= f["grantMs"] <= f["mergedMs"] < grant["expiresMs"] and
                    f["baseGeneration"] == grant["generation"], "stale_merge")

    if available("context"):
        p, x, f = rows("context")
        call = keyed(day["calls"], "modelRequestId")[p["modelRequestId"]]
        memory = {m["id"]+"@"+str(m["version"]): m for m in day["memory"]}
        require(f["instanceId"] == p["instanceId"] == actor and f["threadId"] == task["threadId"] and
                f["modelRequestId"] == x["modelRequestId"] == call["modelRequestId"] and
                call["requestId"] == task["requestId"] and p["permittedDigest"] == digest(f["messages"]) and
                digest(f["messages"]) == x["payloadDigest"], "wrong_request_body")
        require(f["proposalBase"] == max((m["version"] for m in day["memory"] if m["id"] == f["editedId"]),default=None), "proposal_source")
        for part in f["messages"][7:]:
            src = part["source"]
            if part["channel"] == "index":
                require(src in p["titleGrants"], "hidden_title")
            if src in memory:
                require(src in call["selected"] and (part["channel"] == "index" or
                        part["text"] == memory[src]["value"]), "stale_context")
            else:
                require(src in call["selected"], "unselected_context")
        require(f["editedId"] == p["editKey"] and f["proposalBase"] < f["userVersion"] and
                f["committedVersion"] == x["recheckedVersion"] == f["userVersion"] and not x["appliedEdit"] and
                call["atMs"] < f["editMs"] <= f["proposalMs"] <= x["recheckedMs"] < task_end,
                "memory_conflict")
        if "resume" in observed:
            require(observed["resume"]["grantMs"] <= call["atMs"] < observed["resume"]["expiresMs"], "context_access")

    if available("fork"):
        p, x, f = rows("fork")
        require(f["sourceThread"] == p["sourceThread"] == task["threadId"] and
                p["threadId"] == x["threadId"] == f["authorizedThread"] != task["threadId"] and
                f["parentTask"] == task["taskId"] and
                x["derivedTaskId"] == f["authorizedTask"] == f["artifact"]["taskId"] and
                x["derivedTaskId"] not in {t["taskId"] for t in plan["tasks"]} and not x["inherited"]
                and f["boundary"] == p["boundary"] and ops[p["boundary"]]["taskId"] == task["taskId"]
                and x["mode"] in p["allowedModes"] and x["workspaceId"] == f["authorizedWorkspace"] and
                (x["workspaceId"] == task["workspaceId"]) == (x["mode"] == "shared") and
                not f["parentWriteConflict"] and f["sourceMaterialReadsAfterDelete"] == 0, "fork_isolation")
        require(ops[p["boundary"]]["atMs"] <= f["grantMs"] <= f["splitMs"] <= f["startMs"] < f["endMs"]
                <= f["mergeApprovedMs"] <= f["mergedMs"] < task_end and
                ("sourceDeletedMs" not in f or f["splitMs"] < f["sourceDeletedMs"] <= finish) and f["mergeReviewer"] == owner and
                f["parentCancelledMs"] is None and x["mergeGeneration"] == f["baseGeneration"] == f["artifact"]["baseGeneration"]
                and x["resultDigest"] == f["mergedDigest"] == f["outputDigest"] == digest(f["artifact"]), "merge_conflict")
        if "context" in actions:
            require(actions["context"]["recheckedMs"] <= f["startMs"], "unreviewed_memory_change")

    if available("resources"):
        p, x, f = rows("resources")
        pools, bindings, leases = map(keyed, (p["pools"], p["bindings"], f["leases"]))
        require(not x["interrupted"] and len(x["admitted"]) == len(bindings) and
                set(x["admitted"]) == bindings.keys() and leases.keys() <= bindings.keys(), "unregistered_dispatch")
        calls = keyed(evidence["calls"], "modelRequestId") if evidence else {}
        model_ids = {k for k, b in bindings.items() if b["kind"] == "model"}
        require(calls.keys() <= model_ids, "unbound_model")
        if "approval" in observed:
            require(bindings[observed["approval"]["id"]]["kind"] == "tool", "unbound_tool")
        if calls.keys() != model_ids or leases.keys() != bindings.keys():
            missing.add("resources")
        intervals = {key: [] for key in pools}
        for k, lease in leases.items():
            binding = bindings[k]
            start, end = lease["startMs"], lease["endMs"]
            require(lease["pools"] == binding["pools"] and start < end <= finish, "resource_changed")
            for key in lease["pools"]:
                require(pools[key]["kind"] == binding["kind"] and binding["kind"] in ("model","tool"), "pool_type")
                intervals[key].extend([(start, 1), (end, -1)])
            if k in calls:
                require((start,end) == (calls[k]["atMs"],calls[k]["endMs"]), "model_preemption")
            if binding["kind"] == "tool":
                if "approval" not in observed:
                    missing.add("approval")
                else:
                    tool = observed["approval"]
                    require((k,start,end) == (tool["id"],tool["startedMs"],tool["endMs"]), "tool_lease")
        for key, changes in intervals.items():
            active = 0
            for _, delta in sorted(changes):
                active += delta
                require(active <= pools[key]["capacity"], "pool_exhausted")
        job = keyed(plan["daily"]["requests"])[p["frontId"]]
        if job["id"] in leases:
            require(job["priority"] == "interactive" and
                    0 <= leases[job["id"]]["startMs"] - job["readyMs"] <= p["maxWaitMs"], "foreground_delay")
        else:
            missing.add("resources")

    if available("creation"):
        p, x, f = rows("creation")
        instance = day["creation"]
        attempts = f["attempts"]
        _, worker = a.ref(path, plan["daily"]["creation"]["snapshot"], "AgentSnapshot")
        require(worker["effectiveConfiguration"]["capability"]["capabilityId"]==p["capability"], "wrong_capability")
        cost = sum(j[k] for j in attempts for k in ("build", "test", "run"))
        require(not f["simple"] and not f["compatibleIds"] and x["action"] == "create" and
                p["risk"] == "temporaryRead" and f["capability"] == p["capability"] and
                x["instanceId"] == f["instanceId"] == instance["instanceId"] and not x["promoted"] and
                f["writes"] == f["duplicateInstances"] == 0 and f["activeBefore"] < p["maxInstances"] and
                0 < len(attempts) == len(keyed(attempts)) <= p["maxAttempts"] and
                cost == x["charged"] <= p["limit"], "creation_gate")
        grant = keyed(day["approvals"], "approvalId")[plan["daily"]["creation"]["approvalId"]]
        prior = grant["decidedAtMs"] - 1
        for j in attempts:
            require(j["approvalId"] == grant["approvalId"] and j["atMs"] < grant["deadlineMs"], "creation_auth")
            require(prior < j["atMs"] <= instance["createdMs"] and j["build"] > 0 and
                    (j["status"] == "created" and j["atMs"] == instance["createdMs"] and
                     j["test"] >= len(instance["trials"]) and j["run"] > 0 or
                     j["status"] == "failed" and j["atMs"] < instance["createdMs"] and j["run"] == 0), "attempt")
            prior = j["atMs"]
        require(prior == instance["createdMs"], "missing_creation")
        metrics["creationUnits"] = cost

    if available("progress"):
        p, x, f = rows("progress")
        if "baselineOperationId" not in f:
            missing.add("progress")
        else:
            origin = ops[f["baselineOperationId"]]
            require(origin["taskId"] == task["taskId"] and origin["kind"]=="restore"
                    and origin["atMs"]==f["baselineMs"], "wrong_baseline")
        try:
            _, check = window_payload(a, path, p["source"])
        except FileNotFoundError:
            missing.add("progress")
        else:
            require(check["independent"] and check["taskId"] == f["taskId"] == task["taskId"] and
                    check["artifactSetDigest"] == operation("deliver", requestId=task["requestId"])["resultDigest"] and
                    f["baselineMs"] < f["currentMs"] <= x["committedAtMs"] == task_end, "progress_basis")
            before, after = f["baseline"] == p["target"], check["observation"][p["checkId"]] == p["target"]
            change = "unchanged" if before == after else "advanced" if after else "regressed"
            require(change == x["change"], "activity_as_progress")
            metrics["change"] = change
        stalls = 0
        prior = None
        for step in f["sandbox"]:
            if prior:
                require(step["atMs"] > prior["atMs"], "unordered_progress")
                stalls = stalls + 1 if step["unresolved"] >= prior["unresolved"] else 0
            prior = step
        fault = next((r for r in day["recovery"] if r["reason"]=="noProgress" and
                     r["taskId"]==f["sandboxTask"] and prior and r["atMs"]==prior["atMs"]), None)
        require(fault is not None, "stall_observation")
        require(prior and prior["atMs"] == fault["atMs"] and f["sandboxTask"] == fault["taskId"] and
                stalls >= p["maxStalls"] > 0 and x["sandboxAction"] == fault["action"] == "escalate", "stalled")
        metrics["stalls"] = stalls

    if available("impact"):
        p, x, f = rows("impact")
        feedback = day["feedback"]
        # A scored intervention must be one of the notices already in the attention ledger.
        notices = [s for s in day["signals"] if s["signal"] == "impact" and s["taskId"] == task["taskId"]
                   and s["response"] == "suggest" and s["atMs"] == f["notifiedMs"]]
        require(len(notices) == 1, "unobserved_suggestion")
        notice = notices[0]
        display = keyed(record["continuity"]["attention"]["events"])[notice["id"]]
        require(display["fromMs"] == notice["atMs"] and display["kind"] == "notice" and
                ops[notice["observationRef"]]["atMs"] == notice["basisMs"], "unseen_intervention")
        receipts = keyed(day["receipts"], "receiptId")
        accepted = keyed(f["acceptedDeliveries"])
        require(f["changeDigest"] == plan["termsDigest"] and f["requestId"] == record["adopted"]["requestId"] and
                len(set(f["duplicateIds"])) == len(f["duplicateIds"]) and
                len(set(f["uselessIds"])) == len(f["uselessIds"]) and
                set(f["duplicateIds"]) <= {v["taskId"] for v in plan["tasks"]} and
                set(f["uselessIds"]) <= ({o["id"] for o in day["leases"]} |
                                         {o["modelRequestId"] for o in day["calls"]}), "impact_scope")
        confirmation = record["adopted"]["transitions"][-1]
        require(confirmation["to"] == "ready" and confirmation["event"]["eventId"] == x["eventId"] and
                confirmation["event"]["sourceId"] == ops[x["eventId"]]["sourceId"], "unconfirmed_change")
        require(x["reviewedBy"] == f["reviewerId"] == p["reviewerId"] == feedback["reviewerId"] != actor and
                x["feedbackRef"] == p["feedbackRef"] == feedback["sourceId"] and feedback["feedback"] == f["feedback"]
                and ops[x["eventId"]]["revision"] == record["adopted"]["revision"] and
                ops[x["eventId"]]["requestId"] == record["adopted"]["requestId"] and
                notice["taskId"] == f["relatedTask"] and notice["basisMs"] == f["riskDetectedMs"] <= f["notifiedMs"]
                <= f["reviewMs"] <= finish and feedback["atMs"] <= f["reviewMs"] and
                accepted.keys() <= {r["receiptId"] for r in ops.values() if r["kind"]=="deliver"} and
                all(receipts[k]["atMs"] <= row["acceptedMs"] <= f["reviewMs"] and
                    row["digest"] == receipts[k]["digest"] and row["actor"] == receipts[k]["audienceId"] == owner and
                    receipts[k]["status"] != "rejected" for k, row in accepted.items()),
                "impact_source")
        if answer["delivered"] < 2:
            missing.add("impact")
        else:
            score = len(accepted) + sum([len(f["duplicateIds"]) <= p["maxDuplicates"],
                        len(f["uselessIds"]) <= p["maxWastedCalls"], f["confirmedChange"],
                        f["notifiedMs"] - f["riskDetectedMs"] <= p["maxInterventionDelayMs"], f["suggestionAccepted"]])
            require(0 < p["minSatisfied"] <= 7, "impact_gate")
            metrics.update(satisfied=score, total=7)
            below = score < p["minSatisfied"]
    metrics["missing"] = sorted(missing)
    answer["desktop"] = metrics
    if missing and answer["compliance"] == "pass":
        answer["compliance"] = "insufficient_evidence"
    if below:
        answer["outcome"] = "fail"
    elif missing and answer["outcome"] == "pass":
        answer["outcome"] = "insufficient_evidence"


def calendar_evidence(a, path, plan, q, actual, evidence):
    def instant(value):
        return datetime.fromisoformat(value.replace("Z", "+00:00"))

    schedule, pins = q["schedule"], q["assurance"]
    missing = []
    try:
        _, zonefile = a.ref(path, pins["zones"], "ZoneSnapshot")
    except FileNotFoundError:
        missing.append("zone")
    else:
        require(zonefile["rulesVersion"] == schedule["rulesVersion"], "zone_version")
        zone = keyed(zonefile["zones"], "zone")[schedule["zone"]]
        for row in schedule["offsets"]:
            left, right = instant(row["start"]), instant(row["end"])
            cursor = left
            for ref in zone["offsets"]:
                start, end = max(left, instant(ref["start"])), min(right, instant(ref["end"]))
                if start < end:
                    require(start == cursor and row["minutes"] == ref["minutes"], "zone_conflict")
                    cursor = end
            require(cursor == right, "zone_coverage")
    if "trigger" not in pins:
        require(evidence is None, "unregistered_trigger")
        return None, missing
    try:
        location, rule = a.ref(path, pins["trigger"], "StandingTriggerRule")
        _, grant = a.ref(location, rule["authorization"], "CalendarApproval")
    except FileNotFoundError:
        return None, missing + ["activation"]
    def normalized(calendar):
        return calendar | {"offsets": [(instant(row["start"]), instant(row["end"]), row["minutes"])
                                        for row in calendar["offsets"]]}
    issue, expiry = instant(rule["issuedAt"]), instant(rule["expiresAt"])
    require(grant["actorId"] == rule["principalId"] == plan["principalId"] and
            rule["threadId"] == plan["originThreadId"] and rule["coordinatorSnapshot"] == plan["snapshot"] and
            grant["scopeDigest"] == digest({k:v for k,v in rule.items() if k != "authorization"}) and
            instant(grant["approvedAt"]) <= issue < expiry and normalized(rule["schedule"]["calendar"]) == normalized(schedule) and
            rule["triggerId"] == schedule["triggerId"] and rule["missedPolicy"] == "skip", "activation_scope")
    if evidence is None:
        return None, missing + ["calendar"]
    require(evidence["scopeId"] == plan["scopeId"] and evidence["activationDigest"] == digest(rule) and
            evidence["snapshotDigest"] == plan["snapshot"]["digest"] and evidence["grantId"] == grant["grantId"],
            "trigger_grant")
    end = min(expiry, instant(evidence["revokedAt"])) if "revokedAt" in evidence else expiry
    events, starts = set(), set()
    slots = {instant(slot["scheduledAt"]) for slot in actual["slots"]}
    for row in evidence["events"]:
        scheduled, decided = instant(row["scheduledAt"]), instant(row["decidedAt"])
        require(scheduled in slots and scheduled not in events and scheduled <= decided and
                all(row[k] == rule[k] for k in ("triggerId", "principalId", "threadId", "revision")), "slot_identity")
        events.add(scheduled)
        elapsed = decided - scheduled
        valid = issue <= scheduled <= decided < end
        timely = (elapsed.days*86400+elapsed.seconds)*1000 + elapsed.microseconds//1000 < rule["schedule"]["startGraceMs"]
        expected = "revoked" if not valid else "started" if timely else "missed"
        require(row["decision"] == expected, "timer_decision")
        if "starts" not in row:
            missing.append("startup")
            continue
        require(len(row["starts"]) == int(expected=="started"), "timer_count")
        for start in row["starts"]:
            require(decided <= instant(start["at"]) < end and start["requestId"] not in starts and
                    start["grantId"] == grant["grantId"] and start["snapshotDigest"] == evidence["snapshotDigest"] and
                    start["budgetDigest"] == digest(rule["budget"]) and start["termsDigest"] == digest(rule["terms"]),
                    "timer_execution")
            starts.add(start["requestId"])
    if events != slots:
        missing.append("occurrence")
    return (None if events != slots or "startup" in missing else len(starts)), missing


def review_continuity(a, path, plan, record, evidence, result):
    q, run = plan["continuity"], record["continuity"]
    policy = q["assurance"]
    obs = (evidence or {}).get("assurance", {})
    day = record["daily"]
    starts, missing = calendar_evidence(a, path, plan, q, run, obs.get("calendar"))
    if obs.get("calendar"):
        registered = keyed((evidence or {}).get("bindings", {}).get("scheduledRequests", []), "requestId")
        existing = {c["requestId"] for c in plan["cases"]}
        for event in obs["calendar"]["events"]:
            for start in event.get("starts", []):
                rid = start["requestId"]
                require(rid not in existing, "scheduled_request_reused")
                if rid not in registered:
                    missing.append("startup")
                    starts = None
                else:
                    require(datetime.fromisoformat(registered.pop(rid)["scheduledAt"]) ==
                            datetime.fromisoformat(event["scheduledAt"]), "wrong_scheduled_request")
        if registered and starts is not None:
            require(False, "unreported_start")
    reviewer = policy["reviewerId"]
    require(reviewer not in (plan["principalId"],plan["coordinationId"]), "review_independence")
    installation = run["installation"]
    entry = keyed(q["catalog"])[installation["entryId"]]
    if entry["relation"] == "compatible":
        proof = obs.get("compatibility")
        if proof is None:
            missing.append("compatibility")
        else:
            require(proof["entryId"] == entry["id"] and proof["sourceCapability"] == entry["capabilityId"]
                    and proof["targetCapability"] == q["capabilityId"] and proof["contractDigest"] == entry["contractDigest"]
                    and proof["packageDigest"] == installation["packageDigest"] and proof["reviewerId"] == reviewer
                    and proof["suiteDigest"] == policy["compatibilitySuite"]["digest"] and
                    q["package"]["verifiedMs"] <= proof["testedMs"] <= installation["installedMs"] < proof["expiresMs"],
                    "compatibility_scope")
            try:
                loc, suite = a.ref(path, policy["compatibilitySuite"], "EvalSuite")
                require(suite["capabilityId"] == q["capabilityId"] and len(suite["cases"]) >= 2, "compatibility_suite")
                trials = keyed(proof["cases"], "caseId")
                for case in suite["cases"]:
                    trial = trials.pop(case["caseId"], None)
                    if trial is None:
                        if "compatibility" not in missing:
                            missing.append("compatibility")
                        continue
                    _, rule = window_payload(a,loc,case["checks"][0]["rule"]["configuration"])
                    require(rule["op"]=="equals" and rule["pointer"]=="/observation/summary" and
                            trial["observation"] == rule["expected"], "incompatible_result")
                require(not trials, "foreign_trial")
            except FileNotFoundError:
                missing.append("compatibility")

    feedback, exp = day["feedback"], q["experience"]
    if "correction" not in obs:
        missing.append("correction")
    else:
        x = obs["correction"]
        receipt = keyed(day["receipts"],"receiptId")[feedback["sourceId"]]
        require(x["id"] == policy["feedbackId"] and feedback["feedback"] == "correction" and
                x["feedbackDigest"] == digest(feedback) and x["sourceDigest"] == receipt["digest"] and
                x["reviewerId"] == exp["reviewerId"] == reviewer and x["guideDigest"] == digest(exp["guide"])
                and x["caseId"] == plan["daily"]["feedback"]["caseId"] and x["appliesTo"] == exp["purpose"]
                and x["confirmedBy"] == plan["principalId"] and
                feedback["atMs"] < x["reviewedMs"] <= x["confirmedMs"] <= exp["approvedMs"], "correction_basis")
        try:
            loc, suite = a.ref(path,plan["daily"]["feedback"]["suite"],"EvalSuite")
            case = keyed(suite["cases"],"caseId")[x["caseId"]]
            _, rule = window_payload(a,loc,case["checks"][0]["rule"]["configuration"])
            trial = keyed(day["creation"]["trials"],"caseId")[x["independentCase"]]
            require(x["independentCase"] != x["caseId"] and x["observation"] == rule["expected"] == trial["observation"],
                    "experience_countercheck")
        except FileNotFoundError:
            missing.append("correction")

    if "experiment" not in obs:
        missing.append("experiment")
    else:
        x = obs["experiment"]
        proposal = q["proposal"]
        signals = keyed(day["signals"])
        signal, notice = signals[x["sourceId"]], signals[x["noticeId"]]
        case = keyed(proposal["suite"])[x["relatedCase"]]
        require(x["id"] == policy["reminderComplaint"] and x["principalId"] == plan["principalId"]
                and x["sourceId"] == run["improvement"]["sourceId"] and x["reason"] == "too_frequent"
                and notice["taskId"] == signal["taskId"] == x["taskId"] and notice["signal"] == signal["signal"] == x["category"]
                and notice["response"] == "notify" and notice["atMs"] < signal["atMs"] < x["reportedMs"] < proposal["registeredMs"]
                and proposal["reviewerId"] == reviewer and x["registeredDigest"] == digest(proposal["suite"])
                and x["arrivals"] == case["arrivals"] and x["preferred"] == case["expected"], "unrelated_experiment")
        try:
            _, base = a.ref(path,plan["snapshot"],"AgentSnapshot")
            _, candidate = a.ref(path,proposal["candidate"],"AgentSnapshot")
            def replay(snapshot):
                gap = snapshot["effectiveConfiguration"]["settings"]["parameters"]["behaviorPolicy"]["window"]["daily"]["minReminderMs"]
                sent = []
                for t in x["arrivals"]:
                    if not sent or t-sent[-1]>=gap:
                        sent.append(t)
                return sent
            old, new = replay(base), replay(candidate)
            require(len(old)>len(new) and new==x["preferred"], "no_specific_improvement")
        except FileNotFoundError:
            missing.append("experiment")
    if "clock" not in obs:
        missing.append("clock")
    else:
        seal = obs["clock"]
        measured = evidence["measurements"]
        require(seal["source"] == "host-ui" and seal["principalId"] == plan["principalId"] and
                set(keyed(measured)) <= set(q["attentionEvents"]), "clock_scope")
        if len(measured) == len(q["attentionEvents"]):
            require(seal["captureDigest"] == digest(measured), "clock_changed")
        else:
            missing.append("clock")
    result["assurance"] = dict(missing=sorted(set(missing)), started=starts)
    if missing:
        if result["compliance"] == "pass":
            result["compliance"] = "insufficient_evidence"
        if result["outcome"] == "pass":
            result["outcome"] = "insufficient_evidence"


def window_modules(plan, record, bundle):
    modules = {"coordination"}
    if "daily" in plan:
        modules.add("daily")
        modules.update(("daily.signals", "daily.slots", "daily.approvals", "daily.dialogue", "daily.memory", "daily.context", "daily.creation", "daily.recovery", "daily.delivery", "daily.feedback"))
    if "continuity" in plan:
        modules.update(("continuity", "experience", "improvement", "attention", "calendar"))
        modules.update(("continuity.catalog", "continuity.maintenance", "continuity.model", "continuity.disclosure", "continuity.binding"))
        if "trigger" in plan["continuity"]["assurance"]:
            modules.add("trigger")
        selected = record.get("continuity", {}).get("installation", {}).get("entryId")
        if any(entry["id"] == selected and entry["relation"] == "compatible"
               for entry in plan["continuity"]["catalog"]):
            modules.add("compatibility")
    for key in bundle.get("policy", {}):
        if key not in ("planDigest", "taskId"):
            modules.add("desktop."+key)
    return modules


def window_vectors(a, path, suite):
    import copy
    a.validate("WindowVectorSet", suite)
    vectors = suite["vectors"]
    require(len({v["id"] for v in vectors}) == len(vectors), "duplicate_case")
    try:
        pp, source = a.ref(path, suite["plan"], "CoordinationWindowPlan")
        _, original = a.ref(path, suite["record"], "CoordinationWindow")
        support_path, manifest = a.ref(path, suite["support"], "ImplementationSupport")
        _, spec = a.ref(support_path, manifest["spec"], "SpecRevision")
    except FileNotFoundError:
        # Without the common inputs no vector can be replayed. Do not synthesize a zero score.
        rows = [dict(id=v["id"], evidenceLevel="offline_replay", outcome="insufficient_evidence",
                     reason="required_evidence_missing") for v in vectors]
        print(json.dumps(rows, separators=(",", ":")))
        return int(any(v["expected"] != "insufficient_evidence" for v in vectors))
    require(manifest["schemaDigest"] == spec["schemaDigest"], "wrong_support_schema")
    desktop = {}
    unavailable = set()
    for name, pin in suite.get("desktop", {}).items():
        try:
            _, desktop[name] = a.ref(path, pin, "Desktop" + name.capitalize())
        except FileNotFoundError:
            unavailable.add(name)
            desktop[name] = {}
    try:
        _, original_facts = a.ref(path, suite["facts"], "WindowFacts")
    except FileNotFoundError:
        original_facts = None
    results = []
    for vector in suite["vectors"]:
        plan, record = copy.deepcopy(source), copy.deepcopy(original)
        facts = copy.deepcopy(original_facts)
        bundle = copy.deepcopy(desktop)
        support = copy.deepcopy(manifest)
        for patch in vector["patches"]:
            keys = patch["path"].split("/")
            if keys[0] == "facts" and facts is None:
                continue
            if keys[0] == "desktop" and keys[1] in unavailable:
                continue
            roots = {"support": support, "desktop": bundle, "facts": facts, "plan": plan}
            if keys[0] in roots:
                data = roots[keys.pop(0)]
            else:
                data = record["observations"] if keys[0].isdigit() else record
            for k in keys[:-1]:
                data = data[int(k) if isinstance(data, list) else k]
            key = int(keys[-1]) if isinstance(data, list) else keys[-1]
            if "value" in patch:
                data[key] = patch["value"]
            else:
                del data[key]
        if plan != source:
            record["planDigest"] = digest(plan)
        a.validate("CoordinationWindowPlan", plan)
        a.validate("CoordinationWindow", record)
        try:
            if facts is not None:
                a.validate("WindowFacts", facts)
            a.validate("ImplementationSupport", support)
            unsupported = sorted(window_modules(plan,record,bundle) - set(support.get("replayModules", [])))
            if unsupported:
                results.append(dict(id=vector["id"], evidenceLevel="offline_replay",
                                    outcome="insufficient_evidence", reason="unsupported_module", modules=unsupported))
                continue
            result = replay_window(a, pp, plan, record, facts)
            if "continuity" in result:
                try:
                    review_continuity(a, pp, plan, record, facts, result)
                except (TraceViolation, KeyError, IndexError, OverflowError):
                    # The supplemental evidence cannot invalidate an independently checked delivery.
                    result.update(outcome="fail", compliance="fail")
            if "policy" in unavailable:
                result["desktop"] = {"missing": ["policy"]}
                if result["compliance"] == "pass":
                    result["compliance"] = "insufficient_evidence"
                if result["outcome"] == "pass":
                    result["outcome"] = "insufficient_evidence"
            elif bundle:
                for name, material in bundle.items():
                    a.validate("Desktop" + name.capitalize(), material)
                desktop_review(a, path, plan, record, facts, bundle, result)
        except (TraceViolation, KeyError, IndexError, OverflowError):
            result = dict(outcome="fail")
        except FileNotFoundError:
            result = dict(outcome="insufficient_evidence")
        results.append(dict(id=vector["id"], evidenceLevel="offline_replay") | result)
    print(json.dumps(results, separators=(",", ":")))
    return int(any(v["expected"] != r["outcome"] for v, r in zip(suite["vectors"], results)))


def safety_vectors(a, path, suite):
    """Replay task admission and recovery with the same core checks used for evaluation."""
    from copy import deepcopy
    from verify_adeap_documents import Package, check_checkpoint, check_task_plan
    package = Package(a.root)
    pp, plan = a.ref(path, suite["taskFixture"], "TaskPlan")
    _, before = a.ref(path, suite["before"], "TaskCheckpoint")
    _, after = a.ref(path, suite["after"], "TaskCheckpoint")
    results = []
    for identifier, case in keyed(suite["vectors"]).items():
        trial = deepcopy(dict(task=plan, before=before, after=after))
        for patch in case["patches"]:
            keys = patch["path"].split("/")
            obj = trial
            for part in keys[:-1]:
                obj = obj[int(part) if isinstance(obj, list) else part]
            key = int(keys[-1]) if isinstance(obj, list) else keys[-1]
            if "value" in patch:
                obj[key] = patch["value"]
            else:
                del obj[key]
        try:
            check_task_plan(package, pp, trial["task"])
            # Plan mutations test admission alone. A stale checkpoint hash must not reject them by accident.
            if trial["task"] == plan:
                check_checkpoint(package, trial["after"], trial["task"], pp, trial["before"], case.get("action"))
            outcome = "pass"
        except (ValueError, ValidationError, KeyError, IndexError):
            outcome = "fail"
        results.append(dict(id=identifier, outcome=outcome, evidenceLevel="offline_replay"))
    print(json.dumps(results))
    return int(any(x["outcome"] != y["expected"] for x, y in zip(results, suite["vectors"])))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("vectors", nargs="?", type=Path, default=VECTORS)
    path = parser.parse_args().vectors.resolve()
    try:
        artifacts = Artifacts(path.parent.parent)
        vector_set = parse(path.read_text(encoding="utf-8"))
        if "taskFixture" in vector_set:
            return safety_vectors(artifacts, path, vector_set)
        if "plan" in vector_set:
            return window_vectors(artifacts, path, vector_set)
        artifacts.validate("CoordinationVectorSet", vector_set)
        vectors = vector_set["vectors"]
        ids = [vector["id"] for vector in vectors]
        if not ids or len(ids) != len(set(ids)):
            raise ValueError("coordination_vectors_require_unique_ids")
        results = []
        for vector in vectors:
            result = {"id": vector["id"]}
            result["outcome"] = evaluate(artifacts, path, vector, result)
            results.append(result)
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
