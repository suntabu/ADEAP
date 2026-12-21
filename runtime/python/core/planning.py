"""Bind an ADEAP target and compile host test cases to sealed 0.7 TaskPlans."""

import shutil
from copy import deepcopy
from pathlib import Path

from common import follow, jcs, local, now, read, ref, require, save, sha, validate

from . import model
from .registry import safe_schema, within

EQUALS = "urn:adeap:checker:json-equals"
ROOT = Path(__file__).resolve().parents[1]


def implementation():
    paths = [ROOT / "common.py", ROOT / "runner.py", *sorted((ROOT / "core").glob("*.py"))]
    return {p.relative_to(ROOT).as_posix(): sha(p) for p in paths}


def index(rows, key):
    values = {item[key]: item for item in rows}
    require(len(values) == len(rows), f"duplicate {key}")
    return values


def resolve_output(schema, agent_type, output):
    """Expand the two protocol output contracts from the installed Schema only."""
    name = {"decision": "DecisionOutput", "research-report": "ResearchReportOutput"}.get(agent_type)
    if not name or output != {"$ref": f"urn:adeap:schema:0.7#/$defs/{name}"}:
        return output  # safe_schema rejects any other external URI, including nested ones.

    def expand(node, parents):
        if isinstance(node, list):
            return [expand(child, parents) for child in node]
        if not isinstance(node, dict):
            return node
        if "$ref" in node:
            key = node["$ref"].removeprefix("#/$defs/")
            require(len(node) == 1 and key in schema["$defs"] and key not in parents, "unsupported protocol ref")
            return expand(schema["$defs"][key], parents | {key})
        return {key: expand(value, parents) for key, value in node.items()}

    return expand(schema["$defs"][name], {name})


def waves(jobs, dependencies, width):
    """Each batch reads one immutable pre-batch state. Conflicts wait for the next batch."""
    todo = {j["to"]: set(j["writeScope"]) for j in jobs}
    require(
        set(dependencies) <= todo.keys() and all(isinstance(v, list) for v in dependencies.values()),
        "unknown job or invalid dependencies",
    )
    done = set()
    result = []
    while todo:
        batch, claimed = [], set()
        for who, writes in todo.items():
            if set(dependencies.get(who, [])) <= done and not claimed.intersection(writes):
                batch.append(who)
                claimed.update(writes)
                if len(batch) == width:
                    break
        require(batch, "unknown or cyclic dependency")
        for who in batch:
            del todo[who]
        done.update(batch)
        result.append(batch)
    return result


class Planner:
    def __init__(self, package, frozen, suite, registry):
        self.package, self.f, self.suite, self.registry = package, frozen, suite, registry
        self.created = now()
        self.inputs = {}
        self.sequence = 0

    def put(self, name, obj, kind=None):
        if kind:
            validate(self.f, obj, kind)
        dest = self.f / name
        save(dest, obj)
        return ref(self.f, dest)

    def source(self, path, link=None):
        if link:
            path, doc = follow(path.parent, link, self.package)
        else:
            require(path.is_relative_to(self.package), "target outside package")
            doc = read(path)
        self.inputs[path.relative_to(self.package).as_posix()] = jcs(doc)
        return path, doc

    def bind(self, path, doc):
        kind = doc["kind"]
        require(
            kind in ("AgentManifest", "AgentSnapshot", "AgentDefinition", "AgentGroupDefinition"),
            "unsupported package entry",
        )
        validate(self.f, doc)
        if kind == "AgentManifest":
            require("activationGate" not in doc, "activation gate requires a qualified host")
            link = doc["currentSnapshot"]
            require(link in doc["snapshots"], "unpublished snapshot")
            if "spec" in doc:
                _, spec = self.source(path, doc["spec"])
                require(spec["schemaDigest"] == jcs(read(self.f / "protocol.schema.json")), "different schema")
            source, snapshot = self.source(path, link)
            require(
                snapshot["kind"] == "AgentSnapshot" and snapshot["target"] == doc["target"], "manifest identity"
            )
            return self.bind(source, snapshot)

        self.sequence += 1
        name = f"binding-{self.sequence}"
        pinned = kind == "AgentSnapshot"
        if pinned:
            target, ec = doc["target"], deepcopy(doc["effectiveConfiguration"])
            settings = ec["settings"]
        else:
            group = kind == "AgentGroupDefinition"
            target = dict(kind="group" if group else "agent", id=doc["groupId" if group else "agentId"])
            keys = (
                ("members", "policy") if group else ("model", "prompt", "tools", "maxModelRounds", "parameters")
            )
            settings = {key: deepcopy(doc[key]) for key in keys}
            ec = dict(settings=settings, capability=doc["capability"])
            if not group:
                ec.update(agentType=doc["agentType"], responsibilities=doc["responsibilities"])
        if target["kind"] == "agent" and ec["agentType"] in ("decision", "research-report"):
            ec["capability"]["outputSchema"] = resolve_output(
                read(self.f / "protocol.schema.json"), ec["agentType"], ec["capability"]["outputSchema"]
            )
        for key in ("inputSchema", "outputSchema"):
            safe_schema(ec["capability"][key])
        if target["kind"] == "agent":
            require(
                ec["agentType"] in ("general", "decision", "research-report"), "unsupported task agent type"
            )
            if ec["agentType"] == "decision":
                index(settings["parameters"]["choices"], "id")
                require(not settings["tools"], "single-round decision cannot use tools")
            if ec["agentType"] == "research-report":
                index(settings["parameters"]["topics"], "topicId")
            prompt = settings["prompt"]
            if pinned:
                _, renderer = self.source(path, prompt["renderer"])
                _, templates = self.source(path, prompt["templates"])
                require(renderer["rules"] == model.RULES, "unsupported renderer")
            else:
                renderer = dict(rendererId=prompt.pop("rendererId"), version="1", rules=model.RULES)
                templates = {"templates": self.suite.get("templates", [])}
            require(renderer["rendererId"] == self.suite["rendererId"], "unknown renderer binding")
            renderer["implementationDigest"] = sha(Path(model.__file__))
            catalogs = index(templates["templates"], "templateId")
            require(set(prompt["templateIds"]) <= catalogs.keys(), "unknown template")
            prompt["renderer"] = self.put(name + ".renderer.json", renderer, "PromptRenderer")
            prompt["templates"] = self.put(name + ".templates.json", templates, "PromptTemplates")
            spec = self.suite["model"]
            require(settings["model"]["modelId"] == spec["modelId"], "unknown model")
            parameters = spec.get("parameters", settings["model"]["parameters"])
            require(
                set(parameters) <= {"temperature", "maxOutputTokens", "seed"}
                and type(parameters["maxOutputTokens"]) is int
                and parameters["maxOutputTokens"] > 0
                and 0 <= parameters["temperature"] <= 2,
                "unsupported model parameters",
            )
            settings["model"] = dict(
                modelId=spec["modelId"],
                parameters=parameters,
                binding=dict(resourceId=spec["alias"], version=spec["version"]),
            )
            settings["tools"] = [self.registry.bind(t) for t in settings["tools"]]
            index(settings["tools"], "toolId")
            index(settings["tools"], "modelName")
        else:
            index(settings["members"], "memberId")
            policy = settings["policy"]
            names = {m["memberId"] for m in settings["members"]}
            require(policy["submitBy"] in names and set(policy["delegateBy"]) <= names, "unknown policy member")
            workers = []
            for pos in settings["members"]:
                if pinned:
                    child, member = self.source(path, pos["snapshot"])
                    require(member["kind"] == "AgentSnapshot", "unpublished member")
                else:
                    source = pos.pop("agent")
                    child, member = self.source(local(path.parent, source["uri"], self.package))
                    require(member["kind"] == "AgentDefinition", "expected member definition")
                    pos["agentId"] = source["agentId"]
                require(
                    member.get("target") == dict(kind="agent", id=pos["agentId"])
                    if pinned
                    else member["agentId"] == pos["agentId"],
                    "member identity",
                )
                if pos.get("role") == "coordinator":
                    # Task-only host. Verify the original pin but never run a coordinator as a worker.
                    require(pinned and policy["selection"] == "on_demand" and
                            member["effectiveConfiguration"]["agentType"] == "super-agent" and
                            pos["memberId"] != policy["submitBy"] and pos["memberId"] not in policy["delegateBy"],
                            "unsupported coordination task")
                    validate(self.f, member, "AgentSnapshot")
                    continue
                workers.append(pos)
                pos["snapshot"], bound = self.bind(child, member)
                if pos["memberId"] == policy["submitBy"]:
                    require(bound["effectiveConfiguration"]["agentType"] == "general", "unsupported submitter")
            settings["members"] = workers
            execution = settings["policy"].get("execution")
            if execution:
                rule = execution["reviewRule"]
                require((rule["checkerId"], rule["version"]) == (EQUALS, "1"), "unsupported review")
                _, config = self.source(path, rule["configuration"])
                rule["configuration"] = self.put(name + ".review.json", config, "JsonEqualsRule")
        snapshot = dict(
            protocolVersion="0.7",
            kind="AgentSnapshot",
            target=target,
            createdAt=self.created,
            snapshotId="local-" + jcs(ec)[7:23],
            effectiveConfiguration=ec,
        )
        return self.put(name + ".json", snapshot, "AgentSnapshot"), snapshot

    def plan(self, number, case, link, snapshot):
        prefix = f"case-{number}"
        ec = snapshot["effectiveConfiguration"]
        safe_schema(ec["capability"]["inputSchema"]).validate(case["input"])
        initial, outputs = case["initial"], case["artifacts"]
        require(
            isinstance(initial, dict) and isinstance(outputs, list) and len(outputs) == len(set(outputs)),
            "invalid workspace",
        )
        for path in set(initial) | set(outputs):
            validate(self.f, path, "ArtifactPath")
        checks = case.get("checks", {})
        if snapshot["target"]["kind"] == "group":
            settings = ec["settings"]
            policy = settings["policy"]
            lead = policy["submitBy"]
            require(set(checks) == set(policy["requiredChecks"]), "public checks mismatch")
            slots = index(settings["members"], "memberId")
            chosen = case.get("members", list(slots))
            require(
                len(chosen) == len(set(chosen))
                and lead in chosen
                and set(chosen) <= slots.keys()
                and (policy["selection"] == "on_demand" or set(chosen) == slots.keys())
                and (len(chosen) == 1 or lead in policy["delegateBy"]),
                "unauthorized roster",
            )
            width = policy["maxParallel"]
        else:
            lead, chosen, width = "self", ["self"], 1
            slots = {lead: dict(snapshot=link, writeScope=outputs)}
            require("members" not in case, "single target")
        members, jobs = [], []
        for i, who in enumerate(chosen):
            slot = slots[who]
            require(slot.get("role") != "coordinator", "coordinator is not a worker")
            scope = [p for p in outputs if within(p, slot["writeScope"])]
            members.append(
                dict(memberId=who, instanceId=f"{prefix}-{i}", snapshot=slot["snapshot"], writeScope=scope)
            )
            if who != lead:
                member = follow(self.f, slot["snapshot"], self.f)[1]["effectiveConfiguration"]
                safe_schema(member["capability"]["inputSchema"]).validate(case["input"])
                jobs.append(
                    {
                        "from": lead,
                        "to": who,
                        "writeScope": scope,
                        "objective": "\n".join(r["description"] for r in member["responsibilities"]),
                    }
                )
        require(set(outputs) <= {p for m in members for p in m["writeScope"]}, "unassigned artifact")
        rules = []
        for i, (key, config) in enumerate(checks.items()):
            require(config["observer"] in self.registry.checks, "unregistered checker")
            rule = self.put(f"{prefix}-rule-{i}.json", config["equals"], "JsonEqualsRule")
            rules.append(dict(checkId=key, rule=dict(checkerId=EQUALS, version="1", configuration=rule)))
        plan = dict(
            protocolVersion="0.7",
            kind="TaskPlan",
            taskId=case["id"],
            targetSnapshot=link,
            initialState=self.put(prefix + ".initial.json", initial),
            input=case["input"],
            members=members,
            submitBy=lead,
            delegations=jobs,
            requiredChecks=list(checks),
            checkRules=rules,
            budget=case.get("budget", self.suite["budget"]),
        )
        require(isinstance(case["assertions"], list) and case["assertions"], "missing business assertions")
        for assertion in case["assertions"]:
            validate(self.f, assertion, "JsonEqualsRule")
        return dict(
            plan=self.put(prefix + ".plan.json", plan, "TaskPlan"),
            batches=waves(jobs, case.get("dependsOn", {}), width),
        )


def prepare(package, entry, tests, root, registry, *, created_at=None):
    suite = read(tests)
    jcs(suite)
    require(
        suite["cases"] and suite["model"]["provider"] in registry.providers, "empty suite or missing provider"
    )
    index(suite["cases"], "id")
    frozen = root / "frozen"
    root.mkdir(parents=True)
    frozen.mkdir()
    shutil.copyfile(ROOT.parents[1] / "docs/spec/schemas/protocol.schema.json", frozen / "protocol.schema.json")
    planner = Planner(package, frozen, suite, registry)
    if created_at is not None:
        planner.created = created_at
    link, snapshot = planner.bind(*planner.source(entry))
    plans = [planner.plan(n, case, link, snapshot) for n, case in enumerate(suite["cases"])]
    save(frozen / "suite.json", suite)
    save(
        root / "lock.json",
        dict(
            target=link,
            plans=plans,
            registeredAt=now(),
            sources=planner.inputs,
            implementation=implementation(),
            plugins=registry.plugins,
            files={p.name: sha(p) for p in frozen.iterdir()},
        ),
    )
    return sha(root / "lock.json")
