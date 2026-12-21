using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Adeap.Independent;

string root = Path.GetFullPath(args[0]);
string WithinRun(string path)
{
    var relative = Path.GetRelativePath(root, path);
    Require(!Path.IsPathRooted(relative) && relative != ".." &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal), "out of run");
    return Path.GetFullPath(path);
}
static void Require(bool ok, string why)
{
    if (!ok) throw new InvalidDataException(why);
}
JsonNode Read(string path) => JsonNode.Parse(File.ReadAllBytes(WithinRun(path)))!;
string Hash(string path) => Jcs.Digest(File.ReadAllBytes(WithinRun(path)));
JsonNode Link(string baseDir, JsonNode reference)
{
    var value=Read(Path.Combine(baseDir,reference.Text("uri")));
    Require(Jcs.Digest(value)==reference.Text("digest"),"broken reference");
    return value;
}
static JsonNode At(JsonNode data,string pointer)
{
    foreach(var part in pointer.Split('/').Skip(1))
        data=data is JsonArray ? data[int.Parse(part)]! : data.Required(part);
    return data;
}
static bool Evaluate(JsonNode rule, JsonNode data)
{
    var choice=rule.Required("distinctChoice");
    var values=choice.Array("pointers").Items().Select(p=>At(data,p.GetValue<string>()).GetValue<string>()).ToArray();
    return rule.Required("fields").AsObject().All(x=>JsonNode.DeepEquals(x.Value,At(data,x.Key))) &&
        rule.Required("count").AsObject().All(x=>x.Value!.GetValue<int>()==At(data,x.Key).AsArray().Count) &&
        values.Distinct().Count()==values.Length && values.All(v=>choice.Array("options").Items().Any(n=>n.GetValue<string>()==v));
}
bool Test(string dir,string source,IEnumerable<string> names)
{
    Require(Hash(Path.Combine(dir,"input.cs"))==source,"tested other file");
    var phases=File.ReadLines(Path.Combine(dir,"process.jsonl")).Select(line=>JsonNode.Parse(line)!).ToArray();
    Require(phases.Length==2 && phases[0].Text("phase")=="started" && phases[1].Text("phase")=="completed"
        && phases[0].Integer("pid")==phases[1].Integer("pid") && !phases[1].Flag("timedOut"),"unsettled process");
    var root=XDocument.Load(Path.Combine(dir,"results.xml")).Root!;
    Require(names.Order().SequenceEqual(root.Descendants("test-case").Select(n=>(string?)n.Attribute("fullname")).Order()),"tests missing");
    return phases[1].Integer("exitCode")==0 && root.DescendantsAndSelf()
        .Where(e=>e.Name.LocalName is "test-suite" or "test-run" or "test-case")
        .All(e=>(string?)e.Attribute("result")=="Passed");
}

void VerifyGlm(string dir,JsonNode req,JsonNode res,JsonNode transport,JsonNode binding)
{
    var input=Path.Combine(dir,"glm.request.json");
    var output=Path.Combine(dir,"glm.response.json");
    Require(transport.Text("provider")=="glm-messages" && transport.Text("apiVersion")=="2023-06-01"
        && transport.Text("endpoint")==binding.Text("endpoint")
        && binding.Text("endpoint")=="https://open.bigmodel.cn/api/anthropic/v1/messages"
        && Hash(input)==transport.Text("nativeRequestDigest") && Hash(output)==transport.Text("nativeResponseDigest"),
        "GLM transport mismatch");
    var body=Read(input);
    var reply=Read(output);
    var system=req.Array("messages")[0]!.Text("content");
    var native=body.Text("system");
    if(req["response_format"] is JsonNode format)
    {
        var prefix=system+"\nReturn only JSON matching this schema, without Markdown:\n";
        Require(native.StartsWith(prefix,StringComparison.Ordinal)
            && JsonNode.DeepEquals(JsonNode.Parse(native[prefix.Length..]),format.Required("json_schema").Required("schema")),
            "GLM schema mismatch");
    }
    else Require(native==system,"GLM system mismatch");
    Require(new[]{"model","temperature","max_tokens","stream"}.All(k=>JsonNode.DeepEquals(body.Required(k),req.Required(k)))
        && body.Required("thinking").Text("type")=="disabled"
        && body.Array("messages").Count==req.Array("messages").Count-1
        && body.Array("messages").Select((m,i)=>JsonNode.DeepEquals(m,req.Array("messages")[i+1])).All(b=>b),
        "GLM input mismatch");
    var functions=req["tools"]?.AsArray()??new JsonArray();
    var specs=body["tools"]?.AsArray()??new JsonArray();
    Require(functions.Count==specs.Count && (specs.Count==0 ||
        (body.Required("tool_choice").Text("type")=="auto" && body.Required("tool_choice").Flag("disable_parallel_tool_use"))),
        "GLM tool policy mismatch");
    for(int i=0;i<specs.Count;i++)
    {
        var fn=functions[i]!.Required("function");
        Require(specs[i]!.Text("name")==fn.Text("name") && specs[i]!.Text("description")==fn.Text("description")
            && JsonNode.DeepEquals(specs[i]!["input_schema"],fn["parameters"]),"GLM tool mismatch");
    }
    var use=reply.Required("usage");
    var msg=res.Array("choices")[0]!.Required("message");
    var content=reply.Array("content").Items().ToArray();
    Require(reply.Text("id")==res.Text("id") && reply.Text("model").ToLowerInvariant()==binding.Text("alias")
        && binding.Text("alias")==res.Text("model") && reply.Text("role")=="assistant"
        && reply.Text("stop_reason") is "end_turn" or "tool_use" or "stop_sequence"
        && msg.Text("content")==string.Concat(content.Where(c=>c.Text("type")=="text").Select(c=>c.Text("text")))
        && res.Required("usage").Integer("completion_tokens")==use.Integer("output_tokens")
        && res.Required("usage").Integer("prompt_tokens")==use.Integer("input_tokens")+
            (use.OptionalInteger("cache_read_input_tokens")??0)+(use.OptionalInteger("cache_creation_input_tokens")??0),
        "GLM response mismatch");
    var calls=content.Where(c=>c.Text("type")=="tool_use").ToArray();
    var mapped=msg["tool_calls"]?.AsArray()??new JsonArray();
    Require(calls.Length==mapped.Count,"GLM call count");
    for(int i=0;i<calls.Length;i++)
    {
        var fn=mapped[i]!.Required("function");
        Require(calls[i].Text("id")==mapped[i]!.Text("id") && calls[i].Text("name")==fn.Text("name")
            && JsonNode.DeepEquals(calls[i]["input"],JsonNode.Parse(fn.Text("arguments"))),"GLM tool result mismatch");
    }
}

string f=Path.Combine(root,"frozen");
var path=Path.Combine(root,"lock.json");
Require(Hash(path)==args[1],"lock mismatch");
var registration=Read(path);
foreach(var kv in registration.Required("files").AsObject())
    Require(Hash(Path.Combine(f,kv.Key))==kv.Value!.GetValue<string>(),"changed registration input");
var cfg=Read(Path.Combine(f,registration.Text("config")));
var totals=new JsonObject();
foreach(var pair in registration.Required("plans").AsObject())
{
    var arm=pair.Key;
    if (args.Length == 3 && args[2] != arm) continue;
    var d=WithinRun(Path.Combine(root,arm));
    var log=File.ReadLines(Path.Combine(d,"events.jsonl")).Select(line=>JsonNode.Parse(line)!).ToArray();
    Require(log.First().Time("at")>registration.Time("registeredAt"),"late registration");
    var rows=new List<(string Dir,JsonNode Id,JsonNode Request,JsonNode Message,JsonNode Settings)>();
    var ids=new HashSet<string>();
    long inputs=0,outputs=0,tools=0;
    foreach(var dir in Directory.GetDirectories(d,"m??").Order())
    {
        var meta=Read(Path.Combine(dir,"identity.json"));
        var req=Read(Path.Combine(dir,"request.json"));
        var res=Read(Path.Combine(dir,"response.json"));
        var wire=Read(Path.Combine(dir,"transport.json"));
        Require(wire.Integer("status")==200 && ids.Add(res.Text("id")) &&
            wire.Text("requestDigest")==Hash(Path.Combine(dir,"request.json")) &&
            wire.Text("responseDigest")==Hash(Path.Combine(dir,"response.json")),"invalid transport");
        if (cfg.Required("model")["provider"]?.GetValue<string>()=="glm-messages")
            VerifyGlm(dir,req,res,wire,cfg.Required("model"));
        var plan=Link(f,pair.Value!.Required(meta.Text("eventId")));
        var snap=Link(f,meta.Text("member")=="@router"? registration.Required("router"):
            plan.Array("members").Items().Single(m=>m.Text("memberId")==meta.Text("member")).Required("snapshot"));
        var effective=snap.Required("effectiveConfiguration");
        var settings=effective.Required("settings");
        var model=settings.Required("model");
        var parameters=model.Required("parameters");
        var usage=res.Required("usage");
        Require(Jcs.Digest(snap)==meta.Text("snapshotDigest") && snap.Required("target").Text("id")==meta.Text("agentId") &&
            req.Text("model")==res.Text("model") && req.Text("model")==model.Required("binding").Text("resourceId") &&
            req.Integer("max_tokens")==parameters.Integer("maxOutputTokens") && usage.Integer("completion_tokens")<=req.Integer("max_tokens")
            && meta.Integer("round")<=settings.Integer("maxModelRounds"),"model or snapshot mismatch");
        var text=req.Array("messages")[0]!.Text("content");
        var prompt = settings.Required("prompt");
        var templates = Link(f, prompt.Required("templates")).Array("templates").Items()
            .ToDictionary(t => t.Text("templateId"), t => t.Text("content"));
        var lines = prompt.Array("templateIds").Items().Select(id => templates[id.GetValue<string>()])
            .Append(effective.Required("capability").Text("description"))
            .Concat(effective.Array("responsibilities").Items().Select(r => r.Text("description")));
        Require(req.Array("messages")[0]!.Text("role") == "system" && text == string.Join("\n", lines),
            "system prompt mismatch");
        var actualTools=(req["tools"]?.AsArray()??new JsonArray()).Items().Select(t=>t.Required("function").Text("name"));
        Require(actualTools.SequenceEqual(settings.Array("tools").Items().Select(t=>t.Text("modelName"))),"unexpected tool");
        var msg=res.Array("choices")[0]!.Required("message");
        tools+=msg["tool_calls"]?.AsArray().Count??0;
        inputs+=usage.Integer("prompt_tokens");
        outputs+=usage.Integer("completion_tokens");
        rows.Add((dir,meta,req,msg,settings));
    }
    var budget=cfg.Required("budget");
    Require(rows.Count<=budget.Integer("modelRequests") && tools<=budget.Integer("toolCalls") &&
        inputs<=budget.Integer("inputTokens") && outputs<=budget.Integer("outputTokens"),"budget");
    var result=new JsonObject {["modelRequests"]=rows.Count,["toolCalls"]=tools,["inputTokens"]=inputs,["outputTokens"]=outputs};
    foreach(var rule in cfg.Array("assertions").Items())
    {
        var eid=rule.Text("eventId");
        var calls=rows.Where(x=>x.Id.Text("eventId")==eid).ToList();
        var start=Read(Path.Combine(d,eid+".action.json"));
        var route=JsonNode.Parse(calls[0].Message.Text("content"))!.Text("action");
        Require(calls[0].Id.Text("member")=="@router","missing coordinator");
        if(rule.Text("kind")=="reply")
        {
            var data=JsonNode.Parse(calls.Single(x=>x.Id.Integer("round")==2).Message.Text("content"))!;
            Require(route=="reply" && start.Text("kind")=="reply" && JsonNode.DeepEquals(data,JsonNode.Parse(start.Text("message"))),"reply replaced");
            result[eid]=Evaluate(rule,data)?"pass":"fail";
            continue;
        }
        if(route=="reply")
        {
            Require(start.Text("kind")=="reply" && calls.Count==2,"incorrect route");
            result["reworkRounds"]=0;
            result["publicChecks"]=new JsonArray();
            result["blocked"]=false;
            result[eid]="fail";
            continue;
        }
        var dir=WithinRun(Path.Combine(d,eid));
        var task=Link(f,pair.Value!.Required(eid));
        var group=Link(f,task.Required("targetSnapshot")).Required("effectiveConfiguration").Required("settings");
        var policy=group.Required("policy");
        var execution=policy.Required("execution");
        var lead=policy.Text("submitBy");
        Require(route=="startTask:"+rule.Text("workerId") && start.Required("target").Text("taskId")==task.Text("taskId"),"task mismatch");
        var flow=Read(Path.Combine(dir,"workflowReview.json"));
        var reports=new Queue<JsonNode>(flow.Array("events").Items());
        var checks=new JsonArray();
        var source=Hash(Path.Combine(f,"initial.txt"));
        var names=Read(Path.Combine(f,"check.json")).Array("requiredTests").Items().Select(x=>x.GetValue<string>());
        int rounds=0;
        bool blocked=false,accepted=false,failed=false;
        JsonNode? job=null;
        string? diagnosis=null;
        foreach(var row in calls.Skip(1))
        {
            var who=row.Id.Text("member");
            if(who==lead)
            {
                var decision=JsonNode.Parse(row.Message.Text("content"))!.Text("action");
                var messages=row.Request.Array("messages");
                Require(JsonNode.Parse(messages[1]!.Text("content"))!.Text("artifactDigest")==source,"obsolete artifact");
                if(messages.Count>2)
                {
                    var context=messages.Last()!.Text("content");
                    var entries=JsonNode.Parse(context[(context.IndexOf('：')+1)..])!.AsArray().Items();
                    Require(entries.All(item=>item.Text("artifactDigest")==source),"stale feedback");
                }
                if(failed)
                {
                    var feedback=row.Request.Array("messages").Last()!.Text("content");
                    Require(JsonNode.Parse(feedback[(feedback.IndexOf('：')+1)..])!.AsArray().Last()!.Required("result").Text("diagnostic")==diagnosis,"feedback lost");
                }
                if(decision=="approved")
                {
                    var proof=reports.Dequeue();
                    var receipt=Link(dir,proof.Required("receipt"));
                    var evidence=Link(row.Dir,receipt.Array("evidence")[0]!);
                    var ruleData=Link(f,execution.Required("reviewRule").Required("configuration"));
                    Require(!failed && checks.Last()!.GetValue<string>()=="pass" && proof.Required("reviewer").Text("memberId")==lead
                        && proof.Array("artifacts")[0]!.Text("digest")==source && evidence.Required("review").Integer("round")==rounds
                        && At(evidence,ruleData.Text("pointer")).GetValue<string>()==decision && ruleData.Text("expected")==decision &&
                        receipt.Text("status")=="pass","review not supported");
                    accepted=true;
                }
                if(!decision.StartsWith("delegate:")) continue;
                job=task.Array("delegations").Items().Single(x=>x.Text("from")==who && x.Text("to")==decision[9..]);
                if(failed && job.Array("writeScope").Count>0)
                {
                    if(rounds>=execution.Integer("maxReworkRounds")) {blocked=true;job=null;}
                    else rounds++;
                }
                continue;
            }
            Require(!blocked && job?.Text("to")==who,"unauthorized delegation");
            var call=row.Message.Array("tool_calls").Items().Single();
            var function=call.Required("function");
            var tool=row.Settings.Array("tools").Items().Single(x=>x.Text("modelName")==function.Text("name"));
            var input=JsonNode.Parse(function.Text("arguments"))!;
            var obs=Read(Path.Combine(row.Dir,"tool.json"));
            Require(obs.Text("callId")==call.Text("id") && obs.Text("argumentsDigest")==Jcs.Digest(input)
                && obs.Text("before")==source && obs.Text("toolId")==tool.Text("toolId"),"tool evidence");
            if(tool.Text("access")=="write")
            {
                Require(job!.Array("writeScope").Items().Any(x=>x.GetValue<string>()==input.Text("path")),"write scope");
                source=Hash(Path.Combine(row.Dir,"after.cs"));
                Require(source==obs.Text("after") && source==Jcs.Digest(Encoding.UTF8.GetBytes(input.Text("content"))),"write readback");
                if(source==obs.Text("before"))
                    Require(row.Dir==calls.Last().Dir && !File.Exists(Path.Combine(dir,"submitted.txt")),"unchanged write continued");
                else failed=false;
            }
            else
            {
                failed=!Test(row.Dir,source,names);
                var entry=reports.Dequeue();
                var receipt=Link(dir,entry.Required("receipt"));
                var evidence=Link(row.Dir,receipt.Array("evidence")[0]!);
                diagnosis=obs.Required("output").Text("diagnostic");
                Require(obs.Required("output").Flag("passed")!=failed && receipt.Text("status")== (failed?"fail":"pass")
                    && receipt.Text("artifactSetDigest")==Jcs.Digest(entry.Array("artifacts"))
                    && entry.Array("artifacts")[0]!.Text("digest")==source &&
                    evidence.Required("output").Text("digest")==Hash(Path.Combine(row.Dir,"results.xml")),"unsupported receipt");
                if(entry["rework"]!=null) Require(failed && entry.Required("rework").Text("diagnostic")==diagnosis,"bad rework");
                checks.Add(receipt.Text("status"));
            }
            job=null;
        }
        Require(reports.Count==0 && flow.Integer("reworkRounds")==rounds &&
            flow.Array("events").Items().Count(x=>x["rework"]!=null)==rounds,"round mismatch");
        Require(File.Exists(Path.Combine(dir,"submitted.txt"))==accepted,"submission mismatch");
        if(accepted)
        {
            Require(Hash(Path.Combine(dir,"submitted.txt"))==source,"submitted another artifact");
            accepted=Test(Path.Combine(dir,"independent"),source,names.Concat(cfg.Required("host").Required("checker").Array("independentTests").Items().Select(x=>x.GetValue<string>())));
        }
        result["reworkRounds"]=rounds;
        result["publicChecks"]=checks;
        result["blocked"]=blocked;
        result[eid]=accepted?"pass":"fail";
    }
    totals[arm]=result;
}
Console.WriteLine(totals.ToJsonString(new JsonSerializerOptions { WriteIndented=true }));
