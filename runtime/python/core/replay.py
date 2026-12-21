"""Read sealed task records as data. No imports from the plugin or evidence directory."""

from collections import Counter
from copy import deepcopy

from common import follow, jcs, parse, read, require, sha
from .task import artifact_set, equals
from .observations import derive


def check_rule(rule, frozen):
    require(
        (rule["checkerId"], rule["version"]) == ("urn:adeap:checker:json-equals", "1"), "unsupported checker"
    )
    config = follow(frozen, rule["configuration"], frozen)[1]
    require(config["op"] == "equals", "unsupported operation")
    return config


def verify_receipt(root, folder, plan, name, rule, artifacts, config, events, derived=None):
    receipt = read(folder / "receipt.json")
    proof = read(folder / "observation.json")
    require(
        receipt["checkId"] == name
        and receipt["evidence"] == [{"uri": "observation.json", "digest": jcs(proof)}],
        "bad observation link",
    )
    files = artifact_set(artifacts)
    for item in (proof, receipt):
        require(
            item["taskId"] == plan["taskId"]
            and item["checkerId"] == rule["checkerId"]
            and item["checkerVersion"] == rule["version"]
            and item["independent"] is False
            and item["artifactSetDigest"] == jcs(files),
            "wrong check binding",
        )
    node = None
    if events is not None:
        node = next(events)
        require(
            node["receipt"]
            == {"uri": (folder / "receipt.json").relative_to(root).as_posix(), "digest": jcs(receipt)}
            and node["artifacts"] == files
            and node["kind"] == ("review" if folder.name == "review" else "public_check"),
            "workflow binding",
        )
    if derived is not None:
        require(
            proof["producerId"] == "urn:adeap:host:local" and jcs(proof["observation"]) == jcs(derived),
            "observer conflicts with raw evidence",
        )
    passed = equals({"observation": proof["observation"] if derived is None else derived}, config)
    require(receipt["status"] == ("pass" if passed else "fail"), "inconsistent check status")
    return passed, proof, node


def verify_request(request, settings, slot, structured, turns, plan):
    params = settings["model"]["parameters"]
    require(
        request["temperature"] == params["temperature"]
        and request["max_tokens"] == params["maxOutputTokens"]
        and request.get("seed") == params.get("seed")
        and request["stream"] is False,
        "model parameters",
    )
    visible = [t for t in settings["tools"] if t["access"] == "read" or slot["writeScope"]]
    expected = (
        []
        if structured
        else [
            dict(
                type="function",
                function=dict(name=t["modelName"], description=t["description"], parameters=t["inputSchema"]),
            )
            for t in visible
        ]
    )
    require(jcs(request.get("tools", [])) == jcs(expected), "tool visibility")
    messages = request["messages"]
    history = [dict(m, content=parse(m["content"])) if m["role"] == "tool" else m for m in messages[2:]]
    require(
        messages[0]["role"] == "system" and messages[1]["role"] == "user" and jcs(history) == jcs(turns),
        "tool conversation",
    )
    context = parse(messages[1]["content"])
    require(jcs(context["input"]) == jcs(plan["input"]), "different input")
    return context


def score_case(frozen, root, lock, suite, i, case, seen):
    audit = []
    summary = read(root / "outcome.json")
    plan = follow(frozen, lock["plans"][i]["plan"], frozen)[1]
    target = follow(frozen, plan["targetSnapshot"], frozen)[1]
    files = follow(frozen, plan["initialState"], frozen)[1]
    require(
        plan["kind"] == "TaskPlan"
        and plan["taskId"] == case["id"]
        and plan["targetSnapshot"] == lock["target"]
        and jcs(files) == jcs(case["initial"])
        and jcs(plan["input"]) == jcs(case["input"])
        and plan["budget"] == case.get("budget", suite["budget"]),
        "inconsistent plan",
    )
    lead = plan["submitBy"]
    slots = {m["memberId"]: m for m in plan["members"]}
    require(len(slots) == len(plan["members"]) and lead in slots, "invalid roster")
    agents = {who: follow(frozen, slot["snapshot"], frozen)[1] for who, slot in slots.items()}
    from datetime import datetime
    import re
    for snapshot in [target, *agents.values()]:
        stamp = snapshot["createdAt"]
        require(re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.][0-9]+)?Z", stamp),
                "invalid snapshot time")
        datetime.fromisoformat(stamp)
    settings = target["effectiveConfiguration"]["settings"]
    policy = settings.get("policy")
    if policy:
        require(
            policy["submitBy"] == lead and policy["requiredChecks"] == plan["requiredChecks"], "wrong policy"
        )
        for who, slot in slots.items():
            (pin,) = [m for m in settings["members"] if m["memberId"] == who]
            require(
                pin["snapshot"] == slot["snapshot"]
                and pin["agentId"] == agents[who]["target"]["id"]
                and all(
                    any(p == s or s.endswith("/") and p.startswith(s) for s in pin["writeScope"])
                    for p in slot["writeScope"]
                ),
                "invalid pin or scope",
            )
    else:
        require(len(slots) == 1 and slots[lead]["snapshot"] == plan["targetSnapshot"], "invalid solo")
    rule_ids = [item["checkId"] for item in plan["checkRules"]]
    require(
        len(set(rule_ids)) == len(rule_ids)
        and set(rule_ids) == set(case.get("checks", {})) == set(plan["requiredChecks"]),
        "wrong checks",
    )
    execution = (policy or {}).get("execution")
    review = execution and (execution["review"] == "always" or plan["delegations"])
    workflow = read(root / "workflow.json") if execution else None
    events = iter(workflow["events"]) if execution else None
    usage, rounds, artifacts, outputs = Counter(), Counter(), {}, {}
    public, observations, review_passed = {}, {}, None
    retries = 0
    retry = None
    steps = sorted(int(p.name[5:]) for p in root.glob("step-*"))
    require(
        steps and len(steps) > 1 and len(steps) == summary["step"] + 1 and steps == list(range(len(steps))),
        "missing steps",
    )
    for step in steps:
        base = root / f"step-{step}"
        checking = step == steps[-1] or (base / "check-0/receipt.json").is_file()
        views, owners, participants = {}, {}, set()
        turns, completed, contexts = {}, set(), {}
        for folder in sorted(base.glob("m[0-9]*"), key=lambda p: int(p.name[1:])):
            usage["modelRequests"] += 1
            require(folder.name == f"m{usage['modelRequests']:02d}", "non-contiguous requests")
            identity = read(folder / "identity.json")
            who = identity["member"]
            require(who not in completed and (not checking or who == lead), "extra participant")
            participants.add(who)
            slot, snapshot = slots[who], agents[who]
            rounds[who] += 1
            settings = snapshot["effectiveConfiguration"]["settings"]
            require(
                identity["snapshotDigest"] == jcs(snapshot)
                and identity["agentId"] == snapshot["target"]["id"]
                and identity["eventId"] == plan["taskId"]
                and rounds[who] == identity["round"] <= settings["maxModelRounds"],
                "wrong participant",
            )
            request, answer = read(folder / "request.json"), read(folder / "response.json")
            require(
                answer["model"] == request["model"] == settings["model"]["binding"]["resourceId"],
                "model mismatch",
            )
            structured = checking or rounds[who] == settings["maxModelRounds"]
            contexts[who] = verify_request(request, settings, slot, structured, turns.setdefault(who, []), plan)
            if not checking:
                require(
                    contexts[who]["writeScope"] == slot["writeScope"]
                    and jcs(contexts[who]["files"]) == jcs(files),
                    "wrong work context",
                )
            if (folder / "transport.json").is_file():
                wire = read(folder / "transport.json")
                require(
                    wire["status"] == 200
                    and wire["requestDigest"] == sha(folder / "request.json")
                    and wire["responseDigest"] == sha(folder / "response.json"),
                    "transport mismatch",
                )
            charge = answer["usage"]
            require(
                all(type(charge[k]) is int and charge[k] >= 0 for k in ("prompt_tokens", "completion_tokens")),
                "invalid usage",
            )
            require(
                charge["prompt_tokens"] <= settings["prompt"]["maxInputTokens"]
                and charge["completion_tokens"] <= request["max_tokens"],
                "request budget",
            )
            usage.update(inputTokens=charge["prompt_tokens"], outputTokens=charge["completion_tokens"])
            (choice,) = answer["choices"]
            message = choice["message"]
            if not message.get("tool_calls"):
                require(
                    not (folder / "tool.json").exists() and not (folder / "intent.json").exists(), "orphan tool"
                )
                outputs[who] = parse(message["content"])
                if not checking:
                    require(jcs(outputs[who]) == jcs(read(folder / "output.json")), "wrong worker output")
                completed.add(who)
                continue
            (call,) = message["tool_calls"]
            tool, intent = read(folder / "tool.json"), read(folder / "intent.json")
            require(
                call["id"] and all(t.get("tool_call_id") != call["id"] for t in turns[who]), "duplicate call"
            )
            turns[who].extend(
                [
                    dict(role="assistant", content=message.get("content"), tool_calls=[call]),
                    dict(role="tool", tool_call_id=call["id"], content=tool["output"]),
                ]
            )
            usage["toolCalls"] += 1
            (bound,) = [t for t in settings["tools"] if t["toolId"] == tool["toolId"]]
            require(
                call["id"] == tool["callId"] == intent["callId"]
                and tool["toolId"] == intent["toolId"]
                and call["function"]["name"] == bound["modelName"]
                and tool["member"] == who
                and any(t["function"]["name"] == bound["modelName"] for t in request["tools"])
                and set(tool["changes"]) <= set(slot["writeScope"])
                and (not tool["changes"] or bound["access"] == "write"),
                "unauthorized tool evidence",
            )
            if who not in views:
                views[who] = deepcopy(files)
            require(intent["before"] == jcs(views[who]), "wrong tool input")
            for path in tool["changes"]:
                require(owners.setdefault(path, who) == who, "concurrent write")
            views[who].update(tool["changes"])
            require(tool["after"] == jcs(views[who]), "wrong tool output")
            artifacts.update(tool["changes"])
        require(participants == completed, "unfinished calls")
        files.update(artifacts)
        final = step == steps[-1]
        if not checking:
            require(participants and (retry is None or retry in participants), "missing worker")
            retry = None
            continue
        require(retry is None, "missing repair step")
        for n, item in enumerate(plan["checkRules"]):
            name, rule = item["checkId"], item["rule"]
            config = check_rule(rule, frozen)
            require(jcs(config) == jcs(case["checks"][name]["equals"]), "different rule")
            folder = base / f"check-{n}"
            derived, facts = derive(case["checks"][name], folder, lock, artifacts, seen)
            ok, _, event = verify_receipt(root, folder, plan, name, rule, artifacts, config, events, derived)
            audit.append(
                dict(
                    step=step, checkId=name, passed=ok, artifactSetDigest=jcs(artifact_set(artifacts)), **facts
                )
            )
            public[name], observations[name] = ok, derived
            if event and "rework" in event:
                repair = event["rework"]
                (owner,) = repair["members"]
                require(
                    not ok
                    and retry is None
                    and slots[owner]["writeScope"]
                    and repair["writeScope"] == slots[owner]["writeScope"]
                    and jcs(parse(repair["diagnostic"])) == jcs(observations[name]),
                    "unjustified repair",
                )
                retry = owner
        if review or plan["delegations"]:
            require(
                jcs(contexts[lead]["checks"]) == jcs(observations)
                and jcs(contexts[lead]["artifacts"]) == jcs(artifacts),
                "wrong review context",
            )
        if review:
            rule = execution["reviewRule"]
            review_passed, proof, event = verify_receipt(
                root,
                base / "review",
                plan,
                "workflow-review",
                rule,
                artifacts,
                check_rule(rule, frozen),
                events,
            )
            expected = dict(memberId=lead, instanceId=slots[lead]["instanceId"])
            require(
                lead in participants
                and event["reviewer"] == expected
                and "rework" not in event
                and proof["review"] == dict(expected, **{"round": retries})
                and proof["producerId"] == agents[lead]["target"]["id"]
                and jcs(proof["observation"]) == jcs(outputs[lead]),
                "review mismatch",
            )
        require((retry is None) == final, "unconfirmed rework")
        if retry is not None:
            retries += 1

    delivery = read(base / "delivery.json")
    usage["elapsedMs"] = summary["usage"]["elapsedMs"]
    require(
        type(usage["elapsedMs"]) is int
        and usage["elapsedMs"] >= 0
        and set(rounds) == set(slots)
        and jcs(dict(usage)) == jcs(summary["usage"])
        and jcs(artifacts) == jcs(delivery["artifacts"])
        and artifact_set(artifacts) == delivery["artifactSet"]
        and delivery["by"] == lead
        and jcs(outputs[lead]) == jcs(delivery["output"])
        and jcs(observations) == jcs(delivery["checks"])
        and isinstance(delivery["submitted"], bool),
        "inconsistent delivery",
    )
    require(
        summary["rework"] == retries
        and (
            not execution
            or (
                workflow["reworkRounds"] == retries <= execution["maxReworkRounds"]
                and next(events, None) is None
            )
        ),
        "wrong rework count",
    )
    within = all(usage[k] <= v for k, v in plan["budget"].items())
    require(case["assertions"] and all(r["op"] == "equals" for r in case["assertions"]), "invalid assertion")
    assertions = [equals(delivery, rule) for rule in case["assertions"]]
    ok = (
        set(artifacts) == set(case["artifacts"])
        and within
        and all(public.values())
        and review_passed is not False
        and delivery["submitted"]
        and all(assertions)
    )
    return dict(
        id=case["id"],
        verdict="pass" if ok else "fail",
        assertions=assertions,
        submitted=delivery["submitted"],
        usage=dict(usage),
        rework=retries,
        publicChecks=public,
        rawChecks=audit,
        reviewPassed=review_passed,
        withinBudget=within,
    )
