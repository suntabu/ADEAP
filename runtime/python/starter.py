"""Trusted project templates and the no-network decision exercise."""
from copy import deepcopy
import json
from pathlib import Path
import re
import tempfile
import uuid

from common import follow, jcs, local, now, read, ref, require, save, sha, validate
from core import model

ROOT = Path(__file__).resolve().parents[2]
SPEC = ROOT / "docs/spec"
SCHEMA = SPEC / "schemas"
CORE = SPEC / "examples/core"
TEAM = ROOT / "examples/fulfillment"
ROLES = CORE / "operational-assurance/roles"
DRAFTS = {"general": CORE / "agents/solo/agent.definition.json",
          "research-report": ROLES / "research.definition.json",
          "super-agent": CORE / "agents/personal-coordinator/agent.definition.json",
          "memory-agent": CORE / "agents/memory-organizer/agent.definition.json"}
RID = "urn:example:renderer:local-core"
MODEL = "urn:adeap:local:classifier"
SIM = "adeap-keywords-v1"
TEXT = ("按 parameters.question 对 input.situation 分类。criteria 为逗号分隔的关键词，"
        "匹配词数最多的类别胜出。无匹配或并列时使用最后一个类别。只返回 selected 和 choiceId。")
CASES = [
    ("修改按钮颜色", "frontend"), ("修复页面闪烁", "frontend"),
    ("更新表单提示", "frontend"), ("调整移动端布局", "frontend"),
    ("新增查询接口", "backend"), ("优化数据库索引", "backend"),
    ("清理过期缓存", "backend"), ("修复鉴权失败", "backend"),
    ("讨论下季度目标", "other"), ("需求待确认", "other"),
]


def family(doc):
    target = doc["target"]
    for kind, role in (("agent", "decision"), ("group", "group")):
        if target["kind"] == kind and re.fullmatch("urn:adeap:local:" + role + ":[0-9a-f]{32}", target["id"]):
            return role
    return None


def materials():
    return dict(renderer=dict(rendererId=RID, version="1", implementationDigest=sha(Path(model.__file__)),
                              rules=model.RULES),
                templates=dict(templates=[dict(templateId="development", content=TEXT)]))


def snapshot(root, source, created):
    require(source["agentType"] == "decision" and not source["tools"] and source["model"]["modelId"] == MODEL,
            "unsupported_role")
    settings = deepcopy({k: source[k] for k in ("prompt", "model", "parameters", "tools", "maxModelRounds")})
    prompt = settings["prompt"]
    require(prompt.pop("rendererId") == RID and prompt["templateIds"] == ["development"], "unsupported_template")
    for key, content in materials().items():
        file = root / (key + ".json")
        require(read(file) == content, "unsupported_template")
        prompt[key] = ref(root, file)
    settings["model"]["binding"] = dict(resourceId=SIM, version="1")
    ec = dict(agentType="decision", responsibilities=source["responsibilities"],
              capability=source["capability"], settings=settings)
    return dict(kind="AgentSnapshot", protocolVersion="0.7", target=dict(kind="agent", id=source["agentId"]),
                snapshotId="draft-" + jcs([created, ec])[7:23], createdAt=created, effectiveConfiguration=ec)


def check(root, snap):
    ec = snap["effectiveConfiguration"]
    settings = ec["settings"]
    require(family(snap) == "decision" and ec["agentType"] == "decision" and not settings["tools"]
            and settings["model"]["modelId"] == MODEL and settings["maxModelRounds"] == 1
            and settings["model"]["binding"] == dict(resourceId=SIM, version="1"), "unsupported_role")
    require(settings["prompt"]["templateIds"] == ["development"], "unsupported_template")
    ids = [row["id"] for row in settings["parameters"]["choices"]]
    require(len(set(ids)) == len(ids), "duplicate_choice")
    for key, content in materials().items():
        link = settings["prompt"][key]
        require(link["uri"] == key + ".json" and follow(root, link, root)[1] == content, "unsupported_template")


def arm(root, selection, dest, created, draft=None, sources=None):
    for key, item in materials().items():
        save(dest / (key + ".json"), item)
    snap = selection[1]
    if draft is not None:
        snap = snapshot(root, draft, created)
        save(dest / "sources/agent.json", draft)
    validate(SCHEMA, snap, "AgentSnapshot")
    check(dest, snap)
    file = dest / ("snapshot." + snap["snapshotId"] + ".json")
    save(file, snap)
    return dict(snapshot=ref(dest, file), label=snap["snapshotId"], limit=0)


def choice_ids(directory, pair):
    """Read the two pinned decision vocabularies, never the mutable source."""
    def ids(arm):
        root = directory / arm
        snap = follow(root, pair["arms"][arm]["snapshot"], root)[1]
        settings = snap["effectiveConfiguration"]["settings"]
        return {choice["id"] for choice in settings["parameters"]["choices"]}
    return ids("baseline"), ids("candidate")


def decision(root):
    src = read(ROLES / "decision.definition.json")
    src["capability"].update(capabilityId="urn:adeap:local:triage", description="根据需求文本分流。")
    src["responsibilities"][0]["description"] = "每次只选一个类别。"
    src["model"] = dict(modelId=MODEL, parameters=dict(temperature=0, maxOutputTokens=256))
    choices = [dict(id="frontend", criteria="按钮,页面,表单"), dict(id="backend", criteria="接口,数据库,缓存"),
               dict(id="other", criteria="无法确定")]
    src["parameters"].update(question="这个需求交给哪个团队？", choices=choices)
    for key, content in materials().items():
        save(root / (key + ".json"), content)
    save(root / "cases.json", [dict(id=f"R{i:02}", text=text, expected=answer)
                               for i, (text, answer) in enumerate(CASES, 1)])
    return src


def create(parent, request):
    role, name = request["kind"], request["name"].strip()
    require(role in (*DRAFTS, "decision", "group") and name and len(name) <= 100 and name.isprintable(), "invalid_project")
    uid = uuid.uuid4().hex
    identity = "urn:adeap:local:" + role + ":" + uid
    dest = parent / (role + "-" + uid[:12])
    entry = "agent.definition.json"
    with tempfile.TemporaryDirectory(dir=parent) as stage:
        root = Path(stage) / "project"
        root.mkdir()
        group = role == "group"
        if group:
            src = read(TEAM / entry)
        else:
            src = decision(root) if role == "decision" else read(DRAFTS[role])
        src["groupId" if group else "agentId"] = identity
        src["name"] = name
        validate(SCHEMA, src)
        save(root / entry, src)
        if role in ("decision", "group"):
            entry = "agent.manifest.json"
            doc = read(TEAM / entry)
            doc["target"] = dict(kind="group" if group else "agent", id=identity)
            save(root / doc["spec"]["uri"], follow(TEAM, doc["spec"], TEAM)[1])
            if group:
                for path in TEAM.rglob("*.json"):
                    rel = path.relative_to(TEAM)
                    if rel.parts[0] in ("clerk", "supervisor", "review.json", "templates.json", "renderer.json"):
                        save(root / rel, read(path))
                snap = read(TEAM / "snapshot.v1.json")
                snap.update(target=doc["target"], createdAt=now())
            else:
                snap = snapshot(root, src, now())
                snap["snapshotId"] = "v1"
            validate(SCHEMA, snap)
            save(root / "snapshot.v1.json", snap)
            doc["currentSnapshot"] = ref(root, root / "snapshot.v1.json")
            doc["snapshots"] = [doc["currentSnapshot"]]
            validate(SCHEMA, doc)
            save(root / entry, doc)
            from candidates import catalog
            catalog(root / entry)
        require(not dest.exists(), "project_exists")
        root.rename(dest)
    return dict(entry=str(dest / entry), project=str(dest))


def cases(rows):
    require(isinstance(rows, list) and 1 <= len(rows) <= 100, "invalid_cases")
    result = []
    ids = set()
    for row in rows:
        require(isinstance(row, dict) and set(row) == {"id", "text", "expected"} and
                all(isinstance(v, str) and v.strip() for v in row.values()) and
                re.fullmatch("[A-Za-z0-9_-]{1,64}", row["id"]) and row["id"] not in ids and
                len(row["text"]) <= 2048 and len(row["expected"]) <= 128, "invalid_cases")
        ids.add(row["id"])
        result.append(dict(id=row["id"], input=dict(situation=row["text"]), initial={}, artifacts=[],
                           assertions=[dict(pointer="/output/choiceId", op="equals", expected=row["expected"])]))
    return result


def live_model():
    return dict(provider="loopback", endpoint="http://127.0.0.1:18742/v1/chat/completions",
                modelId=MODEL, alias="Qwen3-4B-Instruct-2507-Q4_K_M", version="Q4_K_M")


def suite(manifest):
    path = local(manifest.parent, "cases.json", manifest.parent)
    require(path.stat().st_size <= 1024 * 1024, "invalid_cases")
    return dict(rendererId=RID, model=live_model(), budget=dict(modelRequests=1, toolCalls=0,
                inputTokens=10000, outputTokens=256, elapsedMs=120000), cases=cases(read(path)))


def export_suite(folder, suite, capability):
    """An inspectable protocol view of the same checks locked in bound-suite.json."""
    save(folder / "empty.json", {})
    items = []
    for i, case in enumerate(suite["cases"]):
        path = folder / f"check-{i}.json"
        save(path, case["assertions"][0])
        rule = dict(checkerId="urn:adeap:checker:json-equals", version="1", configuration=ref(folder, path))
        items.append(dict(caseId=case["id"], input=case["input"], trials=1, initialState=ref(folder, folder / "empty.json"),
                          checks=[dict(checkId="choice", description="核对分流结果", required=True, rule=rule)],
                          requirements=[dict(id="route", description="选中预期类别", assertions=["choice"])]))
    doc = dict(protocolVersion="0.7", kind="EvalSuite", suiteId="urn:adeap:local:suite:" + jcs(items)[7:],
               capabilityId=capability, cases=items)
    validate(SCHEMA, doc)
    save(folder / "suite.json", doc)


def simulate(folder, body):
    # Provider boundary: only the actual request is visible. Never consult cases or scoring.
    context = json.loads(body["messages"][1]["content"])
    text = context["input"]["situation"].casefold()
    choices = context["parameters"]["choices"]
    scores = []
    for row in choices[:-1]:
        words = {word.strip().casefold() for word in re.split("[,，]", row["criteria"]) if word.strip()}
        scores.append(sum(word in text for word in words))
    best = max(scores)
    selected = choices[scores.index(best) if best and scores.count(best) == 1 else -1]
    output = dict(status="selected", choiceId=selected["id"])
    msg = dict(role="assistant", content=json.dumps(output, ensure_ascii=False))
    answer = dict(model=body["model"], choices=[dict(message=msg)], usage=dict(prompt_tokens=0, completion_tokens=0))
    save(folder / "response.json", answer)
    return answer
