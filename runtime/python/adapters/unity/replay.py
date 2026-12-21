"""Independent offline scoring. No imports from the coordinator or adapters."""
import hashlib
import json
import sys
from datetime import datetime
from pathlib import Path
from xml.etree import ElementTree as ET

import rfc8785
import jsonschema
from referencing import Registry


def bounded(p):
    path = p.resolve()
    if not path.is_relative_to(root):
        raise ValueError("out of run")
    return path


def read(p):
    return json.loads(bounded(p).read_bytes())


def raw(p):
    return "sha256:"+hashlib.sha256(bounded(p).read_bytes()).hexdigest()


def digest(item):
    return "sha256:"+hashlib.sha256(rfc8785.dumps(item)).hexdigest()


def check(value):
    if not value:
        raise ValueError("inconsistent evidence")


def ptr(obj,path):
    for token in path.split("/")[1:]:
        obj=obj[int(token)] if isinstance(obj,list) else obj[token]
    return obj


def matches(rule,data):
    choices=rule["distinctChoice"]
    values=[ptr(data,k) for k in choices["pointers"]]
    return (len(values)==len(set(values)) and set(values)<=set(choices["options"]) and
            all(ptr(data,k)==v for k,v in rule["fields"].items()) and
            all(len(ptr(data,k))==v for k,v in rule["count"].items()))


def unity(folder, source, names):
    check(raw(folder/"input.cs")==source)
    begin,end=map(json.loads,(folder/"process.jsonl").read_bytes().splitlines())
    check(begin["phase"]=="started" and end["phase"]=="completed" and not end["timedOut"]
          and begin["pid"]==end["pid"] and begin["startedAt"]==end["startedAt"])
    root=ET.parse(folder/"results.xml").getroot()
    cases=root.findall(".//test-case")
    check(sorted(c.get("fullname") for c in cases)==sorted(names))
    return end["exitCode"]==0 and all(n.get("result")=="Passed" for n in [root,*root.iter("test-suite"),*cases])


def verify_glm(folder,req,res,witness,model):
    check(witness["provider"]=="glm-messages" and witness["endpoint"]==model["endpoint"]==
          "https://open.bigmodel.cn/api/anthropic/v1/messages" and witness["apiVersion"]=="2023-06-01")
    check(raw(folder/"glm.request.json")==witness["nativeRequestDigest"] and
          raw(folder/"glm.response.json")==witness["nativeResponseDigest"])
    body=read(folder/"glm.request.json")
    reply=read(folder/"glm.response.json")
    check(body["messages"]==req["messages"][1:] and body["thinking"]=={"type":"disabled"} and
          all(body[k]==req[k] for k in ("model","temperature","max_tokens","stream")))
    system=req["messages"][0]["content"]
    if "response_format" in req:
        system+="\nReturn only JSON matching this schema, without Markdown:\n"+json.dumps(
            req["response_format"]["json_schema"]["schema"],ensure_ascii=False,separators=(",",":"))
    check(body["system"]==system)
    check(body.get("tools",[])==[dict(name=t["name"],description=t["description"],input_schema=t["parameters"])
          for t in (item["function"] for item in req.get("tools",[]))])
    if "tools" in req:
        check(body["tool_choice"]==dict(type="auto",disable_parallel_tool_use=True))
    check(reply["model"].lower()==res["model"]==body["model"]==model["alias"] and reply["id"]==res["id"]
          and reply["role"]=="assistant" and reply["stop_reason"] in ("end_turn","tool_use","stop_sequence"))
    usage=reply["usage"]
    check(res["usage"]["prompt_tokens"]==usage["input_tokens"]+usage.get("cache_creation_input_tokens",0)
          +usage.get("cache_read_input_tokens",0) and res["usage"]["completion_tokens"]==usage["output_tokens"])
    msg=res["choices"][0]["message"]
    check(msg["content"]=="".join(p["text"] for p in reply["content"] if p["type"]=="text"))
    check([(p["id"],p["name"],p["input"]) for p in reply["content"] if p["type"]=="tool_use"]==
          [(c["id"],c["function"]["name"],json.loads(c["function"]["arguments"])) for c in msg.get("tool_calls",[])])


def replay(root,lock,arm):
    f=root/"frozen"
    check(arm.isidentifier())
    d=root/arm
    cfg=read(f/lock["config"])
    schema=read(f/"protocol.schema.json")
    def validate(value,kind):
        jsonschema.Draft202012Validator({"$defs":schema["$defs"],"$ref":"#/$defs/"+kind}, registry=Registry()).validate(value)
    def get(link,base=f):
        p=(base/link["uri"]).resolve()
        check(p.is_relative_to(root))
        obj=read(p)
        check(digest(obj)==link["digest"])
        return obj
    def trace(folder):
        req=read(folder/"request.json")
        resp=read(folder/"response.json")
        witness=read(folder/"transport.json")
        check(witness["status"]==200 and raw(folder/"request.json")==witness["requestDigest"]
              and raw(folder/"response.json")==witness["responseDigest"])
        if cfg["model"].get("provider")=="glm-messages":
            verify_glm(folder,req,resp,witness,cfg["model"])
        return req,resp
    log=list(map(json.loads,(d/"events.jsonl").read_bytes().splitlines()))
    check(log[0]["kind"]=="open" and log[0]["at"]>lock["registeredAt"])
    requests={}
    totals=dict(modelRequests=0,toolCalls=0,inputTokens=0,outputTokens=0)
    physical=set()
    events={e["eventId"]:e for e in cfg["events"]}
    router=get(lock["router"])
    for folder in sorted(d.glob("m[0-9][0-9]")):
        meta=read(folder/"identity.json")
        eid=meta["eventId"]
        member=meta["member"]
        plan=get(lock["plans"][arm][eid])
        snap=router if member=="@router" else get(next(m["snapshot"] for m in plan["members"] if m["memberId"]==member))
        check(meta["snapshotDigest"]==digest(snap) and meta["agentId"]==snap["target"]["id"])
        settings=snap["effectiveConfiguration"]["settings"]
        req,resp=trace(folder)
        check(resp["id"] not in physical)
        physical.add(resp["id"])
        check(req["model"]==resp["model"]==settings["model"]["binding"]["resourceId"] and
              req["temperature"]==settings["model"]["parameters"]["temperature"] and
              req["max_tokens"]==settings["model"]["parameters"]["maxOutputTokens"]>=resp["usage"]["completion_tokens"])
        prompt=settings["prompt"]
        templates={x["templateId"]:x["content"] for x in get(prompt["templates"])["templates"]}
        effective=snap["effectiveConfiguration"]
        expected="\n".join([templates[x] for x in prompt["templateIds"]] +
                           [effective["capability"]["description"]] +
                           [r["description"] for r in effective["responsibilities"]])
        check(req["messages"][0]=={"role":"system","content":expected})
        check([t["function"]["name"] for t in req.get("tools",[])]==[t["modelName"] for t in settings["tools"]])
        totals["modelRequests"]+=1
        totals["inputTokens"]+=resp["usage"]["prompt_tokens"]
        totals["outputTokens"]+=resp["usage"]["completion_tokens"]
        msg=resp["choices"][0]["message"]
        totals["toolCalls"]+=len(msg.get("tool_calls",[]))
        requests.setdefault(eid,[]).append((folder,member,req,msg,settings))
    check(all(totals[k]<=cfg["budget"][k] for k in totals))
    result=dict(**totals)
    for rule in cfg["assertions"]:
        eid=rule["eventId"]
        check(eid.isidentifier())
        rows=requests[eid]
        event=events[eid]
        decision=json.loads(rows[0][3]["content"])["action"]
        check(rows[0][1]=="@router" and json.loads(rows[0][2]["messages"][1]["content"])["event"]==event)
        action=read(d/(eid+".action.json"))
        validate(action,"CoordinationAction")
        if rule["kind"]=="reply":
            check(decision==action["kind"]=="reply" and len(rows)==2 and rows[1][1]=="@router")
            data=json.loads(rows[1][3]["content"])
            check(data==json.loads(action["message"]) and event["principalId"]==action["audienceId"])
            result[eid]="pass" if matches(rule,data) else "fail"
            continue
        plan=get(lock["plans"][arm][eid])
        validate(plan,"TaskPlan")
        if decision=="reply":
            check(action["kind"]=="reply" and len(rows)==2)
            result.update(reworkRounds=0,publicChecks=[],blocked=False)
            result[eid]="fail"
            continue
        check(decision=="startTask:"+rule["workerId"] and action["target"]["taskId"]==plan["taskId"])
        policy=get(plan["targetSnapshot"])["effectiveConfiguration"]["settings"]["policy"]
        limit=policy["execution"]["maxReworkRounds"]
        lead=policy["submitBy"]
        flow=read(d/eid/"workflowReview.json")
        validate(flow,"WorkflowReview")
        source=raw(f/"initial.txt")
        required=read(f/"check.json")["requiredTests"]
        steps=iter(flow["events"])
        checks=[]
        rounds=0
        approved=denied=False
        selected=failure=None
        for folder,member,req,msg,settings in rows[1:]:
            if member==lead:
                check(selected is None and lead in policy["delegateBy"])
                view=json.loads(req["messages"][1]["content"])
                check(view["artifactDigest"]==source)
                if len(req["messages"])>2:
                    context=json.loads(req["messages"][-1]["content"].split("：",1)[1])
                    check(all(item["artifactDigest"]==source for item in context))
                decision=json.loads(msg["content"])["action"]
                if failure:
                    check(failure in req["messages"][-1]["content"] or
                          failure in str(json.loads(req["messages"][-1]["content"].split("：",1)[1])[-1]["result"]["diagnostic"]))
                if decision=="approved":
                    row=next(steps)
                    receipt=get(row["receipt"],d/eid)
                    proof=get(receipt["evidence"][0],folder)
                    review=get(policy["execution"]["reviewRule"]["configuration"])
                    check(row["kind"]=="review" and row["reviewer"]["memberId"]==lead and
                          proof["review"]["round"]==rounds and ptr(proof,review["pointer"])==decision==review["expected"]
                          and receipt["status"]=="pass" and receipt["artifactSetDigest"]==digest(row["artifacts"])
                          and row["artifacts"][0]["digest"]==source and checks[-1]=="pass" and not failure)
                    approved=True
                elif decision.startswith("delegate:"):
                    target=decision.split(":",1)[1]
                    job=next(x for x in plan["delegations"] if x["to"]==target and x["from"]==lead)
                    if job["writeScope"] and failure:
                        if rounds>=limit:
                            denied=True
                            continue
                        check(previous["rework"]==dict(diagnostic=failure,members=[target],writeScope=job["writeScope"]))
                        rounds+=1
                    selected=target
                continue
            check(member==selected and not denied)
            selected=None
            call,=msg["tool_calls"]
            args=json.loads(call["function"]["arguments"])
            tool=next(t for t in settings["tools"] if t["modelName"]==call["function"]["name"])
            jsonschema.Draft202012Validator(tool["inputSchema"], registry=Registry()).validate(args)
            obs=read(folder/"tool.json")
            check(obs["before"]==source and obs["callId"]==call["id"] and obs["argumentsDigest"]==digest(args))
            if tool["access"]=="write":
                check(args["path"] in job["writeScope"] and (folder/"after.cs").read_bytes()==args["content"].encode())
                source=raw(folder/"after.cs")
                check(source==obs["after"])
                if source==obs["before"]:
                    check(not (d/eid/"submitted.txt").exists() and folder==rows[-1][0])
                else:
                    failure=None
            else:
                passed=unity(folder,source,required)
                previous=next(steps)
                receipt=get(previous["receipt"],d/eid)
                proof=get(receipt["evidence"][0],folder)
                check(proof["output"]["digest"]==raw(folder/"results.xml") and previous["artifacts"][0]["digest"]==source
                      and digest(previous["artifacts"])==receipt["artifactSetDigest"])
                check(obs["output"]["passed"]==passed and receipt["status"]==("pass" if passed else "fail"))
                checks.append(receipt["status"])
                failure=None if passed else obs["output"]["diagnostic"]
        check(next(steps,None) is None and rounds==flow["reworkRounds"] and rounds<=limit)
        check((d/eid/"submitted.txt").exists()==approved)
        if approved:
            check(raw(d/eid/"submitted.txt")==source)
            approved=unity(d/eid/"independent",source,required+cfg["host"]["checker"]["independentTests"])
        result.update(reworkRounds=rounds,publicChecks=checks,blocked=denied)
        result[eid]="pass" if approved else "fail"
    return result


if __name__=="__main__":
    root=Path(sys.argv[1]).resolve()
    check(raw(root/"lock.json")==sys.argv[2])
    lock=read(root/"lock.json")
    check(all(raw(root/"frozen"/name)==h for name,h in lock["files"].items()))
    arms = [sys.argv[3]] if len(sys.argv) == 4 else lock["plans"]
    print(json.dumps({arm:replay(root,lock,arm) for arm in arms},indent=2))
