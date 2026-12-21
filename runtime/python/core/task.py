"""One TaskPlan, one isolated logical workspace. The host owns writes and final checks."""

import json
import time
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy

from common import follow, jcs, now, parse, pointer, ref, require, save, validate

from .model import Session
from .registry import safe_schema


def equals(value, rule):
    try:
        actual = pointer(value, rule["pointer"])
    except (KeyError, TypeError, ValueError, IndexError):
        return False
    return jcs(actual) == jcs(rule["expected"])


def artifact_set(files):
    return [dict(path=key, digest=jcs(files[key])) for key in sorted(files)]


def check_output(frozen, ec, result, files):
    safe_schema(ec["capability"]["outputSchema"]).validate(result)
    params = ec["settings"]["parameters"]
    if ec["agentType"] == "decision":
        validate(frozen, result, "DecisionOutput")
        if result["status"] == "selected":
            require(result["choiceId"] in {r["id"] for r in params["choices"]}, "invalid choice")
        else:
            expected = "needs_input" if params["onInsufficientInput"] == "ask" else "abstained"
            require(result["status"] == expected, "wrong fallback")
    if ec["agentType"] == "research-report":
        validate(frozen, result, "ResearchReportOutput")
        topics = {r["topicId"] for r in params["topics"]}
        require(
            topics == {x["topicId"] for x in result["findings"] + result["openQuestions"]}, "topic mismatch"
        )
        for finding in result["findings"]:
            for link in finding["sourceRefs"]:
                require(
                    link["uri"] in files and link["digest"] == jcs(files[link["uri"]]), "unavailable citation"
                )


class Task(Session):
    def __init__(self, frozen, folder, record, case, registry, exchange, state):
        plan = follow(frozen, record["plan"], frozen)[1]
        super().__init__(frozen, folder, plan, exchange)
        self.plan, self.case, self.registry = plan, case, registry
        self.task = plan["taskId"]
        self.target = self.load(plan["targetSnapshot"])["effectiveConfiguration"]
        self.lead = plan["submitBy"]
        self.roster = {m["memberId"]: m for m in plan["members"]}
        self.agents = {m: self.load(row["snapshot"]) for m, row in self.roster.items()}
        self.batches = record["batches"]
        self.policy = self.target["settings"].get("policy", {})
        self.execution = self.policy.get("execution")
        self.reserve = self.execution["finalBudgetReserve"] if self.execution else {}
        if state is None:
            state = dict(
                files=follow(frozen, plan["initialState"], frozen)[1],
                written=[],
                results={},
                queue=deepcopy(record["batches"] or [[self.lead]]),
                rework=0,
                diagnostics={},
                started=time.time(),
                rounds={},
                usage={},
                workflow=[],
            )
        self.state = state
        self.usage.update(state["usage"])
        self.rounds.update({(self.task, key): n for key, n in state["rounds"].items()})
        self.t0 -= max(self.usage["elapsedMs"] / 1000, time.time() - state["started"])

    def work(self, who):
        agent = self.agents[who]
        ec = agent["effectiveConfiguration"]
        settings = ec["settings"]
        output = ec["capability"]["outputSchema"]
        scope = self.roster[who]["writeScope"]
        visible = {t["modelName"]: t for t in settings["tools"] if t["access"] == "read" or scope}
        files = deepcopy(self.state["files"])
        delta, turns, seen = {}, [], set()
        reserve = self.reserve if who != self.lead else {}
        context = dict(
            input=self.plan["input"],
            files=files.copy(),
            writeScope=scope,
            prior=self.state["results"],
            feedback=self.state["diagnostics"],
            outputSchema=output,
            instruction="Use authorized tools for changes. Finish with one JSON object matching outputSchema.",
        )
        if settings["parameters"]:
            context["parameters"] = settings["parameters"]
        self.log("start", member=who)
        while True:
            last = self.rounds[self.task, who] + 1 >= settings["maxModelRounds"]
            structured = not visible or last
            answer, seq = self.call(
                agent,
                who,
                self.task,
                context,
                output if structured else None,
                turns=turns,
                visible=list(visible.values()),
                reserve=reserve,
            )
            if structured or not answer.get("tool_calls"):
                result = answer if structured else parse(answer["content"])
                check_output(self.f, ec, result, files)
                save(self.out / f"m{seq:02d}/output.json", result)
                return result, delta

            calls = answer["tool_calls"]
            require(answer["role"] == "assistant" and len(calls) == 1, "expected one sequential tool call")
            call = calls[0]
            name, ident = call["function"]["name"], call["id"]
            require(name in visible and ident and ident not in seen, "invisible tool or reused call")
            seen.add(ident)
            tool = visible[name]
            with self.mutex:
                hold = dict(reserve)
                hold["toolCalls"] = hold.get("toolCalls", 0) + 1
                require(self.remaining(hold), "tool budget")
                self.usage["toolCalls"] += 1
            folder = self.out / f"m{seq:02d}"
            save(folder / "intent.json", dict(callId=ident, toolId=tool["toolId"], before=jcs(files), at=now()))
            value, changes = self.registry.invoke(tool, call, files, scope, folder)
            delta.update(changes)
            files.update(changes)
            save(
                folder / "tool.json",
                dict(
                    callId=ident,
                    toolId=tool["toolId"],
                    member=who,
                    output=value,
                    changes=changes,
                    after=jcs(files),
                    at=now(),
                ),
            )
            self.log("tool", member=who, seq=seq, action=name)
            turns.extend(
                [
                    dict(role="assistant", content=answer.get("content"), tool_calls=calls),
                    dict(role="tool", tool_call_id=ident, content=json.dumps(value, ensure_ascii=False)),
                ]
            )

    def receipt(self, folder, key, rule, observation, artifacts, reviewer=None):
        folder.mkdir(parents=True, exist_ok=True)
        settings = follow(self.f, rule["configuration"], self.f)[1]
        passed = equals(dict(observation=observation), settings)
        common = dict(
            taskId=self.task,
            artifactSetDigest=jcs(artifact_set(artifacts)),
            independent=False,
            checkerId=rule["checkerId"],
            checkerVersion=rule["version"],
        )
        proof = dict(**common, observation=observation, producerId="urn:adeap:host:local")
        if reviewer:
            proof.update(
                producerId=self.agents[self.lead]["target"]["id"],
                review=dict(**reviewer, **{"round": self.state["rework"]}),
            )
        validate(self.f, proof, "CheckEvidence")
        save(folder / "observation.json", proof)
        receipt = dict(
            protocolVersion="0.7",
            kind="CheckReceipt",
            checkId=key,
            **common,
            status="pass" if passed else "fail",
            evidence=[ref(folder, folder / "observation.json")],
        )
        validate(self.f, receipt)
        save(folder / "receipt.json", receipt)
        event = dict(
            kind="review" if reviewer else "public_check",
            artifacts=artifact_set(artifacts),
            receipt=ref(self.out.parent, folder / "receipt.json"),
        )
        if reviewer:
            event["reviewer"] = reviewer
        self.state["workflow"].append(event)
        return passed

    def retry_batches(self, writer):
        affected = {writer}
        queue = []
        for batch in self.batches or [[writer]]:
            for who in batch:
                if affected.intersection(self.case.get("dependsOn", {}).get(who, [])):
                    affected.add(who)
            if affected.intersection(batch):
                queue.append([who for who in batch if who in affected])
        # A writer needs a tool turn and an output turn. Do not discard an
        # observed failure to start an attempt which cannot possibly finish.
        required = {who: (2 if who == writer else 1) for who in affected}
        if self.plan["delegations"] or (self.execution and self.execution["review"] == "always"):
            required[self.lead] = required.get(self.lead, 0) + 1
        if any(self.rounds[self.task, who] + turns >
               self.agents[who]["effectiveConfiguration"]["settings"]["maxModelRounds"]
               for who, turns in required.items()):
            return []
        if not self.remaining({"modelRequests": sum(required.values()), "toolCalls": 1}):
            return []
        return queue

    def finish(self):
        state = self.state
        artifacts = {p: state["files"][p] for p in self.case["artifacts"] if p in state["written"]}
        complete = len(artifacts) == len(self.case["artifacts"])
        observations, failures = {}, []
        for i, item in enumerate(self.plan["checkRules"]):
            name = item["checkId"]
            config = self.case["checks"][name]
            folder = self.out / f"check-{i}"
            folder.mkdir()
            observation = self.registry.checks[config["observer"]](deepcopy(artifacts), folder)
            observations[name] = observation
            if not self.receipt(folder, name, item["rule"], observation, artifacts):
                failures.append(name)
        review = self.execution and (self.execution["review"] == "always" or self.plan["delegations"])
        if self.plan["delegations"] or review:
            lead = self.agents[self.lead]
            schema = self.target["capability"]["outputSchema"]
            context = dict(
                input=self.plan["input"],
                artifacts=artifacts,
                results=state["results"],
                checks=observations,
                missing=sorted(set(self.case["artifacts"]) - set(artifacts)),
                instruction="Review actual results, then return the group output.",
            )
            result, _ = self.call(lead, self.lead, self.task, context, schema)
            if review:
                reviewer = dict(memberId=self.lead, instanceId=self.roster[self.lead]["instanceId"])
                if not self.receipt(
                    self.out / "review",
                    "workflow-review",
                    self.execution["reviewRule"],
                    result,
                    artifacts,
                    reviewer,
                ):
                    failures.append("workflow-review")
        else:
            result = state["results"][self.lead]
        safe_schema(self.target["capability"]["outputSchema"]).validate(result)
        ok = bool(complete and not failures and self.remaining({}))
        # A single diagnosed owner can retry. Never guess which of several writers to restart.
        writers = [m for m in self.roster.values() if m["writeScope"]]
        if (
            failures
            and failures[0] in observations
            and self.execution
            and len(writers) == 1
            and state["rework"] < self.execution["maxReworkRounds"]
            and self.remaining(self.reserve)
            and (queue := self.retry_batches(writers[0]["memberId"]))
        ):
            member = writers[0]["memberId"]
            row = next(
                e
                for e in reversed(state["workflow"])
                if e["kind"] == "public_check"
                and follow(self.out.parent, e["receipt"], self.out.parent)[1]["checkId"] == failures[0]
            )
            diagnostic = json.dumps(observations[failures[0]], ensure_ascii=False)
            row["rework"] = dict(diagnostic=diagnostic, members=[member], writeScope=writers[0]["writeScope"])
            state["diagnostics"] = {failures[0]: observations[failures[0]]}
            state["queue"] = queue
            for batch in queue:
                for who in batch:
                    state["results"].pop(who, None)
            state["rework"] += 1
            return
        if self.execution:
            workflow = dict(reworkRounds=state["rework"], events=state["workflow"])
            validate(self.f, workflow, "WorkflowReview")
            save(self.out.parent / "workflow.json", workflow)
        state["delivery"] = dict(
            submitted=ok,
            output=result,
            artifacts=artifacts,
            checks=observations,
            failures=failures,
            artifactSet=artifact_set(artifacts),
            by=self.lead,
        )
        save(self.out / "delivery.json", state["delivery"])

    def step(self):
        state = self.state
        require(self.remaining({}), "deadline elapsed")
        if state["queue"]:
            batch = state["queue"].pop(0)
            # Serialize when simultaneous worst-case reservations do not fit.
            if len(batch) > 1:
                hold = dict(self.reserve)
                for i, member in enumerate(batch):
                    cfg = self.agents[member]["effectiveConfiguration"]["settings"]
                    for key, n in (
                        ("inputTokens", cfg["prompt"]["maxInputTokens"]),
                        ("outputTokens", cfg["model"]["parameters"]["maxOutputTokens"]),
                        ("modelRequests", 1),
                        ("toolCalls", int(bool(cfg["tools"]))),
                    ):
                        hold[key] = hold.get(key, 0) + n
                    if i and not self.remaining(hold):
                        state["queue"].insert(0, batch[i:])
                        batch = batch[:i]
                        break
            self.log("batch", members=batch)
            with ThreadPoolExecutor(max_workers=len(batch)) as pool:
                changes = list(pool.map(self.work, batch))
            for who, (output, delta) in zip(batch, changes):
                state["results"][who] = output
                state["files"].update(delta)
                state["written"] = sorted(set(state["written"]) | delta.keys())
        else:
            self.finish()
        self.remaining({})
        state["usage"] = dict(self.usage)
        state["rounds"] = {key[1]: v for key, v in self.rounds.items()}
        return state
