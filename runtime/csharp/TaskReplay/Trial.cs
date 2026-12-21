using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adeap.Independent;
using static Adeap.TaskReplay.Evidence;

namespace Adeap.TaskReplay;

internal sealed record Result(string id, string verdict, bool[] assertions, bool submitted,
    Dictionary<string, long> usage, int rework, Dictionary<string, bool> publicChecks,
    bool? reviewPassed, bool withinBudget, JsonArray rawChecks);

internal sealed class Trial
{
    private readonly Evidence evidence;
    private readonly Observers observers;
    private readonly JsonArray rawChecks = [];
    private readonly string prefix, lead;
    private readonly JsonNode test, plan;
    private readonly JsonNode? execution;
    private readonly Dictionary<string, JsonNode> slots, agents;
    private readonly JsonObject workspace;
    private readonly JsonObject changes = [];
    private readonly Dictionary<string, long> usage = new();
    private readonly Dictionary<string, long> rounds = new();
    private readonly Dictionary<string, JsonNode?> responses = new();
    private readonly JsonArray events;
    private int eventIndex, retries;
    private string? retryOwner;
    private bool? reviewPassed;
    private readonly Dictionary<string, bool> checks = new();
    private readonly JsonObject observations = [];
    private bool Review => execution != null &&
        (execution.Text("review") == "always" || plan.Array("delegations").Count != 0);

    public Trial(Evidence evidence, Observers observers, JsonNode suite, JsonNode test, int index)
    {
        this.evidence = evidence;
        this.observers = observers;
        this.test = test;
        prefix = $"work/case-{index}/";
        plan = evidence.Follow(evidence.Lock.Array("plans")[index]!.Required("plan"));
        workspace = evidence.Follow(plan.Required("initialState")).AsObject();
        Require(plan.Text("kind") == "TaskPlan" && plan.Text("taskId") == test.Text("id") &&
                Same(plan["input"], test["input"]) && Same(test["initial"], workspace) &&
                Same(plan["budget"], test["budget"] ?? suite["budget"]) &&
                Same(plan["targetSnapshot"], evidence.Lock["target"]), "wrong plan");
        var target = evidence.Follow(plan.Required("targetSnapshot"));
        var settings = target.Required("effectiveConfiguration").Required("settings");
        var policy = settings["policy"];
        execution = policy?["execution"];
        lead = plan.Text("submitBy");
        slots = plan.Array("members").Items().ToDictionary(m => m.Text("memberId"));
        agents = slots.ToDictionary(pair => pair.Key, pair => evidence.Follow(pair.Value.Required("snapshot")));
        foreach (var snapshot in agents.Values.Append(target))
        {
            string stamp = snapshot.Text("createdAt");
            Require(Regex.IsMatch(stamp, @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.][0-9]+)?Z\z")
                && DateTime.TryParseExact(stamp[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _), "invalid snapshot time");
        }
        Require(slots.ContainsKey(lead), "missing submitter");
        if (policy != null)
        {
            Require(policy.Text("submitBy") == lead && Same(policy["requiredChecks"], plan["requiredChecks"]),
                "group policy mismatch");
            var members = settings.Array("members").Items().ToDictionary(m => m.Text("memberId"));
            foreach (var (who, slot) in slots)
            {
                var pin = members[who];
                var scopes = pin.Array("writeScope").Items().Select(n => n.GetValue<string>()).ToArray();
                Require(pin.Text("agentId") == agents[who].Required("target").Text("id") &&
                        Same(pin["snapshot"], slot["snapshot"]) &&
                        slot.Array("writeScope").Items().Select(n => n.GetValue<string>()).All(p =>
                            scopes.Any(s => s == p || s.EndsWith('/') && p.StartsWith(s, StringComparison.Ordinal))),
                    "invalid member or scope");
            }
        }
        else Require(slots.Count == 1 && Same(slots[lead]["snapshot"], plan["targetSnapshot"]), "solo pin");
        var rules = plan.Array("checkRules").Items().Select(c => c.Text("checkId")).ToArray();
        Require(rules.Distinct().Count() == rules.Length &&
                rules.ToHashSet().SetEquals(plan.Array("requiredChecks").Items().Select(x => x.GetValue<string>()))
                && rules.ToHashSet().SetEquals((test["checks"]?.AsObject() ?? []).Select(k => k.Key)),
            "incomplete check rules");
        events = [];
        if (execution != null)
        {
            var workflow = evidence.Read(prefix + "workflow.json");
            events = workflow.Array("events");
            Require(workflow.Integer("reworkRounds") == events.Items().Count(e => e["rework"] != null),
                "workflow count");
        }
    }

    private void Charge(string key, long amount)
    {
        Require(amount >= 0, "negative usage");
        usage[key] = checked(usage.GetValueOrDefault(key) + amount);
    }

    private readonly Dictionary<string, JsonArray> conversations = new();
    private readonly HashSet<string> completed = new();
    private JsonNode? reviewContext;

    private void VerifyRequest(JsonNode request, JsonNode settings, string who, bool checking, long round)
    {
        var parameters = settings.Required("model").Required("parameters");
        var scope = slots[who].Array("writeScope");
        Require(request.Integer("max_tokens") == parameters.Integer("maxOutputTokens") &&
                Same(request["temperature"], parameters["temperature"]) && Same(request["seed"], parameters["seed"]) &&
                !request.Required("stream").GetValue<bool>(), "model parameters");
        var visible = new JsonArray();
        if (!checking && round < settings.Integer("maxModelRounds"))
        {
            foreach (var tool in settings.Array("tools").Items())
            {
                if (tool.Text("access") != "read" && scope.Count == 0) continue;
                visible.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Text("modelName"), ["description"] = tool.Text("description"),
                        ["parameters"] = tool.Required("inputSchema").DeepClone()
                    }
                });
            }
        }
        Require(Same(visible, request["tools"] ?? new JsonArray()), "wrong tool visibility");
        var messages = request.Array("messages").Items().ToArray();
        if (!conversations.TryGetValue(who, out var history)) conversations[who] = history = [];
        Require(!completed.Contains(who) && messages.Length == history.Count + 2 &&
                messages[0].Text("role") == "system" && messages[1].Text("role") == "user", "request messages");
        for (int i = 0; i < history.Count; i++)
        {
            var message = messages[i + 2].DeepClone();
            if (message.Text("role") == "tool") message["content"] = JsonNode.Parse(message.Text("content"));
            Require(Same(message, history[i]), "tool conversation");
        }
        var context = JsonNode.Parse(messages[1].Text("content")) ?? throw new InvalidDataException("missing context");
        Require(Same(context["input"], plan["input"]), "wrong input");
        if (checking)
        {
            Require(who == lead, "wrong submitter");
            reviewContext = context;
        }
        else Require(Same(context["files"], workspace) && Same(context["writeScope"], scope), "wrong work context");
    }

    private void ReadCall(string path, Dictionary<string, JsonObject> views, Dictionary<string, string> owners, bool checking)
    {
        var identity = evidence.Read(path + "identity.json");
        string who = identity.Text("member");
        var agent = agents[who];
        var settings = agent.Required("effectiveConfiguration").Required("settings");
        long round = rounds[who] = rounds.GetValueOrDefault(who) + 1;
        Require(identity.Text("snapshotDigest") == Digest(agent) &&
                identity.Text("agentId") == agent.Required("target").Text("id") &&
                identity.Text("eventId") == plan.Text("taskId") &&
                round == identity.Integer("round") && round <= settings.Integer("maxModelRounds"), "participant");
        var request = evidence.Read(path + "request.json");
        var answer = evidence.Read(path + "response.json");
        VerifyRequest(request, settings, who, checking, round);
        if (evidence.Has(path + "transport.json"))
        {
            var wire = evidence.Read(path + "transport.json");
            Require(wire.Integer("status") == 200 &&
                    wire.Text("requestDigest") == evidence.Hash(path + "request.json") &&
                    wire.Text("responseDigest") == evidence.Hash(path + "response.json"), "transport mismatch");
        }
        string model = settings.Required("model").Required("binding").Text("resourceId");
        Require(request.Text("model") == model && answer.Text("model") == model, "wrong model");
        Require(answer.Required("usage").Integer("prompt_tokens") <= settings.Required("prompt").Integer("maxInputTokens") &&
                answer.Required("usage").Integer("completion_tokens") <= request.Integer("max_tokens"), "request budget");
        Charge("modelRequests", 1);
        Charge("inputTokens", answer.Required("usage").Integer("prompt_tokens"));
        Charge("outputTokens", answer.Required("usage").Integer("completion_tokens"));
        var msg = answer.Array("choices").Items().Single().Required("message");
        var calls = msg["tool_calls"]?.AsArray();
        if (calls == null || calls.Count == 0)
        {
            Require(!evidence.Has(path + "tool.json") && !evidence.Has(path + "intent.json"), "orphan tool");
            responses[who] = JsonNode.Parse(msg.Text("content"), documentOptions: new() { AllowDuplicateProperties = false });
            if (!checking) Require(Same(responses[who], evidence.Read(path + "output.json")), "worker output");
            completed.Add(who);
            return;
        }

        var call = calls.Items().Single();
        var receipt = evidence.Read(path + "tool.json");
        var intent = evidence.Read(path + "intent.json");
        var bound = settings.Array("tools").Items().Single(t => t.Text("toolId") == receipt.Text("toolId"));
        string name = bound.Text("modelName");
        Require(receipt.Text("member") == who && intent.Text("toolId") == receipt.Text("toolId") &&
                call.Text("id") == receipt.Text("callId") && call.Text("id") == intent.Text("callId") &&
                call.Required("function").Text("name") == name &&
                request.Array("tools").Items().Any(t => t.Required("function").Text("name") == name), "tool binding");
        var turns = conversations[who];
        string id = call.Text("id");
        Require(id.Length > 0 && turns.Items().All(m => m["tool_call_id"]?.GetValue<string>() != id), "duplicate call");
        turns.Add(new JsonObject { ["role"] = "assistant", ["content"] = msg["content"]?.DeepClone(),
                                   ["tool_calls"] = calls.DeepClone() });
        turns.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id,
                                   ["content"] = receipt["output"]?.DeepClone() });
        Charge("toolCalls", 1);
        if (!views.TryGetValue(who, out var view)) views[who] = view = workspace.DeepClone().AsObject();
        Require(intent.Text("before") == Digest(view), "tool input state");
        foreach (var (key, value) in receipt.Required("changes").AsObject())
        {
            Require(bound.Text("access") == "write" &&
                    slots[who].Array("writeScope").Items().Any(p => p.GetValue<string>() == key) &&
                    owners.GetValueOrDefault(key, who) == who, "unauthorized write");
            owners[key] = who;
            changes[key] = value?.DeepClone();
            view[key] = value?.DeepClone();
        }
        Require(receipt.Text("after") == Digest(view), "tool output state");
    }

    private bool Check(string step, string directory, string id, JsonNode rule, bool review)
    {
        string path = step + directory + "/";
        var receipt = evidence.Read(prefix + path + "receipt.json");
        var proof = evidence.Read(prefix + path + "observation.json");
        var link = receipt.Array("evidence").Items().Single();
        var set = Artifacts(changes);
        Require(rule.Text("checkerId") == "urn:adeap:checker:json-equals" && rule.Text("version") == "1" &&
                receipt.Text("checkId") == id && link.Text("uri") == "observation.json" &&
                link.Text("digest") == Digest(proof), "unsupported or misbound check");
        foreach (var row in new[] { receipt, proof })
            Require(row.Text("taskId") == plan.Text("taskId") && row.Text("artifactSetDigest") == Digest(set)
                    && row.Text("checkerId") == rule.Text("checkerId") && row.Text("checkerVersion") == "1"
                    && !row.Required("independent").GetValue<bool>(), "check identity");
        var config = evidence.Follow(rule.Required("configuration"));
        var value = proof["observation"];
        Require(proof.AsObject().ContainsKey("observation"), "missing observation");
        JsonObject? facts = null;
        if (!review)
        {
            var spec = test.Required("checks").Required(id);
            Require(Same(config, spec["equals"]), "wrong test rule");
            (value, facts) = observers.Derive(spec, prefix + path, changes);
            Require(proof.Text("producerId") == "urn:adeap:host:local", "unknown producer");
            if (!Same(proof["observation"], value))
                throw new ObservationConflictException("observer conflicts with raw evidence");
        }
        bool passed = Matches(new JsonObject { ["observation"] = value?.DeepClone() }, config);
        Require(receipt.Text("status") == (passed ? "pass" : "fail"), "receipt verdict");
        if (facts != null)
        {
            facts["step"] = int.Parse(step[5..^1], System.Globalization.CultureInfo.InvariantCulture);
            facts["checkId"] = id;
            facts["passed"] = passed;
            facts["artifactSetDigest"] = Digest(set);
            rawChecks.Add(facts);
            observations[id] = value?.DeepClone();
        }
        if (execution == null) return passed;
        var ev = events[eventIndex++] ?? throw new InvalidDataException("missing event");
        var reference = ev.Required("receipt");
        Require(ev.Text("kind") == (review ? "review" : "public_check") && Same(set, ev["artifacts"]) &&
                reference.Text("uri") == path + "receipt.json" && reference.Text("digest") == Digest(receipt),
            "workflow binding");
        if (review)
        {
            var reviewer = ev.Required("reviewer");
            var identity = proof.Required("review");
            Require(reviewer.Text("memberId") == lead && reviewer.Text("instanceId") == slots[lead].Text("instanceId")
                    && identity.Same(reviewer, "memberId", "instanceId") && identity.Integer("round") == retries
                    && proof.Text("producerId") == agents[lead].Required("target").Text("id")
                    && Same(value, responses[lead]), "wrong review");
        }
        if (ev["rework"] is { } repair)
        {
            string writer = repair.Array("members").Items().Single().GetValue<string>();
            Require(!review && !passed && retryOwner == null && slots[writer].Array("writeScope").Count != 0 &&
                    Same(slots[writer]["writeScope"], repair["writeScope"]) &&
                    Same(JsonNode.Parse(repair.Text("diagnostic")), value), "unjustified rework");
            retryOwner = writer;
        }
        return passed;
    }

    public Result Verify()
    {
        var summary = evidence.Read(prefix + "outcome.json");
        long last = summary.Integer("step");
        Require(last >= 1 && last < evidence.Count, "invalid steps");
        int expectedCalls = evidence.CallCount(prefix, last);
        for (int i = 0; i <= last; i++)
        {
            string step = $"step-{i}/";
            conversations.Clear();
            completed.Clear();
            reviewContext = null;
            bool checking = i == last || evidence.Has(prefix + step + "check-0/receipt.json");
            var views = new Dictionary<string, JsonObject>();
            var owners = new Dictionary<string, string>();
            var count = usage.GetValueOrDefault("modelRequests");
            long previous = count;
            long ownerRound = retryOwner == null ? 0 : rounds.GetValueOrDefault(retryOwner);
            while (evidence.Has(prefix + step + $"m{count + 1:00}/identity.json"))
                ReadCall(prefix + step + $"m{++count:00}/", views, owners, checking);
            Require(completed.SetEquals(conversations.Keys), "unfinished calls");
            foreach (var key in owners.Keys) workspace[key] = changes[key]?.DeepClone();
            if (!checking)
            {
                Require(previous < count, "empty work step");
                if (retryOwner != null)
                {
                    Require(rounds.GetValueOrDefault(retryOwner) > ownerRound &&
                            retries < execution!.Integer("maxReworkRounds"), "invalid rework");
                    retries++;
                    retryOwner = null;
                }
                continue;
            }
            Require(retryOwner == null, "missing repair step");
            int n = 0;
            foreach (var row in plan.Array("checkRules").Items())
            {
                string id = row.Text("checkId");
                checks[id] = Check(step, $"check-{n++}", id, row.Required("rule"), false);
            }
            if (Review || plan.Array("delegations").Count > 0)
                Require(reviewContext != null && Same(reviewContext["checks"], observations) &&
                        Same(reviewContext["artifacts"], changes), "wrong review context");
            if (Review)
            {
                Require(evidence.Read(prefix + step + $"m{count:00}/identity.json").Text("member") == lead,
                    "missing review request");
                reviewPassed = Check(step, "review", "workflow-review", execution!.Required("reviewRule"), true);
            }
            Require((retryOwner != null) == (i != last), "unfinished rework");
        }

        var delivery = evidence.Read(prefix + $"step-{last}/delivery.json");
        Charge("elapsedMs", summary.Required("usage").Integer("elapsedMs"));
        Require(usage.GetValueOrDefault("modelRequests") == expectedCalls &&
                eventIndex == events.Count && retries == summary.Integer("rework") &&
                Same(JsonSerializer.SerializeToNode(usage), summary["usage"]) && rounds.Keys.ToHashSet().SetEquals(slots.Keys) &&
                Same(changes, delivery["artifacts"]) && Same(Artifacts(changes), delivery["artifactSet"]) &&
                Same(observations, delivery["checks"]) && lead == delivery.Text("by") &&
                Same(responses[lead], delivery["output"]), "inconsistent delivery");

        bool submitted = delivery.Required("submitted").GetValue<bool>();
        bool budget = plan.Required("budget").AsObject().All(x => usage.GetValueOrDefault(x.Key) <= x.Value!.GetValue<long>());
        bool complete = changes.Select(x => x.Key).ToHashSet().SetEquals(test.Array("artifacts").Items().Select(x => x.GetValue<string>()));
        bool[] assertions = test.Array("assertions").Items().Select(r => Matches(delivery, r)).ToArray();
        Require(assertions.Length > 0, "no assertions");
        bool ok = complete && submitted && budget && checks.Values.All(x => x) && reviewPassed != false &&
                  assertions.All(x => x);
        return new(test.Text("id"), ok ? "pass" : "fail", assertions, submitted, usage, retries, checks, reviewPassed, budget, rawChecks);
    }
}
