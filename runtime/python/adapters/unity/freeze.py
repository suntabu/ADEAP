"""Bind existing ADEAP agents to local resources and prepare locked plan candidates."""
import os
import shutil
import glm_messages
import sys
from pathlib import Path

from common import follow, jcs, local, now, read, ref, require, save, sha, validate

HERE = Path(__file__).resolve().parents[2]
REPO = HERE.parents[1]
DOCS = REPO / "docs/spec"
CORE = DOCS / "examples/core"


def freeze(config, output, *, experiment=None, manifest=None):
    cfg = read(config)
    assets = cfg["host"]["checker"]
    from .resources import check_profile
    check_profile(REPO, assets)
    require(cfg["spec"] == "spec-revision.2026-12-20.1.json", "unsupported revision")
    require(config.suffix == ".json" and config.name not in {"protocol.schema.json",cfg["spec"]}, "invalid input name")
    if experiment:
        cfg["profiles"] = {name: obj["limit"] for name, obj in experiment["arms"].items()}
        cfg["title"] = "ADEAP development comparison"
    if manifest is not None:
        require(experiment is None, "conflicting modes")
        from candidates import catalog
        package_root, _, current, choices = catalog(manifest)
        active_path, active, selected = choices[current]
        cfg["profiles"] = {"current":active["effectiveConfiguration"]["settings"]["policy"]["execution"]["maxReworkRounds"]}
        cfg["title"] = "ADEAP current snapshot"
    model = cfg["model"]
    for key,entry in (("editor",assets),("server",model),("weights",model)):
        if key not in entry:
            continue
        variable = {"editor": "ADEAP_UNITY_EDITOR", "server": "ADEAP_MODEL_SERVER",
                    "weights": "ADEAP_MODEL_WEIGHTS"}[key]
        require(entry[key] == "env:" + variable, f"Host binding must use {variable}")
        loc = os.environ.get(variable)
        require(loc and Path(loc).is_absolute(), f"Set {variable} to a local absolute file path")
        resolved = Path(loc).expanduser().resolve(strict=True)
        require(resolved.is_file(),f"Not a file: {key}")
        entry[key] = str(resolved)
    output.mkdir(parents=True)
    f = output / "frozen"
    f.mkdir()
    save(f / config.name, cfg)
    shutil.copyfile(HERE / "VERSION", f / "VERSION")
    for path in [DOCS / "schemas/protocol.schema.json", DOCS / "protocol.md", CORE / cfg["spec"]]:
        shutil.copyfile(path, f / path.name)
    spec = read(f / cfg["spec"])
    require(sha(f / "protocol.md") == spec["normativeDocumentDigest"] and
            jcs(read(f / "protocol.schema.json")) == spec["schemaDigest"], "wrong specification")
    require(cfg["initial"]["path"] == assets["allowedSource"], "unknown artifact")
    source = local(REPO, cfg["initial"]["source"], REPO)
    require(sha(source) == cfg["initial"]["digest"], "initial candidate changed")
    shutil.copyfile(source, f / "initial.txt")
    save(f / "initial.json", {"path": cfg["initial"]["path"], "digest": sha(source)})
    for part in ("Assets", "Packages", "ProjectSettings"):
        shutil.copytree(REPO / assets["project"] / part, f / "project" / part)
    shutil.copyfile(REPO / assets["launcher"], f / "check.ps1")
    shutil.copyfile(REPO / assets["guard"], f / "guard.py")
    for item in cfg["assertions"]:
        if "independent" in item:
            name = item["independent"]
            require(name=="holdout.cs", "unsupported independent test")
            shutil.copyfile(local(HERE, name, HERE), f / Path(name).name)
    for path in HERE.glob("*.py"):
        shutil.copyfile(path, f / path.name)
    for package in ("core", "adapters"):
        shutil.copytree(HERE / package, f / package, ignore=shutil.ignore_patterns("__pycache__"))
    for file in ("replay.py", "Program.cs"):
        shutil.copyfile(HERE / "adapters/unity" / file, f / file)
    for path in (HERE / "Replay").glob("*.*"):
        if path.is_file():
            shutil.copyfile(path, f / path.name)
    shutil.copyfile(REPO/"evaluation/independent/CSharp/Artifacts.cs",f/"Artifacts.cs")
    for path in (HERE/"Replay/bin/Debug/net10.0").glob("*"):
        if path.suffix in (".dll",".json"):
            shutil.copyfile(path,f/path.name)
    require((f/"Replay.dll").exists(),"build Replay first")
    tools = cfg["host"]["toolBindings"]
    cloud = model.get("provider") == glm_messages.PROVIDER
    if cloud:
        physical = glm_messages.binding(model,assets["editor"])
    else:
        physical = {k: sha(Path(p)) for k,p in dict(weights=model["weights"],server=model["server"],editor=assets["editor"]).items()}
    invocation = dict(resourceId="local-process",version="1",arguments=["-runTests","-testPlatform","EditMode"],
                      implementationDigest=sha(f/"check.ps1"))
    test_rule = dict(format="nunit3", successExitCode=0, requiredTests=assets["tests"],invocation=invocation)
    validate(f,test_rule,"ProcessTestsRule")
    save(f/"check.json",test_rule)

    def original(folder):
        entry = local(CORE, folder, CORE) / "agent.manifest.json"
        manifest = read(entry)
        validate(f,manifest)
        require(follow(entry.parent,manifest["spec"],CORE)[1] == spec,"different agent spec")
        path,obj = follow(entry.parent,manifest["currentSnapshot"],CORE)
        require(obj["target"] == manifest["target"],"wrong manifest target")
        return path,obj

    def bind(path, doc, name, root=CORE):
        validate(f,doc)
        ident = doc["target"]["id"]
        save(f/"original"/(name+".json"),doc)
        ec = doc["effectiveConfiguration"]
        settings = ec["settings"]
        require(ec["agentType"] in ("general","super-agent"),"unsupported agent type")
        settings["model"] = dict(modelId=("urn:cloud:model:" if cloud else "urn:local:model:")+model["alias"],parameters=model["parameters"],
            binding=dict(resourceId=model["alias"],version=physical["provider" if cloud else "weights"]))
        prompt = settings["prompt"]
        for key in ("renderer","templates"):
            _, item = follow(path.parent,prompt[key],root)
            if key == "renderer":
                require(item["rules"] == {"order":["system_templates","input","authorized_tool_results"],"expandOnce":True},
                        "unknown renderer")
                item["implementationDigest"]=sha(f/"core/model.py")
            elif ident in cfg["host"]["instructions"]:
                item["templates"].append(dict(templateId="local",content=cfg["host"]["instructions"][ident]))
                prompt["templateIds"].append("local")
            dest = f/(name+"."+key+".json")
            save(dest,item)
            prompt[key] = ref(f,dest)
        if ec["agentType"]=="super-agent":
            settings["parameters"]["coordinationBudget"]=cfg["coordBudget"]
            if "hostAccess" in settings["parameters"]:
                settings["parameters"]["hostAccess"]["requestBudget"]=cfg["budget"]
        settings["tools"].extend(cfg["host"]["extensions"].get(ident,[]))
        for tool in settings["tools"]:
            binding=tools[tool["toolId"]]
            tool.update({k:binding[k] for k in ("resourceId","modelName","version")},digest=sha(f/"adapters/unity/resources.py"))
        doc.pop("sourceArchive",None)
        doc.update(snapshotId=doc["snapshotId"]+"-local",createdAt=created)
        validate(f,doc)
        dest=f/(name+".json")
        save(dest,doc)
        return ref(f,dest)

    created=experiment["createdAt"] if experiment else now()
    if manifest is not None:
        # The portable candidate keeps the timestamp and relative binding names used by its trial.
        created=active["createdAt"]
    router=bind(*original(cfg["coordinator"]),"router")
    def bind_group(gp, group, root, prefix):
        validate(f,group)
        save(f/"original"/(prefix+"group.json"),group)
        group.pop("sourceArchive",None)
        settings=group["effectiveConfiguration"]["settings"]
        policy=settings["policy"]
        execution=policy["execution"]
        rule=execution["reviewRule"]
        _,review=follow(gp.parent,rule["configuration"],root)
        require(rule["checkerId"]=="urn:adeap:checker:json-equals" and rule["version"]=="1" and
                review["op"]=="equals","unsupported review rule")
        save(f/(prefix+"review.json"),review)
        rule["configuration"]=ref(f,f/(prefix+"review.json"))
        roster=[]
        for m in settings["members"]:
            path,agent=follow(gp.parent,m["snapshot"],root)
            mid=m["memberId"]
            require(mid.isidentifier() and agent["target"]["id"]==m["agentId"],"member identity")
            m["snapshot"]=bind(path,agent,prefix+"member-"+mid,root)
            if m.get("role")!="coordinator":
                allowed=[cfg["initial"]["path"]] if any(cfg["initial"]["path"]==scope or
                       (scope.endswith("/") and cfg["initial"]["path"].startswith(scope)) for scope in m["writeScope"]) else []
                roster.append(dict(memberId=mid,instanceId=mid+"-instance",snapshot=m["snapshot"],writeScope=allowed))
        lead=policy["submitBy"]
        require(lead in policy["delegateBy"] and policy["requiredChecks"]==[assets["id"]],"unsupported submission policy")
        return group, roster, lead

    if manifest is not None:
        shared = bind_group(active_path, active, package_root, "candidate-" if current.startswith("draft-") else "baseline-")
    elif not experiment:
        shared = bind_group(*original(cfg["group"]), CORE, "")

    plans={}
    for arm,limit in cfg["profiles"].items():
        require(arm.isidentifier(),"invalid label")
        if experiment:
            spec_arm = experiment["arms"][arm]
            folder = Path(experiment["directory"]) / arm
            gp, obj = follow(folder, spec_arm["snapshot"], folder)
            group, roster, lead = bind_group(gp, obj, folder, arm+"-")
        else:
            group, roster, lead = shared
        policy = group["effectiveConfiguration"]["settings"]["policy"]
        execution = policy["execution"]
        if experiment or manifest is not None:
            require(limit == execution["maxReworkRounds"], "policy changed")
        else:
            execution["maxReworkRounds"]=limit
        group.update(createdAt=created,snapshotId=group["snapshotId"]+"-bound" if experiment or manifest is not None else "local-"+arm)
        validate(f,group)
        target=f/("group-"+arm+".json")
        save(target,group)
        plans[arm]={}
        for event in cfg["events"]:
            validate(f,event,"CoordinationEvent")
            eid=event["eventId"]
            require(eid.isidentifier() and eid not in plans[arm],"event id conflict")
            members=[dict(r,instanceId=arm+"-"+eid+"-"+r["memberId"]) for r in roster]
            jobs=[{"from":lead,"to":m["memberId"],"writeScope":m["writeScope"],
                   "objective":"；".join(r["description"] for r in read(f/m["snapshot"]["uri"])["effectiveConfiguration"]["responsibilities"])}
                  for m in members if m["memberId"]!=lead]
            plan=dict(protocolVersion="0.7",kind="TaskPlan",taskId=arm+"-"+eid,targetSnapshot=ref(f,target),
                      initialState=ref(f,f/"initial.json"),input=event["content"],members=members,budget=cfg["budget"],
                      submitBy=lead,delegations=jobs,requiredChecks=policy["requiredChecks"],
                      checkRules=[dict(checkId=assets["id"],rule=dict(checkerId="urn:adeap:checker:process-tests",
                                  version="1",configuration=ref(f,f/"check.json")))])
            validate(f,plan)
            dest=f/("plan-"+arm+"-"+eid+".json")
            save(dest,plan)
            plans[arm][eid]=ref(f,dest)
    lock=dict(registeredAt=now(),config=config.name,router=router,plans=plans,physical=physical,
              files={p.relative_to(f).as_posix():sha(p) for p in sorted(f.rglob("*")) if p.is_file()})
    if experiment:
        lock["development"] = {k:v for k,v in experiment.items() if k != "directory"}
    if manifest is not None:
        lock["publishedSnapshot"] = {"snapshotId":current, "digest":selected["digest"]}
    save(output/"lock.json",lock)
    return sha(output/"lock.json")
