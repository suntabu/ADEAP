"""Coordinated development experiment and its original event/evidence format."""
import collections
import concurrent.futures
import json
import shutil
import glm_messages
import time
from pathlib import Path

import jsonschema
from core.model import Session
from core.providers import local_provider
from . import resources
from common import follow, jcs, now, parse, pointer, read, ref, require, save, sha, validate


def choice(options):
    return dict(type="object", additionalProperties=False, required=["action","reason"],
                properties=dict(action=dict(type="string",enum=options),reason=dict(type="string",minLength=1)))


class Window(Session):
    def __init__(self, root, lock, arm):
        folder = root / "frozen"
        config = read(folder / lock["config"])
        cloud = config["model"].get("provider") == glm_messages.PROVIDER
        super().__init__(folder, root / arm, config, glm_messages.exchange if cloud else local_provider(config["model"]["endpoint"]))
        self.lock = lock
        self.router=self.load(lock["router"])
        self.policy=self.router["effectiveConfiguration"]["settings"]["parameters"]
        self.coord=collections.defaultdict(collections.Counter)
        self.log("open",arm=arm)

    def coordinate(self,event):
        eid=event["eventId"]
        agent=self.router
        require(agent["effectiveConfiguration"]["agentType"]=="super-agent","not coordinator")
        grants=self.policy["hostAccess"]
        actions=set(next(x["actions"] for x in self.policy["eventRules"] if
                         (x["sourceId"],x["eventType"])==(event["sourceId"],event["eventType"]))) & set(grants["operations"])
        plan=self.load(self.lock["plans"][self.arm][eid])
        group=self.load(plan["targetSnapshot"])
        capability=group["effectiveConfiguration"]["capability"]
        contract=self.cfg["contracts"][eid]
        options=["ignore"] if "ignore" in actions else []
        if "ask" in actions:
            options.append("ask")
        if "reply" in actions and grants["selfHandle"]=="read_only_reply" and contract["requiredAccess"]=="read" and "replySchema" in contract:
            options.append("reply")
        workers={}
        can_write=any(m["writeScope"] for m in plan["members"])
        if ("startTask" in actions and "discoverAgents" in grants["operations"] and
                (can_write or contract["requiredAccess"]=="read") and jsonschema.Draft202012Validator(
                capability["inputSchema"]).is_valid(event["content"])):
            key="startTask:"+self.cfg["workerId"]
            workers[key]=capability["description"]
            options.append(key)
        started=time.monotonic()
        result,seq=self.call(agent,"@router",eid,dict(event=event,available=workers,actions=options,delivery=contract["delivery"],
            instruction="根据职责和匹配程度选择动作。需要工作区操作时派发匹配执行者。可自行只读完成的选择 reply。ask 仅用于缺必要信息。"),choice(options))
        self.log("route",member="@router",event=eid,seq=seq,**result)
        action=result["action"]
        data=dict(kind=action,actionId=eid)
        if action in workers:
            data.update(kind="startTask",expectedTaskVersion=0,target=dict(workerId=self.cfg["workerId"],
                        workspaceId=self.arm+"-"+self.cfg["workspaceId"],taskId=plan["taskId"]))
        elif action=="reply":
            reply,_=self.call(agent,"@router",eid,dict(request=event,format=contract["replySchema"]),contract["replySchema"])
            data.update(audienceId=event["principalId"],message=json.dumps(reply,ensure_ascii=False))
        else:
            return dict(status="not_handled",reason=result["reason"])
        require((time.monotonic()-started)*1000<=self.policy["coordinationBudget"]["elapsedMs"],"coordination deadline")
        validate(self.f,data,"CoordinationAction")
        save(self.out/(eid+".action.json"),data)
        if action in workers:
            return self.group(eid,plan,group)
        return dict(status="reply",message=reply)

    def group(self,eid,plan,group):
        output=self.out/eid
        output.mkdir()
        work=output/"artifact.txt"
        shutil.copyfile(self.f/"initial.txt",work)
        initial=follow(self.f,plan["initialState"],self.f)[1]
        require(sha(work)==initial["digest"],"initial mismatch")
        settings=group["effectiveConfiguration"]["settings"]
        policy=settings["policy"]
        execution=policy["execution"]
        reserve=execution["finalBudgetReserve"]
        lead=policy["submitBy"]
        require(lead==plan["submitBy"] and lead in policy["delegateBy"] and
                plan["budget"]==self.budget and plan["requiredChecks"]==policy["requiredChecks"],"unauthorized plan")
        slots={m["memberId"]:m for m in settings["members"] if m.get("role")!="coordinator"}
        roster={m["memberId"]:m for m in plan["members"]}
        agents={}
        for mid,entry in roster.items():
            agent=self.load(entry["snapshot"])
            slot=slots[mid]
            require(slot["snapshot"]==entry["snapshot"] and agent["target"]["id"]==slot["agentId"],"wrong pin")
            require(all(any(s==p or s.endswith("/") and p.startswith(s) for s in slot["writeScope"])
                        for p in entry["writeScope"]),"write scope escalation")
            agents[mid]=agent
        require(len(roster)==len(plan["members"]) and (policy["selection"]=="on_demand" or roster.keys()==slots.keys()),"roster")
        jobs={item["to"]:item for item in plan["delegations"] if item["from"]==lead}
        require(all(j["writeScope"]==roster[m]["writeScope"] for m,j in jobs.items()),"wrong delegation")
        checks={e["checkId"]:e["rule"] for e in plan["checkRules"]}
        review=execution["reviewRule"]
        review_rule=follow(self.f,review["configuration"],self.f)[1]
        workflow=dict(events=[],reworkRounds=0)
        history=[]
        state={}
        last_failed=None
        visited=set()
        def end(status,reason):
            validate(self.f,workflow,"WorkflowReview")
            save(output/"workflowReview.json",workflow)
            self.log("finish",event=eid,member=lead,action=reason)
            return dict(status=status,reason=reason,reworkRounds=workflow["reworkRounds"],digest=sha(work))

        def receipt(folder,check,rule,passed,details,reviewer=None):
            artifact=[dict(path=initial["path"],digest=sha(work))]
            common=dict(taskId=plan["taskId"],artifactSetDigest=jcs(artifact),independent=False,
                        checkerId=rule["checkerId"],checkerVersion=rule["version"])
            proof=dict(**common,**details)
            validate(self.f,proof,"CheckEvidence")
            save(folder/"check.evidence.json",proof)
            doc=dict(protocolVersion="0.7",kind="CheckReceipt",**common,checkId=check,
                     status="pass" if passed else "fail",evidence=[ref(folder,folder/"check.evidence.json")])
            validate(self.f,doc)
            save(folder/"receipt.json",doc)
            row=dict(kind="review" if reviewer else "public_check",artifacts=artifact,receipt=ref(output,folder/"receipt.json"))
            if reviewer:
                row["reviewer"]=reviewer
            workflow["events"].append(row)
            return row

        while True:
            passed=all(state.get(k,{}).get("passed") for k in plan["requiredChecks"])
            current=sha(work)
            # A completed write invalidates observations of the old candidate.
            # No second repair against the same failure without a new check.
            history=[h for h in history if h["artifactDigest"]==current]
            missing=set(plan["requiredChecks"])-state.keys()
            needs_check=bool(workflow["reworkRounds"] and missing and not last_failed)
            options=["delegate:"+mid for mid,job in jobs.items() if not (needs_check and job["writeScope"])]
            if passed:
                options.append("approved")
            options.append("stop")
            catalog={m:dict(objective=j["objective"],tools=[t["modelName"] for t in agents[m]["effectiveConfiguration"]["settings"]["tools"]])
                     for m,j in jobs.items()}
            view=dict(task=plan["input"],artifact=dict(path=initial["path"],content=work.read_text(encoding="utf8")),
                      artifactDigest=current,pendingChecks=sorted(missing),
                      members=catalog,allowedActions=options,requiredChecks=plan["requiredChecks"],currentChecks=state,
                      instruction="选择一个 allowedActions 值。delegate:成员 表示派发工作，approved 表示审核通过。reason 用一句话写依据和具体指令。stop 只用于无法补救的任务。不得假设未执行的检查已通过。")
            decision,seq=self.call(agents[lead],lead,eid,view,choice(options),history[-2:])
            self.log("decision",member=lead,seq=seq,event=eid,**decision)
            action=decision["action"]
            if action=="stop":
                return end("rejected","lead_stopped")
            if action=="approved":
                output_value=dict(summary=action)
                jsonschema.Draft202012Validator(group["effectiveConfiguration"]["capability"]["outputSchema"]).validate(output_value)
                observation=dict(observation=output_value)
                ok=self.remaining({}) and passed and pointer(observation,review_rule["pointer"])==review_rule["expected"]
                reviewer=dict(memberId=lead,instanceId=roster[lead]["instanceId"])
                receipt(self.out/f"m{seq:02d}","workflow-review",review,ok,
                        dict(producerId=slots[lead]["agentId"],**observation,
                             review={**reviewer,"round":workflow["reworkRounds"]}),reviewer)
                if ok:
                    shutil.copyfile(work,output/"submitted.txt")
                    return end("submitted","approved")
                return end("rejected","review_failed")
            mid=action.split(":",1)[1]
            job=jobs[mid]
            is_write=bool(job["writeScope"])
            key=(sha(work),mid)
            if key in visited:
                return end("rejected","unchanged_work")
            visited.add(key)
            require(not (needs_check and is_write),"missing fresh diagnosis")
            if is_write and last_failed:
                if workflow["reworkRounds"]>=execution["maxReworkRounds"]:
                    return end("rejected","maxReworkRounds")
                pending=collections.Counter(reserve)
                pending.update(modelRequests=2,toolCalls=1,outputTokens=agents[mid]["effectiveConfiguration"]["settings"]["model"]["parameters"]["maxOutputTokens"])
                pending.update(elapsedMs=self.cfg["host"]["checker"]["timeout"]*1000,
                               inputTokens=agents[mid]["effectiveConfiguration"]["settings"]["prompt"]["maxInputTokens"])
                if not self.remaining(pending):
                    return end("rejected","reserve_exhausted")
                row,diagnostic=last_failed
                row["rework"]=dict(diagnostic=diagnostic,members=[mid],writeScope=job["writeScope"])
                workflow["reworkRounds"]+=1
                self.log("rework",member=mid,event=eid,round=workflow["reworkRounds"],on=sha(work),diagnostic=diagnostic)
            self.log("delegate",member=mid,event=eid,by=lead,because=seq)
            agent=agents[mid]
            task=dict(task=plan["input"],assignment=job["objective"],directive=decision["reason"],
                      instruction="本次分工只执行自己的职责。需要操作时必须发出一次原生工具调用，不能只回复说明或 Markdown。",
                      artifact=view["artifact"])
            msg,call=self.call(agent,mid,eid,task,result=history[-2:],reserve=reserve if is_write else None)
            calls=msg.get("tool_calls",[])
            if len(calls)!=1:
                return end("rejected","missing_or_multiple_tool_calls")
            request=calls[0]
            function=request["function"]
            tool=next(t for t in agent["effectiveConfiguration"]["settings"]["tools"] if t["modelName"]==function["name"])
            args=parse(function["arguments"])
            jsonschema.Draft202012Validator(tool["inputSchema"]).validate(args)
            binding=self.cfg["host"]["toolBindings"][tool["toolId"]]
            folder=self.out/f"m{call:02d}"
            before=sha(work)
            hold=collections.Counter(reserve if is_write else {})
            hold.update(toolCalls=1)
            if "checkId" in binding:
                hold.update(elapsedMs=self.cfg["host"]["checker"]["timeout"]*1000)
            require(self.remaining(hold),"tool budget")
            self.usage["toolCalls"]+=1
            self.log("tool",member=mid,action=function["name"],seq=call,callId=request["id"],event=eid)
            value=resources.invoke(self.f,folder,work,tool,args,job["writeScope"],self.cfg)
            jsonschema.Draft202012Validator(tool["outputSchema"]).validate(value)
            record=dict(callId=request["id"],member=mid,toolId=tool["toolId"],argumentsDigest=jcs(args),
                        before=before,after=sha(work),output=value,at=now())
            save(folder/"tool.json",record)
            self.log("result",member=mid,seq=call,event=eid,action=value)
            history.append(dict(member=mid,artifactDigest=sha(work),result=value))
            if tool["access"]=="write":
                if before==sha(work):
                    return end("rejected","unchanged_artifact")
                state.clear()
                last_failed=None
            if "checkId" in binding:
                check=binding["checkId"]
                rule=checks[check]
                run=follow(self.f,rule["configuration"],self.f)[1]
                terminal=parse((folder/"process.jsonl").read_bytes().splitlines()[-1])
                proof=dict(producerId=slots[mid]["agentId"],process=dict(completed=True,timedOut=False,
                          exitCode=terminal["exitCode"],invocationDigest=jcs(run["invocation"])),
                          output=dict(uri="results.xml",digest=sha(folder/"results.xml"),mediaType="application/xml"))
                row=receipt(folder,check,rule,value["passed"],proof)
                state[check]=value
                if not value["passed"]:
                    last_failed=(row,value["diagnostic"])

    def execute(self):
        outcomes={}
        with concurrent.futures.ThreadPoolExecutor(max_workers=self.policy["maxRunningTasks"]) as pool:
            futures={event["eventId"]:pool.submit(self.coordinate,event) for event in self.cfg["events"]}
            for eid,future in futures.items():
                try:
                    outcomes[eid]=future.result()
                except Exception as ex:
                    import traceback
                    traceback.print_exc()
                    outcomes[eid]=dict(status="error",error=str(ex)[:500])
        ok=self.remaining({})
        save(self.out/"outcomes.json",dict(events=outcomes,usage=dict(self.usage),withinBudget=ok))
        self.log("closed",action=outcomes)
        for rule in self.cfg["assertions"]:
            eid=rule["eventId"]
            if "independent" in rule and outcomes[eid]["status"]=="submitted":
                folder=self.out/eid
                result=resources.test(self.f,folder/"independent",folder/"submitted.txt",self.cfg,rule["independent"])
                save(folder/"independent/result.json",result)
                self.log("independent",event=eid,action=result)


def execute(root, digest):
    require(sha(root/"lock.json")==digest,"wrong lock")
    lock=read(root/"lock.json")
    f=root/"frozen"
    require(all(sha(f/file)==digest for file,digest in lock["files"].items()),"frozen inputs changed")
    cfg=read(f/lock["config"])
    if cfg["model"].get("provider")==glm_messages.PROVIDER:
        require(glm_messages.binding(cfg["model"],cfg["host"]["checker"]["editor"])==lock["physical"],"binding changed")
    else:
        require(cfg["model"]["endpoint"]=="http://127.0.0.1:18742/v1/chat/completions","loopback only")
        for k,path in dict(weights=cfg["model"]["weights"],server=cfg["model"]["server"],editor=cfg["host"]["checker"]["editor"]).items():
            require(sha(Path(path))==lock["physical"][k],"binding changed")
    for arm in lock["plans"]:
        Window(root,lock,arm).execute()
