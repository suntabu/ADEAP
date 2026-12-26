"""Validate ADEAP's local core and independently recompute its offline examples."""

import argparse
from copy import deepcopy
from datetime import date
from fractions import Fraction
import hashlib
import json
from math import comb, isfinite
from pathlib import Path
import re
from stat import S_ISREG
from unicodedata import normalize
from urllib.parse import unquote, urlsplit

from jsonschema import Draft202012Validator, FormatChecker, ValidationError
from xml.etree import ElementTree

from adeap_workflow_review import REVIEW_CHECK_ID, check_workflow_review


ROOT = Path(__file__).resolve().parents[2]
ADEAP = ROOT / "docs/spec"
EXAMPLES = ADEAP / "examples"
VECTORS = Path(__file__).with_name("adeap_core_vectors.json")
SAFE = 2**53 - 1
METRICS = ("modelRequests", "toolCalls", "inputTokens", "outputTokens", "elapsedMs")
CHECKERS = {
    ("urn:adeap:checker:json-equals", "1"): "JsonEqualsRule",
    ("urn:adeap:checker:process-tests", "1"): "ProcessTestsRule",
}
VERIFIER_VERSION = "0.7.3"
SPEC_REVISION = "2026-12-24.3"
REFERENCE_IMPLEMENTATION = "urn:adeap:implementation:python-reference"


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def unique_object(pairs):
    value = {}
    for key, item in pairs:
        require(key not in value, "duplicate_json_member")
        value[key] = item
    return value


def parse(text):
    value = json.loads(text, object_pairs_hook=unique_object,
                       parse_constant=lambda _: require(False, "nonfinite_json_number"))
    canonical(value)
    return value


def canonical(value):
    """JCS serialization for protocol JSON, checked against the shared encoding vectors."""
    if isinstance(value, dict):
        keys = sorted(value, key=lambda item: item.encode("utf-16-be"))
        return b"{" + b",".join(canonical(key) + b":" + canonical(value[key]) for key in keys) + b"}"
    if isinstance(value, list):
        return b"[" + b",".join(map(canonical, value)) + b"]"
    if type(value) is int and abs(value) > SAFE:
        value = float(value)
    if type(value) is float:
        require(isfinite(value), "nonfinite_json_number")
        if not value:
            return b"0"
        mantissa, _, power = repr(abs(value)).partition("e")
        whole, _, fraction = mantissa.partition(".")
        digits = whole + fraction
        significant = digits.lstrip("0")
        point = len(whole) + int(power or "0") - (len(digits) - len(significant))
        significant = significant.rstrip("0")
        if 0 < point <= 21:
            padded = significant.ljust(point, "0")
            number = padded[:point] + ("." + padded[point:] if len(padded) > point else "")
        elif -6 < point <= 0:
            number = "0." + "0" * -point + significant
        else:
            suffix = "." + significant[1:] if len(significant) > 1 else ""
            number = f"{significant[0]}{suffix}e{point - 1:+d}"
        return (("-" if value < 0 else "") + number).encode("ascii")
    require(type(value) in (str, int, bool, type(None)), "unsupported_json_value")
    return json.dumps(value, ensure_ascii=False).encode("utf-8")


def digest(value):
    return "sha256:" + hashlib.sha256(canonical(value)).hexdigest()


def workspace_path_label(value, *, allow_directory=False, reason="invalid_artifact_path"):
    require(isinstance(value, str) and value == normalize("NFC", value)
            and not re.search(r"[:\\\x00-\x1f\x7f\ud800-\udfff]", value), reason)
    path = value.removesuffix("/") if allow_directory else value
    require(all(part and part not in (".", "..") for part in path.split("/")), reason)
    return value


def artifact_set_digest(artifacts):
    by_path = {}
    for artifact in artifacts:
        path = workspace_path_label(artifact["path"]).encode("utf-8")
        require(path not in by_path, "duplicate_artifact_path")
        by_path[path] = artifact
    return digest([by_path[path] for path in sorted(by_path)])


def artifact_files(containing, artifacts):
    workspace = Path(containing).parent.resolve()
    root_parts = workspace.parts
    paths, identities = set(), set()
    for artifact in artifacts:
        try:
            path = workspace.joinpath(*workspace_path_label(artifact["path"]).split("/")).resolve()
        except (OSError, RuntimeError) as error:
            raise ValueError("unresolvable_artifact_path") from error
        parts = path.parts
        require(len(parts) > len(root_parts) and parts[:len(root_parts)] == root_parts, "artifact_outside_workspace")
        require(parts not in paths, "artifact_path_collision")
        paths.add(parts)
        try:
            stat = path.stat()
        except OSError:
            pass  # File availability is checked separately against the supplied evidence.
        else:
            require(S_ISREG(stat.st_mode), "artifact_not_file")
            if stat.st_ino:
                identity = (stat.st_dev, stat.st_ino)
                require(identity not in identities, "artifact_path_collision")
                identities.add(identity)
        yield artifact, path, normalize("NFC", path.relative_to(workspace).as_posix())


def select(value, pointer):
    for part in pointer.split("/")[1:]:
        key = part.replace("~1", "/").replace("~0", "~")
        value = value[int(key)] if isinstance(value, list) else value[key]
    return value


def replace(value, pointer, replacement):
    require(pointer.startswith("/") and pointer != "/", "invalid_mutation_pointer")
    parent = select(value, pointer.rsplit("/", 1)[0])
    key = pointer.rsplit("/", 1)[1].replace("~1", "/").replace("~0", "~")
    parent[int(key) if isinstance(parent, list) else key] = deepcopy(replacement)


def validate_coverage(requirements, assertions):
    ids = [item["id"] for item in requirements]
    require(len(ids) == len(set(ids)), "duplicate_requirement_id")
    require(len(assertions) == len(set(assertions)), "duplicate_assertion_id")
    available = set(assertions)
    for item in requirements:
        require(set(item["assertions"]) <= available, "requirement_not_covered")


def validate_requirements(suite, promoted=()):
    for case in suite["cases"]:
        mandatory = [check["checkId"] for check in case["checks"]
                     if check["required"] or check["checkId"] in promoted]
        validate_coverage(case["requirements"], mandatory)


def check_business_rule(package, path, request, reference):
    _, rule = package.ref(path, reference, "WorkflowAssertionRule")
    expected = rule["expected"]
    if (rule["checkerId"], rule["version"]) == ("urn:adeap:checker:json-fields", "1"):
        assertions = expected["conditions"]
    else:
        assertions = expected["assertions"]
    validate_coverage(request["requirements"], [item["assertionId"] for item in assertions])


def planned_keys(suite):
    return [(case["caseId"], index) for case in suite["cases"] for index in range(1, case["trials"] + 1)]


def trial_key(trial):
    return trial["caseId"], trial["trialIndex"]


def timestamp(value):
    match = re.fullmatch(r"(\d{4}-\d\d-\d\d)T([01]\d|2[0-3]):([0-5]\d):([0-5]\d)(?:\.(\d+))?Z", value)
    require(match is not None, "utc_required")
    day, hours, minutes, seconds, fraction = match.groups()
    whole = date.fromisoformat(day).toordinal() * 86400 + int(hours) * 3600 + int(minutes) * 60 + int(seconds)
    return Fraction(whole) + (Fraction(int(fraction), 10**len(fraction)) if fraction else 0)


class MissingEvidence(ValueError):
    pass


class Package:
    def __init__(self, root=EXAMPLES):
        self.root = Path(root).resolve()
        self.schema = parse((ADEAP / "schemas/protocol.schema.json").read_text(encoding="utf-8"))
        Draft202012Validator.check_schema(self.schema)
        self.spec = {
            "protocolVersion": "0.7", "kind": "SpecRevision", "specId": "urn:adeap:spec:0.7",
            "revision": SPEC_REVISION, "schemaDigest": digest(self.schema),
            "normativeDocumentDigest": "sha256:" + hashlib.sha256((ADEAP / "protocol.md").read_bytes()).hexdigest(),
        }
        self.defs = self.schema["$defs"]
        pending = [self.schema]
        while pending:
            node = pending.pop()
            if isinstance(node, dict):
                if "$ref" in node:
                    require(node["$ref"].startswith("#/$defs/") and node["$ref"].split("/")[-1] in self.defs,
                            "unresolved_core_schema_reference")
                pending.extend(node.values())
            elif isinstance(node, list):
                pending.extend(node)
        self.kinds = {item["$ref"].split("/")[-1] for item in self.schema["oneOf"]}
        self.documents = {path.resolve(): parse(path.read_text(encoding="utf-8"))
                          for path in self.root.rglob("*.json")}
        self.raw_files = {path.resolve(): path.read_bytes() for path in self.root.rglob('*') if path.is_file()}
        self.unavailable = set()
        self.checked_refs = set()
        self.check_evidence = {}
        self.unsupported_checks = set()
        self.claim_mismatches = []

    def validate(self, value, kind=None):
        kind = kind or ("ImplementationSupport" if "implementationId" in value else value.get("kind"))
        require(kind in self.defs, "unsupported_document_kind")
        Draft202012Validator({"$defs": self.defs, "$ref": "#/$defs/" + kind},
                            format_checker=FormatChecker()).validate(value)

    def path(self, containing, uri):
        parts = urlsplit(uri)
        relative = unquote(parts.path, errors="strict")
        require(relative and not (parts.scheme or parts.netloc or parts.query or parts.fragment)
                and not relative.startswith(("/", "\\")) and not re.search(r"[:\\\x00-\x1f]", relative),
                "nonlocal_artifact_uri")
        path = (Path(containing).parent / relative).resolve()
        require(path.is_relative_to(self.root), "artifact_outside_examples")
        return path

    def document(self, path, kind=None):
        path = Path(path).resolve()
        if path in self.unavailable or path not in self.documents:
            raise MissingEvidence("artifact_missing")
        value = self.documents[path]
        if kind:
            self.validate(value, kind)
            if kind in self.kinds:
                require(value.get("kind") == kind, "artifact_kind_mismatch")
        return value

    def ref(self, containing, reference, kind=None):
        path = self.path(containing, reference["uri"])
        value = self.document(path, kind)
        require(digest(value) == reference["digest"], "artifact_digest_mismatch")
        self.checked_refs.add((Path(containing), path))
        return path, value

    def agent_link(self, containing, member, group_id):
        link = member["agent"]
        path = self.path(containing, link["uri"])
        agent = self.document(path, "AgentDefinition")
        require(agent["agentId"] == link["agentId"], "member_agent_identity_mismatch")
        check_group_member_type(member, agent["agentType"], agent["parameters"], group_id)
        self.checked_refs.add((Path(containing), path))
        return agent

    def check_spec(self, containing, reference):
        _, spec = self.ref(containing, reference, "SpecRevision")
        require(spec == self.spec, "unsupported_spec_revision")

    def manifest_definition(self, containing, manifest):
        self.check_spec(containing, manifest["spec"])
        path = self.path(containing, manifest["definition"]["uri"])
        target = manifest["target"]
        agent = target["kind"] == "agent"
        definition = self.document(path, "AgentDefinition" if agent else "AgentGroupDefinition")
        require(definition["agentId" if agent else "groupId"] == target["id"], "manifest_definition_identity_mismatch")
        require(path == (Path(containing).parent / "agent.definition.json").resolve(), "manifest_definition_wrong_location")
        self.checked_refs.add((Path(containing), path))

    def raw(self, containing, reference):
        path = self.path(containing, reference["uri"])
        if path in self.unavailable or path not in self.raw_files:
            raise MissingEvidence("artifact_missing")
        value = self.raw_files[path]
        require("sha256:" + hashlib.sha256(value).hexdigest() == reference["digest"],
                "raw_artifact_digest_mismatch")
        self.checked_refs.add((Path(containing), path))
        return value

    def references(self, value, shape):
        if not isinstance(shape, dict):
            return
        if shape.get("x-adeap-bytes"):
            yield value, None, True
            return
        if "$ref" in shape:
            name = shape["$ref"].split("/")[-1]
            if name in ("Ref", "ArtifactRef"):
                yield value, shape.get("x-adeap-type"), False
                return
            yield from self.references(value, self.defs[name])
        for composition in ("allOf", "oneOf", "anyOf"):
            for child in shape.get(composition, []):
                if composition == "allOf" or Draft202012Validator({"$defs": self.defs, **child}).is_valid(value):
                    yield from self.references(value, child)
        if "if" in shape:
            matches = Draft202012Validator({"$defs": self.defs, **shape["if"]}).is_valid(value)
            yield from self.references(value, shape.get("then" if matches else "else"))
        if isinstance(value, dict):
            properties = shape.get("properties", {})
            for key, item in value.items():
                yield from self.references(item, properties.get(key, shape.get("additionalProperties", False)))
        if isinstance(value, list) and "items" in shape:
            for item in value:
                yield from self.references(item, shape["items"])

    def verify_references(self):
        active, complete = set(), set()
        source_archives = {
            self.path(path, value["sourceArchive"]["uri"])
            for path, value in self.documents.items()
            if isinstance(value, dict) and value.get("kind") == "AgentSnapshot" and "sourceArchive" in value
        }

        def visit(path, declared=None):
            require(path not in active, "artifact_reference_cycle")
            if path in complete:
                return
            active.add(path)
            value = self.document(path)
            shape = declared or value.get("kind") if isinstance(value, dict) else declared
            if shape in self.defs:
                self.validate(value, shape)
                if shape == "AgentDefinition" and value["agentType"] == "super-agent":
                    check_coordination_parameters(value["parameters"])
                if shape == "AgentGroupDefinition" and path not in source_archives:
                    members = value["members"]
                    check_group_policy(members, value["policy"])
                    for member in members:
                        self.agent_link(path, member, value["groupId"])
                if shape == "AgentSnapshot":
                    verify_snapshot_configuration(self, path, value)
                if shape == "TaskPlan":
                    check_task_snapshot(self, path, value["targetSnapshot"])
                if shape == "EvalSuite":
                    validate_requirements(value)
                if shape in ("SystemPairedPlan", "WorkflowEvaluationPlan", "EvaluationRegistration",
                             "SuperAgentWorkflowRecord", "ActivationDecision") and "spec" in value:
                    self.check_spec(path, value["spec"])
                if shape == "SuperAgentWorkflowRecord":
                    for request in value["requests"]:
                        if "acceptanceRule" in request:
                            check_business_rule(self, path, request, request["acceptanceRule"])
                    for row in value.get("requestRevisions", []):
                        terms = row["terms"]
                        check_business_rule(self, path, terms, terms["acceptanceRule"])
                if shape == "SystemPairedPlan":
                    for case in value["cases"]:
                        for request in case["requests"]:
                            check_business_rule(self, path, request, request["rule"])
                if shape == "AgentManifest":
                    self.manifest_definition(path, value)
                for reference, target_kind, raw in self.references(value, self.defs[shape]):
                    if raw:
                        self.raw(path, reference)
                    elif shape == "AgentSnapshot" and reference is value.get("sourceArchive"):
                        expected = "AgentDefinition" if value["target"]["kind"] == "agent" else "AgentGroupDefinition"
                        _, source_archive = self.ref(path, reference, expected)
                        identity_field = "agentId" if expected == "AgentDefinition" else "groupId"
                        require(source_archive[identity_field] == value["target"]["id"], "source_archive_target_mismatch")
                    else:
                        target, _ = self.ref(path, reference, target_kind)
                        visit(target, target_kind)
            active.remove(path)
            complete.add(path)

        for path, value in self.documents.items():
            if isinstance(value, dict) and value.get("protocolVersion"):
                declared = "ImplementationSupport" if "implementationId" in value else value.get("kind")
                self.validate(value, declared)
                visit(path, declared)
        return len(complete), len(self.checked_refs)

    def rehash_references(self):
        """Rehash synthetic dependencies without changing their semantic claims."""
        finished, active = set(), set()

        def update(path, declared=None):
            if path in self.unavailable or path not in self.documents or path in finished:
                return
            require(path not in active, "artifact_reference_cycle")
            active.add(path)
            value = self.documents[path]
            shape = declared or value.get("kind") if isinstance(value, dict) else declared
            if shape in self.defs:
                for reference, target_kind, raw in self.references(value, self.defs[shape]):
                    target = self.path(path, reference["uri"])
                    if target in self.unavailable:
                        continue
                    if raw:
                        if target in self.raw_files:
                            reference["digest"] = "sha256:" + hashlib.sha256(self.raw_files[target]).hexdigest()
                    elif target in self.documents:
                        update(target, target_kind)
                        reference["digest"] = digest(self.documents[target])
            active.remove(path)
            finished.add(path)

        for path, value in self.documents.items():
            if isinstance(value, dict) and value.get("kind") in self.kinds:
                update(path)


def validate_jcs():
    vectors = parse((ADEAP / "schemas/jcs-vectors.json").read_text(encoding="utf-8"))["vectors"]
    for vector in vectors:
        try:
            actual = canonical(parse(vector["input"])).decode("utf-8")
        except (ValueError, UnicodeError, OverflowError):
            require(vector.get("invalid"), "valid_jcs_vector_rejected")
        else:
            require(not vector.get("invalid") and actual == vector["canonical"], "jcs_vector_mismatch")
    return len(vectors)


def snapshot(package, containing, ref):
    path, document = package.ref(containing, ref, "AgentSnapshot")
    verify_snapshot_configuration(package, path, document)
    return path, document, document["effectiveConfiguration"]


def check_coordination_parameters(parameters):
    rules = {(rule["sourceId"], rule["eventType"]) for rule in parameters["eventRules"]}
    require(len(rules) == len(parameters["eventRules"]), "duplicate_coordination_event_rule")
    if "controlPolicy" in parameters:
        require(all("contract" in rule for rule in parameters["eventRules"]), "missing_event_contract")
        require(not parameters["controlPolicy"]["maxDelegationDepth"]
                or parameters.get("workflow", {}).get("conversationOperations"), "delegation_without_authority")
    workers = {worker["workerId"] for worker in parameters["workers"]}
    require(len(workers) == len(parameters["workers"]), "duplicate_coordination_worker")
    if policy := parameters.get("behaviorPolicy"):
        require(set(policy["workerOrder"]) == workers, "wrong_behavior_worker_order")
        if window := policy.get("window"):
            require("controlPolicy" in parameters and "hostAccess" in parameters, "missing_window_binding")
            if "discovered" in window["sourceOrder"]:
                require({"discoverAgents", "startTask"} <= set(parameters["hostAccess"]["operations"]),
                        "missing_discovery_permissions")


def check_group_member_type(member, agent_type, parameters, group_id):
    require(agent_type != "memory-agent", "memory_agent_cannot_execute_business")
    is_coordinator = member.get("role") == "coordinator"
    require(is_coordinator == (agent_type == "super-agent"), "group_member_role_type_mismatch")
    if is_coordinator:
        require(not member["writeScope"], "group_coordinator_cannot_write")
        owner_target = {"kind": "group", "id": group_id}
        require(all(worker["target"] == owner_target for worker in parameters["workers"]
                    if worker.get("binding") == "owner-group"), "coordination_worker_owner_group_mismatch")


def check_group_policy(members, policy):
    member_ids = {member["memberId"] for member in members}
    require(len(member_ids) == len(members), "duplicate_group_member")
    coordinator_ids = {member["memberId"] for member in members if member.get("role") == "coordinator"}
    require(len(coordinator_ids) <= 1, "duplicate_group_coordinator")
    require(bool(member_ids - coordinator_ids), "group_execution_member_required")
    selected = {policy["submitBy"], *policy["delegateBy"]}
    require(selected <= member_ids, "group_policy_member_unknown")
    require(not selected & coordinator_ids, "group_policy_coordinator_cannot_execute")


def check_task_snapshot(package, path, reference):
    _, selected, config = snapshot(package, path, reference)
    require(config.get("agentType") != "super-agent", "super_agent_cannot_be_task_target")
    require(config.get("agentType") != "memory-agent", "memory_agent_cannot_execute_business")
    return selected, config


def verify_snapshot_configuration(package, path, document):
    config = document["effectiveConfiguration"]
    settings = config["settings"]
    if document["target"]["kind"] == "agent":
        prompt = settings["prompt"]
        _, templates = package.ref(path, prompt["templates"], "PromptTemplates")
        available = [template["templateId"] for template in templates["templates"]]
        require(all(available.count(selected) == 1 for selected in prompt["templateIds"]), "snapshot_prompt_template_unresolved")
        if config["agentType"] == "super-agent":
            parameters = settings["parameters"]
            check_coordination_parameters(parameters)
            for worker in parameters["workers"]:
                if worker.get("binding") == "owner-group":
                    continue
                _, selected = package.ref(path, worker["snapshot"], "AgentSnapshot")
                require(selected["target"] == worker["target"], "coordination_worker_identity_mismatch")
                require(selected["effectiveConfiguration"].get("agentType") != "memory-agent",
                        "memory_agent_cannot_execute_business")
                require(selected["effectiveConfiguration"].get("agentType") != "super-agent",
                        "super_agent_cannot_be_coordination_worker")
        return
    members = settings["members"]
    check_group_policy(members, settings["policy"])
    for member in members:
        _, selected = package.ref(path, member["snapshot"], "AgentSnapshot")
        require(selected["target"]["kind"] == "agent", "group_member_snapshot_not_agent")
        require(selected["target"]["id"] == member["agentId"], "group_member_agent_identity_mismatch")
        selected_config = selected["effectiveConfiguration"]
        check_group_member_type(member, selected_config["agentType"], selected_config["settings"]["parameters"],
                                document["target"]["id"])
        for scope in member["writeScope"]:
            normalized_scope(scope)


def normalized_scope(value):
    return workspace_path_label(value, allow_directory=True, reason="invalid_write_scope")


def scope_within(child, parent):
    child, parent = normalized_scope(child), normalized_scope(parent)
    return child == parent or parent.endswith("/") and child.startswith(parent)


def check_group_publication(package, draft_path, draft, snapshot_path, reference):
    package.validate(draft, "AgentGroupDefinition")
    path, published, config = snapshot(package, snapshot_path, reference)
    require(published["target"] == {"kind": "group", "id": draft["groupId"]}, "group_publication_identity_mismatch")
    check_group_policy(draft["members"], draft["policy"])
    authored = {member["memberId"]: member for member in draft["members"]}
    members = config["settings"]["members"]
    require(authored.keys() == {member["memberId"] for member in members}, "group_publication_members_mismatch")
    for member in members:
        definition = authored[member["memberId"]]
        agent = package.agent_link(draft_path, definition, draft["groupId"])
        _, pin = package.ref(path, member["snapshot"], "AgentSnapshot")
        require(pin["target"]["id"] == agent["agentId"], "group_publication_member_identity_mismatch")
        require(member.get("role") == definition.get("role"), "group_publication_role_mismatch")
        require(all(any(scope_within(child, parent) for parent in definition["writeScope"])
                    for child in member["writeScope"]), "group_publication_scope_expanded")
    return "pass", "group_publication_valid"


def check_task_plan(package, path, plan):
    package.validate(plan, "TaskPlan")
    target, config = check_task_snapshot(package, path, plan["targetSnapshot"])
    members = {member["memberId"]: member for member in plan["members"]}
    require(len(members) == len(plan["members"]), "duplicate_task_member")
    require(len({member["instanceId"] for member in members.values()}) == len(members), "duplicate_instance_id")
    require(REVIEW_CHECK_ID not in plan["requiredChecks"]
            and all(check["checkId"] != REVIEW_CHECK_ID for check in plan["checkRules"]), "check_id_role_conflict")
    if target["target"]["kind"] == "group":
        group_members = config["settings"]["members"]
        require(not any(member["memberId"] in members for member in group_members if member.get("role") == "coordinator"),
                "group_coordinator_cannot_execute_task")
        allowed = {member["memberId"]: member for member in group_members if member.get("role") != "coordinator"}
        policy = config["settings"]["policy"]
        require("reviewer" not in plan or "execution" in policy and plan["reviewer"] in members,
                "workflow_reviewer_not_selected")
        require(plan["submitBy"] == policy["submitBy"], "submission_not_authorized")
        require(set(policy["requiredChecks"]) <= set(plan["requiredChecks"]), "submission_checks_omitted")
        if policy["selection"] == "all":
            require(set(members) == set(allowed), "required_group_members_missing")
        for member_id, member in members.items():
            require(member_id in allowed and member["snapshot"]["digest"] == allowed[member_id]["snapshot"]["digest"],
                    "member_not_in_target_snapshot")
            require(all(any(scope_within(child, parent) for parent in allowed[member_id]["writeScope"])
                        for child in member["writeScope"]), "write_scope_expanded")
        delegates = set(policy["delegateBy"])
    else:
        require("reviewer" not in plan, "workflow_reviewer_not_selected")
        require(len(members) == 1 and next(iter(members.values()))["snapshot"]["digest"] == plan["targetSnapshot"]["digest"],
                "single_baseline_has_additional_agent")
        delegates = set(members)
    require(plan["submitBy"] in members, "submitter_not_selected")
    for action in plan["delegations"]:
        require(action["from"] in delegates and action["from"] in members and action["to"] in members,
                "delegation_not_authorized")
        require(action["from"] != action["to"], "self_delegation")
        require(all(any(scope_within(child, parent) for parent in members[action["to"]]["writeScope"])
                    for child in action["writeScope"]), "delegation_scope_expanded")
    for member in members.values():
        snapshot(package, path, member["snapshot"])
        for scope in member["writeScope"]:
            normalized_scope(scope)
    checks = [row["checkId"] for row in plan["checkRules"]]
    require(len(set(checks)) == len(checks) and set(plan["requiredChecks"]) <= set(checks), "invalid_check_bindings")
    contract = config["capability"]["inputSchema"]
    # Never resolve network references supplied by a package.
    from referencing import Registry
    from referencing.exceptions import Unresolvable
    from jsonschema.exceptions import SchemaError
    try:
        Draft202012Validator.check_schema(contract)
        valid = Draft202012Validator(contract, registry=Registry(), format_checker=FormatChecker()).is_valid(plan["input"])
    except (SchemaError, Unresolvable) as error:
        raise ValueError("unsupported_input_contract") from error
    require(valid, "task_input_mismatch")
    return "pass", "task_plan_valid"


def check_checkpoint(package, checkpoint, plan, plan_path, previous=None, action=None):
    package.validate(checkpoint, "TaskCheckpoint")
    artifact_set_digest(checkpoint["artifacts"])
    require(checkpoint["taskId"] == plan["taskId"] and checkpoint["planDigest"] == digest(plan)
            and checkpoint["snapshotDigest"] == plan["targetSnapshot"]["digest"], "checkpoint_scope_mismatch")
    _, _, config = snapshot(package, plan_path, plan["targetSnapshot"])
    execution = config["settings"].get("policy", {}).get("execution")
    if execution is not None:
        require("reworkRounds" in checkpoint, "checkpoint_rework_rounds_missing")
        require(checkpoint["reworkRounds"] <= execution["maxReworkRounds"], "workflow_rework_limit_exceeded")
    else:
        require(checkpoint.get("reworkRounds", 0) == 0, "checkpoint_rework_without_policy")
    if previous:
        package.validate(previous, "TaskCheckpoint")
        require(all(previous[key] == checkpoint[key] for key in ("taskId", "planDigest", "snapshotDigest")),
                "checkpoint_scope_mismatch")
        require(checkpoint["sequence"] > previous["sequence"], "checkpoint_sequence_regressed")
        if execution is not None:
            require("reworkRounds" in previous, "checkpoint_rework_rounds_missing")
            require(checkpoint["reworkRounds"] >= previous["reworkRounds"], "resume_reset_rework_rounds")
        for metric in METRICS:
            old, new = previous["used"][metric], checkpoint["used"][metric]
            require(old is None or new is not None and new >= old, "resume_reset_usage")
        for metric in ("modelRequests", "toolCalls", "inputTokens", "outputTokens"):
            old, new = previous["used"][metric], checkpoint["used"][metric]
            require(old is None or new is None or new + checkpoint["pending"][metric] >= old + previous["pending"][metric],
                    "unproven_reservation_release")
        old_inputs = {entry["inputId"]: entry for entry in previous["inputs"]}
        current_inputs = {entry["inputId"]: entry for entry in checkpoint["inputs"]}
        require(set(old_inputs) <= set(current_inputs), "resume_dropped_input")
        for input_id, old in old_inputs.items():
            new = current_inputs[input_id]
            require(new["memberId"] == old["memberId"] and new["maxModelRounds"] == old["maxModelRounds"], "resume_changed_input_limit")
            require(new["modelRequests"] >= old["modelRequests"], "resume_reset_input_usage")
            require(new["modelRequests"] + new["pendingModelRequests"] >= old["modelRequests"] + old["pendingModelRequests"],
                    "unproven_input_reservation_release")
        current_operations = {entry["operationId"]: entry for entry in checkpoint["operations"]}
        for old in previous["operations"]:
            if old["state"] in ("unknown", "pending"):
                require(old["operationId"] in current_operations, "resume_dropped_unresolved_operation")
                new = current_operations[old["operationId"]]
                require(new["toolId"] == old["toolId"] and new["effect"] == old["effect"], "resume_changed_operation_identity")
                require(new["state"] in ("unknown", "pending") or "result" in new, "unproven_operation_resolution")
    for metric in METRICS:
        used = checkpoint["used"][metric]
        pending = checkpoint["pending"].get(metric, 0)
        if used is not None:
            require(used + pending <= plan["budget"][metric], "shared_budget_exceeded")
    require(len({entry["inputId"] for entry in checkpoint["inputs"]}) == len(checkpoint["inputs"]), "duplicate_input")
    require(len({entry["operationId"] for entry in checkpoint["operations"]}) == len(checkpoint["operations"]),
            "duplicate_operation")
    ceilings = {m["memberId"]: snapshot(package, plan_path, m["snapshot"])[2]["settings"]["maxModelRounds"]
                for m in plan["members"]}
    for entry in checkpoint["inputs"]:
        require(entry["maxModelRounds"] <= ceilings.get(entry["memberId"], 0), "input_limit_above_snapshot")
        require(entry["modelRequests"] + entry["pendingModelRequests"] <= entry["maxModelRounds"], "input_rounds_exceeded")
    if action:
        operation = next((entry for entry in checkpoint["operations"] if entry["operationId"] == action.get("operationId")), None)
        if action["type"] == "retry":
            require(operation is not None, "unknown_retry_operation")
            require(checkpoint["used"]["toolCalls"] is not None
                    and checkpoint["used"]["toolCalls"] + checkpoint["pending"]["toolCalls"] < plan["budget"]["toolCalls"],
                    "shared_tool_budget_exhausted")
            # Only the operational replay verifies provider proofs and physical attempts.
            require(operation["effect"] != "write" or operation["state"] == "not_started",
                    "unknown_write_must_be_reconciled")
        if action["type"] == "send_model":
            input_state = next(entry for entry in checkpoint["inputs"] if entry["inputId"] == action["inputId"])
            require(input_state["modelRequests"] + input_state["pendingModelRequests"] < input_state["maxModelRounds"],
                    "input_rounds_exhausted")
            require(checkpoint["used"]["modelRequests"] is not None
                    and checkpoint["used"]["modelRequests"] + checkpoint["pending"]["modelRequests"] < plan["budget"]["modelRequests"],
                    "shared_model_budget_exhausted")
    return "pass", "checkpoint_valid"


def check_receipt(package, receipt_path, receipt, check, result, rule_containing, independent=True, trusted=None,
                  expected_review=None):
    rule_binding = check["rule"]
    supported = CHECKERS
    checker_key = rule_binding["checkerId"], rule_binding["version"]
    if checker_key not in supported:
        package.unsupported_checks.add(checker_key)
        return "unsupported"
    try:
        _, rule = package.ref(rule_containing, rule_binding["configuration"], supported[checker_key])
    except MissingEvidence:
        return "unknown"
    except ValidationError:
        package.unsupported_checks.add(checker_key)
        return "unsupported"
    if receipt is None:
        return "unknown"
    artifact_digest = artifact_set_digest(result["artifacts"])
    require(receipt["taskId"] == result["taskId"] and receipt["artifactSetDigest"] == artifact_digest,
            "check_artifact_mismatch")
    require(receipt["checkId"] == check["checkId"] and receipt["checkerId"] == rule_binding["checkerId"]
            and receipt["checkerVersion"] == rule_binding["version"], "checker_rule_mismatch")
    if independent and not receipt["independent"]:
        return "unknown"
    states = []
    for reference in receipt["evidence"]:
        try:
            _, raw = package.ref(receipt_path, reference, "CheckEvidence")
        except MissingEvidence:
            states.append("unknown")
            continue
        package.check_evidence.setdefault(result["taskId"], set()).add(reference["digest"])
        if (raw.get("taskId") != result["taskId"] or raw.get("artifactSetDigest") != artifact_digest
                or raw.get("checkerId") != receipt["checkerId"]
                or raw.get("checkerVersion") != receipt["checkerVersion"]
                or independent and raw.get("independent") is not True
                or trusted is not None and reference["digest"] not in trusted):
            states.append("unknown")
            continue
        if expected_review is not None:
            if "review" not in raw:
                states.append("unknown")
                continue
            require(raw["review"] == expected_review, "workflow_review_evidence_actor_mismatch")
        if supported[checker_key] == "JsonEqualsRule":
            try:
                observation = select(raw, rule["pointer"])
            except (KeyError, IndexError, TypeError):
                states.append("unknown")
            else:
                states.append("pass" if canonical(observation) == canonical(rule["expected"]) else "fail")
            continue
        process = raw.get("process", {})
        if process.get("invocationDigest") != digest(rule["invocation"]):
            states.append("unknown")
            continue
        if not process.get("completed") or process.get("timedOut") or process.get("exitCode") is None:
            states.append("unknown")
            continue
        if process["exitCode"] != rule["successExitCode"]:
            states.append("fail")
            continue
        try:
            payload = package.raw(package.path(receipt_path, reference["uri"]), raw["output"])
        except (MissingEvidence, KeyError):
            states.append("unknown")
            continue
        if rule["format"] == "process":
            states.append("pass")
            continue
        if raw["output"]["mediaType"] != "application/xml":
            states.append("unknown")
            continue
        try:
            require(b"<!DOCTYPE" not in payload.upper() and b"<!ENTITY" not in payload.upper(),
                    "unsupported_xml_declaration")
            root = ElementTree.fromstring(payload)
            cases = list(root.iter("test-case"))
            names = [case.get("fullname") for case in cases]
            outcomes = [case.get("result") for case in cases]
            known = {"Passed", "Failed", "Skipped", "Inconclusive"}
            valid = (root.tag == "test-run" and len(names) == len(set(names))
                     and all(names) and all(outcome in known for outcome in outcomes)
                     and ("testcasecount" not in root.attrib or int(root.attrib["testcasecount"]) == len(cases))
                     and int(root.attrib["total"]) == len(cases)
                     and int(root.attrib["passed"]) == outcomes.count("Passed")
                     and int(root.attrib["failed"]) == outcomes.count("Failed")
                     and int(root.attrib.get("skipped", "0")) == outcomes.count("Skipped")
                     and int(root.attrib.get("inconclusive", "0")) == outcomes.count("Inconclusive"))
            containers = [root, *root.iter("test-suite")]
            terminal_results = [node.get("result") for node in containers]
            explicit_container_failure = any(
                node.get("result") == "Failed" and node.find("failure") is not None
                for node in containers
            )
        except (ElementTree.ParseError, ValueError, KeyError):
            states.append("unknown")
            continue
        if not valid:
            states.append("unknown")
        elif "Failed" in outcomes or explicit_container_failure:
            states.append("fail")
        elif any(state != "Passed" for state in terminal_results):
            states.append("unknown")
        elif not set(rule["requiredTests"]) <= set(names):
            states.append("unknown")
        elif any(outcomes[names.index(name)] != "Passed" for name in rule["requiredTests"]):
            states.append("unknown")
        else:
            states.append("pass")
    actual = "fail" if "fail" in states else "unknown" if not states or "unknown" in states else "pass"
    # The assertion is recomputed from raw facts. A wrong claimed status cannot turn failure into success.
    if actual != receipt["status"]:
        package.claim_mismatches.append((result["taskId"], receipt["checkId"]))
    return actual


def task_receipts(package, path, result):
    receipts = {}
    artifacts_digest = artifact_set_digest(result["artifacts"])
    for reference in result["checks"]:
        try:
            receipt_path, receipt = package.ref(path, reference, "CheckReceipt")
        except MissingEvidence:
            continue
        require(receipt["checkId"] != REVIEW_CHECK_ID, "check_id_role_conflict")
        require(receipt["checkId"] not in receipts, "duplicate_check_receipt")
        require(receipt["taskId"] == result["taskId"]
                and receipt["artifactSetDigest"] == artifacts_digest, "check_artifact_mismatch")
        receipts[receipt["checkId"]] = receipt_path, receipt
    return receipts


def task_status(package, path, result, case=None, suite_path=None, required_checks=(), trusted=None):
    package.validate(result, "TaskResult")
    plan_path, plan = package.ref(path, result["plan"], "TaskPlan")
    check_task_plan(package, plan_path, plan)
    require(result["taskId"] == plan["taskId"] and result["snapshot"]["digest"] == plan["targetSnapshot"]["digest"],
            "task_snapshot_mismatch")
    snapshot_path, _, config = snapshot(package, path, result["snapshot"])
    require(result["actualConfigurationDigest"] == digest(config), "actual_configuration_mismatch")
    Draft202012Validator(config["capability"]["inputSchema"]).validate(plan["input"])
    if case is not None:
        require(canonical(plan["input"]) == canonical(case["input"])
                and plan["initialState"]["digest"] == case["initialState"]["digest"], "trial_input_mismatch")
    artifacts_digest = artifact_set_digest(result["artifacts"])
    require(result["submission"]["artifactSetDigest"] == artifacts_digest, "submission_artifact_mismatch")
    committed = result["submission"]["status"] == "committed"
    if committed:
        require(result["submission"]["by"] == plan["submitBy"], "submission_not_authorized")
        Draft202012Validator(config["capability"]["outputSchema"]).validate(result["output"])
    material_complete = True
    for artifact, filename, resolved_label in artifact_files(path, result["artifacts"]):
        require(any(scope_within(artifact["path"], scope) and scope_within(resolved_label, scope)
                    for member in plan["members"] for scope in member["writeScope"]),
                "final_artifact_outside_write_scope")
        if filename in package.unavailable or filename not in package.raw_files:
            material_complete = False
            continue
        require("sha256:" + hashlib.sha256(package.raw_files[filename]).hexdigest() == artifact["digest"],
                "final_artifact_bytes_mismatch")
    try:
        run_path, raw_run = package.ref(path, result["run"], "RunRecord")
    except MissingEvidence:
        run = None
    else:
        run = {**raw_run, "_evidenceDigest": result["run"]["digest"], "_path": run_path}
        require(run["taskId"] == result["taskId"] and run["planDigest"] == digest(plan)
                and run["snapshotDigest"] == result["snapshot"]["digest"]
                and run["actualConfigurationDigest"] == result["actualConfigurationDigest"]
                and run["inputDigest"] == digest(plan["input"])
                and run["initialStateDigest"] == plan["initialState"]["digest"]
                and run["outputDigest"] == digest(result["output"]), "run_scope_mismatch")
        require(run["artifactSetDigest"] == artifacts_digest and run["submission"] == result["submission"],
                "run_submission_mismatch")
        require(run["usage"] == result["usage"] and run["usageComplete"] == result["usageComplete"], "run_usage_mismatch")
        require(run["budget"] == plan["budget"], "run_budget_mismatch")
        require(timestamp(run["acceptedAt"]) <= timestamp(run["completedAt"]), "run_time_order_invalid")
        if run["startedAt"] is not None:
            require(timestamp(run["acceptedAt"]) <= timestamp(run["startedAt"]) <= timestamp(run["completedAt"]),
                    "run_time_order_invalid")
        require((timestamp(run["deadlineAt"]) - timestamp(run["acceptedAt"])) * 1000 == plan["budget"]["elapsedMs"],
                "run_deadline_mismatch")
        elapsed = (timestamp(run["completedAt"]) - timestamp(run["acceptedAt"])) * 1000
        require(result["usage"]["elapsedMs"] is None
                or result["usage"]["elapsedMs"] == (elapsed.numerator + elapsed.denominator - 1) // elapsed.denominator,
                "end_to_end_duration_mismatch")
    receipts = task_receipts(package, path, result)
    rules = {check["checkId"]: check for check in plan["checkRules"]}
    require(len(rules) == len(plan["checkRules"]) and set(rules) == set(plan["requiredChecks"]),
            "host_check_rules_mismatch")
    if case is not None:
        require(len({check["checkId"] for check in case["checks"]}) == len(case["checks"]), "duplicate_case_check")
        require(not set(rules) & {check["checkId"] for check in case["checks"]}, "check_id_role_conflict")
        require(all(check["checkId"] != REVIEW_CHECK_ID for check in case["checks"]), "check_id_role_conflict")
    public_states = [
        check_receipt(package, *receipts.get(check_id, (None, None)), rules[check_id], result, plan_path, False, trusted)
        for check_id in plan["requiredChecks"]
    ]
    if committed and "fail" in public_states:
        raise ValueError("host_committed_without_required_checks")
    states = []
    if case is not None:
        known_ids = {check["checkId"] for check in case["checks"]}
        require(set(required_checks) <= known_ids, "policy_check_missing")
        for check in case["checks"]:
            if check["required"] or check["checkId"] in required_checks:
                pair = receipts.get(check["checkId"])
                states.append(check_receipt(package, *(pair or (None, None)), check, result, suite_path, True, trusted))
    if run is None or trusted is not None and run["_evidenceDigest"] not in trusted:
        return ("fail" if "fail" in states else "unknown"), plan, run
    workflow = check_workflow_review(package, snapshot_path, config["settings"].get("policy", {}),
                                     plan_path, plan, result, run, trusted, check_receipt=check_receipt,
                                     artifact_set_digest=artifact_set_digest, scope_within=scope_within,
                                     missing_evidence=MissingEvidence)
    require(not committed or workflow != "fail", "host_committed_without_required_review")
    # Independently known failures retain their force when some workflow evidence is missing.
    if "fail" in states:
        return "fail", plan, run
    valid_delivery = (committed and material_complete and run["admitted"] and not run["notStarted"] and run["effectsSettled"]
                      and not run["noDelivery"] and workflow == "pass" and all(state == "pass" for state in public_states))
    if valid_delivery and (case is None or states and all(state == "pass" for state in states)):
        return "pass", plan, run
    if (run["notStarted"] and not committed and not result["artifacts"]
            and not result["checks"] and all(result["usage"][metric] == 0 for metric in METRICS if metric != "elapsedMs")):
        return "not_started", plan, run
    if (not committed and not run["notStarted"] and run["admitted"] and run["terminalObserved"] and run["noDelivery"]
            and run["effectsSettled"] and timestamp(run["completedAt"]) >= timestamp(run["deadlineAt"])):
        return "fail", plan, run
    return "unknown", plan, run


def report_trials(package, path, report, required_checks=(), trusted=None):
    package.validate(report, "EvalReport")
    suite_path, suite = package.ref(path, report["suite"], "EvalSuite")
    validate_requirements(suite, required_checks)
    require(len({case["caseId"] for case in suite["cases"]}) == len(suite["cases"]), "duplicate_suite_case")
    require(list(map(trial_key, report["trials"])) == planned_keys(suite), "planned_trials_missing_or_reordered")
    case_by_id = {case["caseId"]: case for case in suite["cases"]}
    outcomes = []
    used_tasks = set()
    for trial in report["trials"]:
        try:
            result_path, result = package.ref(path, trial["result"], "TaskResult")
        except MissingEvidence:
            outcomes.append((trial_key(trial), "unknown", None, None, None))
            continue
        require(result["taskId"] not in used_tasks, "reused_trial_execution")
        used_tasks.add(result["taskId"])
        require(result["snapshot"]["digest"] == report["snapshot"]["digest"], "report_actual_snapshot_mismatch")
        try:
            status, plan, run = task_status(package, result_path, result, case_by_id[trial["caseId"]], suite_path,
                                            required_checks, trusted)
        except MissingEvidence:
            status, plan, run = "unknown", None, None
        outcomes.append((trial_key(trial), status, result, plan, run))
    return suite, outcomes


def participant_observation(package, result_path, plan, run, state):
    closure = run.get("dispatchClosure")
    actual = run["participants"]
    if run["notStarted"]:
        return "match" if state == "not_started" and not actual and closure is None else "mismatch"
    plan_path = package.path(result_path, package.document(result_path)["plan"]["uri"])
    expected = []
    for member in plan["members"]:
        _, _, config = snapshot(package, plan_path, member["snapshot"])
        expected.append({"memberId": member["memberId"], "instanceId": member["instanceId"],
                         "snapshotDigest": member["snapshot"]["digest"], "configurationDigest": digest(config),
                         "model": config["settings"]["model"]})
    submitter = next(entry for entry in expected if entry["memberId"] == plan["submitBy"])
    actual_ids = {entry["memberId"] for entry in actual}
    if actual != [entry for entry in expected if entry["memberId"] in actual_ids] or run["model"] != submitter["model"]:
        return "mismatch"
    unobserved = {entry["memberId"]: entry["instanceId"] for entry in expected if entry["memberId"] not in actual_ids}
    if closure is None:
        return "missing" if unobserved else "match"
    if (state not in ("fail", "unknown")
            or not timestamp(run["startedAt"]) <= timestamp(closure["closedAt"]) <= timestamp(run["completedAt"])):
        return "mismatch"
    entries = closure["neverStartedMembers"]
    never_started = {entry["memberId"]: entry["instanceId"] for entry in entries}
    if (len(never_started) != len(entries) or plan["submitBy"] in never_started
            or any(unobserved.get(member) != instance for member, instance in never_started.items())):
        return "mismatch"
    for event in run.get("workflowReview", {}).get("events", []):
        if (event["kind"] == "review" and event["reviewer"]["memberId"] in never_started
                or never_started.keys() & set(event.get("rework", {}).get("members", []))):
            return "mismatch"
    return "match" if state == "fail" and never_started == unobserved else "missing"


def observed_usage(run):
    usage = dict(run["usage"])
    elapsed = (timestamp(run["completedAt"]) - timestamp(run["acceptedAt"])) * 1000
    usage["elapsedMs"] = (elapsed.numerator + elapsed.denominator - 1) // elapsed.denominator
    return usage


def hard_checks(package, report_path, suite, trials, required, trusted=None):
    cases = {case["caseId"]: case for case in suite["cases"]}
    failed = missing = False
    for (case_id, _), _, result, plan, run in trials:
        if result is None or plan is None or trusted is not None and (run is None or run["_evidenceDigest"] not in trusted):
            missing |= bool(required)
            continue
        if run is not None:
            usage = observed_usage(run)
            failed |= any(usage[metric] is not None and usage[metric] > plan["budget"][metric]
                          for metric in METRICS)
            missing |= trusted is not None and (not run["usageComplete"] or any(value is None for value in usage.values()))
        result_path = next(path for path, value in package.documents.items() if value is result)
        suite_path = package.path(report_path, package.document(report_path)["suite"]["uri"])
        plan_path = package.path(result_path, result["plan"]["uri"])
        rules = {check["checkId"]: (suite_path, check, True) for check in cases[case_id]["checks"]}
        rules.update({check["checkId"]: (plan_path, check, False) for check in plan["checkRules"]})
        receipts = task_receipts(package, result_path, result)
        for check_id in required:
            if check_id not in rules:
                missing = True
                continue
            containing, rule, independent = rules[check_id]
            state = check_receipt(package, *receipts.get(check_id, (None, None)), rule, result, containing, independent, trusted)
            failed |= state == "fail"
            missing |= state not in ("pass", "fail")
    return failed, missing


def registered_scope(package, report_path, report, decision, trials, trusted):
    if "registration" not in report:
        return "report_ineligible"
    try:
        path, registration = package.ref(report_path, report["registration"], "EvaluationRegistration")
        package.check_spec(path, registration["spec"])
        for key, kind in (("suite", "EvalSuite"), ("snapshot", "AgentSnapshot"), ("policy", "AcceptancePolicy")):
            package.ref(path, registration[key], kind)
        _, witness = package.ref(path, registration["observation"])
        body = {k: v for k, v in registration.items() if k != "observation"}
        locked = timestamp(registration["lockedAt"])
        if registration["observation"]["digest"] not in trusted:
            return "required_evidence_missing"
        if (witness["registrationDigest"] != digest(body) or timestamp(witness["lockedAt"]) != locked
                or registration["mode"] != "formal" or registration["evaluatorId"] != report["evaluatorId"]
                or any(registration[k]["digest"] != report[k]["digest"] for k in ("suite", "snapshot"))
                or registration["policy"]["digest"] != decision["policy"]["digest"]):
            return "report_ineligible"
        for _, _, _, plan, run in trials:
            if plan is None or run is None:
                return "required_evidence_missing"
            if locked >= timestamp(run["acceptedAt"]):
                return "report_ineligible"
            if "budget" in registration and not registration["budget"] == plan["budget"] == run["budget"]:
                return "report_ineligible"
    except (MissingEvidence, KeyError):
        return "required_evidence_missing"
    except (ValidationError, ValueError, TypeError):
        return "report_ineligible"
    return None


def acceptance(package, path, decision, trusted_evidence=()):
    if "purpose" not in decision:
        return "insufficient_evidence", "report_ineligible"
    package.validate(decision, "EvalDecision")
    package.check_evidence = {}
    package.unsupported_checks = set()
    try:
        report_path, report = package.ref(path, decision["report"])
        if report.get("mode") == "formal" and ("registration" not in report or "pairedPlan" in report):
            return "insufficient_evidence", "report_ineligible"
        package.validate(report, "EvalReport")
        _, policy = package.ref(path, decision["policy"], "AcceptancePolicy")
        package.ref(report_path, report["suite"], "EvalSuite")
    except MissingEvidence:
        return "insufficient_evidence", "required_evidence_missing"
    require(policy["suite"]["digest"] == report["suite"]["digest"], "acceptance_suite_mismatch")
    trusted = set(trusted_evidence) if report["mode"] == "formal" else None
    suite, trials = report_trials(package, report_path, report, policy["requiredChecks"], trusted)
    if trusted is not None:
        if decision["purpose"] != "registered_acceptance":
            return "insufficient_evidence", "report_ineligible"
        reason = registered_scope(package, report_path, report, decision, trials, trusted)
        if reason:
            return "insufficient_evidence", reason
    failed, hard_missing = hard_checks(package, report_path, suite, trials, policy.get("hardChecks", []), trusted)
    if failed:
        return "reject", "required_check_failed"
    if report["mode"] == "formal":
        workspaces = set()
        participants_missing = False
        for _, state, result, plan, run in trials:
            if run is None:
                return "insufficient_evidence", "required_evidence_missing"
            result_path = next(p for p, value in package.documents.items() if value is result)
            if (run["mode"] != "formal" or run["_evidenceDigest"] not in trusted
                    or run["isolation"]["initialStateDigest"] != plan["initialState"]["digest"]
                    or not run["isolation"]["scoreInputsHidden"]
                    or run["isolation"]["workspaceId"] in workspaces):
                return "insufficient_evidence", "report_ineligible"
            observation = participant_observation(package, result_path, plan, run, state)
            if observation == "mismatch":
                return "insufficient_evidence", "report_ineligible"
            participants_missing |= observation == "missing"
            workspaces.add(run["isolation"]["workspaceId"])
        if participants_missing:
            return "insufficient_evidence", "required_evidence_missing"
    if package.unsupported_checks:
        return "insufficient_evidence", "unsupported_checker"
    if hard_missing:
        return "insufficient_evidence", "required_evidence_missing"
    for case in suite["cases"]:
        require(0 <= policy["minPassed"] <= case["trials"] and 0 <= policy["minDecided"] <= case["trials"],
                "invalid_acceptance_threshold")
        states = [status for (case_id, _), status, *_ in trials if case_id == case["caseId"]]
        if states.count("pass") + states.count("fail") < policy["minDecided"]:
            return "insufficient_evidence", "unsupported_checker" if package.unsupported_checks else "required_evidence_missing"
        if states.count("pass") < policy["minPassed"]:
            if states.count("pass") + sum(state not in ("pass", "fail") for state in states) >= policy["minPassed"]:
                return "insufficient_evidence", "unsupported_checker" if package.unsupported_checks else "required_evidence_missing"
            return "reject", "pass_threshold_not_met"
    return "accept", "criteria_met"


def quality(pairs):
    limits = {"pass": (1, 1), "fail": (0, 0), "unknown": (0, 1)}
    count_keys = {"pass": "passed", "fail": "failed", "unknown": "unknown"}
    counts = {arm: dict.fromkeys(count_keys.values(), 0) for arm in ("baseline", "candidate")}
    determined = baseline_only = candidate_only = lower = upper = 0
    for pair in pairs:
        baseline, candidate = pair["baseline"], pair["candidate"]
        counts["baseline"][count_keys[baseline]] += 1
        counts["candidate"][count_keys[candidate]] += 1
        determined += baseline != "unknown" and candidate != "unknown"
        baseline_only += baseline == "pass" and candidate == "fail"
        candidate_only += candidate == "pass" and baseline == "fail"
        lower += limits[candidate][0] - limits[baseline][1]
        upper += limits[candidate][1] - limits[baseline][0]
    return {"plannedPairs": len(pairs), "determinedPairs": determined, "baselineOnlyPassed": baseline_only,
            "candidateOnlyPassed": candidate_only, "deltaLowerNumerator": lower, "deltaUpperNumerator": upper, **counts}


def check_snapshot_change(package, path, document):
    package.validate(document, "SnapshotChange")
    _, before, old_config = snapshot(package, path, document["before"])
    _, after, new_config = snapshot(package, path, document["after"])
    require(before["target"] == after["target"] == document["target"], "snapshot_change_target_mismatch")
    changed = deepcopy(old_config)
    for operation in document["changes"]:
        pointer = operation["pointer"]
        if operation["op"] != "add":
            require(canonical(select(changed, pointer)) == canonical(operation["before"]), "change_before_mismatch")
        if operation["op"] == "remove":
            parent = select(changed, pointer.rsplit("/", 1)[0])
            key = pointer.rsplit("/", 1)[1].replace("~1", "/").replace("~0", "~")
            del parent[int(key) if isinstance(parent, list) else key]
        else:
            replace(changed, pointer, operation["after"])
    require(canonical(changed) == canonical(new_config), "snapshot_diff_incomplete")
    return "pass", "snapshot_change_valid"


def check_manifest(package, path, document):
    package.validate(document, "AgentManifest")
    require(document["currentSnapshot"]["digest"] in {ref["digest"] for ref in document["snapshots"]},
            "current_snapshot_not_published")
    for ref in document["snapshots"]:
        _, declared, _ = snapshot(package, path, ref)
        require(declared["target"] == document["target"], "manifest_snapshot_target_mismatch")
    package.manifest_definition(path, document)
    return "pass", "manifest_valid"


def total_usage(trials, trusted=None):
    totals = {}
    for metric in METRICS:
        values = []
        for _, _, result, _, run in trials:
            known = (result is not None and run is not None and run["usageComplete"]
                     and (trusted is None or run["_evidenceDigest"] in trusted))
            values.append(observed_usage(run)[metric] if known else None)
        totals[metric] = sum(values) if all(value is not None for value in values) else None
        require(totals[metric] is None or totals[metric] <= SAFE, "resource_total_overflow")
    return totals


def sign_plan(package, plan_path, plan, suite, require_evidence=False):
    if "significance" not in plan:
        return True
    require(all(case["trials"] == 1 for case in suite["cases"]), "paired_sign_repeated_trials_unsupported")
    try:
        _, holdout = package.ref(plan_path, plan["holdout"], "HoldoutRecord")
    except MissingEvidence:
        return False
    try:
        units_path = package.path(plan_path, plan["holdout"]["uri"])
        _, unit_record = package.ref(units_path, holdout["independentUnits"], "IndependentUnitsRecord")
    except MissingEvidence:
        return False
    units = unit_record["units"]
    if not units:
        return False
    require([(unit["caseId"], unit["trialIndex"]) for unit in units] == planned_keys(suite),
            "paired_sign_unit_keys_mismatch")
    require(len({unit["unitId"] for unit in units}) == len(units), "paired_sign_units_not_independent")
    return True


def supported_paired_execution(execution):
    return execution == {
        "order": "plan_order_parallel_arms",
        "randomization": None,
        "recoveryInjection": None,
        "reset": "fresh_workspace_per_arm",
        "maxReopens": 0,
        "aggregation": "single_attempt",
    }


def observed_paired_order(trials, trusted):
    admitted_times = [timestamp(run["acceptedAt"]) for _, _, _, _, run in trials
                      if run is not None and run["_evidenceDigest"] in trusted]
    return all(previous < current for previous, current in zip(admitted_times, admitted_times[1:]))


def paired_result(package, path, document, trusted_evidence=()):
    package.validate(document, "PairedReport")
    package.check_evidence = {}
    package.unsupported_checks = set()
    try:
        plan_path, plan = package.ref(path, document["plan"])
        if plan.get("mode") == "formal":
            if "registration" not in document:
                return {"decision": "insufficient_evidence", "reason": "plan_ineligible"}
            try:
                package.check_spec(plan_path, plan["spec"])
            except (KeyError, ValidationError, ValueError):
                return {"decision": "insufficient_evidence", "reason": "plan_ineligible"}
        package.validate(plan, "PairedPlan")
        suite_path, suite = package.ref(plan_path, plan["suite"], "EvalSuite")
    except MissingEvidence:
        return {"decision": "insufficient_evidence", "reason": "plan_ineligible"}
    keys = planned_keys(suite)
    require(list(map(trial_key, plan["pairs"])) == keys, "paired_plan_keys_mismatch")
    require(len({gate["metric"] for gate in plan["resourceGates"]}) == len(plan["resourceGates"]), "duplicate_resource_gate")
    independent = sign_plan(package, plan_path, plan, suite)
    trusted = set(trusted_evidence) if plan["mode"] == "formal" else None
    arms = []
    for arm in ("baseline", "candidate"):
        try:
            report_path, report = package.ref(path, document[arm + "Report"])
            if trusted is not None and ("pairedPlan" not in report or "registration" in report):
                return {"decision": "insufficient_evidence", "reason": "plan_ineligible"}
            package.validate(report, "EvalReport")
        except MissingEvidence:
            arms.append((None, None, [(key, "unknown", None, None, None) for key in keys]))
            continue
        require(report["suite"]["digest"] == plan["suite"]["digest"] and report["evaluatorId"] == plan["evaluatorId"],
                "paired_report_scope_mismatch")
        require(report["snapshot"]["digest"] == plan[arm]["digest"], "paired_report_snapshot_mismatch")
        require(report["mode"] == plan["mode"], "paired_mode_mismatch")
        if trusted is not None:
            if "pairedPlan" not in report or report["pairedPlan"]["digest"] != document["plan"]["digest"]:
                return {"decision": "insufficient_evidence", "reason": "plan_ineligible"}
            package.ref(report_path, report["pairedPlan"], "PairedPlan")
        snapshot_path, target, config = snapshot(package, plan_path, plan[arm])
        require(target["target"]["kind"] == ("agent" if arm == "baseline" else "group"), "paired_target_kind_mismatch")
        configurations = [config]
        if arm == "candidate":
            configurations = [snapshot(package, snapshot_path, member["snapshot"])[2]
                              for member in config["settings"]["members"]]
        require(all(effective["settings"]["model"] == plan["model"] for effective in configurations),
                "paired_model_mismatch")
        _, trials = report_trials(package, report_path, report, trusted=trusted)
        for _, _, result, task_plan, run in trials:
            if result is None or task_plan is None:
                continue
            require(task_plan["budget"] == plan["budget"], "paired_total_budget_mismatch")
            if run is not None:
                require(run["model"] == plan["model"] and run["budget"] == plan["budget"], "paired_actual_settings_mismatch")
        arms.append((report_path, report, trials))
    baseline_path, baseline_report, baseline = arms[0]
    candidate_path, candidate_report, candidate = arms[1]
    for left, right in zip(baseline, candidate):
        if left[3] is not None and right[3] is not None:
            left_rules = {check["checkId"]: (check["rule"]["checkerId"], check["rule"]["version"],
                                            check["rule"]["configuration"]["digest"]) for check in left[3]["checkRules"]}
            right_rules = {check["checkId"]: (check["rule"]["checkerId"], check["rule"]["version"],
                                             check["rule"]["configuration"]["digest"]) for check in right[3]["checkRules"]}
            require(set(left[3]["requiredChecks"]) == set(right[3]["requiredChecks"])
                    and left_rules == right_rules, "paired_public_checks_mismatch")
    pairs = [
        {"caseId": key[0], "trialIndex": key[1],
         "baseline": left[1] if left[1] in ("pass", "fail") else "unknown",
         "candidate": right[1] if right[1] in ("pass", "fail") else "unknown"}
        for key, left, right in zip(keys, baseline, candidate)
    ]
    summary = quality(pairs)
    left_usage, right_usage = total_usage(baseline, trusted), total_usage(candidate, trusted)
    differences = {metric: right_usage[metric] - left_usage[metric]
                   if left_usage[metric] is not None and right_usage[metric] is not None else None for metric in METRICS}
    require(all(value is None or abs(value) <= SAFE for value in differences.values()), "resource_delta_overflow")
    computed = {"pairs": pairs, "quality": summary,
                "resources": {"baseline": left_usage, "candidate": right_usage, "delta": differences}}
    # Registration eligibility and statistical completeness are independent questions.
    plan_eligible = execution_eligible = True
    participants_missing = False
    facts_missing = any(result is None or run is None for _, _, result, _, run in baseline + candidate)
    if plan["mode"] == "formal":
        try:
            holdout_path, holdout = package.ref(plan_path, plan["holdout"], "HoldoutRecord")
            _, execution = package.ref(holdout_path, holdout["execution"], "PairedExecutionProtocol")
            _, qualification = package.ref(plan_path, plan["baselineQualification"], "BaselineQualification")
            _, registration = package.ref(path, document.get("registration", {}), "RegistrationRecord")
        except (MissingEvidence, KeyError):
            plan_eligible = False
            holdout = registration = {}
        else:
            plan_eligible = (
                plan["holdout"]["digest"] in trusted and plan["baselineQualification"]["digest"] in trusted
                and document["registration"]["digest"] in trusted
                and holdout["suiteDigest"] == plan["suite"]["digest"] and holdout["planId"] == plan["planId"]
                and holdout["privateToEvaluator"] is True
                and holdout["caseIds"] == [case["caseId"] for case in suite["cases"]]
                and timestamp(plan["lockedAt"]) <= timestamp(holdout["registeredAt"]) < timestamp(holdout["firstStartedAt"])
                and qualification["baselineSnapshotDigest"] == plan["baseline"]["digest"]
                and registration["planDigest"] == document["plan"]["digest"]
                and registration["holdoutDigest"] == plan["holdout"]["digest"]
                and timestamp(plan["lockedAt"]) <= timestamp(registration["registeredAt"])
                and supported_paired_execution(execution)
            )
        execution_eligible &= observed_paired_order(baseline, trusted) and observed_paired_order(candidate, trusted)
        workspaces = set()
        for _, state, result, task_plan, run in baseline + candidate:
            if result is None or run is None:
                continue
            result_path = next(p for p, value in package.documents.items() if value is result)
            isolation = run["isolation"]
            workspace = isolation["workspaceId"]
            observation = participant_observation(package, result_path, task_plan, run, state)
            participants_missing |= observation == "missing"
            execution_eligible &= (
                run["_evidenceDigest"] in trusted and run["mode"] == "formal"
                and all(entry["model"] == plan["model"] for entry in run["participants"])
                and observation != "mismatch" and isolation["initialStateDigest"] == task_plan["initialState"]["digest"]
                and isolation["scoreInputsHidden"] and run["noHoldoutAccess"]
                and workspace not in workspaces
            )
            if plan_eligible:
                execution_eligible &= timestamp(registration["registeredAt"]) < timestamp(run["acceptedAt"])
                if run["startedAt"] is not None:
                    execution_eligible &= timestamp(holdout["firstStartedAt"]) <= timestamp(run["startedAt"])
            workspaces.add(workspace)
    hard_failure = hard_unknown = False
    for report_path, report, trials in arms:
        if report is None:
            hard_unknown |= bool(plan["requiredChecks"])
            continue
        failed, missing = hard_checks(package, report_path, suite, trials, plan["requiredChecks"], trusted)
        hard_failure |= failed
        hard_unknown |= missing
    significance = None
    statistics_missing = False
    if "significance" in plan:
        if independent and summary["determinedPairs"] == len(keys):
            wins = summary["candidateOnlyPassed"]
            discordant = wins + summary["baselineOnlyPassed"]
            significance = {"numerator": str(sum(comb(discordant, i) for i in range(wins, discordant + 1))),
                            "denominator": str(2**discordant)}
            computed["significance"] = significance
        else:
            statistics_missing = True
    threshold = plan["minimumSuccessGainBasisPoints"] * len(keys)
    known_resource_failure = any(differences[gate["metric"]] is not None
                                 and differences[gate["metric"]] > gate["maxDelta"] for gate in plan["resourceGates"])
    if not plan_eligible:
        decision, reason = "insufficient_evidence", "plan_ineligible"
    elif hard_failure:
        decision, reason = "not_established", "hard_gate_failed"
    elif known_resource_failure:
        decision, reason = "not_established", "resource_threshold_not_met"
    elif not execution_eligible:
        decision, reason = "insufficient_evidence", "plan_ineligible"
    elif participants_missing:
        decision, reason = "insufficient_evidence", "required_evidence_missing"
    elif summary["deltaUpperNumerator"] * 10000 < threshold:
        decision, reason = "not_established", "quality_threshold_not_met"
    elif significance and int(significance["numerator"]) * 10000 > int(significance["denominator"]) * plan["significance"]["alphaBasisPoints"]:
        decision, reason = "not_established", "significance_threshold_not_met"
    elif package.unsupported_checks:
        decision, reason = "insufficient_evidence", "unsupported_checker"
    elif (summary["deltaLowerNumerator"] * 10000 < threshold
          or len(keys) - summary["determinedPairs"] > plan["maxUnknownPairs"]
          or hard_unknown or facts_missing or statistics_missing
          or any(differences[gate["metric"]] is None for gate in plan["resourceGates"])):
        decision, reason = "insufficient_evidence", "required_evidence_missing"
    else:
        decision, reason = "established", "criteria_met"
    computed.update(decision=decision, reason=reason)
    return computed


def formal_fixture(package, actual_mode=True, *, single=False):
    """Construct new offline host observations. This never upgrades original demonstration evidence."""
    plan_path = package.root / "core/paired/plan.json"
    package.documents[plan_path]["mode"] = "formal"
    for name in ("baseline", "candidate"):
        folder = package.root / "core/evaluation"
        report = package.documents[folder / f"{name}.report.json"]
        report["mode"] = "formal"
        report["pairedPlan"] = {"uri": "../paired/plan.json", "digest": digest(package.documents[plan_path])}
    if single:
        report = package.documents[folder / "candidate.report.json"]
        del report["pairedPlan"]
        decision = package.documents[folder / "candidate.decision.json"]
        decision["purpose"] = "registered_acceptance"
        registration = {
            "protocolVersion": "0.7", "kind": "EvaluationRegistration", "registrationId": "synthetic-single",
            "mode": "formal", "lockedAt": "2026-11-23T00:00:02Z", "evaluatorId": report["evaluatorId"],
            "spec": deepcopy(package.documents[plan_path]["spec"]), "suite": deepcopy(report["suite"]),
            "snapshot": deepcopy(report["snapshot"]), "policy": deepcopy(decision["policy"]),
        }
        witness = {"lockedAt": registration["lockedAt"], "registrationDigest": digest(registration)}
        package.documents[folder / "lock.synthetic.json"] = witness
        registration["observation"] = {"uri": "lock.synthetic.json", "digest": digest(witness)}
        package.documents[folder / "registration.synthetic.json"] = registration
        report["registration"] = {"uri": "registration.synthetic.json", "digest": digest(registration)}
    if actual_mode:
        for value in package.documents.values():
            if isinstance(value, dict) and value.get("kind") == "RunRecord":
                value["mode"] = "formal"
    package.rehash_references()
    plan = package.document(plan_path)
    registration_path = package.root / "core/paired/registration.synthetic.json"
    package.documents[registration_path] = {
        "planDigest": digest(plan), "holdoutDigest": plan["holdout"]["digest"],
        "registeredAt": "2026-11-23T00:00:02Z",
    }
    package.documents[package.root / "core/paired/report.json"]["registration"] = {
        "uri": "registration.synthetic.json", "digest": digest(package.documents[registration_path]),
    }
    package.rehash_references()


def run_vectors(package, fixture):
    count = 0
    for vector in fixture["vectors"]:
        vector = {**fixture.get("fixtures", {}).get(vector.get("fixture"), {}), **vector}
        current = deepcopy(package)
        current.unavailable = {(current.root / name).resolve() for name in vector.get("unavailable", [])}
        for name, payload in vector.get("rawFiles", {}).items():
            current.raw_files[(current.root / name).resolve()] = payload.encode("utf-8")
        for filename, value in vector.get("documents", {}).items():
            current.documents[(current.root / filename).resolve()] = deepcopy(value)
        for mutation in vector.get("prepare", []):
            replace(current.documents[(current.root / mutation["file"]).resolve()], mutation["pointer"], mutation["value"])
        if vector.get("setup"):
            require(vector["setup"] in ("formal", "registration_only"), "unsupported_vector_setup")
            formal_fixture(current, vector["setup"] == "formal", single=vector["check"] == "acceptance")
        for removal in vector.get("omit", []):
            del current.documents[current.root / removal["file"]][removal["field"]]
        for mutation in vector.get("mutations", []):
            filename = current.root / mutation["file"]
            replace(current.documents[filename.resolve()], mutation["pointer"], mutation["value"])
        if vector.get("rehashReferences"):
            current.rehash_references()
        path = (current.root / vector["source"]).resolve()
        try:
            document = current.document(path)
            if vector["check"] == "shape":
                current.validate(document, vector.get("kind"))
                result = ("pass", "schema_valid")
            elif vector["check"] == "support":
                result = check_support(current, document, vector.get("reference", False))
            elif vector["check"] == "references":
                current.verify_references()
                result = ("pass", "references_valid")
            elif vector["check"] == "snapshot_change":
                result = check_snapshot_change(current, path, document)
            elif vector["check"] == "manifest":
                result = check_manifest(current, path, document)
            elif vector["check"] == "snapshot":
                snapshot(current, path.parent / "local-reference.json", {"uri": path.name, "digest": digest(document)})
                result = "pass", "snapshot_valid"
            elif vector["check"] == "group_publication":
                draft_path = current.root / vector["draft"]
                reference = {"uri": path.name, "digest": digest(document)}
                result = check_group_publication(current, draft_path, current.document(draft_path), path, reference)
            elif vector["check"] == "task_plan":
                result = check_task_plan(current, path, document)
            elif vector["check"] == "checkpoint":
                plan_path = current.root / vector["plan"]
                plan = current.document(plan_path)
                previous = deepcopy(document) if vector.get("previous") else None
                if previous:
                    for mutation in vector["previous"]:
                        replace(previous, mutation["pointer"], mutation["value"])
                result = check_checkpoint(current, document, plan, plan_path, previous, vector.get("action"))
            elif vector["check"] == "acceptance":
                trusted = set(vector.get("trustedEvidenceDigests", []))
                trusted.update(digest(current.document(current.root / filename)) for filename in vector.get("trustedSources", []))
                result = acceptance(current, path, document, trusted)
            elif vector["check"] == "checker":
                result_path = current.root / vector["result"]
                task = current.document(result_path)
                suite_path = current.root / vector["suite"]
                case = current.document(suite_path)["cases"][vector["caseIndex"]]
                check = next(c for c in case["checks"] if c["checkId"] == vector["checkId"])
                result = (check_receipt(current, path, document, check, task, suite_path), "check_result")
            elif vector["check"] == "task":
                suite_path = current.root / vector["suite"]
                case = current.document(suite_path)["cases"][vector["caseIndex"]]
                state, _, _ = task_status(current, path, document, case, suite_path)
                result = state, "business_result"
            elif vector["check"] == "paired_plan":
                suite = current.ref(path, document["suite"], "EvalSuite")[1]
                result = ("pass", "paired_plan_valid") if sign_plan(current, path, document, suite, True) else ("insufficient_evidence", "required_evidence_missing")
            elif vector["check"] == "paired":
                trusted = set(vector.get("trustedEvidenceDigests", []))
                trusted.update(digest(current.document(current.root / filename)) for filename in vector.get("trustedSources", []))
                computed = paired_result(current, path, document, trusted)
                result = computed["decision"], computed["reason"]
                if vector.get("verifyClaim"):
                    for field, value in computed.items():
                        require(document.get(field) == value, f"paired_claim_{field}_mismatch")
                for field, expected in vector.get("computed", {}).items():
                    require(computed[field] == expected, f"computed_{field}_mismatch")
            else:
                raise ValueError("unsupported_vector_check")
        except Exception as error:
            result = ("invalid", str(error) if isinstance(error, ValueError) else type(error).__name__)
        require(list(result) == vector["expected"], f"{vector['id']}: expected {vector['expected']}, got {result}")
        print(f"{vector['id']}: {result[0]} / {result[1]}")
        count += 1
    print(f"Passed {count} local-core conformance vectors. Synthetic evidence does not establish a real Agent advantage.")


def check_support(package, document, reference=False):
    package.validate(document, "ImplementationSupport")
    if reference:
        require(document["implementationId"] == REFERENCE_IMPLEMENTATION, "reference_support_identity_mismatch")
    package.check_spec(package.root / "core/support.json", document["spec"])
    if document["implementationId"] != REFERENCE_IMPLEMENTATION:
        return "pass", "support_manifest_valid"
    require(document["schemaDigest"] == digest(package.schema), "support_schema_mismatch")
    require(document["version"] == VERIFIER_VERSION, "support_version_mismatch")
    modules = package.schema["$defs"]["ImplementationSupport"]["properties"]["replayModules"]["items"]["enum"]
    require(set(document.get("replayModules", [])) == set(modules), "support_module_dispatch_mismatch")
    require(set(document["capabilities"]) == {"local-evaluation", "formal-pairing"}, "support_capability_not_implemented")
    declared = {(entry["checkerId"], entry["version"]) for entry in document["checkers"]}
    require(len(declared) == len(document["checkers"]) and declared <= set(CHECKERS), "support_checker_not_registered")
    require(declared == set(CHECKERS), "support_checker_dispatch_mismatch")
    return "pass", "support_manifest_valid"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--vectors", type=Path, default=VECTORS)
    args = parser.parse_args()
    package = Package()
    check_support(package, package.document(package.root / "core/support.json"), reference=True)
    print(f"ADEAP {VERIFIER_VERSION} offline verifier; document protocol 0.7.")
    documents, references = package.verify_references()
    print(f"Validated {documents} local artifacts and {references} references across {len(package.kinds)} core kinds.")
    print(f"Passed {validate_jcs()} JCS vectors.")
    inline = 0
    for page in [ADEAP / "protocol.md", *EXAMPLES.rglob("*.md")]:
        for block in re.findall(r"```json\s*\n(.*?)```", page.read_text(encoding="utf-8"), re.S):
            value = parse(block)
            if isinstance(value, dict) and "protocolVersion" in value:
                package.validate(value)
            inline += 1
    print(f"Parsed {inline} active Markdown JSON blocks; checked all core Schema references.")
    run_vectors(package, parse(args.vectors.read_text(encoding="utf-8")))


if __name__ == "__main__":
    main()
