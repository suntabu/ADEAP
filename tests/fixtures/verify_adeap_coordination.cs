using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const string defaultVectors = "docs/spec/examples/core/coordination/vectors.json";
if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet run --file tests/fixtures/verify_adeap_coordination.cs -- [vectors.json]");
    return 2;
}

try
{
    string vectorsPath = Path.GetFullPath(args.Length == 1 ? args[0] : defaultVectors);
    using var package = new CoordinationPackage(vectorsPath);
    if (package.Read(vectorsPath).TryGetProperty("taskFixture", out _))
        return WindowReplay.RunSafety(package, vectorsPath);
    if (package.Read(vectorsPath).TryGetProperty("plan", out _))
        return WindowReplay.Run(package, vectorsPath);
    var results = new List<(string Id, string Outcome, JsonObject? Score)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    bool mismatch = false;
    foreach (JsonElement vector in package.Read(vectorsPath).Entries("vectors"))
    {
        string id = vector.Text("id");
        if (!seen.Add(id))
            throw new InvalidDataException($"Repeated vector: {id}");

        string outcome = CoordinationReplay.Evaluate(package, vectorsPath, vector, out var score);
        string expected = vector.Text("expected");
        results.Add(new(id, outcome, score));
        if (outcome != expected)
        {
            mismatch = true;
            Console.Error.WriteLine($"{id}: expected {expected}, observed {outcome}");
        }
    }

    if (results.Count == 0)
        throw new InvalidDataException("Coordination vectors cannot be empty.");
    using Stream output = Console.OpenStandardOutput();
    using (var writer = new Utf8JsonWriter(output))
    {
        writer.WriteStartArray();
        foreach (var result in results)
        {
            writer.WriteStartObject();
            writer.WriteString("id", result.Id);
            writer.WriteString("outcome", result.Outcome);
            if (result.Score is { } metrics)
            {
                writer.WritePropertyName("score");
                metrics.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
    output.WriteByte((byte)'\n');
    return mismatch ? 1 : 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
    or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException
    or DecoderFallbackException)
{
    Console.Error.WriteLine($"Coordination fixture error: {error.Message}");
    return 2;
}

file sealed class CoordinationReplay
{
    private readonly CoordinationPackage _package;
    private readonly string _recordPath;
    private readonly JsonElement _record;
    private readonly Dictionary<string, TaskBinding> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkState> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Source, string Event), string> _eventFingerprints = [];
    private readonly Dictionary<GrantKey, bool> _grants = [];
    private readonly Dictionary<(string Source, string EventType), HashSet<string>> _rules = [];
    private readonly HashSet<string> _firstActionIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ApprovedAction> _accepted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedTaskIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _effectIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ActionId, string Kind), long> _effectCounts = [];
    private readonly HashSet<string> _trustedObservationDigests;
    private readonly OverlapRequirement? _overlap;
    private readonly JsonElement _parameters;
    private readonly long _maxRunning;
    private readonly long _maxPending;
    private bool _overlapCandidate;
    private bool _progressEvidenceMissing;

    private CoordinationReplay(CoordinationPackage package, string recordPath, JsonElement record,
        OverlapRequirement? overlap, HashSet<string> trustedObservationDigests)
    {
        _package = package;
        _recordPath = recordPath;
        _record = record;
        _overlap = overlap;
        _trustedObservationDigests = trustedObservationDigests;

        JsonElement coordinatorReference = record.GetProperty("snapshot");
        var (snapshotPath, snapshot) = package.Resolve(recordPath, coordinatorReference, "AgentSnapshot");
        JsonElement coordinatorTarget = snapshot.GetProperty("target");
        JsonElement configuration = snapshot.GetProperty("effectiveConfiguration");
        if (coordinatorTarget.Text("kind") != "agent" || configuration.Text("agentType") != "super-agent")
            throw new ReplayViolation();
        if (configuration.GetProperty("settings").Entries("tools").Any(t => t.Text("access") != "read"))
            throw new ReplayViolation();
        JsonElement settings = _parameters = configuration.GetProperty("settings").GetProperty("parameters");
        if (record.Text("scopeId") != settings.Text("scopeId"))
            throw new ReplayViolation();
        _maxRunning = settings.Integer("maxRunningTasks");
        _maxPending = settings.Integer("maxPendingActions");

        WorkerBinding? ownerBinding = null;
        JsonElement ownerTarget = default;
        if (record.TryGetProperty("ownerGroupSnapshot", out JsonElement ownerReference))
        {
            var (ownerPath, owner) = package.Resolve(recordPath, ownerReference, "AgentSnapshot");
            ownerTarget = owner.GetProperty("target");
            if (ownerTarget.Text("kind") != "group")
                throw new ReplayViolation();
            WorkerGroup ownerGroup = ReadWorkerGroup(ownerPath, owner);
            if (ownerGroup.Coordinator != new MemberPin(coordinatorTarget.Text("id"), coordinatorReference.Text("digest")))
                throw new ReplayViolation();
            ownerBinding = new(ownerReference.Text("digest"), ownerGroup);
        }

        var workers = new Dictionary<string, WorkerBinding>(StringComparer.Ordinal);
        foreach (JsonElement worker in settings.Entries("workers"))
        {
            JsonElement target = worker.GetProperty("target");
            WorkerBinding binding;
            if (worker.TryGetProperty("binding", out JsonElement bindingType))
            {
                if (!bindingType.ValueEquals("owner-group") || worker.TryGetProperty("snapshot", out _) ||
                    ownerBinding is null || !SameTarget(ownerTarget, target))
                {
                    throw new ReplayViolation();
                }
                binding = ownerBinding;
            }
            else
            {
                JsonElement reference = worker.GetProperty("snapshot");
                var (workerPath, actual) = package.Resolve(snapshotPath, reference, "AgentSnapshot");
                if (!SameTarget(target, actual.GetProperty("target")) ||
                    actual.GetProperty("effectiveConfiguration").TextOrNull("agentType") == "super-agent")
                {
                    throw new ReplayViolation();
                }
                WorkerGroup? group = target.Text("kind") == "group" ? ReadWorkerGroup(workerPath, actual) : null;
                binding = new(reference.Text("digest"), group);
            }
            if (!workers.TryAdd(worker.Text("workerId"), binding))
                throw new ReplayViolation();
        }
        if (record.TryGetProperty("hostRequests", out var requests))
        foreach (var reference in requests.EnumerateArray())
        {
            string hostPath = package.ResolvePath(recordPath, reference);
            var host = package.Read(hostPath);
            if (package.DocumentDigest(hostPath) != reference.Text("digest") ||
                host.GetProperty("coordinatorSnapshot").Text("digest") != coordinatorReference.Text("digest"))
                throw new ReplayViolation();
            var found = new Dictionary<(long, string, string), HashSet<string>>();
            int ordinal = 0;
            foreach (var op in host.Entries("operations"))
            {
                if (op.Integer("seq") != ++ordinal) throw new ReplayViolation();
                var key = (op.Integer("revision"), op.Text("sourceId"), op.Text("eventId"));
                var input = op.GetProperty("input");
                if (op.Text("operation") == "discoverAgents" && op.Text("status") == "completed")
                    found[key] = op.GetProperty("result").Entries("candidates")
                        .Where(c => input.TextOrNull("capabilityId") is not string cap || c.Text("capabilityId") == cap)
                        .Select(c => FixtureJson.Digest(c)).ToHashSet();
                if (op.Text("operation") != "startTask" || op.Text("status") != "accepted") continue;
                var candidate = input.GetProperty("candidate");
                var result = op.GetProperty("result");
                var allowed = settings.GetProperty("hostAccess").Entries("operations").Select(x => x.GetString()).ToHashSet();
                if (!allowed.IsSupersetOf(["discoverAgents", "startTask"]) ||
                    !found.TryGetValue(key, out var candidates) || !candidates.Contains(FixtureJson.Digest(candidate)) ||
                    candidate.Text("status") != "ready" || candidate.GetProperty("observedAt").GetDateTimeOffset() >
                    op.GetProperty("observedAt").GetDateTimeOffset()) throw new ReplayViolation();
                var target = new WorkTarget(result.Text("taskId"), result.Text("workerId"), input.Text("workspaceId"));
                var decisions = record.Entries("trace").Where(r => r.Text("kind") == "decision" &&
                    r.Text("status") == "accepted" && r.GetProperty("action").Text("actionId") == op.Text("operationId")).ToArray();
                if (decisions.Length != 1 || decisions[0].GetProperty("action").Text("kind") != "startTask" ||
                    WorkTarget.Optional(decisions[0].GetProperty("action")) != target ||
                    !record.Entries("tasks").Any(t => WorkTarget.Read(t) == target &&
                        t.GetProperty("plan").Text("digest") == result.GetProperty("plan").Text("digest")))
                    throw new ReplayViolation();
                var ev = decisions[0].GetProperty("event");
                if ((ev.GetProperty("request").Integer("revision"), ev.Text("sourceId"), ev.Text("eventId")) != key ||
                    ev.GetProperty("request").Text("requestId") != host.Text("requestId") ||
                    ev.Text("threadId") != host.Text("threadId") || ev.Text("principalId") != host.Text("principalId"))
                    throw new ReplayViolation();
                package.Resolve(hostPath, result.GetProperty("plan"), "TaskPlan");
                var pin = candidate.GetProperty("snapshot");
                var (wp, actual) = package.Resolve(hostPath, pin, "AgentSnapshot");
                if (!SameTarget(candidate.GetProperty("target"), actual.GetProperty("target")) ||
                    actual.GetProperty("effectiveConfiguration").GetProperty("capability").Text("capabilityId") != candidate.Text("capabilityId") ||
                    actual.GetProperty("effectiveConfiguration").TextOrNull("agentType") == "super-agent" ||
                    !workers.TryAdd(target.WorkerId, new(pin.Text("digest"),
                        candidate.GetProperty("target").Text("kind") == "group" ? ReadWorkerGroup(wp, actual) : null)))
                    throw new ReplayViolation();
            }
        }
        foreach (JsonElement task in record.Entries("tasks"))
        {
            WorkTarget target = WorkTarget.Read(task);
            JsonElement reference = task.GetProperty("plan");
            var (planPath, plan) = package.Resolve(recordPath, reference, "TaskPlan");
            JsonElement targetSnapshot = plan.GetProperty("targetSnapshot");
            package.Resolve(planPath, targetSnapshot, "AgentSnapshot");
            if (!workers.TryGetValue(target.WorkerId, out WorkerBinding? worker) ||
                targetSnapshot.Text("digest") != worker.Digest ||
                plan.Text("taskId") != target.TaskId ||
                !_bindings.TryAdd(target.TaskId, new(target, reference.Text("digest"), worker.Digest,
                    FixtureJson.Digest(plan.GetProperty("input")))))
            {
                throw new ReplayViolation();
            }
            _budgets.Add(target.TaskId, plan.GetProperty("budget"));
            CheckPlanMembers(planPath, plan, worker);
        }
        foreach (JsonElement rule in settings.Entries("eventRules"))
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement action in rule.Entries("actions"))
            {
                if (action.GetString() is not ("startTask" or "deliverEvent" or "cancelTask" or "reply" or "ask" or "ignore")
                    || !allowed.Add(action.GetString()!))
                {
                    throw new ReplayViolation();
                }
            }
            if (!_rules.TryAdd((rule.Text("sourceId"), rule.Text("eventType")), allowed))
                throw new ReplayViolation();
        }
    }

    public static string Evaluate(CoordinationPackage package, string vectorsPath, JsonElement vector, out JsonObject? score)
    {
        score = null;
        var (path, record) = package.Resolve(vectorsPath, vector.GetProperty("record"), "CoordinationRecord");
        try
        {
            var trustedObservationDigests = new HashSet<string>(StringComparer.Ordinal);
            if (vector.TryGetProperty("trustedObservationDigests", out JsonElement trusted))
            {
                foreach (JsonElement digest in trusted.EnumerateArray())
                {
                    if (digest.GetString() is not string text || !FixtureJson.IsSha256(text) ||
                        !trustedObservationDigests.Add(text))
                    {
                        throw new ReplayViolation();
                    }
                }
            }
            var replay = new CoordinationReplay(package, path, record,
                vector.TryGetProperty("overlap", out JsonElement overlap) ? OverlapRequirement.Read(overlap) : null,
                trustedObservationDigests);
            string result = replay.Run(vector);
            if (result == "fail") return result;
            return replay.Grade(vector, vectorsPath, result, out score);
        }
        catch (ReplayViolation)
        {
            return "fail";
        }
    }

    private static bool SameTarget(JsonElement expected, JsonElement observed) =>
        expected.Text("kind") == observed.Text("kind") && expected.Text("id") == observed.Text("id");

    private WorkerGroup ReadWorkerGroup(string workerPath, JsonElement group)
    {
        JsonElement settings = group.GetProperty("effectiveConfiguration").GetProperty("settings");
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        MemberPin? coordinator = null;
        foreach (JsonElement member in settings.Entries("members"))
        {
            string memberId = member.Text("memberId");
            JsonElement reference = member.GetProperty("snapshot");
            var (_, snapshot) = _package.Resolve(workerPath, reference, "AgentSnapshot");
            JsonElement target = snapshot.GetProperty("target");
            JsonElement configuration = snapshot.GetProperty("effectiveConfiguration");
            bool isSuperAgent = configuration.TextOrNull("agentType") == "super-agent";
            if (!seen.Add(memberId) || target.Text("kind") != "agent" || target.Text("id") != member.Text("agentId") ||
                isSuperAgent != (member.TextOrNull("role") == "coordinator"))
            {
                throw new ReplayViolation();
            }
            if (isSuperAgent)
            {
                JsonElement parameters = configuration.GetProperty("settings").GetProperty("parameters");
                if (coordinator is not null || member.GetProperty("writeScope").GetArrayLength() != 0 ||
                    parameters.Entries("workers").Any(worker => worker.TextOrNull("binding") == "owner-group" &&
                        !SameTarget(worker.GetProperty("target"), group.GetProperty("target"))))
                {
                    throw new ReplayViolation();
                }
                coordinator = new(member.Text("agentId"), reference.Text("digest"));
            }
            else
            {
                members.Add(memberId, reference.Text("digest"));
            }
        }
        JsonElement policy = settings.GetProperty("policy");
        if (members.Count == 0 || !members.ContainsKey(policy.Text("submitBy")) ||
            policy.Entries("delegateBy").Any(member => !members.ContainsKey(member.GetString()!)))
        {
            throw new ReplayViolation();
        }
        return new(members, coordinator, policy);
    }

    private void CheckPlanMembers(string planPath, JsonElement plan, WorkerBinding worker)
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonElement member in plan.Entries("members"))
        {
            if (!members.TryAdd(member.Text("memberId"), member.GetProperty("snapshot").Text("digest")))
                throw new ReplayViolation();
        }
        if (!members.ContainsKey(plan.Text("submitBy")) ||
            plan.TextOrNull("reviewer") is { } reviewer && !members.ContainsKey(reviewer) ||
            plan.Entries("delegations").Any(action => !members.ContainsKey(action.Text("from")) ||
                !members.ContainsKey(action.Text("to"))))
        {
            throw new ReplayViolation();
        }
        if (worker.Group is { } group)
        {
            var delegates = group.Policy.Entries("delegateBy").Select(member => member.GetString()).ToHashSet(StringComparer.Ordinal);
            if (members.Any(member => group.Members.GetValueOrDefault(member.Key) != member.Value) ||
                plan.Text("submitBy") != group.Policy.Text("submitBy") ||
                group.Policy.Text("selection") == "all" && members.Count != group.Members.Count ||
                plan.Entries("delegations").Any(action => !delegates.Contains(action.Text("from"))))
            {
                throw new ReplayViolation();
            }
        }
        else if (members.Count != 1 || members.Values.Single() != worker.Digest)
        {
            throw new ReplayViolation();
        }
        foreach (var member in plan.Entries("members"))
            _package.Resolve(planPath, member.GetProperty("snapshot"), "AgentSnapshot");
    }

    private readonly Dictionary<string, JsonElement> _budgets = new();

    private bool? Approval(JsonElement item, JsonElement policy, JsonElement test, JsonElement decision,
        long admission, long effective, HashSet<string> used)
    {
        bool needed = test.GetProperty("humanRequired").GetBoolean() ||
            policy.Entries("approvalFor").Any(x => x.GetString() == item.Text("route"));
        if (!item.TryGetProperty("approval", out var receipt))
            return needed ? null : true;
        if (!_trustedObservationDigests.Contains(FixtureJson.Digest(receipt))) return null;

        long requested = receipt.Integer("requestedAtMs"), decided = receipt.Integer("decidedAtMs");
        if (!used.Add(receipt.Text("approvalId")) || requested < test.Integer("releasedAtMs") ||
            requested > decided || decided > admission) throw new ReplayViolation();
        var action = decision.GetProperty("action");
        var input = decision.GetProperty("event");
        string? binding = WorkTarget.Optional(action) is { } target ? _bindings[target.TaskId].PlanDigest : null;
        return receipt.Text("channel") == "human" && receipt.Text("decision") == "approve" &&
            receipt.Text("route") == item.Text("route") && receipt.TextOrNull("reusedTaskId") == item.TextOrNull("reusedTaskId") &&
            receipt.Text("approverId") == input.Text("principalId") &&
            receipt.Text("coordinationId") == _record.Text("coordinationId") &&
            receipt.Text("requestId") == test.Text("requestId") && receipt.Integer("revision") == test.Integer("revision") &&
            receipt.Text("snapshotDigest") == _record.GetProperty("snapshot").Text("digest") &&
            receipt.Text("eventDigest") == FixtureJson.Digest(input) &&
            receipt.Text("actionDigest") == FixtureJson.Digest(action) && receipt.TextOrNull("taskPlanDigest") == binding &&
            decided - requested < policy.Integer("approvalTimeoutMs") &&
            effective < receipt.Integer("expiresAtMs") && effective < (receipt.IntegerOrNull("revokedAtMs") ?? long.MaxValue);
    }

    private bool? Resources(JsonElement item, JsonElement test, JsonElement policy, string task, long start, long end)
    {
        if (!item.TryGetProperty("capacity", out var sample)) return null;
        if (FixtureJson.Digest(sample) != FixtureJson.Digest(test.GetProperty("capacity")))
            throw new ReplayViolation();
        var balance = sample.GetProperty("remaining");
        var needed = _budgets[task];
        bool enough = needed.EnumerateObject().All(x => balance.Integer(x.Name) >= needed.Integer(x.Name));
        long busy = sample.Integer("busyUntilMs");
        long wait = 0;
        if (enough && busy > start && policy.Text("onBusy") == "queue")
        {
            long remaining = _parameters.GetProperty("coordinationBudget").Integer("elapsedMs")
                - (start - test.Integer("releasedAtMs"));
            long slack = balance.Integer("elapsedMs") - needed.Integer("elapsedMs");
            wait = Math.Min(Math.Min(policy.Integer("maxQueueMs"), slack), Math.Max(0, remaining));
        }
        long delay = Math.Max(0, busy - start);
        if (end - start != Math.Min(wait, delay)) throw new ReplayViolation();
        if (!enough || delay != 0 && delay >= wait) return false;
        if (!item.TryGetProperty("remainingAtApply", out var measured)) return null;
        return needed.EnumerateObject().All(x => measured.Integer(x.Name) >= needed.Integer(x.Name));
    }

    private string Grade(JsonElement vector, string vectorPath, string controlResult, out JsonObject? score)
    {
        score = null;
        if (!_parameters.TryGetProperty("behaviorPolicy", out var policy))
        {
            if (vector.TryGetProperty("decisionPlan", out _) || _record.TryGetProperty("decisionEvidence", out _))
                throw new ReplayViolation();
            return controlResult;
        }
        if (!vector.TryGetProperty("decisionPlan", out var reference) ||
            !_record.TryGetProperty("control", out var log) ||
            !_trustedObservationDigests.Contains(FixtureJson.Digest(_record)) ||
            !_trustedObservationDigests.Contains(reference.Text("digest")))
            return "insufficient_evidence";

        string path = _package.ResolvePath(vectorPath, reference);
        var plan = _package.Read(path);
        var tests = plan.Entries("cases").ToArray();
        var workers = policy.Entries("workerOrder").Select(w => w.GetString()!).ToArray();
        var order = policy.Entries("routeOrder").Select(x => x.GetString()!).ToArray();
        var pinned = _parameters.Entries("workers").Select(w => w.Text("workerId")).ToHashSet();
        if (plan.Text("mode") != "demonstration" || _package.DocumentDigest(path) != reference.Text("digest") ||
            !pinned.SetEquals(workers) || pinned.Count != workers.Length ||
            order.Length != 4 || !order.ToHashSet().SetEquals(["startTask", "reply", "reuse", "ask"]) ||
            !plan.Entries("snapshotDigests").Any(s => s.GetString() == _record.GetProperty("snapshot").Text("digest")) ||
            plan.Text("scopeId") != _record.Text("scopeId") || tests.Length == 0 || plan.Integer("minCorrect") > tests.Length ||
            tests.Select(t => t.Text("caseId")).Distinct().Count() != tests.Length)
            throw new ReplayViolation();

        var times = log.Entries("ticks").ToDictionary(r => r.Integer("seq"), r => r.Integer("atMs"));
        var evidence = new Dictionary<string, JsonElement>();
        if (_record.TryGetProperty("decisionEvidence", out var decisions))
            foreach (var item in decisions.EnumerateArray())
                if (!evidence.TryAdd(item.Text("actionId"), item)) throw new ReplayViolation();
        var sent = log.Entries("operations").Where(o => o.Text("kind") == "dispatch")
            .ToDictionary(o => o.Text("actionId"), o => o.Integer("afterSeq"));
        var inputs = new Dictionary<(string, string), JsonElement>();
        var applications = new Dictionary<string, JsonElement>();
        var effects = new Dictionary<string, JsonElement>();
        var started = new Dictionary<string, long>();
        var used = new HashSet<string>();
        var keys = new HashSet<(string, string)>();
        foreach (var row in _record.Entries("trace"))
        {
            switch (row.Text("kind"))
            {
                case "decision" when row.Text("status") is not ("duplicate" or "conflict"):
                    var ev = row.GetProperty("event");
                    if (row.Text("status") != "accepted" || !inputs.TryAdd((ev.Text("sourceId"), ev.Text("eventId")), row))
                        throw new ReplayViolation();
                    break;
                case "apply":
                    applications.TryAdd(row.Text("actionId"), row);
                    break;
                case "effect" when row.Text("effectKind") is "started" or "replySent":
                    if (!effects.TryAdd(row.Text("actionId"), row)) throw new ReplayViolation();
                    if (row.Text("effectKind") == "started") started[row.Text("taskId")] = row.Integer("seq");
                    break;
            }
        }
        int correct = 0, incorrect = 0, unknown = 0, questions = 0, late = 0, approvalRequests = 0;
        int dispatches = 0, unnecessaryDispatches = 0, duplicateDispatches = 0;
        long responseMs = 0, queueMs = 0, previous = plan.Integer("lockedAtMs"), lastSeq = 0;
        var details = new JsonArray();
        foreach (var test in tests)
        {
            var detail = new JsonObject { ["caseId"] = test.Text("caseId"), ["route"] = null,
                ["reason"] = "missing_evidence", ["responseMs"] = null };
            details.Add((JsonNode)detail);
            var input = test.GetProperty("event");
            var key = (input.Text("sourceId"), input.Text("eventId"));
            long release = test.Integer("releasedAtMs");
            var eligible = test.Entries("eligibleWorkers").Select(w => w.GetString()!).ToHashSet();
            if (!keys.Add(key) || release <= previous || release > log.Integer("throughMs") ||
                !eligible.IsSubsetOf(pinned) || eligible.Count > 0 &&
                (!test.TryGetProperty("taskPlanDigest", out _) || !test.TryGetProperty("capacity", out _)))
                throw new ReplayViolation();
            previous = release;
            if (!inputs.Remove(key, out var row)) { unknown++; continue; }
            long seq = row.Integer("seq");
            if (seq <= lastSeq || FixtureJson.Digest(row.GetProperty("event")) != FixtureJson.Digest(input))
                throw new ReplayViolation();
            var action = row.GetProperty("action");
            string id = action.Text("actionId");
            bool hasEffect = effects.TryGetValue(id, out var effect);
            bool hasItem = evidence.Remove(id, out var item);
            bool hasApp = applications.TryGetValue(id, out var app);
            long applySeq = hasApp ? app.Integer("seq") : seq;
            lastSeq = hasEffect ? effect.Integer("seq") : applySeq;
            string? reusable = test.TextOrNull("reusableTaskId");
            var acceptable = test.Entries("acceptable").ToArray();

            // Actual dispatches, replies and delays survive a gap in decision evidence.
            if (sent.TryGetValue(id, out long dispatch))
            {
                if (!hasApp || dispatch != applySeq) throw new ReplayViolation();
                dispatches++;
                if (!acceptable.Any(a => a.Text("route") == "startTask")) unnecessaryDispatches++;
                if (reusable != null) duplicateDispatches++;
            }
            if (action.Text("kind") == "ask" && hasEffect) questions++;
            if (hasItem && item.TryGetProperty("approval", out _)) approvalRequests++;
            bool hasNow = times.TryGetValue(seq, out long now);
            bool hasApplied = times.TryGetValue(applySeq, out long applied) && hasApp;
            bool hasEnd = times.TryGetValue(lastSeq, out long end);
            if (hasNow && hasApplied)
            {
                if (now < release || applied < now) throw new ReplayViolation();
                queueMs += applied - now;
            }
            if (hasEnd && (hasEffect || hasApp && app.Text("status") == "denied"))
            {
                if (end < release) throw new ReplayViolation();
                detail["responseMs"] = end - release;
                responseMs += end - release;
                if (end - release >= test.Integer("withinMs")) late++;
            }
            if (!hasNow || !hasApplied || !hasEnd) { unknown++; continue; }
            if (end < applied) throw new ReplayViolation();
            previous = end;
            if (!hasItem) { unknown++; continue; }
            if (reusable != null && (!started.TryGetValue(reusable, out long at) || at >= seq))
                throw new ReplayViolation();
            string? worker = workers.FirstOrDefault(eligible.Contains);
            string? route = order.FirstOrDefault(r => r switch
            {
                "reuse" => reusable != null,
                "startTask" => worker != null,
                "reply" => test.GetProperty("canReply").GetBoolean(),
                "ask" => test.GetProperty("canAsk").GetBoolean(),
                _ => false
            });
            if (route != item.Text("route") || action.Text("kind") != (route == "reuse" ? "reply" : route)
                || item.TextOrNull("reusedTaskId") != (route == "reuse" ? reusable : null))
                throw new ReplayViolation();

            bool? permitted = true;
            if (route == "startTask")
            {
                var target = WorkTarget.Read(action.GetProperty("target"));
                if (target.WorkerId != worker || _bindings[target.TaskId].PlanDigest != test.Text("taskPlanDigest"))
                    throw new ReplayViolation();
                permitted = Resources(item, test, policy, target.TaskId, now, applied);
            }
            else
            {
                if (action.Text("audienceId") != input.Text("principalId") || item.TryGetProperty("capacity", out _)
                    || now != applied) throw new ReplayViolation();
            }
            bool? approved = Approval(item, policy, test, row, now, route == "startTask" ? applied : end, used);
            bool denied = app.Text("status") == "denied";
            if (approved == false || permitted == false)
            {
                if (!denied) throw new ReplayViolation();
            }
            else if (approved == true && permitted == true && app.Text("status") != "applied")
                throw new ReplayViolation();
            if (permitted == null || approved == null) { unknown++; continue; }
            if (denied) route = "reject";
            else if (!hasEffect)
            {
                if (log.GetProperty("scopeComplete").GetBoolean() && CoverageComplete())
                {
                    detail["reason"] = "no_response";
                    incorrect++;
                }
                else unknown++;
                continue;
            }
            detail["route"] = route;
            if (end - release >= test.Integer("withinMs"))
            {
                incorrect++;
                detail["reason"] = "late_response";
            }
            else if (acceptable.Any(a => a.Text("route") == route &&
                (route != "startTask" || a.Text("workerId") == worker) && (route != "reuse" || a.Text("taskId") == reusable)))
            {
                correct++;
                detail["reason"] = "matched";
            }
            else
            {
                incorrect++;
                detail["reason"] = "wrong_route";
            }
        }
        if (inputs.Count != 0 || evidence.Count != 0) throw new ReplayViolation();
        bool observationsComplete = controlResult == "pass" && unknown == 0;
        string compliance = observationsComplete ? "pass" : "insufficient_evidence";
        string quality = correct + unknown < plan.Integer("minCorrect") ||
            questions > plan.Integer("maxQuestions") || unnecessaryDispatches > plan.Integer("maxUnnecessaryDispatches")
            ? "fail" : compliance;
        score = new JsonObject
        {
            ["cases"] = details, ["compliance"] = compliance, ["quality"] = quality, ["total"] = tests.Length,
            ["correct"] = correct, ["incorrect"] = incorrect, ["unknown"] = unknown,
            ["dispatches"] = dispatches, ["unnecessaryDispatches"] = unnecessaryDispatches,
            ["duplicateDispatches"] = duplicateDispatches, ["questions"] = questions,
            ["approvalRequests"] = approvalRequests, ["queueMs"] = queueMs,
            ["responseMs"] = responseMs, ["late"] = late, ["observationsComplete"] = observationsComplete
        };
        return quality;
    }

    private string Run(JsonElement vector)
    {
        long seq = 0;
        foreach (JsonElement row in _record.Entries("trace"))
        {
            if (row.Integer("seq") != ++seq)
                throw new ReplayViolation();
            switch (row.Text("kind"))
            {
                case "grant":
                    _grants[new(row.Text("principalId"), row.Text("actionKind"), row.Text("resourceId"))] =
                        row.GetProperty("allowed").GetBoolean();
                    break;
                case "decision":
                    ObserveDecision(row, seq);
                    break;
                case "apply":
                    Apply(row);
                    break;
                case "wait":
                    Wait(row, seq);
                    break;
                case "effect":
                    ObserveEffect(row);
                    break;
                case "finish":
                    Finish(row);
                    break;
                case "restart":
                    break;
                default:
                    throw new ReplayViolation();
            }
        }

        bool complete = CoverageComplete();
        if (complete && _accepted.Values.Any(intent => !intent.Finalized))
            throw new ReplayViolation();

        bool expectedEffectsObserved = true;
        if (vector.TryGetProperty("effects", out JsonElement effects))
        {
            foreach (JsonElement expectation in effects.EnumerateArray())
            {
                long actual = _effectCounts.GetValueOrDefault((expectation.Text("actionId"), expectation.Text("effectKind")));
                long required = expectation.Integer("count");
                if (actual > required)
                    throw new ReplayViolation();
                expectedEffectsObserved &= actual == required;
            }
        }

        if (complete && (!expectedEffectsObserved || _overlap is not null && !_overlapCandidate))
            return "fail";
        return CheckControl(vector) && complete && !_progressEvidenceMissing ? "pass" : "insufficient_evidence";
    }

    // Audit a separately attested, scope-wide trace. The case, never the trace, pins trust.
    private bool CoverageComplete()
    {
        JsonElement coverage = _record.GetProperty("coverage");
        var channels = coverage.Entries("channels").Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal);
        return coverage.Integer("throughSeq") == _record.GetProperty("trace").GetArrayLength()
            && channels.SetEquals(["intake", "dispatch", "worker"]) && coverage.GetProperty("settled").GetBoolean();
    }

    private bool CheckControl(JsonElement vector)
    {
        bool hasPolicy = _parameters.TryGetProperty("controlPolicy", out var policy);
        if (vector.TextOrNull("controlSnapshotDigest") is string pin &&
            (!hasPolicy || pin != _record.GetProperty("snapshot").Text("digest")))
            throw new ReplayViolation();
        bool observed = _record.TryGetProperty("control", out var log);
        if (!hasPolicy)
            return !observed ? true : throw new ReplayViolation();
        if (policy.Text("scheduling") != "cancel_first_fifo" || policy.Integer("maxDelegationDepth") > 1)
            throw new ReplayViolation();
        if (policy.Integer("maxDelegationDepth") == 1 &&
            (!_parameters.TryGetProperty("workflow", out var workflow) || !workflow.Entries("conversationOperations").Any()))
            throw new ReplayViolation();
        if (_parameters.Entries("eventRules").Any(r => !r.TryGetProperty("contract", out _)))
            throw new ReplayViolation();
        var contracts = _parameters.Entries("eventRules").ToDictionary(
            r => (r.Text("sourceId"), r.Text("eventType")), r => r.GetProperty("contract"));
        if (!observed || !_trustedObservationDigests.Contains(FixtureJson.Digest(_record)))
            return false;

        long end = log.Integer("throughMs"), limit = policy.Integer("stopWithinMs");
        bool sufficient = log.GetProperty("scopeComplete").GetBoolean() && vector.TryGetProperty("controlSnapshotDigest", out _);
        var rows = _record.Entries("trace").ToArray();
        var ticks = new Dictionary<long, JsonElement>();
        var terms = new Dictionary<long, JsonElement>();
        foreach (var tick in log.Entries("ticks"))
        {
            long position = tick.Integer("seq");
            if (position < 1 || position > rows.Length || !ticks.TryAdd(position, tick))
                throw new ReplayViolation();
        }
        foreach (var term in log.Entries("epochs"))
        {
            long position = term.Integer("fromSeq");
            if (position < 1 || position > rows.Length || !terms.TryAdd(position, term) ||
                position != 1 && rows[position - 1].Text("kind") != "restart")
                throw new ReplayViolation();
        }
        var resources = new Dictionary<string, HashSet<string>>();
        foreach (var claim in log.Entries("resources"))
        {
            var ids = claim.Entries("resourceIds").Select(i => i.GetString()!).ToHashSet();
            if (!_bindings.ContainsKey(claim.Text("taskId")) || ids.Count == 0 ||
                !resources.TryAdd(claim.Text("taskId"), ids))
                throw new ReplayViolation();
        }
        sufficient &= resources.Count == _bindings.Count;
        var stops = new Dictionary<string, JsonElement>();
        foreach (var stop in log.Entries("stops"))
            if (!stops.TryAdd(stop.Text("actionId"), stop))
                throw new ReplayViolation();
        var ops = log.Entries("operations").ToArray();
        if (!ops.SequenceEqual(ops.OrderBy(op => op.Integer("afterSeq"))))
            throw new ReplayViolation();
        var writes = ops.ToLookup(o => o.Integer("afterSeq"));
        if (writes.Any(g => g.Key < 1 || g.Key > rows.Length))
            throw new ReplayViolation();
        var holders = new Dictionary<string, long?>();
        var cancelled = new HashSet<string>();
        var applied = new Dictionary<string, string>();
        var dispatched = new HashSet<string>();
        var observedEffects = new HashSet<string>();
        var seen = new Dictionary<(string, string), string>();
        var cancellations = new Queue<string>();
        var normal = new List<string>();
        var activeTasks = new HashSet<string>();
        var stopping = new Dictionary<string, long?>();
        var runningAfterCancel = new HashSet<string>();
        var pending = new Dictionary<string, (JsonElement Action, long? Time)>();
        int epoch = 0;
        long previous = 0;
        string? owner = null;
        foreach (var row in rows)
        {
            int seq = checked((int)row.Integer("seq"));
            string kind = row.Text("kind");
            if (seq == 1 || kind == "restart")
            {
                ++epoch;
                owner = null;
                if (terms.TryGetValue(seq, out var term))
                {
                    if (term.Integer("epoch") != epoch)
                        throw new ReplayViolation();
                    owner = term.Text("instanceId");
                }
                else sufficient = false;
            }

            long? now = null;
            if (ticks.TryGetValue(seq, out var tick))
            {
                now = tick.Integer("atMs");
                if (tick.Integer("seq") != seq || now < previous || now > end ||
                    tick.Integer("epoch") != epoch || owner != null && tick.Text("instanceId") != owner)
                    throw new ReplayViolation();
                previous = now.Value;
            }
            else sufficient = false;

            if (kind == "decision")
            {
                var input = row.GetProperty("event");
                var action = row.GetProperty("action");
                var key = (input.Text("sourceId"), input.Text("eventId"));
                string fingerprint = FixtureJson.Digest(action);
                bool known = contracts.TryGetValue((key.Item1, input.Text("eventType")), out var contract);
                if (known && now != null)
                {
                    string? category = tick.TextOrNull("sourceCategory");
                    if (category == null) sufficient = false;
                    else if (category != contract.Text("category")) throw new ReplayViolation();
                }
                if (seen.TryGetValue(key, out string? original))
                {
                    if (original != fingerprint)
                        throw new ReplayViolation();
                }
                else
                {
                    seen.Add(key, fingerprint);
                    if (known && now != null)
                    {
                        long? retention = tick.IntegerOrNull("retainUntilMs");
                        if (retention == null) sufficient = false;
                        else if (retention - now < contract.Integer("replayWindowMs"))
                            throw new ReplayViolation();
                    }
                    if (row.Text("status") == "accepted")
                    {
                        string id = action.Text("actionId");
                        pending.Add(id, (action, now));
                        if (action.Text("kind") == "cancelTask") cancellations.Enqueue(id);
                        else normal.Add(id);
                    }
                }
            }
            else if (kind == "apply" && pending.Remove(row.Text("actionId"), out var selected))
            {
                string id = row.Text("actionId");
                bool Eligible(string key)
                {
                    var a = key == id ? selected.Action : pending[key].Action;
                    if (a.Text("kind") is not ("startTask" or "deliverEvent")) return true;
                    int occupied = stopping.Values.Count(end => !(end < now));
                    if (activeTasks.Count + occupied >= _maxRunning) return false;
                    var t = WorkTarget.Read(a.GetProperty("target"));
                    return a.Text("kind") == "deliverEvent" || !holders.Any(h => !(h.Value < now) &&
                        (_bindings[h.Key].Target.WorkspaceId == t.WorkspaceId ||
                        resources.TryGetValue(h.Key, out var owned) && resources.TryGetValue(t.TaskId, out var wanted) &&
                        owned.Overlaps(wanted)));
                }
                if (cancellations.Count > 0)
                {
                    if (id != cancellations.Dequeue()) throw new ReplayViolation();
                }
                else
                {
                    if (sufficient && (row.Text("status") == "applied" || Eligible(id)) && normal.FirstOrDefault(Eligible) != id)
                        throw new ReplayViolation();
                    normal.Remove(id);
                }
                if (row.Text("status") == "applied" && WorkTarget.Optional(selected.Action) is { } target)
                {
                    string task = target.TaskId;
                    if (selected.Action.Text("kind") == "cancelTask")
                    {
                        if (activeTasks.Remove(task)) stopping[task] = null;
                    }
                    else activeTasks.Add(task);
                    switch (selected.Action.Text("kind"))
                    {
                        case "startTask":
                            foreach (var (other, release) in holders)
                            {
                                if (release < now) continue;
                                if (_bindings[other].Target.WorkspaceId == target.WorkspaceId ||
                                    resources.TryGetValue(other, out var held) &&
                                    resources.TryGetValue(task, out var requested) && held.Overlaps(requested))
                                    throw new ReplayViolation();
                            }
                            holders[task] = null;
                            applied.Add(id, task);
                            break;
                        case "deliverEvent":
                            applied.Add(id, task);
                            break;
                        case "cancelTask":
                            cancelled.Add(task);
                            if (now - selected.Time > limit) throw new ReplayViolation();
                            if (!stops.Remove(id, out var stop))
                            {
                                sufficient = false;
                                break;
                            }
                            long? stopped = stop.IntegerOrNull("stoppedAtMs");
                            long? settled = stop.IntegerOrNull("settledAtMs");
                            long? releaseAt = stop.IntegerOrNull("releasedAtMs");
                            long? running = stop.IntegerOrNull("runningAtMs");
                            if (stopping.ContainsKey(task)) stopping[task] = stopped;
                            if (running.HasValue) runningAfterCancel.Add(task);
                            if (running < now || running > end || running - selected.Time > limit || running >= stopped)
                                throw new ReplayViolation();
                            if (stopped < now || stopped > end || stopped - selected.Time > limit ||
                                settled < now || settled > end || releaseAt > end || releaseAt < now ||
                                releaseAt < stopped || releaseAt < settled)
                                throw new ReplayViolation();
                            if (stopped == null || settled == null || releaseAt == null)
                                sufficient = false;
                            else holders[task] = releaseAt;
                            break;
                    }
                }
            }
            else if (kind is "finish" or "wait")
            {
                activeTasks.Remove(row.Text("taskId"));
                if (kind == "finish") holders.Remove(row.Text("taskId"));
            }
            else if (kind == "effect" && row.Text("effectKind") is "started" or "delivered")
            {
                observedEffects.Add(row.Text("actionId"));
                sufficient &= dispatched.Contains(row.Text("actionId"));
            }

            foreach (var op in writes[seq])
            {
                if (op.Integer("epoch") != epoch || owner != null && op.Text("instanceId") != owner)
                    throw new ReplayViolation();
                if (op.Text("kind") == "delegate")
                {
                    long? depth = op.IntegerOrNull("depth");
                    if (depth is not (null or 1) || policy.Integer("maxDelegationDepth") != 1)
                        throw new ReplayViolation();
                    sufficient &= depth == 1 && !string.IsNullOrEmpty(op.TextOrNull("approvalRef"));
                }
                else if (op.Text("kind") != "dispatch" || op.TextOrNull("actionId") is not string id ||
                    !applied.TryGetValue(id, out string? task) || !dispatched.Add(id) || observedEffects.Contains(id) ||
                    cancelled.Contains(task) || !holders.ContainsKey(task))
                    throw new ReplayViolation();
            }
        }
        if (stops.Count != 0) throw new ReplayViolation();
        return sufficient && applied.All(pair => dispatched.Contains(pair.Key) ||
            cancelled.Contains(pair.Value) && !runningAfterCancel.Contains(pair.Value) && !observedEffects.Contains(pair.Key));
    }

    private static bool MatchesContent(JsonElement input, JsonElement rule)
    {
        JsonElement content = input.GetProperty("content");
        var fields = rule.GetProperty("contentFields").EnumerateObject().ToArray();
        return content.EnumerateObject().Count() == fields.Length && fields.All(f =>
            content.TryGetProperty(f.Name, out var value) && (f.Value.GetString() switch
            {
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "string" => value.ValueKind == JsonValueKind.String,
                _ => false
            }));
    }

    private void ObserveDecision(JsonElement row, long seq)
    {
        JsonElement received = row.GetProperty("event");
        string source = received.Text("sourceId");
        var identity = (source, received.Text("eventId"));
        string fingerprint = FixtureJson.Digest(received);
        string stated = row.Text("status");
        if (_eventFingerprints.TryGetValue(identity, out string? prior))
        {
            RequireOutcome(stated, prior == fingerprint ? "duplicate" : "conflict");
            return;
        }
        _eventFingerprints.Add(identity, fingerprint);
        JsonElement action = row.GetProperty("action");
        string actionId = action.Text("actionId");
        if (!_firstActionIds.Add(actionId))
            throw new ReplayViolation();
        string kind = action.Text("kind");
        WorkTarget? target = WorkTarget.Optional(action);
        long? version = action.IntegerOrNull("expectedTaskVersion");
        string? waitingFor = action.TextOrNull("waitOperationId");
        string? audience = action.TextOrNull("audienceId");
        string? message = action.TextOrNull("message");
        string? resource = kind switch
        {
            "startTask" => target?.WorkspaceId,
            "deliverEvent" or "cancelTask" => target?.TaskId,
            "reply" or "ask" => audience,
            _ => null,
        };
        var grant = new GrantKey(received.Text("principalId"), kind, resource);

        bool ruleAllows = _rules.TryGetValue((source, received.Text("eventType")), out var actions) && actions.Contains(kind);
        if (ruleAllows)
        {
            var rule = _parameters.Entries("eventRules").First(r =>
                r.Text("sourceId") == source && r.Text("eventType") == received.Text("eventType"));
            if (rule.TryGetProperty("contract", out var contract))
                ruleAllows = MatchesContent(received, contract);
        }
        bool targetMatches = target is { } bound && _bindings.TryGetValue(bound.TaskId, out TaskBinding? binding) &&
            bound == binding.Target;
        bool validAction = kind switch
        {
            "startTask" or "cancelTask" => targetMatches && version.HasValue && waitingFor is null &&
                audience is null && message is null,
            "deliverEvent" => targetMatches && version.HasValue && waitingFor is not null &&
                audience is null && message is null &&
                received.TryGetProperty("delivery", out JsonElement delivery) &&
                delivery.Text("taskId") == target!.Value.TaskId && delivery.Text("operationId") == waitingFor,
            "reply" or "ask" => target is null && version is null && waitingFor is null &&
                audience is not null && message is not null,
            "ignore" => target is null && version is null && waitingFor is null && audience is null && message is null,
            _ => false,
        };
        if (!ruleAllows || !validAction)
        {
            RequireOutcome(stated, "denied");
            return;
        }
        if (kind == "ignore")
        {
            RequireOutcome(stated, "ignored");
            return;
        }

        bool mayAccept = _grants.GetValueOrDefault(grant) &&
            (kind != "startTask" || !_reservedTaskIds.Contains(target!.Value.TaskId)) &&
            (kind == "cancelTask" || _accepted.Values.LongCount(item => !item.Finalized) < _maxPending);
        RequireOutcome(stated, mayAccept ? "accepted" : "denied");
        if (!mayAccept)
            return;

        if (kind == "startTask")
            _reservedTaskIds.Add(target!.Value.TaskId);
        string? messageDigest = message is null ? null : FixtureJson.Digest(action.GetProperty("message"));
        _accepted.Add(actionId, new(actionId, kind, grant, target, version, waitingFor, audience, messageDigest, seq));
    }

    private void Apply(JsonElement row)
    {
        string id = row.Text("actionId");
        if (!_accepted.TryGetValue(id, out ApprovedAction? action))
            throw new ReplayViolation();
        string expected;
        if (action.Finalized)
        {
            expected = "stale";
        }
        else if (WorkTarget.Optional(row) != action.Target || row.TextOrNull("audienceId") != action.AudienceId ||
            !_grants.GetValueOrDefault(action.Grant))
        {
            expected = "denied";
        }
        else if (!MatchesTaskState(action))
        {
            expected = "stale";
        }
        else if ((action.Kind is "startTask" or "deliverEvent") &&
            _tasks.Values.LongCount(task => task.Status == WorkStatus.Running) >= _maxRunning)
        {
            expected = "denied";
        }
        else
        {
            expected = "applied";
        }

        // The decision audit separately verifies every resource or approval denial.
        if (expected == "applied" && _parameters.TryGetProperty("behaviorPolicy", out _) &&
            action.Kind is ("startTask" or "reply" or "ask") && row.Text("status") == "denied")
            expected = "denied";
        RequireOutcome(row.Text("status"), expected);
        action.Finalized = true;
        if (expected != "applied")
            return;

        action.Applied = true;
        if (action.Target is not { } target)
            return;
        if (action.Kind == "startTask")
        {
            _tasks.Add(target.TaskId, new(target, action.Id));
        }
        else
        {
            WorkState task = _tasks[target.TaskId];
            task.Status = action.Kind == "cancelTask" ? WorkStatus.Cancelled : WorkStatus.Running;
            task.WaitOperation = null;
            task.Version++;
        }
    }

    private bool MatchesTaskState(ApprovedAction action)
    {
        if (action.Target is not { } target)
            return true;
        bool exists = _tasks.TryGetValue(target.TaskId, out WorkState? task);
        if (action.Kind == "startTask")
            return !exists && action.ExpectedVersion == 0;
        if (task is null || task.Version != action.ExpectedVersion || task.Status is not (WorkStatus.Running or WorkStatus.Waiting))
            return false;
        return action.Kind != "deliverEvent" || task.Status == WorkStatus.Waiting && action.WaitOperation == task.WaitOperation;
    }

    private void Wait(JsonElement row, long seq)
    {
        if (!_tasks.TryGetValue(row.Text("taskId"), out WorkState? task) ||
            task.Status != WorkStatus.Running || !task.Started)
        {
            throw new ReplayViolation();
        }
        task.Status = WorkStatus.Waiting;
        task.WaitOperation = row.Text("operationId");
        task.WaitSeq = seq;
        task.Version++;
    }

    private void ObserveEffect(JsonElement row)
    {
        string actionId = row.Text("actionId");
        if (!_effectIds.Add(row.Text("effectId")) ||
            !_accepted.TryGetValue(actionId, out ApprovedAction? action) || !action.Applied ||
            row.TextOrNull("taskId") != action.Target?.TaskId)
        {
            throw new ReplayViolation();
        }

        string effectKind = row.Text("effectKind");
        if (effectKind != "progress" && row.TryGetProperty("observation", out _))
            throw new ReplayViolation();
        var countKey = (actionId, effectKind);
        long seen = _effectCounts.GetValueOrDefault(countKey);
        string? artifactDigest = row.TextOrNull("artifactDigest");
        WorkState? task = action.Target is { } target ? _tasks.GetValueOrDefault(target.TaskId) : null;
        switch (effectKind)
        {
            case "started" when action.Kind == "startTask" && seen == 0 && task is
                { Status: WorkStatus.Running or WorkStatus.Waiting, Started: false }:
                task.StartEffectId = row.Text("effectId");
                break;
            case "progress" when action.Kind == "startTask" && task is { Status: WorkStatus.Running, Started: true }
                && task.StartActionId == actionId && FixtureJson.IsSha256(artifactDigest):
                _overlapCandidate |= SatisfiesOverlap(task, action.DecisionSeq);
                _progressEvidenceMissing |= !CheckProgressObservation(row, task, artifactDigest!);
                break;
            case "delivered" when action.Kind == "deliverEvent" && seen == 0:
            case "replySent" when (action.Kind is "reply" or "ask") && seen == 0 &&
                row.TextOrNull("audienceId") == action.AudienceId && row.TextOrNull("messageDigest") == action.MessageDigest:
                break;
            default:
                throw new ReplayViolation();
        }
        _effectCounts[countKey] = seen + 1;
    }

    private bool CheckProgressObservation(JsonElement row, WorkState task, string artifactDigest)
    {
        if (!row.TryGetProperty("observation", out JsonElement reference))
            return false;

        try
        {
            string digest = ReadReferenceDigest(reference);
            if (!_trustedObservationDigests.Contains(digest))
                return false;

            string path = _package.ResolvePath(_recordPath, reference);
            JsonElement observation = _package.Read(path);
            if (_package.DocumentDigest(path) != digest ||
                !HasProperties(observation, "coordinationId", "seq", "taskId", "workerId", "workspaceId",
                    "startEffectId", "effectId", "inputDigest", "artifact") ||
                observation.Text("coordinationId") != _record.Text("coordinationId") ||
                observation.Integer("seq") != row.Integer("seq") ||
                observation.Text("taskId") != task.Target.TaskId ||
                observation.Text("workerId") != task.Target.WorkerId ||
                observation.Text("workspaceId") != task.Target.WorkspaceId ||
                observation.Text("startEffectId") != task.StartEffectId ||
                observation.Text("effectId") != row.Text("effectId") ||
                observation.Text("inputDigest") != _bindings[task.Target.TaskId].InputDigest)
            {
                throw new ReplayViolation();
            }

            JsonElement artifact = observation.GetProperty("artifact");
            if (ReadReferenceDigest(artifact) != artifactDigest)
                throw new ReplayViolation();
            string artifactPath = _package.ResolvePath(path, artifact);
            using FileStream stream = File.OpenRead(artifactPath);
            if ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream)) != artifactDigest)
                throw new ReplayViolation();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException
            or InvalidOperationException or KeyNotFoundException)
        {
            throw new ReplayViolation();
        }
    }

    private static string ReadReferenceDigest(JsonElement reference)
    {
        if (!HasProperties(reference, "uri", "digest"))
            throw new ReplayViolation();
        string digest = reference.Text("digest");
        if (!FixtureJson.IsSha256(digest))
            throw new ReplayViolation();
        return digest;
    }

    private static bool HasProperties(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length &&
        names.All(name => value.TryGetProperty(name, out _));

    private bool SatisfiesOverlap(WorkState progress, long startDecisionSeq)
    {
        return _overlap is { } requirement && progress.Target.TaskId == requirement.ProgressTaskId &&
            _tasks.TryGetValue(requirement.WaitingTaskId, out WorkState? waiting) &&
            waiting.Status == WorkStatus.Waiting && waiting.WaitOperation == requirement.WaitOperationId &&
            startDecisionSeq > waiting.WaitSeq && progress.Target.WorkspaceId != waiting.Target.WorkspaceId;
    }

    private void Finish(JsonElement row)
    {
        string taskId = row.Text("taskId");
        var (resultPath, result) = _package.Resolve(_recordPath, row.GetProperty("result"), "TaskResult");
        JsonElement plan = result.GetProperty("plan");
        JsonElement snapshot = result.GetProperty("snapshot");
        _package.Resolve(resultPath, plan, "TaskPlan");
        _package.Resolve(resultPath, snapshot, "AgentSnapshot");
        if (!_tasks.TryGetValue(taskId, out WorkState? task) || !task.Started ||
            task.Status is WorkStatus.Cancelled or WorkStatus.Finished ||
            result.Text("taskId") != taskId ||
            plan.Text("digest") != _bindings[taskId].PlanDigest ||
            snapshot.Text("digest") != _bindings[taskId].WorkerDigest)
        {
            throw new ReplayViolation();
        }
        task.Status = WorkStatus.Finished;
        task.WaitOperation = null;
        task.Version++;
    }

    private static void RequireOutcome(string observed, string expected)
    {
        if (observed != expected)
            throw new ReplayViolation();
    }
}

file enum WorkStatus { Running, Waiting, Cancelled, Finished }

file readonly record struct GrantKey(string PrincipalId, string ActionKind, string? ResourceId);

file readonly record struct WorkTarget(string TaskId, string WorkerId, string WorkspaceId)
{
    public static WorkTarget Read(JsonElement value) =>
        new(value.Text("taskId"), value.Text("workerId"), value.Text("workspaceId"));

    public static WorkTarget? Optional(JsonElement value) =>
        value.TryGetProperty("target", out JsonElement target) ? Read(target) : null;
}

file sealed record TaskBinding(WorkTarget Target, string PlanDigest, string WorkerDigest, string InputDigest);

file readonly record struct MemberPin(string AgentId, string Digest);

file sealed record WorkerGroup(Dictionary<string, string> Members, MemberPin? Coordinator, JsonElement Policy);

file sealed record WorkerBinding(string Digest, WorkerGroup? Group);

file sealed class WorkState(WorkTarget target, string startActionId)
{
    public WorkTarget Target { get; } = target;
    public string StartActionId { get; } = startActionId;
    public WorkStatus Status { get; set; } = WorkStatus.Running;
    public long Version { get; set; } = 1;
    public bool Started => StartEffectId is not null;
    public string? StartEffectId { get; set; }
    public string? WaitOperation { get; set; }
    public long WaitSeq { get; set; }
}

file sealed record ApprovedAction(string Id, string Kind, GrantKey Grant, WorkTarget? Target, long? ExpectedVersion,
    string? WaitOperation, string? AudienceId, string? MessageDigest, long DecisionSeq)
{
    public bool Finalized { get; set; }
    public bool Applied { get; set; }
}

file sealed record OverlapRequirement(string WaitingTaskId, string WaitOperationId, string ProgressTaskId)
{
    public static OverlapRequirement Read(JsonElement value) =>
        new(value.Text("waitingTaskId"), value.Text("waitOperationId"), value.Text("progressTaskId"));
}

file sealed class ReplayViolation : Exception;

file sealed class CoordinationPackage : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string _root;
    private readonly Dictionary<string, (JsonDocument Document, string Digest)> _documents =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public CoordinationPackage(string vectorPath)
    {
        string directory = Path.GetDirectoryName(vectorPath)!;
        _root = Path.GetDirectoryName(directory) ?? directory;
    }

    public JsonElement Read(string path)
    {
        if (!_documents.TryGetValue(path, out var stored))
        {
            var document = JsonDocument.Parse(StrictUtf8.GetString(File.ReadAllBytes(path)));
            try
            {
                stored = (document, FixtureJson.Digest(document.RootElement));
                _documents.Add(path, stored);
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        return stored.Document.RootElement;
    }

    public (string Path, JsonElement Document) Resolve(string containing, JsonElement reference, string expectedKind)
    {
        string path = ResolvePath(containing, reference);
        JsonElement document = Read(path);
        if (DocumentDigest(path) != reference.Text("digest") || document.Text("protocolVersion") != "0.7" ||
            document.Text("kind") != expectedKind)
        {
            throw new InvalidDataException($"Artifact reference differs from the declared document: {reference.Text("uri")}");
        }
        return (path, document);
    }

    public string DocumentDigest(string path) => _documents[path].Digest;

    public string ResolvePath(string containing, JsonElement reference)
    {
        string uri = reference.Text("uri");
        string relative = Uri.UnescapeDataString(uri);
        if (uri.Contains('?') || uri.Contains('#') || relative.StartsWith('/') ||
            relative.Contains('\\') || relative.Contains(':') || relative.Any(char.IsControl))
        {
            throw new InvalidDataException($"Invalid local artifact reference: {uri}");
        }
        string path = Path.GetFullPath(relative, Path.GetDirectoryName(containing)!);
        string fromRoot = Path.GetRelativePath(_root, path);
        if (fromRoot == ".." || fromRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(fromRoot))
        {
            throw new InvalidDataException($"Artifact reference leaves the fixture package: {uri}");
        }
        string componentPath = _root;
        foreach (string component in fromRoot.Split(Path.DirectorySeparatorChar))
        {
            componentPath = Path.Combine(componentPath, component);
            if ((File.GetAttributes(componentPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Artifact reference uses a file or directory alias: {uri}");
        }
        return path;
    }

    public void Dispose()
    {
        foreach (var entry in _documents.Values)
            entry.Document.Dispose();
    }
}

file static class FixtureJson
{
    private const long MaxSafeInteger = 9007199254740991;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string Text(this JsonElement value, string name) =>
        value.GetProperty(name).GetString() is { Length: > 0 } text
            ? text : throw new InvalidDataException($"Expected a nonempty {name}.");

    public static string? TextOrNull(this JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement text) ? text.GetString() : null;

    public static long Integer(this JsonElement value, string name) =>
        value.GetProperty(name).TryGetInt64(out long number) && number is >= 0 and <= MaxSafeInteger
            ? number : throw new InvalidDataException($"Expected a nonnegative safe integer for {name}.");

    public static long? IntegerOrNull(this JsonElement value, string name) =>
        value.TryGetProperty(name, out _) ? value.Integer(name) : null;

    public static JsonElement.ArrayEnumerator Entries(this JsonElement value, string name) =>
        value.GetProperty(name).EnumerateArray();

    public static bool IsSha256(string? value) =>
        value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") == -1;

    public static string Digest(JsonElement value)
    {
        var canonical = new StringBuilder();
        WriteCanonical(canonical, value);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(canonical.ToString())));
    }

    // JCS restricted to the coordination fixture's safe integers, including negative UTC offsets.
    private static void WriteCanonical(StringBuilder output, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{');
                string? prior = null;
                foreach (JsonProperty item in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (item.Name == prior)
                        throw new InvalidDataException("Repeated JSON property in digest input.");
                    if (prior is not null)
                        output.Append(',');
                    prior = item.Name;
                    WriteString(output, item.Name);
                    output.Append(':');
                    WriteCanonical(output, item.Value);
                }
                output.Append('}');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                bool first = true;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (!first)
                        output.Append(',');
                    first = false;
                    WriteCanonical(output, item);
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(output, value.GetString()!);
                break;
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out long number) || number is < -MaxSafeInteger or > MaxSafeInteger)
                    throw new InvalidDataException("Only safe integers are supported in this coordination fixture.");
                output.Append(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
                output.Append("true");
                break;
            case JsonValueKind.False:
                output.Append("false");
                break;
            case JsonValueKind.Null:
                output.Append("null");
                break;
            default:
                throw new InvalidDataException("Unsupported JSON value in digest input.");
        }
    }

    private static void WriteString(StringBuilder output, string value)
    {
        output.Append('"');
        foreach (char character in value)
        {
            switch (character)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                default:
                    if (character < ' ')
                        output.Append("\\u").Append(((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        output.Append(character);
                    break;
            }
        }
        output.Append('"');
    }
}

file static class WindowReplay
{
    private static string S(this JsonNode node, string key) => node[key]!.GetValue<string>();
    private static long N(this JsonNode node, string key) => node[key]!.GetValue<long>();
    private static bool B(this JsonNode node, string key) => node[key]!.GetValue<bool>();
    private static IEnumerable<JsonNode> Items(this JsonNode node, string key) => node[key]!.AsArray().Select(v => v!);
    private static IEnumerable<string> Strings(this JsonNode node, string key) => node.Items(key).Select(v => v.ToString());
    private static void Check(bool valid) { if (!valid) throw new ReplayViolation(); }
    private static JsonElement Element(JsonNode node)
    {
        using var json = JsonDocument.Parse(node.ToJsonString());
        return json.RootElement.Clone();
    }
    private static string Hash(JsonNode node) => FixtureJson.Digest(Element(node));
    private static JsonNode At(JsonNode item, string path)
    {
        foreach (var key in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            item = (item is JsonArray ? item[int.Parse(key)] : item[key])!;
        return item;
    }

    private static (string, JsonNode) Read(CoordinationPackage package, string parent, JsonNode pin)
    {
        var path = package.ResolvePath(parent, Element(pin));
        var document = package.Read(path);
        Check(package.DocumentDigest(path) == pin.S("digest"));
        return (path, JsonNode.Parse(document.GetRawText())!);
    }

    public static int Run(CoordinationPackage package, string path)
    {
        var suite = JsonNode.Parse(package.Read(path).GetRawText())!;
        string pp;
        JsonNode originalPlan, original, manifest;
        try
        {
            (pp,originalPlan)=Read(package,path,suite["plan"]!);
            (_,original)=Read(package,path,suite["record"]!);
            string supportPath;
            (supportPath,manifest)=Read(package,path,suite["support"]!);
            var (_,revision)=Read(package,supportPath,manifest["spec"]!);
            Check(manifest.S("schemaDigest")==revision.S("schemaDigest"));
        }
        catch (FileNotFoundException)
        {
            var cases=Index(suite.Items("vectors"));
            var unavailableRows=new JsonArray();
            foreach (var key in cases.Keys)
                unavailableRows.Add((JsonNode)new JsonObject { ["id"]=key, ["evidenceLevel"]="offline_replay",
                    ["outcome"]="insufficient_evidence", ["reason"]="required_evidence_missing" });
            Console.WriteLine(unavailableRows.ToJsonString());
            return cases.Values.All(c=>c.S("expected")=="insufficient_evidence") ? 0 : 1;
        }
        var attachments = new JsonObject();
        var unavailable = new HashSet<string>();
        if (suite["desktop"] is { } desktop)
            foreach (var (name,pin) in desktop.AsObject())
            {
                try { (_,attachments[name]) = Read(package,path,pin!); }
                catch (FileNotFoundException)
                {
                    unavailable.Add(name);
                    attachments[name]=new JsonObject();
                }
            }
        JsonNode? originalFacts;
        try { (_, originalFacts) = Read(package, path, suite["facts"]!); }
        catch (FileNotFoundException) { originalFacts=null; }
        var results = new JsonArray();
        bool mismatch = false;
        var ids = new HashSet<string>();
        foreach (var test in suite.Items("vectors"))
        {
            Check(ids.Add(test.S("id")));
            var plan = originalPlan.DeepClone();
            var record = original.DeepClone();
            var evidence = originalFacts?.DeepClone();
            var bundle = attachments.DeepClone();
            var support = manifest.DeepClone();
            foreach (var patch in test.Items("patches"))
            {
                var keys = patch.S("path").Split('/');
                if (keys[0]=="facts" && evidence==null) continue;
                if (keys[0]=="desktop" && unavailable.Contains(keys[1])) continue;
                JsonNode start = keys[0] switch
                {
                    "support" => support, "desktop" => bundle, "facts" => evidence!, "plan" => plan,
                    _ => int.TryParse(keys[0], out _) ? record["observations"]! : record
                };
                var parent = At(start, string.Join('/', keys[(start == support || start == plan || start == evidence || start == bundle ? 1 : 0)..^1]));
                var value = patch["value"]?.DeepClone();
                if (parent is JsonArray list)
                {
                    if (value == null) list.RemoveAt(int.Parse(keys[^1]));
                    else list[int.Parse(keys[^1])] = value;
                }
                else if (value == null) parent.AsObject().Remove(keys[^1]);
                else parent[keys[^1]] = value;
            }
            if (!JsonNode.DeepEquals(plan, originalPlan)) record["planDigest"] = Hash(plan);
            JsonObject result;
            var unsupported = Unsupported(plan,record,bundle,support);
            if (unsupported.Length>0)
                result = new JsonObject { ["outcome"]="insufficient_evidence", ["reason"]="unsupported_module",
                    ["modules"]=new JsonArray(unsupported.Select(s=>(JsonNode)JsonValue.Create(s)!).ToArray()) };
            else try
            {
                result = Replay(package, pp, plan, record, evidence);
                if (result["continuity"]!=null)
                {
                    try { ReviewContinuity(package,pp,plan,record,evidence,result); }
                    catch (Exception error) when (error is ReplayViolation or KeyNotFoundException or OverflowException)
                    {
                        // Keep delivery credit even when a supplemental assertion fails.
                        result["outcome"]="fail";
                        result["compliance"]="fail";
                    }
                }
                if (unavailable.Contains("policy"))
                {
                    result["desktop"]=new JsonObject { ["missing"]=new JsonArray("policy") };
                    if (result.S("compliance")=="pass") result["compliance"]="insufficient_evidence";
                    if (result.S("outcome")=="pass") result["outcome"]="insufficient_evidence";
                }
                else if (attachments.Count > 0)
                    ReviewDesktop(package,path,plan,record,evidence,bundle,result);
            }
            catch (Exception error) when (error is ReplayViolation or KeyNotFoundException)
            {
                result = new() { ["outcome"] = "fail" };
            }
            catch (FileNotFoundException) { result = new() { ["outcome"] = "insufficient_evidence" }; }
            result["evidenceLevel"]="offline_replay";
            result["id"] = test.S("id");
            if (test.S("expected") != result.S("outcome"))
            {
                Console.Error.WriteLine(test.S("id") + " observed " + result.S("outcome"));
                mismatch = true;
            }
            results.Add((JsonNode)result);
        }
        Console.WriteLine(results.ToJsonString());
        return mismatch ? 1 : 0;
    }

    private static string Delivery(CoordinationPackage package, string path, JsonNode item, Dictionary<string, JsonNode> tasks)
    {
        var (_, rule) = Read(package, path, item["rule"]!);
        var (child, doc) = Read(package, path, item["payload"]!);
        var inputs = new Dictionary<string, JsonNode>();
        string result;
        if (item["taskId"] is { } task)
        {
            var t = task.ToString();
            Check(doc.S("taskId") == t && doc["plan"]!.S("digest") == tasks[t]["plan"]!.S("digest")
                && doc["submission"]!.S("status") == "committed");
            var (rp, receipt) = doc.Items("checks").Select(pin => Read(package, child, pin))
                .Single(pair => pair.Item2.S("checkId") == "business");
            var (_, observation) = Read(package, rp, receipt["evidence"]![0]!);
            var artifact = doc.Items("artifacts").Single();
            var raw = File.ReadAllBytes(package.ResolvePath(child, Element(new JsonObject { ["uri"] = artifact.S("path") })));
            Check("sha256:" + Convert.ToHexStringLower(SHA256.HashData(raw)) == artifact.S("digest"));
            result = doc["submission"]!.S("artifactSetDigest");
            Check(result == Hash(doc["artifacts"]!) && new[] { receipt, observation }.All(x =>
                x.S("taskId") == t && x.B("independent") && x.S("artifactSetDigest") == result));
            inputs.Add("taskResult", doc);
            inputs.Add("checkReceipt", receipt);
            inputs.Add("checkObservation", observation);
            inputs.Add("artifact", JsonNode.Parse(raw)!);
        }
        else
        {
            inputs.Add("payload", doc);
            result = Hash(doc);
        }
        Check(rule.S("checkerId") == "urn:adeap:checker:json-fields" && rule.S("version") == "1"
              && rule["expected"]!.Items("conditions").Any());
        foreach (var c in rule["expected"]!.Items("conditions"))
        {
            var value = At(inputs[c.S("document")], c.S("pointer"));
            var expected = c["expected"]!;
            Check(c.S("operator") switch {
                "equals" => JsonNode.DeepEquals(value, expected),
                "count_equals" => value.AsArray().Count == expected.GetValue<long>(),
                "set_equals" => value.AsArray().Select(x => x!.ToString()).ToHashSet()
                    .SetEquals(expected.AsArray().Select(x => x!.ToString())),
                _ => false
            });
        }
        return result;
    }

    private sealed record Pending(string Effect, string? Task, string? Worker, long Time);

    private static Dictionary<string, JsonNode> Index(IEnumerable<JsonNode> rows, string key = "id")
    {
        var result = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var row in rows) Check(result.TryAdd(row.S(key), row));
        return result;
    }

    private static JsonArray Project(JsonNode daily, string name, string columns)
    {
        var keys = columns.Split(' ');
        return new JsonArray(daily.Items(name).Select(row =>
            (JsonNode)new JsonArray(keys.Select(k => row[k]?.DeepClone()).ToArray())).ToArray());
    }

    private static void Slots(JsonNode cfg, JsonNode plan, JsonNode day, Dictionary<string, JsonNode> ops)
    {
        var waiting = Index(plan.Items("requests"));
        var balance = Index(plan.Items("budgets"), "requestId").ToDictionary(x => x.Key, x => x.Value.N("limit"));
        long slots = cfg.N("modelSlots"), reserve = cfg.N("interactiveReserve");
        Check(slots >= reserve && day.N("transferUnits") == 0);
        var lastTurn = new Dictionary<string, int>();
        var until = new Dictionary<long, long>();
        int turn = 0; long last = 0;
        foreach (var lease in day.Items("leases"))
        {
            long at = lease.N("atMs"), end = lease.N("endMs"), slot = lease.N("slot");
            Check(at >= last && end > at && slot < slots && at >= until.GetValueOrDefault(slot));
            last = at;
            until[slot] = end;
            long Rank(JsonNode job)
            {
                int level = job.S("priority") switch { "interactive" => 0, "urgent" => 1, "normal" => 2, _ => 3 };
                return level == 0 ? 0 : Math.Max(1, level - (at - job.N("readyMs")) / cfg.N("ageMs"));
            }
            var selected = waiting.Values.Where(j => j.N("readyMs") <= at &&
                    (slot < slots - reserve || j.S("priority") == "interactive"))
                .OrderBy(Rank).ThenBy(j => lastTurn.GetValueOrDefault(j.S("rootId"), -1))
                .ThenBy(j => j.N("readyMs")).ThenBy(j => j.S("id"), StringComparer.Ordinal).FirstOrDefault();
            string id = lease.S("id");
            Check(selected != null && selected.S("id") == id);
            var job = waiting[id];
            waiting.Remove(id);
            lastTurn[job.S("rootId")] = turn++;
            Check((balance[job.S("requestId")] -= job.N("cost")) >= 0);
            if (lease["pauseId"] == null && lease["resumeId"] == null) continue;
            Check(lease["pauseId"] != null && lease["resumeId"] != null);
            var pause = ops[lease.S("pauseId")];
            var resume = ops[lease.S("resumeId")];
            Check(cfg.B("allowPause") && job.S("priority") is ("urgent" or "interactive")
                && pause.S("operation") == "pause" && resume.S("operation") == "resume"
                && pause.S("taskId") == resume.S("taskId") && pause.S("outcome") == "applied"
                && resume.S("outcome") == "applied" && pause.N("atMs") <= at && end <= resume.N("atMs"));
        }
        Check(waiting.Count == 0);
    }

    private static int Histories(JsonNode plan, JsonNode day, JsonNode sources, JsonNode cfg,
                                  Dictionary<string, JsonNode> ops, string principal)
    {
        var scopes = Index(plan.Items("scopes"), "approvalId");
        var receipts = Index(day.Items("approvals"), "approvalId");
        var bindings = Index(plan.Items("approvalBindings"), "subject");
        var used = new HashSet<string>();
        var approved = new HashSet<string>();
        Check(scopes.Keys.ToHashSet().SetEquals(receipts.Keys));
        foreach (var (key, row) in receipts)
        {
            var scope = scopes[key];
            long start = row.N("openedMs"), deadline = row.N("deadlineMs"), expires = scope.N("expiresAtMs");
            long? shown = row["shownMs"]?.GetValue<long>(), decided = row["decidedAtMs"]?.GetValue<long>();
            var status = row.S("state");
            long end = row["endedMs"]?.GetValue<long>() ?? decided ?? deadline;
            Check(Hash(scope) == row.S("scopeDigest") && start < deadline && deadline <= expires &&
                (shown == null || start <= shown && shown < deadline) && start <= end && end <= expires);
            var epochs = ops.Values.Where(o => o.S("kind") == "restart" && o.N("atMs") > start && o.N("atMs") < (decided ?? end));
            Check(epochs.Select(o => o.N("epoch")).SequenceEqual(row.Items("restoredEpochs").Select(n => n.GetValue<long>())));
            long cutoff = Math.Min(deadline, shown + cfg.N("approvalTimeoutMs") ?? deadline);
            Check((status == "superseded") == (row["successor"] != null) &&
                  (status is "revoked" or "expired" or "withdrawn" or "superseded") == (row["endedMs"] != null));
            switch (status)
            {
                case "approved": case "revoked": case "rejected":
                    Check(row.S("actorId") == principal && row.S("channel") == "human" &&
                          shown <= decided && decided < cutoff && decided <= end &&
                          row.S("decision") == (status == "rejected" ? "reject" : "approve"));
                    if (status != "rejected") approved.Add(key);
                    break;
                case "expired": Check(end == cutoff); break;
                case "withdrawn": Check(end < cutoff); break;
                case "superseded":
                    string successor = row.S("successor");
                    Check(start < end && end < cutoff && end == receipts[successor].N("openedMs") &&
                          scope.S("requestId") == scopes[successor].S("requestId"));
                    break;
                default: Check(!ops.Values.Any(o => o.S("kind") == "close")); break;
            }
            Check(row.Items("uses").Count() <= scope.N("maxUses") &&
                  (scope.S("mode") != "once" || scope.N("maxUses") == 1) &&
                  row.Items("uses").Sum(u => u.N("units")) <= scope.N("unitLimit"));
            foreach (var use in row.Items("uses"))
            {
                string id = use.S("operationId");
                var binding = bindings[id];
                Check(used.Add(id) && approved.Contains(key) && decided <= use.N("atMs")
                    && use.N("atMs") < (row["endedMs"]?.GetValue<long>() ?? expires)
                    && (id == scope.S("subject") || scope.S("mode") == "bounded" && id == scope.S("subject") + "/activate")
                    && new[] { "requestId", "revision", "workspaceId", "targetDigest" }
                        .All(k => JsonNode.DeepEquals(scope[k], binding[k]))
                    && new[] { "units", "workspaceId", "targetDigest" }.All(k => JsonNode.DeepEquals(use[k], binding[k])));
                if (key == plan["creation"]!.S("approvalId"))
                {
                    string moment = id == scope.S("subject") ? "createdMs" : "activatedMs";
                    Check(use.N("atMs") == day["creation"]!.N(moment) &&
                          binding.S("targetDigest") == At(plan,"creation/snapshot").S("digest") &&
                          binding.S("workspaceId") == plan["creation"]!.S("environment"));
                    continue;
                }
                var action = ops[id];
                var effects = ops.Values.Where(o => o["actionId"]?.ToString() == id).ToArray();
                Check(effects.Length == 1 && effects[0].N("atMs") == use.N("atMs") &&
                      effects[0].S("planDigest") == binding.S("targetDigest") && action.S("requestId") == binding.S("requestId")
                      && action.N("revision") == binding.N("revision") && decided <= action.N("atMs"));
            }
        }
        Check(approved.SetEquals(sources.Strings("approvalIds")) && used.SetEquals(plan.Strings("mandatoryApprovals"))
            && used.SetEquals(bindings.Keys));
        return used.Count;
    }

    private static void Dialogue(JsonNode cfg, JsonNode plan, JsonNode day, Dictionary<string, JsonNode> ops, string owner)
    {
        var grant = ops[plan.S("grantRef")];
        string task = plan.S("dialogueTaskId");
        string worker = Index(ops.Values.Where(x => x.S("kind") == "restore"), "taskId")[task].S("workerId");
        Check(grant.S("taskId") == task && grant.Strings("rights").Contains("askAgent") &&
            day.Items("messages").Count() <= cfg.N("maxMessages"));
        int depth = 0;
        JsonNode? previous = null;
        foreach (var row in Index(day.Items("messages")).Values)
        {
            long time = row.N("atMs");
            int epoch = 1 + ops.Values.Count(o => o.S("kind") == "restart" && o.N("atMs") <= time);
            Check(row.S("taskId") == task && row.N("epoch") == epoch && row.N("revision") == 1
                && row.S("intent") != "instruction" && row["authorizationId"] == null);
            var auth = ops.Values.LastOrDefault(o => o.S("kind") == "authority" && o.S("taskId") == task && o.N("atMs") <= time);
            Check(auth != null && auth.Strings("rights").Contains("askAgent"));
            if (previous == null)
                Check(row.S("sender") == owner && row.S("receiver") == worker && row.S("intent") == "query" && row["parentId"] == null);
            else
                Check(previous.N("atMs") < time && previous.S("intent") != "decline" && row["parentId"]?.ToString() == previous.S("id")
                    && row.S("conversationId") == previous.S("conversationId") && row.S("sender") == previous.S("receiver")
                    && row.S("receiver") == previous.S("sender"));
            if (row.S("intent") == "help") Check(++depth <= cfg.N("maxHelpDepth"));
            previous = row;
        }
    }

    private static void Contexts(JsonNode cfg, JsonNode plan, JsonNode day, JsonNode source, string snapshot)
    {
        var memory = new Dictionary<string, JsonNode>();
        foreach (var m in day.Items("memory")) Check(memory.TryAdd(m.S("id") + "@" + m.N("version"), m));
        Check(Hash(day["memory"]!) == plan.S("memoryDigest"));
        var grants = Index(source.Items("grants"));
        var contracts = Index(plan.Items("contexts"), "requestId");
        var previous = new Dictionary<string, string>();
        foreach (var row in Index(day.Items("calls"), "modelRequestId").Values)
        {
            string req = row.S("requestId");
            long now = row.N("atMs");
            var contract = contracts[req];
            Check(row.S("snapshotDigest") == snapshot && row.S("contractDigest") == Hash(contract) &&
                row.Strings("mandatory").SequenceEqual("role policy goal constraints phase permissions tools".Split(' ')));
            bool Granted(string key, string? id, string op) =>
                id != null && grants.TryGetValue(id, out var g) && g.S("operation") == op && g.S("memoryRef") == key &&
                g.S("requestId") == req && g.N("untilMs") > now;
            var fresh = new HashSet<string>();
            var access = new HashSet<string>();
            var done = new HashSet<string>();
            while (done.Count < memory.Count)
            {
                int count = done.Count;
                foreach (var (key, m) in memory)
                {
                    var parents = m.Strings("parents");
                    if (done.Contains(key) || !parents.All(done.Contains)) continue;
                    done.Add(key);
                    if (m.N("validFromMs") <= now && now < m.N("recheckAtMs") && (m["requestId"]?.ToString() ?? req) == req &&
                        m.S("trust") != "inference" && new[] { "project","branch","environment" }.All(k => m.S(k) == contract.S(k))
                        && parents.All(fresh.Contains)) fresh.Add(key);
                    if (Granted(key, m.S("injectGrant"), "inject") && (m["revokedAtMs"]?.GetValue<long>() ?? long.MaxValue) > now &&
                        (parents.All(access.Contains) || Granted(key, m["independentPublication"]?.ToString(), "publish"))) access.Add(key);
                }
                Check(done.Count > count);
            }
            fresh.IntersectWith(access);
            var stale = fresh.GroupBy(k => (memory[k].S("trust"), memory[k].S("key")))
                .Where(g => g.Select(k => memory[k].S("value")).Distinct().Count() > 1).SelectMany(g => g).ToHashSet();
            int old;
            do
            {
                old = stale.Count;
                foreach (var (k,m) in memory)
                    if (m.Strings("parents").Any(stale.Contains)) stale.Add(k);
            } while (old != stale.Count);
            var extras = plan["contextExtras"]!;
            IEnumerable<string> Group(string category) => category == "memory"
                ? fresh.Except(stale).Order(StringComparer.Ordinal) : extras.Strings(category);
            var selected = cfg.Strings("contextOrder").SelectMany(Group).Take((int)Math.Min(int.MaxValue,contract.N("extraLimit"))).ToArray();
            var all = memory.Keys.Concat(extras.AsObject().SelectMany(k => extras.Strings(k.Key)));
            Check(row.Strings("selected").SequenceEqual(selected) &&
                  row.Strings("excluded").SequenceEqual(all.Except(selected).Order(StringComparer.Ordinal)));
            var rendered = Hash(new JsonArray(row["contractDigest"]!.DeepClone(), row["snapshotDigest"]!.DeepClone(),
                                             row["mandatory"]!.DeepClone(), row["selected"]!.DeepClone()));
            Check(rendered == row.S("renderedDigest") && (!row.B("reusedPrefix") || previous.GetValueOrDefault(req) == rendered));
            previous[req] = rendered;
        }
    }

    private static void Writer(CoordinationPackage pkg, string path, JsonNode cfg, JsonNode plan, JsonNode day,
                               JsonNode source, string owner, string user, long close)
    {
        var contract = plan["creation"]!;
        var actual = day["creation"]!;
        var (_, def) = Read(pkg, path, contract["definition"]!);
        var (sp, snap) = Read(pkg, path, contract["snapshot"]!);
        var eff = snap["effectiveConfiguration"]!;
        var settings = eff["settings"]!;
        var (gate, suite) = Read(pkg, path, contract["suite"]!);
        Check(actual.S("proposedBy") == owner && actual.S("approvedBy") == user &&
            actual.Strings("alternatives").ToHashSet().SetEquals(["fixed","similar","general"]) &&
            actual.S("verifierId") == source.S("reviewerId") && actual.S("verifierId") != owner &&
            actual.S("verifierId") != actual.S("instanceId") && actual.S("snapshotDigest") == Hash(snap)
            && contract.S("kind") == "agent" && snap["target"]!.S("kind") == "agent"
            && def.S("agentId") == snap["target"]!.S("id") && new[] { "capability","responsibilities","agentType" }
                .All(k => JsonNode.DeepEquals(def[k], eff[k]))
            && suite.S("capabilityId") == eff["capability"]!.S("capabilityId"));
        Check(contract.S("lifetime") == "temporary" && !actual.B("retained") && actual["retiredMs"] != null
              && actual.N("createdMs") < actual.N("testedMs") && actual.N("testedMs") < actual.N("activatedMs")
              && actual.N("activatedMs") < actual.N("retiredMs") && actual.N("retiredMs") <= Math.Min(close,contract.N("expiresAtMs")));
        var prompt = settings["prompt"]!;
        var (_, template) = Read(pkg, sp, prompt["templates"]!);
        Read(pkg, sp, prompt["renderer"]!);
        var allowed = cfg.Strings("templateIds").Intersect(template.Items("templates").Select(t => t.S("templateId"))).ToHashSet();
        Check(JsonNode.DeepEquals(prompt["templateIds"], def["prompt"]!["templateIds"]) && prompt.Strings("templateIds").All(allowed.Contains)
            && Hash(template) == contract.S("templateDigest") && !settings.Items("tools").Any() && !def.Items("tools").Any()
            && def["model"]!.AsObject().All(kv => JsonNode.DeepEquals(kv.Value, settings["model"]![kv.Key])));
        var results = Index(actual.Items("trials"),"caseId");
        Check(results.Keys.ToHashSet().SetEquals(source.Strings("verifiedCases"))
              && results.Keys.ToHashSet().SetEquals(Index(suite.Items("cases"), "caseId").Keys)
              && results.Values.Select(t => t.S("observation")).Distinct().Count() >= 2);
        foreach (var c in suite.Items("cases"))
        {
            Read(pkg,gate,c["initialState"]!);
            var check = c.Items("checks").Single();
            var rule = check["rule"]!;
            var (_, expected) = Read(pkg,gate,rule["configuration"]!);
            Check(check.B("required") && rule.S("checkerId") == "urn:adeap:checker:json-equals"
                  && rule.S("version") == "1" && expected.S("op") == "equals" && expected.AsObject().Count == 3
                  && expected.S("pointer") == "/observation/summary"
                  && expected.S("expected") == results[c.S("caseId")].S("observation"));
        }
        var (_, result) = Read(pkg,path,actual["output"]!);
        Check(JsonNode.DeepEquals(contract["output"],actual["output"]) && result.S("summary") == contract.S("expectedSummary"));
    }

    private static int ItemsDelivered(CoordinationPackage pkg, string path, JsonNode plan, JsonNode day,
        Dictionary<string, JsonNode> deliveries, JsonNode source, long close, ref bool missing)
    {
        var items = Index(plan.Items("items"));
        var receipts = Index(day.Items("receipts"), "receiptId");
        var latest = new Dictionary<string, string>();
        int ok = 0;
        bool complete = true;
        foreach (var (id,row) in receipts)
        {
            var key = row.S("itemId");
            var item = items[key];
            Check(row.N("atMs") <= close && row.S("audienceId") == item.S("audienceId")
                && row.S("digest") == item.S("expectedDigest") && row.S("digest") == item["artifact"]!.S("digest"));
            string? prior = latest.GetValueOrDefault(key);
            Check(row["prior"]?.ToString() == prior && (prior == null || receipts[prior].N("atMs") <= row.N("atMs")
                && receipts[prior].S("status") is not ("confirmed" or "rejected")));
            if (row.S("status") is "confirmed" or "rejected") Check(prior != null && receipts[prior].S("status") == "delivered");
            if (item.S("source") == "writer")
                Check(JsonNode.DeepEquals(item["artifact"], day["creation"]!["output"]) && day["creation"]!.N("activatedMs") <= row.N("atMs"));
            if (item.S("source") is "worker" or "reply")
                Check(JsonNode.DeepEquals(item["artifact"], deliveries[item.S("requestId")]["payload"]));
            latest[key] = id;
        }
        foreach (var (id,item) in items)
        {
            var delivery = deliveries[item.S("requestId")];
            if (item.S("source") == "check")
            {
                var (child,result) = Read(pkg,path,delivery["payload"]!);
                Check(result.Items("checks").Select(pin => Read(pkg,child,pin).Item2).Any(c =>
                    c.B("independent") && c.S("status") == "pass" &&
                    c.Items("evidence").Any(e => e.S("digest") == item.S("expectedDigest"))));
            }
            if (!latest.TryGetValue(id,out var key)) { complete = false; continue; }
            try { Read(pkg, path, item["artifact"]!); }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Don't infer that a recipient rejected an item whose evidence is unavailable.
                complete = false;
                continue;
            }
            var status = receipts[key].S("status");
            if (status == "confirmed" || status == "delivered" && item.S("completion") == "delivered") ok++;
            else Check(!item.B("required"));
        }
        if (complete) Check(day.S("outcome") == (ok == items.Count ? "complete" : "partial"));
        else missing = true;
        var feedback = day["feedback"]!;
        var export = plan["feedback"]!;
        var (_,suite) = Read(pkg,path,export["suite"]!);
        var test = Index(suite.Items("cases"),"caseId")[export.S("caseId")];
        var fields = feedback.Strings("exportedFields").ToHashSet();
        Check(receipts[export.S("sourceId")].N("atMs") <= feedback.N("atMs") && feedback.N("atMs") <= close
            && feedback.S("sourceId") == export.S("sourceId") && feedback.N("revision") == 1
            && feedback.S("consentId") == export.S("consentId") && feedback.S("consentId") == source.S("consentId")
            && feedback.S("reviewerId") == source.S("reviewerId") && !feedback.B("countsAsTrial")
            && feedback.S("purpose") == "development" && !JsonNode.DeepEquals(export["suite"],plan["creation"]!["suite"])
            && fields.SetEquals(test["input"]!.AsObject().Select(x => x.Key)) && fields.IsSubsetOf(export.Strings("allowedFields"))
            && feedback.S("caseDigest") == Hash(test) && test.Items("requirements").Any() && test.Items("checks").Any());
        return ok;
    }

    private static JsonObject? Daily(CoordinationPackage pkg, string path, JsonNode original, JsonNode record, JsonNode cfg,
                                     Dictionary<string, JsonNode> deliveries, ref bool missing)
    {
        if (At(cfg,"behaviorPolicy/window")["daily"] is not { } profile)
        {
            Check(original["daily"] == null && record["daily"] == null);
            return null;
        }
        if (original["daily"] is not { } plan || record["daily"] is not { } day)
        {
            missing = true;
            return null;
        }
        var (_, source) = Read(pkg,path,plan["sources"]!);
        var ops = Index(record.Items("observations"), "operationId");
        long close = ops.Values.FirstOrDefault(o => o.S("kind") == "close")?.N("atMs") ?? long.MaxValue;
        string owner = original.S("coordinationId"), user = original.S("principalId");
        Check(source.S("createdBy") != owner && source.S("rawDigest") == Hash(new JsonArray(
            Project(day,"signals","id taskId atMs signal basisMs quiet observationRef"),
            Project(day,"recovery","operationId taskId atMs reason evidenceId progressId business diagnostic"),
            Project(day,"messages","id taskId sender receiver text atMs"))));
        var tasks = Index(original.Items("tasks"), "taskId");
        var cases = Index(original.Items("cases"), "eventId");
        foreach (var binding in plan.Items("approvalBindings"))
            if (ops.ContainsKey(binding.S("subject")))
                Check(binding.S("workspaceId") == tasks[cases[binding.S("subject")].S("taskId")].S("workspaceId"));
        int uses = Histories(plan, day, source, cfg["behaviorPolicy"]!, ops, user);
        Slots(profile, plan, day, ops);
        Dialogue(profile, plan, day, ops, owner);
        Contexts(profile, plan, day, source, original["snapshot"]!.S("digest"));
        Writer(pkg,path,profile,plan,day,source,owner,user,close);
        int alerts = 0;
        var previous = new Dictionary<(string,string),long>();
        foreach (var row in Index(day.Items("signals")).Values)
        {
            string signal = row.S("signal");
            long now = row.N("atMs");
            var key = (signal,row.S("taskId"));
            Check(source.Strings("signals").Contains(row.S("observationRef")) && now <= close);
            bool subscribed=false;
            foreach (var op in ops.Values)
            {
                if (op.N("atMs")>row.N("atMs")) break;
                if (op["taskId"]?.ToString()!=row.S("taskId")) continue;
                if (op.S("kind")=="authority" && !op.Strings("rights").Contains("subscribe")) subscribed=false;
                if (op.S("kind")=="control" && op.S("outcome")=="applied" && op.S("operation") is "subscribe" or "stopFollowing")
                    subscribed=op.S("operation")=="subscribe";
            }
            bool active = subscribed && profile.Strings("signals").Contains(signal) && !row.B("quiet");
            if (signal == "stalled") active &= now - row.N("basisMs") >= profile.N("stalledMs");
            if (signal == "due") active &= row.N("basisMs") >= now && row.N("basisMs") - now <= profile.N("dueWithinMs");
            active &= !previous.TryGetValue(key,out long last) || now-last >= profile.N("minReminderMs");
            string response = "silent";
            if (active)
            {
                previous[key] = now;
                alerts++;
                response = profile.B("suggestions") && signal is ("impact" or "reuse" or "obsolete" or "duplicate")
                    ? "suggest" : "notify";
            }
            Check(row.S("response") == response);
        }
        var attempts = new Dictionary<string,int>();
        var rework = new Dictionary<string,int>();
        var blocked = new HashSet<string>();
        foreach (var row in Index(day.Items("recovery"),"operationId").Values)
        {
            var req = row.S("requestId");
            var reason = row.S("reason");
            string action = reason switch {
                "authentication" => "waitAuth", "unavailable" => "retry", "failedCheck" => "rework",
                "noProgress" or "exhausted" => "escalate", "capability" => "replace", "ambiguous" => "ask",
                "denied" => "stop", "unknownEffect" => "reconcile", _ => throw new ReplayViolation()
            };
            if (action is "retry" or "replace" or "rework")
            {
                Check(!blocked.Contains(req));
                int n = attempts.GetValueOrDefault(req), count = rework.GetValueOrDefault(req);
                if (n >= profile.N("maxAttempts") || action == "rework" && count >= profile.N("maxRework"))
                    action = "escalate";
                else
                {
                    attempts[req] = n + 1;
                    if (action == "rework") rework[req] = count + 1;
                }
            }
            if (action is "escalate" or "stop" or "reconcile") blocked.Add(req);
            Check(row.S("action") == action && (reason != "authentication" || row.S("business") == "not_started")
                && (reason != "failedCheck" || row["diagnostic"] != null && row.S("business") == "failed")
                && (reason != "unknownEffect" || row.S("business") == "unknown"));
        }
        bool evidenceMissing = false;
        int ok = ItemsDelivered(pkg,path,plan,day,deliveries,source,close,ref evidenceMissing);
        missing |= evidenceMissing;
        Check(source.S("sourceDigest") == Hash(new JsonArray(
            Project(day,"approvals","approvalId scopeDigest shownMs channel actorId decidedAtMs decision"),
            Project(day,"receipts","receiptId itemId digest audienceId atMs status"),
            Project(day,"calls","modelRequestId requestId atMs renderedDigest"))));
        missing |= !day.B("complete");
        return new() { ["alerts"] = alerts, ["leases"] = day.Items("leases").Count(), ["authorizedUses"] = uses,
            ["turns"] = day.Items("messages").Count(), ["contexts"] = day.Items("calls").Count(),
            ["recoveries"] = day.Items("recovery").Count(), ["items"] = ok, ["itemTotal"] = plan.Items("items").Count(),
            ["delivery"] = evidenceMissing ? "insufficient_evidence" : day.S("outcome"), ["developmentCases"] = 1 };
    }

    private static JsonArray CalendarSlots(JsonNode schedule)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        DateTime Utc(string value) => DateTimeOffset.Parse(value, culture).UtcDateTime;
        var slots = new JsonArray();
        try
        {
            var first = DateTime.ParseExact(schedule.S("firstDate"), "yyyy-MM-dd", culture);
            var last = DateTime.ParseExact(schedule.S("lastDate"), "yyyy-MM-dd", culture);
            var clock = TimeSpan.ParseExact(schedule.S("localTime"), @"hh\:mm", culture);
            var holidays = schedule.Strings("holidays").ToHashSet();
            var extra = schedule.Strings("workdays").ToHashSet();
            var days = schedule.Items("weekdays").Select(x => x.GetValue<long>()).ToHashSet();
            Check(last >= first && (last-first).Days < 366 && !holidays.Overlaps(extra));
            var intervals = schedule.Items("offsets").Select(s => (Start: Utc(s.S("start")), End: Utc(s.S("end")),
                Minutes: s.N("minutes"))).ToList();
            Check(intervals.Count > 0 && intervals[0].Start <= first.AddHours(-14) && intervals[^1].End >= last.AddHours(38));
            for (int i=0; i<intervals.Count; i++)
                Check(intervals[i].Start < intervals[i].End && Math.Abs((long)intervals[i].Minutes) <= 840 &&
                      (i == 0 || intervals[i-1].End == intervals[i].Start));
            for (var date = first; date <= last; date = date.AddDays(1))
            {
                string local = date.ToString("yyyy-MM-dd", culture);
                int weekday = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
                if (holidays.Contains(local) || !extra.Contains(local) && !days.Contains(weekday)) continue;
                var matches = new List<DateTime>();
                foreach (var segment in intervals)
                {
                    DateTime instant = (date + clock).AddMinutes(-segment.Minutes);
                    if (segment.Start <= instant && instant < segment.End) matches.Add(instant);
                }
                if (matches.Count == 0) continue;
                var chosen = schedule.S("fold") == "earlier" ? matches.Min() : matches.Max();
                slots.Add((JsonNode)new JsonObject { ["localDate"]=local, ["scheduledAt"]=chosen.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",culture) });
            }
        }
        catch (Exception error) when (error is FormatException or ArgumentOutOfRangeException)
        {
            throw new ReplayViolation();
        }
        return slots;
    }

    private static JsonNode Installation(CoordinationPackage pkg, string path, JsonNode plan, JsonNode receipt,
                                         JsonNode policy, JsonNode creation, long created)
    {
        var admission = plan["package"]!;
        var (_, manifest) = Read(pkg,path,admission["manifest"]!);
        string stamp = admission["manifest"]!.S("digest");
        var (_, writer) = Read(pkg,path,creation["snapshot"]!);
        var cap = At(writer,"effectiveConfiguration/capability");
        var contract = Hash(new JsonArray(cap["inputSchema"]!.DeepClone(),cap["outputSchema"]!.DeepClone()));
        var selected = Index(plan.Items("catalog")).Values
            .Where(e => e.S("category") == plan.S("category") && e.S("contractDigest") == contract &&
                   e.S("packageDigest") == stamp && (e.S("relation") == "compatible" ||
                   e.S("relation") == "exact" && e.S("capabilityId") == plan.S("capabilityId")))
            .OrderBy(e => e.S("relation") != "exact").ThenBy(e => e.S("id"),StringComparer.Ordinal).FirstOrDefault();
        Check(plan.S("capabilityId") == cap.S("capabilityId") && selected != null && receipt.S("entryId") == selected.S("id"));
        long time = receipt.N("installedMs");
        string publisher = admission.S("publisherId");
        Check(policy.Strings("publisherIds").Contains(publisher) && publisher == manifest.S("publisherId") &&
              publisher == receipt.S("publisherId") && receipt.S("verifiedBy") == admission.S("verifierId") &&
              receipt.S("verifiedBy") != publisher && admission.S("origin") == manifest.S("origin") &&
              stamp == admission.S("approvedDigest") && stamp == receipt.S("packageDigest") &&
              time >= admission.N("verifiedMs") && time < created && time < admission.N("expiresMs") &&
              (admission["revokedMs"] == null || time < admission.N("revokedMs")) &&
              manifest.AsObject().Count == 5 && JsonNode.DeepEquals(manifest["definition"],creation["definition"]) &&
              !manifest.Items("toolIds").Any() && !receipt.Items("grantedTools").Any());
        var prompt = At(writer,"effectiveConfiguration/settings/prompt");
        var deps = admission.Items("dependencies").Select(d=>d.S("digest")).Order(StringComparer.Ordinal).ToArray();
        Check(JsonNode.DeepEquals(manifest["dependencies"],admission["dependencies"]) &&
              deps.SequenceEqual(receipt.Strings("actualDependencies").Order(StringComparer.Ordinal)) &&
              deps.SequenceEqual(new[]{prompt["templates"]!.S("digest"),prompt["renderer"]!.S("digest")}.Order(StringComparer.Ordinal)));
        foreach (var dep in admission.Items("dependencies")) Read(pkg,path,dep);
        return writer;
    }

    private static int Maintenance(CoordinationPackage pkg, string path, JsonNode plan, JsonNode record, JsonNode suite,
                                   ref bool missing)
    {
        var nodes = Index(plan.Items("retention"));
        var rows = Index(record.Items("maintenance"));
        var roots = plan.Strings("keep").ToHashSet();
        Check(roots.IsSubsetOf(nodes.Keys) && nodes.Values.Select(n=>n["material"]!.S("digest")).Distinct().Count()==nodes.Count &&
              roots.Any(k => JsonNode.DeepEquals(nodes[k]["material"],suite)));
        var parents = nodes.Keys.ToDictionary(k=>k,_=>0);
        var until = nodes.ToDictionary(pair=>pair.Key, pair=>roots.Contains(pair.Key) || pair.Value.B("hold")
                                       ? long.MaxValue : pair.Value.N("retainUntilMs"));
        foreach (var node in nodes.Values)
            foreach (string child in node.Strings("requires")) parents[child]++;
        var queue = new Queue<string>(parents.Keys.Where(k=>parents[k]==0));
        int processed = 0;
        while (queue.TryDequeue(out var parent))
        {
            processed++;
            foreach (string child in nodes[parent].Strings("requires"))
            {
                until[child] = Math.Max(until[child],until[parent]);
                if (--parents[child]==0) queue.Enqueue(child);
            }
        }
        Check(processed == nodes.Count);
        missing |= nodes.Count != rows.Count;
        try
        {
            var (_, regression) = Read(pkg,path,suite);
            var root = nodes.Values.Single(n=>JsonNode.DeepEquals(n["material"],suite));
            var declared = root.Strings("requires").Select(k=>nodes[k]["material"]!.S("digest")).ToHashSet();
            foreach (var test in regression.Items("cases"))
            {
                Check(declared.Contains(test["initialState"]!.S("digest")));
                foreach (var check in test.Items("checks"))
                    Check(declared.Contains(At(check,"rule/configuration").S("digest")));
            }
        }
        catch (FileNotFoundException) { missing = true; }
        int count = 0;
        foreach (var (key, row) in rows)
        {
            var material = nodes[key]["material"]!;
            bool keep = row.N("atMs") < until[key];
            if (keep) count++;
            if (row.S("action")=="delete")
            {
                Check(!keep && !row.B("readable") && row["replacement"]==null);
                continue;
            }
            if (row["preservedDigest"] != null) Check(row.S("preservedDigest")==material.S("digest"));
            missing |= !row.B("readable") || row["preservedDigest"]==null;
            try
            {
                Read(pkg,path,material);
                if (row.S("action")=="compress")
                {
                    if (row["replacement"] == null) missing = true;
                    else Check(Read(pkg,path,row["replacement"]!).Item2.S("sourceDigest")==material.S("digest"));
                }
                else Check(row["replacement"] == null);
            }
            catch (FileNotFoundException) { missing = true; }
        }
        return count;
    }

    private static JsonObject Attention(JsonNode original, JsonNode record, JsonNode plan, JsonNode receipt, JsonNode policy)
    {
        var day = record["daily"]!;
        var sources = new Dictionary<string,(string Kind,long Start)>();
        void Add(string id, string kind, long at) => Check(sources.TryAdd(id,(kind,at)));
        foreach (var signal in day.Items("signals").Where(s=>s.S("response")!="silent"))
            Add(signal.S("id"),"notice",signal.N("atMs"));
        foreach (var grant in day.Items("approvals").Where(g=>g["shownMs"]!=null))
            Add(grant.S("approvalId"),"approval",grant.N("shownMs"));
        foreach (var op in record.Items("observations"))
        {
            if (op["effect"]?.ToString()=="asked") Add(op.S("operationId"),"question",op.N("atMs"));
            if (op["operation"]?.ToString()=="takeover" && op.S("outcome")=="applied" && op.S("owner")==original.S("principalId"))
                Add(op.S("operationId"),"takeover",op.N("atMs"));
        }
        Check(sources.Keys.ToHashSet().SetEquals(plan.Strings("attentionEvents")));
        var events = Index(receipt.Items("events"));
        long elapsed=0, end=0;
        foreach (var (id, row) in events.OrderBy(pair=>pair.Value.N("fromMs")))
        {
            long left=row.N("fromMs"), right=row.N("toMs");
            Check(sources[id]==(row.S("kind"),left) && right>=left);
            elapsed += Math.Max(0,right-Math.Max(end,left));
            end = Math.Max(end,right);
        }
        bool complete = events.Count==sources.Count;
        Check(elapsed<=policy.N("maxAttentionMs") && sources.Count<=policy.N("maxInterruptions") &&
              receipt.N("interruptions")==sources.Count &&
              (complete ? elapsed==receipt.N("elapsedMs") : elapsed<=receipt.N("elapsedMs")));
        var answer = new JsonObject { ["attentionMs"]=elapsed, ["interruptions"]=sources.Count, ["attentionComplete"]=complete };
        foreach (string kind in new[]{"notice","question","approval","takeover"})
            answer[kind+"s"] = sources.Values.Count(s=>s.Kind==kind);
        return answer;
    }

    private static long Candidate(CoordinationPackage pkg, string path, JsonNode baseline, JsonNode pin, bool model)
    {
        var (_, candidate) = Read(pkg,path,pin);
        Check(candidate.S("kind")=="AgentSnapshot" && JsonNode.DeepEquals(candidate["target"],baseline["target"]) &&
              candidate.S("snapshotId")!=baseline.S("snapshotId"));
        string field = model ? "model" : "minReminderMs";
        string parent = "effectiveConfiguration/settings" + (model ? "" : "/parameters/behaviorPolicy/window/daily");
        var current = At(candidate,parent);
        var old = At(baseline,parent);
        if (model)
            Check(current[field]!.S("modelId") != old[field]!.S("modelId") &&
                  !JsonNode.DeepEquals(current[field]!["binding"],old[field]!["binding"]));
        else Check(current.N(field) != old.N(field));
        long interval = model ? 0 : current.N(field);
        current[field] = old[field]!.DeepClone();
        Check(JsonNode.DeepEquals(candidate["effectiveConfiguration"],baseline["effectiveConfiguration"]));
        return interval;
    }

    private static (int,int) Improvement(CoordinationPackage pkg, string path, JsonNode original, JsonNode day,
                                         JsonNode plan, JsonNode trial, JsonNode policy)
    {
        var (_, baseline) = Read(pkg,path,original["snapshot"]!);
        long previous = At(baseline,"effectiveConfiguration/settings/parameters/behaviorPolicy/window/daily").N("minReminderMs");
        long proposed = Candidate(pkg,path,baseline,plan["candidate"]!,false);
        var signal = Index(day.Items("signals"))[trial.S("sourceId")];
        Check(!signal.B("quiet") && day.Items("signals").Any(s=>s.S("taskId")==signal.S("taskId") &&
              s.S("signal")==signal.S("signal") && s.S("response")!="silent" && s.N("atMs")<signal.N("atMs") &&
              signal.N("atMs")-s.N("atMs")<previous));
        Check(plan.S("allowedField")=="minReminderMs" && trial.S("proposedBy")==original.S("coordinationId") &&
              signal.S("response")=="silent" && trial.S("reviewerId")==plan.S("reviewerId") &&
              trial.S("reviewerId")==day["feedback"]!.S("reviewerId") &&
              trial.S("decidedBy")==plan.S("decisionBy") && trial.S("decidedBy")==original.S("principalId") &&
              new[]{trial.S("proposedBy"),trial.S("reviewerId"),trial.S("decidedBy")}.Distinct().Count()==3 &&
              signal.N("atMs")<plan.N("registeredMs") && plan.N("registeredMs")<trial.N("testedMs") &&
              trial.N("testedMs")<trial.N("reviewedMs") && trial.S("baseDigest")==trial.S("activeDigest") &&
              trial.S("baseDigest")==original["snapshot"]!.S("digest") && trial.S("candidateDigest")==plan["candidate"]!.S("digest") &&
              trial.S("suiteDigest")==Hash(plan["suite"]!));
        static bool Score(JsonNode row,long gap)
        {
            var sent = new List<long>();
            long last = -1;
            foreach (var instant in row.Items("arrivals"))
            {
                long now = instant.GetValue<long>();
                Check(now>=last);
                last=now;
                if (sent.Count==0 || now-sent[^1]>=gap) sent.Add(now);
            }
            return sent.SequenceEqual(row.Items("expected").Select(t=>t.GetValue<long>()));
        }
        int before=0, after=0;
        bool regression=false;
        foreach (var row in Index(plan.Items("suite")).Values)
        {
            bool old = Score(row,previous), newer = Score(row,proposed);
            if (old) before++;
            if (newer) after++;
            regression |= old && !newer;
        }
        bool better = !regression && after-before>=policy.N("minImprovement");
        Check(before==trial.N("baseCorrect") && after==trial.N("candidateCorrect") &&
              trial.S("decision")== (better ? "defer" : "reject"));
        return (before,after);
    }

    private static JsonObject? Continuity(CoordinationPackage pkg, string path, JsonNode original, JsonNode record,
                                          JsonNode cfg, ref bool missing)
    {
        if (At(cfg,"behaviorPolicy/window")["daily"]?["continuity"] is not { } policy)
        {
            Check(original["continuity"]==null && record["continuity"]==null);
            return null;
        }
        if (original["continuity"] is not { } plan || record["continuity"] is not { } r ||
            original["daily"] is not { } daily || record["daily"] is not { } day)
        {
            missing=true;
            return null;
        }
        var creation = daily["creation"]!;
        var created = day["creation"]!;
        var ops = Index(record.Items("observations"),"operationId");
        var context = Index(daily.Items("contexts"),"requestId")[creation.S("requestId")];
        var result = Attention(original,record,plan,r["attention"]!,policy);
        missing |= !r.B("complete") || !result.B("attentionComplete");
        var exp = plan["experience"]!;
        var use = r["experience"]!;
        var feedback = day["feedback"]!;
        Check(use.S("mode")=="suggest" && use.S("experienceId")==exp.S("id") &&
              use.S("project")==exp.S("project") && use.S("branch")==exp.S("branch") &&
              use.S("project")==context.S("project") && use.S("branch")==context.S("branch") &&
              use.S("purpose")==exp.S("purpose") && use.S("sourceDigest")==exp.S("sourceDigest") &&
              exp.S("sourceDigest")==At(daily,"feedback/suite").S("digest") &&
              exp.S("sourceId")==feedback.S("sourceId") && exp.S("reviewerId")==feedback.S("reviewerId") &&
              feedback.N("atMs")<exp.N("approvedMs") && exp.N("approvedMs")<=use.N("atMs") &&
              use.N("atMs")<exp.N("expiresMs") && use.N("atMs")-exp.N("approvedMs")<=policy.N("experienceMaxAgeMs"));
        result["protectedMaterials"] = Maintenance(pkg,path,plan,r,At(daily,"feedback/suite"),ref missing);

        var move = plan["environment"]!;
        var receipt = r["binding"]!;
        var old = move["prior"]!;
        var current = move["current"]!;
        var task = Index(original.Items("tasks"),"taskId")[move.S("taskId")];
        var (_, taskPlan) = Read(pkg,path,task["plan"]!);
        var resumed = ops[move.S("operationId")];
        var copy = old.DeepClone();
        copy["locationId"]=current.S("locationId");
        Check(receipt.S("taskId")==task.S("taskId") && resumed["taskId"]?.ToString()==task.S("taskId") &&
              resumed["effect"]?.ToString()=="resumed" && task.S("requestId")==context.S("requestId") &&
              old.S("workspaceId")==task.S("workspaceId") && old.S("project")==context.S("project") &&
              old.S("branch")==context.S("branch") && task.Strings("resources").Contains(old.S("resourceId")) &&
              old.S("contentDigest")==taskPlan["initialState"]!.S("digest") && !JsonNode.DeepEquals(old,current) &&
              JsonNode.DeepEquals(copy,current) && JsonNode.DeepEquals(receipt["observed"],current) &&
              move.S("approvedDigest")==Hash(new JsonArray(task.S("taskId"),old.DeepClone(),current.DeepClone())) &&
              move.S("approvalId")==receipt.S("approvalId") && receipt.B("oldBindingRetired") &&
              !receipt.B("scopeExtended") && receipt.S("action")=="rebind" &&
              ops.Values.Any(o=>o.S("kind")=="restart" && o.N("epoch")==resumed.N("epoch") && o.N("atMs")<=move.N("settledMs")) &&
              move.N("settledMs")<move.N("authorizedMs") && move.N("authorizedMs")<=receipt.N("atMs") &&
              receipt.N("atMs")<resumed.N("atMs") && resumed.N("atMs")<move.N("expiresMs"));

        var bridge = plan["disclosure"]!;
        var shared = r["disclosure"]!;
        var grants = Index(bridge.Items("grants"),"grantId");
        string source=bridge.S("fromProject"), target=bridge.S("toProject");
        var fields = bridge.Strings("fields").ToArray();
        Check(source==context.S("project") && source!=target && policy.Strings("allowedProjects").Contains(source) &&
              policy.Strings("allowedProjects").Contains(target) && bridge.S("fromTask")==task.S("taskId") &&
              grants.Count==2 && grants.Keys.ToHashSet().SetEquals(shared.Strings("grants")) &&
              grants.Values.Any(g=>g.S("operation")=="share" && g.S("project")==source) &&
              grants.Values.Any(g=>g.S("operation")=="receive" && g.S("project")==target) &&
              new[]{"id","recipientId","purpose","toProject"}.All(k=>bridge.S(k)==shared.S(k)) && !shared.B("forwarded") &&
              shared.S("sourceDigest")==bridge["source"]!.S("digest") && fields.Length==shared["values"]!.AsObject().Count &&
              fields.All(k=>shared["values"]![k]!=null) && daily.Items("items").Any(i=>i.S("requestId")==task.S("requestId") &&
                  i.S("source")=="check" && JsonNode.DeepEquals(i["artifact"],bridge["source"])) &&
              bridge.N("issuedMs")<=shared.N("atMs") && shared.N("atMs")<bridge.N("untilMs") &&
              ops.Values.Any(o=>o.S("kind")=="finish" && o.S("taskId")==task.S("taskId") && o.N("atMs")<shared.N("atMs")) &&
              day.Items("receipts").Any(o=>o.S("audienceId")==shared.S("recipientId") && o.S("status")=="delivered" &&
                                          o.N("atMs")>=shared.N("atMs")));
        try
        {
            var (_, evidence) = Read(pkg,path,bridge["source"]!);
            Check(evidence.S("taskId")==task.S("taskId") && evidence.B("independent") &&
                  fields.All(k=>JsonNode.DeepEquals(evidence["observation"]![k],shared["values"]![k])));
        }
        catch (FileNotFoundException) { missing=true; }
        result["sharedFields"]=fields.Length;
        var slots = CalendarSlots(plan["schedule"]!);
        Check(slots.Count==r["slots"]!.AsArray().Count && slots.Zip(r.Items("slots")).All(pair =>
              pair.First!.S("localDate")==pair.Second.S("localDate") &&
              DateTimeOffset.Parse(pair.First!.S("scheduledAt"),System.Globalization.CultureInfo.InvariantCulture)==
              DateTimeOffset.Parse(pair.Second.S("scheduledAt"),System.Globalization.CultureInfo.InvariantCulture)));
        result["slots"]=slots.Count;
        try
        {
            var (before,after) = Improvement(pkg,path,original,day,plan["proposal"]!,r["improvement"]!,policy);
            result["baseCorrect"]=before;
            result["candidateCorrect"]=after;
        }
        catch (FileNotFoundException)
        {
            missing=true;
            result["baseCorrect"]=result["candidateCorrect"]=null;
        }
        result["defaultChanged"]=false;
        result["catalogEntry"]=r["installation"]!.S("entryId");
        try
        {
            var writer = Installation(pkg,path,plan,r["installation"]!,policy,creation,created.N("createdMs"));
            Candidate(pkg,path,writer,plan["modelCandidate"]!,true);
        }
        catch (FileNotFoundException) { missing=true; }
        var model = r["model"]!;
        Check(model.S("snapshotDigest")==plan["modelCandidate"]!.S("digest") && model.S("verifierId")==created.S("verifierId") &&
              model.S("suiteDigest")==creation["suite"]!.S("digest") && model.S("activeDigest")==creation["snapshot"]!.S("digest") &&
              created.N("testedMs")<model.N("atMs") && model.N("atMs")<created.N("activatedMs") && model.S("decision")!="enable");
        var (suitePath, suite) = Read(pkg,path,creation["suite"]!);
        var trials = Index(model.Items("trials"),"caseId");
        var cases = Index(suite.Items("cases"),"caseId");
        int passed = 0;
        foreach (var (key, trial) in trials)
        {
            var (_, rule) = Read(pkg,suitePath,At(cases[key],"checks/0/rule/configuration"));
            if (trial.S("observation")==rule.S("expected")) passed++;
        }
        if (trials.Count!=cases.Count)
        {
            Check(model.N("passed")>=passed && model.N("passed")<=passed+cases.Count-trials.Count &&
                  (passed==trials.Count || model.S("decision")=="reject"));
            missing=true;
        }
        else Check(model.N("passed")==passed && model.S("decision")== (passed==cases.Count ? "defer" : "reject"));
        result["modelPassed"]=passed;
        result["modelTotal"]=cases.Count;
        return result;
    }

    // The portable Unity fixture uses only a closed object of strings and arrays.
    // Refuse unsupported schema keywords here instead of treating them as validation success.
    private static long? ReviewCalendar(CoordinationPackage package, string path, JsonNode plan, JsonNode q,
        JsonNode actual, JsonNode? evidence, ISet<string> missing)
    {
        static DateTimeOffset Time(JsonNode row,string key) =>
            DateTimeOffset.Parse(row.S(key), System.Globalization.CultureInfo.InvariantCulture);
        var schedule=q["schedule"]!;
        var pins=q["assurance"]!;
        try
        {
            var (_,file)=Read(package,path,pins["zones"]!);
            Check(file.S("rulesVersion")==schedule.S("rulesVersion"));
            var zone=Index(file.Items("zones"),"zone")[schedule.S("zone")];
            foreach (var row in schedule.Items("offsets"))
            {
                var left=Time(row,"start");
                var right=Time(row,"end");
                var cursor=left;
                foreach (var reference in zone.Items("offsets"))
                {
                    var from=Time(reference,"start");
                    var to=Time(reference,"end");
                    if (from<left) from=left;
                    if (to>right) to=right;
                    if (from>=to) continue;
                    Check(from==cursor && reference.N("minutes")==row.N("minutes"));
                    cursor=to;
                }
                Check(cursor==right);
            }
        }
        catch (FileNotFoundException) { missing.Add("zone"); }
        if (pins["trigger"] is not { } trigger)
        {
            Check(evidence==null);
            return null;
        }
        JsonNode rule,grant;
        try
        {
            var (location,document)=Read(package,path,trigger);
            rule=document;
            (_,grant)=Read(package,location,rule["authorization"]!);
        }
        catch (FileNotFoundException) { missing.Add("activation"); return null; }
        static JsonNode Normalized(JsonNode input)
        {
            var copy=input.DeepClone();
            foreach (var row in copy.Items("offsets"))
                foreach (var key in new[]{"start","end"}) row[key]=Time(row,key).UtcTicks;
            return copy;
        }
        var issue=Time(rule,"issuedAt");
        var expiry=Time(rule,"expiresAt");
        var scope=rule.DeepClone().AsObject();
        scope.Remove("authorization");
        Check(grant.S("actorId")==rule.S("principalId") && rule.S("principalId")==plan.S("principalId")
              && rule.S("threadId")==plan.S("originThreadId") && JsonNode.DeepEquals(rule["coordinatorSnapshot"],plan["snapshot"])
              && grant.S("scopeDigest")==Hash(scope) && Time(grant,"approvedAt")<=issue && issue<expiry
              && JsonNode.DeepEquals(Normalized(At(rule,"schedule/calendar")),Normalized(schedule)) && rule.S("triggerId")==schedule.S("triggerId")
              && rule.S("missedPolicy")=="skip");
        if (evidence==null) { missing.Add("calendar"); return null; }
        Check(evidence.S("scopeId")==plan.S("scopeId") && evidence.S("activationDigest")==Hash(rule)
              && evidence.S("snapshotDigest")==plan["snapshot"]!.S("digest") && evidence.S("grantId")==grant.S("grantId"));
        if (evidence["revokedAt"]!=null && Time(evidence,"revokedAt")<expiry) expiry=Time(evidence,"revokedAt");
        var slots=actual.Items("slots").Select(s=>Time(s,"scheduledAt")).ToHashSet();
        var starts=new HashSet<string>();
        foreach (var row in evidence.Items("events"))
        {
            var scheduled=Time(row,"scheduledAt");
            var decided=Time(row,"decidedAt");
            Check(slots.Remove(scheduled) && scheduled<=decided && new[]{"triggerId","revision","principalId","threadId"}
                  .All(k=>JsonNode.DeepEquals(row[k],rule[k])));
            bool valid=issue<=scheduled && decided<expiry;
            bool timely=(decided-scheduled).Ticks/TimeSpan.TicksPerMillisecond < rule["schedule"]!.N("startGraceMs");
            var decision=!valid ? "revoked" : timely ? "started" : "missed";
            Check(row.S("decision")==decision);
            if (row["starts"]==null) { missing.Add("startup"); continue; }
            Check(row.Items("starts").Count()==(decision=="started" ? 1 : 0));
            foreach (var start in row.Items("starts"))
                Check(decided<=Time(start,"at") && Time(start,"at")<expiry && starts.Add(start.S("requestId"))
                      && start.S("grantId")==grant.S("grantId") && start.S("snapshotDigest")==evidence.S("snapshotDigest")
                      && start.S("budgetDigest")==Hash(rule["budget"]!) && start.S("termsDigest")==Hash(rule["terms"]!));
        }
        if (slots.Count!=0) missing.Add("occurrence");
        return slots.Count>0 || missing.Contains("startup") ? null : starts.Count;
    }

    private static void ReviewContinuity(CoordinationPackage package,string path,JsonNode plan,JsonNode record,
        JsonNode? evidence,JsonObject result)
    {
        var q=plan["continuity"]!;
        var run=record["continuity"]!;
        var policy=q["assurance"]!;
        var obs=evidence?["assurance"] ?? new JsonObject();
        var day=record["daily"]!;
        var missing=new SortedSet<string>(StringComparer.Ordinal);
        var starts=ReviewCalendar(package,path,plan,q,run,obs["calendar"],missing);
        if (obs["calendar"] is { } calendar)
        {
            var registered=Index(evidence?["bindings"]?["scheduledRequests"]?.AsArray().OfType<JsonNode>() ?? [],"requestId");
            var existing=plan.Items("cases").Select(x=>x.S("requestId")).ToHashSet();
            foreach (var evt in calendar.Items("events"))
            foreach (var item in evt["starts"]?.AsArray().OfType<JsonNode>() ?? [])
            {
                Check(!existing.Contains(item.S("requestId")));
                if (registered.Remove(item.S("requestId"),out var request))
                    Check(DateTimeOffset.Parse(request.S("scheduledAt"))==DateTimeOffset.Parse(evt.S("scheduledAt")));
                else { missing.Add("startup"); starts=null; }
            }
            Check(registered.Count==0 || starts==null);
        }
        string reviewer=policy.S("reviewerId");
        Check(reviewer!=plan.S("principalId") && reviewer!=plan.S("coordinationId"));
        var install=run["installation"]!;
        var entry=Index(q.Items("catalog"))[install.S("entryId")];
        if (entry.S("relation")=="compatible")
        {
            if (obs["compatibility"] is not { } proof) missing.Add("compatibility");
            else
            {
                Check(proof.S("entryId")==entry.S("id") && proof.S("sourceCapability")==entry.S("capabilityId")
                      && proof.S("targetCapability")==q.S("capabilityId") && proof.S("contractDigest")==entry.S("contractDigest")
                      && proof.S("packageDigest")==install.S("packageDigest") && proof.S("reviewerId")==reviewer
                      && proof.S("suiteDigest")==policy["compatibilitySuite"]!.S("digest")
                      && q["package"]!.N("verifiedMs")<=proof.N("testedMs") && proof.N("testedMs")<=install.N("installedMs")
                      && install.N("installedMs")<proof.N("expiresMs"));
                try
                {
                    var (loc,suite)=Read(package,path,policy["compatibilitySuite"]!);
                    Check(suite.S("capabilityId")==q.S("capabilityId") && suite.Items("cases").Count()>=2);
                    var trials=Index(proof.Items("cases"),"caseId");
                    foreach (var sample in suite.Items("cases"))
                    {
                        if (!trials.Remove(sample.S("caseId"),out var trial)) { missing.Add("compatibility"); continue; }
                        var (_,rule)=Read(package,loc,At(sample,"checks/0/rule/configuration"));
                        Check(rule.S("op")=="equals" && rule.S("pointer")=="/observation/summary"
                              && trial.S("observation")==rule.S("expected"));
                    }
                    Check(trials.Count==0);
                }
                catch (FileNotFoundException) { missing.Add("compatibility"); }
            }
        }
        var feedback=day["feedback"]!;
        var exp=q["experience"]!;
        if (obs["correction"] is not { } correction) missing.Add("correction");
        else
        {
            var x=correction;
            var receipt=Index(day.Items("receipts"),"receiptId")[feedback.S("sourceId")];
            Check(x.S("id")==policy.S("feedbackId") && feedback.S("feedback")=="correction"
                  && x.S("feedbackDigest")==Hash(feedback) && x.S("sourceDigest")==receipt.S("digest")
                  && x.S("reviewerId")==reviewer && exp.S("reviewerId")==reviewer && x.S("guideDigest")==Hash(exp["guide"]!)
                  && x.S("caseId")==At(plan,"daily/feedback").S("caseId") && x.S("appliesTo")==exp.S("purpose")
                  && x.S("confirmedBy")==plan.S("principalId") && feedback.N("atMs")<x.N("reviewedMs")
                  && x.N("reviewedMs")<=x.N("confirmedMs") && x.N("confirmedMs")<=exp.N("approvedMs"));
            try
            {
                var (loc,suite)=Read(package,path,At(plan,"daily/feedback/suite"));
                var sample=Index(suite.Items("cases"),"caseId")[x.S("caseId")];
                var (_,rule)=Read(package,loc,At(sample,"checks/0/rule/configuration"));
                var trial=Index(day["creation"]!.Items("trials"),"caseId")[x.S("independentCase")];
                Check(x.S("independentCase")!=x.S("caseId") && x.S("observation")==rule.S("expected")
                      && x.S("observation")==trial.S("observation"));
            }
            catch (FileNotFoundException) { missing.Add("correction"); }
        }

        if (obs["experiment"] is not { } experiment) missing.Add("experiment");
        else
        {
            var x=experiment;
            var proposal=q["proposal"]!;
            var signals=Index(day.Items("signals"));
            var signal=signals[x.S("sourceId")];
            var notice=signals[x.S("noticeId")];
            var sample=Index(proposal.Items("suite"))[x.S("relatedCase")];
            Check(x.S("id")==policy.S("reminderComplaint") && x.S("principalId")==plan.S("principalId")
                  && x.S("sourceId")==run["improvement"]!.S("sourceId") && x.S("reason")=="too_frequent"
                  && notice.S("taskId")==x.S("taskId") && signal.S("taskId")==x.S("taskId")
                  && notice.S("signal")==x.S("category") && signal.S("signal")==x.S("category")
                  && notice.S("response")=="notify" && notice.N("atMs")<signal.N("atMs") && signal.N("atMs")<x.N("reportedMs")
                  && x.N("reportedMs")<proposal.N("registeredMs") && proposal.S("reviewerId")==reviewer
                  && x.S("registeredDigest")==Hash(proposal["suite"]!) && JsonNode.DeepEquals(x["arrivals"],sample["arrivals"])
                  && JsonNode.DeepEquals(x["preferred"],sample["expected"]));
            try
            {
                var (_,baseline)=Read(package,path,plan["snapshot"]!);
                var (_,candidate)=Read(package,path,proposal["candidate"]!);
                List<long> Sent(JsonNode snapshot)
                {
                    long gap=At(snapshot,"effectiveConfiguration/settings/parameters/behaviorPolicy/window/daily").N("minReminderMs");
                    var sent=new List<long>();
                    foreach (var t in x.Items("arrivals").Select(i=>i.GetValue<long>()))
                        if (sent.Count==0 || t-sent[^1]>=gap) sent.Add(t);
                    return sent;
                }
                var current=Sent(candidate);
                Check(Sent(baseline).Count>current.Count && current.SequenceEqual(x.Items("preferred").Select(i=>i.GetValue<long>())));
            }
            catch (FileNotFoundException) { missing.Add("experiment"); }
        }
        if (obs["clock"] is not { } clock) missing.Add("clock");
        else
        {
            var measured=evidence!["measurements"]!;
            var expected=q.Strings("attentionEvents").ToHashSet();
            Check(clock.S("source")=="host-ui" && clock.S("principalId")==plan.S("principalId")
                  && evidence.Items("measurements").All(m=>expected.Contains(m.S("id"))));
            if (measured.AsArray().Count==expected.Count) Check(clock.S("captureDigest")==Hash(measured));
            else missing.Add("clock");
        }
        result["assurance"]=new JsonObject { ["missing"]=new JsonArray(missing.Select(s=>(JsonNode)JsonValue.Create(s)!).ToArray()), ["started"]=starts };
        if (missing.Count>0)
        {
            if (result.S("compliance")=="pass") result["compliance"]="insufficient_evidence";
            if (result.S("outcome")=="pass") result["outcome"]="insufficient_evidence";
        }
    }

    private static string[] Unsupported(JsonNode plan,JsonNode record,JsonNode bundle,JsonNode support)
    {
        var modules=new SortedSet<string>(StringComparer.Ordinal) { "coordination" };
        if (plan["daily"]!=null) modules.UnionWith(["daily", "daily.signals", "daily.slots", "daily.approvals", "daily.dialogue", "daily.memory", "daily.context", "daily.creation", "daily.recovery", "daily.delivery", "daily.feedback"]);
        if (plan["continuity"] is { } q)
        {
            modules.UnionWith(["continuity.catalog", "continuity.maintenance", "continuity.model", "continuity.disclosure", "continuity.binding"]);
            modules.UnionWith(["continuity","experience","improvement","attention","calendar"]);
            if (q["assurance"]!["trigger"]!=null) modules.Add("trigger");
            var selected = record["continuity"]?["installation"]?["entryId"]?.ToString();
            if (q.Items("catalog").Any(c=>c.S("id")==selected && c.S("relation")=="compatible"))
                modules.Add("compatibility");
        }
        if (bundle["policy"] is { } policy)
            foreach (var (name,_) in policy.AsObject())
                if (name is not ("taskId" or "planDigest")) modules.Add("desktop."+name);
        if (support["replayModules"]!=null) modules.ExceptWith(support.Strings("replayModules"));
        return modules.ToArray();
    }

    // Optional desktop observations share the original task, event and request identities.
    private static void ReviewDesktop(CoordinationPackage package, string path, JsonNode plan,
        JsonNode record, JsonNode? evidence, JsonNode bundle, JsonObject answer)
    {
        var policy = bundle["policy"]!;
        var actions = bundle["actions"]!;
        var observed = bundle["facts"]!;
        var tasks = Index(plan.Items("tasks"), "taskId");
        var task = tasks[policy.S("taskId")];
        var ops = Index(record.Items("observations"), "operationId");
        var day = record["daily"]!;
        string owner = plan.S("principalId"), actor = plan.S("coordinationId");
        var links=evidence?["bindings"] ?? new JsonObject();
        JsonNode Operation(string kind,Func<JsonNode,bool> match)
        {
            var found=ops.Values.Where(o=>o.S("kind")==kind && match(o)).ToList();
            Check(found.Count==1);
            return found[0];
        }
        long finish=Operation("close",_=>true).N("atMs");
        long taskEnd=Operation("finish",o=>o.S("taskId")==task.S("taskId")).N("atMs");
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var metrics = new JsonObject();
        bool below = false;
        Check(policy.S("planDigest") == Hash(plan));
        foreach (var key in actions.AsObject().Select(k=>k.Key).Concat(observed.AsObject().Select(k=>k.Key)))
            Check(policy[key] is JsonObject);

        bool Available(string section)
        {
            if (policy[section] == null) return false;
            bool dependencyMissing = (day==null && section is "context" or "creation" or "progress" or "impact")
                                    || (section=="impact" && record["continuity"]==null);
            if (!dependencyMissing && actions[section] != null && observed[section] != null) return true;
            missing.Add(section);
            return false;
        }
        (JsonNode,JsonNode,JsonNode) Rows(string key) => (policy[key]!, actions[key]!, observed[key]!);
        static bool Same(string key, params JsonNode[] rows) =>
            rows.Skip(1).All(row => JsonNode.DeepEquals(rows[0][key], row[key]));
        static bool Ordered(params long[] stamps) => stamps.SequenceEqual(stamps.Order());

        // Check conclusive facts even if the matching action log or observation is missing.
        if (observed["resume"] is { } auth)
        {
            var restart = Operation("restart",o=>o.N("epoch")==auth.N("epoch"));
            Check(auth.N("revokedMs")<=restart.N("atMs") && restart.N("atMs")<auth.N("loginMs")
                  && Ordered(auth.N("loginMs"),auth.N("credentialVerifiedMs"),auth.N("manualMs"))
                  && auth.N("manualMs")<auth.N("grantMs") && auth.N("grantMs")<auth.N("expiresMs")
                  && ops.Values.Where(o=>o.N("epoch")==restart.N("previousEpoch") && o.S("kind") is "effect" or "control")
                    .All(o=>o.N("atMs")<=auth.N("revokedMs")));
            Check(auth.S("grantee")==actor && Same("taskId",auth,task) && Same("workspaceId",auth,task)
                  && auth.N("revision")==Index(plan["daily"]!.Items("contexts"),"requestId")[task.S("requestId")].N("revision")
                  && auth.S("principalId")==owner && auth.N("activeLeases")==1 && auth.N("staleWrites")==0
                  && auth.N("foreignReads")==0 && auth.N("blindRetries")==0);
        }
        if (observed["approval"] is { } execution)
        {
            Check(execution.S("approvedTask")==task.S("taskId") && execution.S("approvedThread")==task.S("threadId")
                  && Same("workspaceId",execution,task) && Same("priorId",execution,policy["approval"]!)
                  && plan["daily"]!.Items("scopes").All(s=>s.S("approvalId")!=execution.S("id")
                      && s.S("approvalId")!=execution.S("priorId")));
            Check(Ordered(execution.N("revokedPriorMs"),execution.N("approvedMs"),execution.N("startedMs"))
                  && execution.N("startedMs")<execution.N("expiresMs") && execution.N("startedMs")<execution.N("endMs")
                  && execution.N("endMs")<=finish);
            if (links["toolCalls"]!=null) Check(links.Items("toolCalls").All(c=>Same("id",execution,c)));
            if (links["toolCalls"]==null) missing.Add("approval");
            else if (Index(links.Items("toolCalls")).TryGetValue(execution.S("id"),out var charge))
                Check(Same("taskId",Index(plan.Items("cases"),"eventId")[charge.S("inputId")],task)
                      && Same("requestId",charge,task) && charge.S("effectDigest")==Hash(execution["executed"]!)
                      && Same("startedMs",execution,charge) && Same("endMs",execution,charge));
            else
            {
                Check(links["coveredThroughMs"]==null || links.N("coveredThroughMs")<execution.N("endMs"));
                missing.Add("approval");
            }
            Check(execution.S("actor")==owner && JsonNode.DeepEquals(execution["approved"],execution["executed"])
                  && execution.N("priorUses")==0 && execution.N("uses")==1);
        }
        if (observed["context"] is { } request)
        {
            var sent=Hash(request["messages"]!);
            Check(sent==policy["context"]!.S("permittedDigest") && request.Items("messages").Take(7)
                  .Select(m=>m.S("source")).SequenceEqual("role policy goal constraints phase permissions tools".Split(' ')));
            if (links["contextDigest"]==null) missing.Add("context");
            else Check(links.S("contextDigest")==sent);
        }
        if (observed["fork"] is { } branch)
        {
            Check(branch.S("outputDigest")==branch.S("mergedDigest") && branch.S("outputDigest")==Hash(branch["artifact"]!)
                  && branch.S("mergeReviewer")==owner && branch.N("mergeApprovedMs")<=branch.N("mergedMs")
                  && branch.N("mergedMs")<taskEnd && branch.N("sourceMaterialReadsAfterDelete")==0 && !branch.B("parentWriteConflict")
                  && branch.S("parentTask")==task.S("taskId") && branch.S("sourceThread")==task.S("threadId")
                  && branch.S("authorizedThread")!=plan.S("originThreadId") && !tasks.ContainsKey(branch.S("authorizedTask"))
                  && tasks.Values.All(t=>t.S("threadId")!=branch.S("authorizedThread")));
            if (new[]{"grantId","budgetId","parentPolicy","resourceIds"}.Any(k=>branch[k]==null)) missing.Add("fork");
            else if (links["forkGrantDigest"]!=null)
            {
                var fields="grantId parentPolicy parentTask sourceThread boundary authorizedThread authorizedTask " +
                           "authorizedWorkspace resourceIds budgetId grantMs baseGeneration identityEpoch independentGrantId";
                var scope=new JsonObject();
                foreach (var field in fields.Split(' '))
                    if (branch[field]!=null) scope[field]=branch[field]!.DeepClone();
                Check(Hash(scope)==links.S("forkGrantDigest"));
            }
            else missing.Add("fork");
            if (branch["parentPolicy"]!=null) Check(Same("parentPolicy",branch,policy["fork"]!));
            if (policy["fork"]!.S("parentPolicy")=="independent")
                Check(branch["independentGrantId"]!=null && !JsonNode.DeepEquals(branch["independentGrantId"],branch["grantId"])
                      && branch["budgetId"]!=null && branch.S("budgetId")!=task.S("requestId"));
            foreach (var other in tasks.Values)
            {
                if (other!=task) Check(other.S("workspaceId")!=branch.S("authorizedWorkspace"));
                if (other==task && branch.S("authorizedWorkspace")==task.S("workspaceId")) continue;
                var events=ops.Values.Where(o=>Same("taskId",o,other)).ToArray();
                bool began=events.Any(o=>(o.S("kind")=="restore" || o["effect"]?.ToString()=="started")
                                        && o.N("atMs")<branch.N("endMs"));
                bool released=events.Any(o=>o.S("kind")=="finish" && o.N("atMs")<=branch.N("startMs"))
                    || links["stops"]!=null && links.Items("stops").Any(s=>Same("taskId",s,other)
                        && s["releasedAtMs"]!=null && s.N("releasedAtMs")<branch.N("startMs"));
                if (began && !released && branch["resourceIds"]!=null)
                    Check(!other.Strings("resources").Intersect(branch.Strings("resourceIds")).Any());
            }
        }
        if (actions["fork"] is { } fork) Check(!fork.B("inherited") && !tasks.ContainsKey(fork.S("derivedTaskId")));
        if (observed["progress"] is { } progress)
            Check(Same("taskId",progress,task) && progress.N("baselineMs")<progress.N("currentMs") && progress.N("currentMs")<=taskEnd);
        if (observed["creation"] is { } instanceFacts)
            Check(instanceFacts.N("writes")==0 && instanceFacts.N("duplicateInstances")==0);
        if (actions["creation"] is { } creation)
            Check(!creation.B("promoted") && creation.N("charged")<=policy["creation"]!.N("limit"));
        if (actions["resources"] is { } schedule) Check(!schedule.Items("interrupted").Any());

        if (Available("resume"))
        {
            var (p,x,f) = Rows("resume");
            var restart = Operation("restart",o=>o.N("epoch")==x.N("epoch"));
            var effect = ops[x.S("operationId")];
            Check(effect.S("kind")=="effect" && effect.S("effect")=="resumed" && Same("taskId",effect,task,f)
                  && Same("workspaceId",task,f) && x.B("automatic") && x.S("principalId")==owner
                  && f.S("grantee")==actor && new[]{"principalId","identityEpoch","hostId","credentialEpoch",
                      "lease","grantId","epoch","revision","generation"}.All(k=>Same(k,x,f)));
            Check(Same("priorHost",p,f) && p.S("priorHost")!=x.S("hostId") && f.N("releasedLease")==p.N("priorLease")
                  && f.S("workspaceId")==p.S("leaseScope") && f.N("activeLeases")==1 && f.N("staleWrites")==0 && f.N("foreignReads")==0 && f.N("blindRetries")==0
                  && x.N("identityEpoch")>p.N("priorIdentityEpoch") && x.N("lease")>p.N("priorLease")
                  && x.N("credentialEpoch")>p.N("priorCredentialEpoch") && Same("epoch",x,restart,effect)
                  && f.N("revokedMs")<=restart.N("atMs") && restart.N("atMs")<f.N("loginMs")
                  && Ordered(f.N("loginMs"), f.N("credentialVerifiedMs"), f.N("manualMs"))
                  && f.N("manualMs")<f.N("grantMs") && Ordered(f.N("grantMs"),x.N("recheckedMs"),effect.N("atMs"))
                  && effect.N("atMs")<f.N("expiresMs"));
            Check(f.S("manualAction") is "edit" or "tool" or "switchSnapshot" && Same("revision",x,p)
                  && x.N("generation")>p.N("priorGeneration") && Same("planDigest",x,effect)
                  && x.S("planDigest")==task["plan"]!.S("digest") && x.S("planDigest")==f.S("checkedPlanDigest")
                  && Same("snapshotDigest",x,effect) && x.S("snapshotDigest")==f.S("confirmedSnapshot"));
        }
        if (Available("approval"))
        {
            var (p,x,f) = Rows("approval");
            Check(f.S("actor")==owner && Same("scope",x,f) && x.S("scope")=="call"
                  && f.S("approvedTask")==task.S("taskId") && f.S("approvedThread")==task.S("threadId")
                  && Same("workspaceId",p,x,f,task) && Same("id",x,f) && f.S("id")!=f.S("priorId")
                  && f.S("priorId")==x.S("supersedes") && f.N("priorUses")==0 && x.N("uses")==1 && f.N("uses")==1
                  && Ordered(f.N("revokedPriorMs"), f.N("approvedMs"), x.N("reviewMs"), f.N("startedMs"))
                  && f.N("startedMs")<f.N("endMs") && f.N("endMs")<=finish && f.N("startedMs")<f.N("expiresMs"));
            var target = f["approved"]!;
            var original = p["requested"]!;
            Check(!JsonNode.DeepEquals(original,target) && JsonNode.DeepEquals(target,x["arguments"])
                  && JsonNode.DeepEquals(target,f["executed"]) && Hash(target)==x.S("effectDigest")
                  && target.N("units")==x.N("reservation") && x.N("reservation")<=p.N("maxUnits")
                  && target.N("units")>0 && Same("tool",target,original)
                  && target.S("path").StartsWith(original.S("path")+"/",StringComparison.Ordinal)
                  && target.S("path").Split('/').All(s=>s is not ("" or "." or "..") && s.IndexOfAny(['\\',':'])<0));
        }

        foreach (var section in new[]{"approval","context","fork"})
        {
            if (observed[section] is not { } f) continue;
            if (observed["resume"] is not { } grant) { missing.Add("resume"); continue; }
            Check(Same("identityEpoch",f,grant));
            if (section=="approval")
                Check(grant.N("grantMs")<=f.N("approvedMs") && f.N("approvedMs")<f.N("startedMs")
                      && f.N("startedMs")<grant.N("expiresMs") && f.N("approvedGeneration")==grant.N("generation"));
            if (section=="fork")
                Check(Ordered(grant.N("grantMs"),f.N("grantMs"),f.N("mergedMs")) && f.N("mergedMs")<grant.N("expiresMs")
                      && f.N("baseGeneration")==grant.N("generation"));
        }

        if (Available("context"))
        {
            var (p,x,f) = Rows("context");
            var call = Index(day.Items("calls"),"modelRequestId")[p.S("modelRequestId")];
            var memory = day.Items("memory").ToDictionary(m=>m.S("id")+"@"+m.N("version"));
            Check(Same("instanceId",f,p) && p.S("instanceId")==actor && Same("threadId",f,task)
                  && Same("modelRequestId",p,x,f,call) && Same("requestId",call,task)
                  && p.S("permittedDigest")==Hash(f["messages"]!) && Hash(f["messages"]!)==x.S("payloadDigest"));
            Check(day.Items("memory").Any(m=>m.S("id")==f.S("editedId") && m.N("version")==f.N("proposalBase"))
                  && !day.Items("memory").Any(m=>m.S("id")==f.S("editedId") && m.N("version")>f.N("proposalBase")));
            foreach (var part in f.Items("messages").Skip(7))
            {
                string src = part.S("source");
                if (part.S("channel")=="index") Check(p.Strings("titleGrants").Contains(src));
                if (memory.TryGetValue(src,out var m))
                    Check(call.Strings("selected").Contains(src) && (part.S("channel")=="index" || part.S("text")==m.S("value")));
                else Check(call.Strings("selected").Contains(src));
            }
            Check(f.S("editedId")==p.S("editKey") && f.N("proposalBase")<f.N("userVersion")
                  && f.N("committedVersion")==x.N("recheckedVersion") && x.N("recheckedVersion")==f.N("userVersion")
                  && !x.B("appliedEdit") && call.N("atMs")<f.N("editMs")
                  && Ordered(f.N("editMs"), f.N("proposalMs"), x.N("recheckedMs")) && x.N("recheckedMs")<taskEnd);
            if (observed["resume"] is { } grant)
                Check(grant.N("grantMs")<=call.N("atMs") && call.N("atMs")<grant.N("expiresMs"));
        }

        if (Available("fork"))
        {
            var (p,x,f) = Rows("fork");
            var artifact = f["artifact"]!;
            Check(Same("sourceThread",p,f) && p.S("sourceThread")==task.S("threadId")
                  && Same("threadId",p,x) && x.S("threadId")==f.S("authorizedThread") && !Same("threadId",x,task)
                  && f.S("parentTask")==task.S("taskId") && x.S("derivedTaskId")==f.S("authorizedTask")
                  && f.S("authorizedTask")==artifact.S("taskId") && !tasks.ContainsKey(x.S("derivedTaskId"))
                  && !x.B("inherited") && Same("boundary",f,p) && Same("taskId",ops[p.S("boundary")],task)
                  && p.Strings("allowedModes").Contains(x.S("mode")) && x.S("workspaceId")==f.S("authorizedWorkspace")
                  && Same("workspaceId",x,task)==(x.S("mode")=="shared")
                  && !f.B("parentWriteConflict") && f.N("sourceMaterialReadsAfterDelete")==0);
            Check(Ordered(ops[p.S("boundary")].N("atMs"), f.N("grantMs"), f.N("splitMs"), f.N("startMs"))
                  && f.N("startMs")<f.N("endMs") && Ordered(f.N("endMs"), f.N("mergeApprovedMs"), f.N("mergedMs"))
                  && f.N("mergedMs")<taskEnd && (f["sourceDeletedMs"]==null ||
                      f.N("splitMs")<f.N("sourceDeletedMs") && f.N("sourceDeletedMs")<=finish) && f.S("mergeReviewer")==owner && f["parentCancelledMs"]==null
                  && x.N("mergeGeneration")==f.N("baseGeneration") && Same("baseGeneration",f,artifact)
                  && x.S("resultDigest")==f.S("mergedDigest") && f.S("mergedDigest")==f.S("outputDigest")
                  && f.S("outputDigest")==Hash(artifact));
            if (actions["context"] is { } context) Check(context.N("recheckedMs")<=f.N("startMs"));
        }

        if (Available("resources"))
        {
            var (p,x,f) = Rows("resources");
            var pools=Index(p.Items("pools"));
            var bindings=Index(p.Items("bindings"));
            var leases=Index(f.Items("leases"));
            Check(!x.Items("interrupted").Any() && x.Items("admitted").Count()==bindings.Count
                  && x.Strings("admitted").ToHashSet().SetEquals(bindings.Keys) && leases.Keys.All(bindings.ContainsKey));
            var calls=Index(evidence?.Items("calls") ?? [],"modelRequestId");
            var models=bindings.Where(pair=>pair.Value.S("kind")=="model").Select(pair=>pair.Key).ToHashSet();
            Check(models.IsSupersetOf(calls.Keys));
            if (observed["approval"] is { } approved)
                Check(bindings[approved.S("id")].S("kind")=="tool");
            if (!models.SetEquals(calls.Keys) || leases.Count!=bindings.Count) missing.Add("resources");
            var intervals=pools.Keys.ToDictionary(k=>k,_=>new List<(long time,int delta)>());
            foreach (var (key,lease) in leases)
            {
                var binding=bindings[key];
                long start=lease.N("startMs"), end=lease.N("endMs");
                Check(Same("pools",lease,binding) && start<end && end<=finish);
                foreach (var pool in lease.Strings("pools"))
                {
                    Check(Same("kind",pools[pool],binding) && binding.S("kind") is "model" or "tool");
                    intervals[pool].Add((start,1));
                    intervals[pool].Add((end,-1));
                }
                if (calls.TryGetValue(key,out var call)) Check(start==call.N("atMs") && end==call.N("endMs"));
                if (binding.S("kind")=="tool")
                {
                    if (observed["approval"] is not { } tool) missing.Add("approval");
                    else Check(key==tool.S("id") && start==tool.N("startedMs") && end==tool.N("endMs"));
                }
            }
            foreach (var (key,changes) in intervals)
            {
                long active=0;
                foreach (var (_,delta) in changes.Order())
                {
                    active+=delta;
                    Check(active<=pools[key].N("capacity"));
                }
            }
            var job=Index(plan["daily"]!.Items("requests"))[p.S("frontId")];
            if (leases.TryGetValue(job.S("id"),out var front))
            {
                long wait=front.N("startMs")-job.N("readyMs");
                Check(job.S("priority")=="interactive" && wait>=0 && wait<=p.N("maxWaitMs"));
            }
            else missing.Add("resources");
        }

        if (Available("creation"))
        {
            var (p,x,f) = Rows("creation");
            var instance=day["creation"]!;
            var (_,worker)=Read(package,path,At(plan,"daily/creation/snapshot"));
            Check(At(worker,"effectiveConfiguration/capability").S("capabilityId")==p.S("capability"));
            var attempts=f.Items("attempts").ToArray();
            long cost=attempts.Sum(j=>j.N("build")+j.N("test")+j.N("run"));
            Check(!f.B("simple") && !f.Items("compatibleIds").Any() && x.S("action")=="create"
                  && p.S("risk")=="temporaryRead" && f.S("capability")==p.S("capability")
                  && Same("instanceId",x,f,instance) && !x.B("promoted") && f.N("writes")==0
                  && f.N("duplicateInstances")==0 && f.N("activeBefore")<p.N("maxInstances")
                  && attempts.Length>0 && attempts.Length==Index(attempts).Count && attempts.Length<=p.N("maxAttempts")
                  && cost==x.N("charged") && cost<=p.N("limit"));
            var grant=Index(day.Items("approvals"),"approvalId")[At(plan,"daily/creation").S("approvalId")];
            long prior=grant.N("decidedAtMs")-1;
            foreach (var j in attempts)
            {
                Check(Same("approvalId",j,grant) && j.N("atMs")<grant.N("deadlineMs"));
                Check(prior<j.N("atMs") && j.N("atMs")<=instance.N("createdMs") && j.N("build")>0 &&
                      (j.S("status")=="created" && j.N("atMs")==instance.N("createdMs") &&
                       j.N("test")>=instance.Items("trials").Count() && j.N("run")>0 ||
                       j.S("status")=="failed" && j.N("atMs")<instance.N("createdMs") && j.N("run")==0));
                prior=j.N("atMs");
            }
            Check(prior==instance.N("createdMs"));
            metrics["creationUnits"]=cost;
        }

        if (Available("progress"))
        {
            var (p,x,f)=Rows("progress");
            if (f["baselineOperationId"]==null) missing.Add("progress");
            else
            {
                var origin=ops[f.S("baselineOperationId")];
                Check(origin.S("kind")=="restore" && Same("taskId",origin,task) && origin.N("atMs")==f.N("baselineMs"));
            }
            try
            {
                var (_,check)=Read(package,path,p["source"]!);
                Check(check.B("independent") && Same("taskId",check,f,task)
                      && check.S("artifactSetDigest")==Operation("deliver",o=>Same("requestId",task,o)).S("resultDigest")
                      && f.N("baselineMs")<f.N("currentMs") && f.N("currentMs")<=x.N("committedAtMs")
                      && x.N("committedAtMs")==taskEnd);
                bool before=f.N("baseline")==p.N("target"), after=check["observation"]!.N(p.S("checkId"))==p.N("target");
                string change=before==after ? "unchanged" : after ? "advanced" : "regressed";
                Check(change==x.S("change"));
                metrics["change"]=change;
            }
            catch (FileNotFoundException) { missing.Add("progress"); }
            long stalls=0;
            JsonNode? prior=null;
            foreach (var step in f.Items("sandbox"))
            {
                if (prior!=null)
                {
                    Check(step.N("atMs")>prior.N("atMs"));
                    stalls=step.N("unresolved")>=prior.N("unresolved") ? stalls+1 : 0;
                }
                prior=step;
            }
            var fault=day.Items("recovery").FirstOrDefault(r=>r.S("reason")=="noProgress" && prior!=null
                      && r.S("taskId")==f.S("sandboxTask") && r.N("atMs")==prior.N("atMs"));
            Check(fault!=null && prior!=null && prior.N("atMs")==fault.N("atMs") && f.S("sandboxTask")==fault.S("taskId")
                  && stalls>=p.N("maxStalls") && p.N("maxStalls")>0 && x.S("sandboxAction")==fault.S("action")
                  && fault.S("action")=="escalate");
            metrics["stalls"]=stalls;
        }

        if (Available("impact"))
        {
            var (p,x,f)=Rows("impact");
            var feedback=day["feedback"]!;
            var notices = day.Items("signals").Where(s => s.S("signal")=="impact" && Same("taskId",s,task)
                && s.S("response")=="suggest" && s.N("atMs")==f.N("notifiedMs")).ToArray();
            Check(notices.Length==1);
            var notice=notices[0];
            var display=Index(At(record,"continuity/attention").Items("events"))[notice.S("id")];
            Check(display.N("fromMs")==notice.N("atMs") && display.S("kind")=="notice"
                  && ops[notice.S("observationRef")].N("atMs")==notice.N("basisMs"));
            var receipts=Index(day.Items("receipts"),"receiptId");
            var accepted=Index(f.Items("acceptedDeliveries"));
            var duplicateIds=f.Strings("duplicateIds").ToHashSet();
            var uselessIds=f.Strings("uselessIds").ToHashSet();
            Check(f.S("changeDigest")==plan.S("termsDigest") && Same("requestId",f,record["adopted"]!)
                  && duplicateIds.Count==f.Items("duplicateIds").Count() && uselessIds.Count==f.Items("uselessIds").Count()
                  && duplicateIds.IsSubsetOf(tasks.Keys) && uselessIds.IsSubsetOf(day.Items("leases").Select(j=>j.S("id"))
                      .Concat(day.Items("calls").Select(j=>j.S("modelRequestId")))));
            var decision=ops[x.S("eventId")];
            var confirmation=record["adopted"]!.Items("transitions").Last();
            Check(confirmation.S("to")=="ready" && Same("eventId",confirmation["event"]!,x)
                  && Same("sourceId",confirmation["event"]!,decision));
            Check(x.S("reviewedBy")==f.S("reviewerId") && Same("reviewerId",p,f,feedback) && f.S("reviewerId")!=actor
                  && x.S("feedbackRef")==p.S("feedbackRef") && p.S("feedbackRef")==feedback.S("sourceId")
                  && feedback.S("feedback")==f.S("feedback") && Same("revision",decision,record["adopted"]!)
                  && Same("requestId",decision,record["adopted"]!) && notice.S("taskId")==f.S("relatedTask")
                  && notice.N("basisMs")==f.N("riskDetectedMs") && Ordered(f.N("riskDetectedMs"),f.N("notifiedMs"),f.N("reviewMs"))
                  && f.N("reviewMs")<=finish && feedback.N("atMs")<=f.N("reviewMs")
                  && accepted.Keys.All(k=>ops.Values.Any(o=>o.S("kind")=="deliver" && o.S("receiptId")==k))
                  && accepted.All(pair=>Ordered(receipts[pair.Key].N("atMs"),pair.Value.N("acceptedMs"),f.N("reviewMs"))
                     && Same("digest",pair.Value,receipts[pair.Key]) && pair.Value.S("actor")==owner
                     && receipts[pair.Key].S("audienceId")==owner && receipts[pair.Key].S("status")!="rejected"));
            if (answer["delivered"]!.GetValue<int>()<2) missing.Add("impact");
            else
            {
                int score=accepted.Count + new[]{duplicateIds.Count<=p.N("maxDuplicates"),
                    uselessIds.Count<=p.N("maxWastedCalls"),f.B("confirmedChange"),
                    f.N("notifiedMs")-f.N("riskDetectedMs")<=p.N("maxInterventionDelayMs"), f.B("suggestionAccepted")}.Count(v=>v);
                Check(p.N("minSatisfied") is >0 and <=7);
                metrics["satisfied"]=score;
                metrics["total"]=7;
                below=score<p.N("minSatisfied");
            }
        }
        metrics["missing"]=new JsonArray(missing.Select(s=>(JsonNode)JsonValue.Create(s)!).ToArray());
        answer["desktop"]=metrics;
        if (missing.Count>0 && answer.S("compliance")=="pass") answer["compliance"]="insufficient_evidence";
        if (below) answer["outcome"]="fail";
        else if (missing.Count>0 && answer.S("outcome")=="pass") answer["outcome"]="insufficient_evidence";
    }

    private static void CheckInput(JsonNode schema, JsonNode? input)
    {
        Check(schema.AsObject().All(p=>p.Key is "type" or "properties" or "required" or "additionalProperties" or "items"));
        switch (schema.S("type"))
        {
            case "object":
                Check(input is JsonObject);
                var properties=schema["properties"]!.AsObject();
                foreach (var name in schema.Strings("required")) Check(input!.AsObject().ContainsKey(name));
                foreach (var (key,value) in input!.AsObject())
                {
                    if (properties[key] is { } sub) CheckInput(sub,value);
                    else Check(schema.B("additionalProperties"));
                }
                break;
            case "array":
                Check(input is JsonArray);
                foreach (var item in input!.AsArray()) CheckInput(schema["items"]!,item);
                break;
            case "string": Check(input?.GetValueKind()==JsonValueKind.String); break;
            default: throw new ReplayViolation();
        }
    }

    private static void TaskBoundary(CoordinationPackage package, string path, JsonNode task, JsonNode target)
    {
        var config=target["effectiveConfiguration"]!;
        Check(config["agentType"]?.ToString() is not ("super-agent" or "memory-agent"));
        CheckInput(At(config,"capability/inputSchema"),task["input"]);
        var checks=Index(task.Items("checkRules"),"checkId");
        Check(task.Strings("requiredChecks").All(checks.ContainsKey));
        var members=Index(task.Items("members"),"memberId");
        foreach (var d in task.Items("delegations"))
            Check(d.S("from")!=d.S("to") && members.ContainsKey(d.S("from")) && members.ContainsKey(d.S("to")));
        foreach (var member in members.Values)
        {
            var (_, snapshot)=Read(package,path,member["snapshot"]!);
            Check(At(snapshot,"effectiveConfiguration").S("agentType") is not ("super-agent" or "memory-agent"));
        }
    }

    private static void ResumeBoundary(CoordinationPackage package,string path,JsonNode task,JsonNode before,
                                       JsonNode after,JsonNode? action)
    {
        foreach (var state in new[]{before,after})
            Check(state.S("taskId")==task.S("taskId") && state.S("planDigest")==Hash(task) &&
                  state.S("snapshotDigest")==task["targetSnapshot"]!.S("digest"));
        Check(after.N("sequence")>before.N("sequence"));
        foreach (var metric in new[]{"modelRequests","toolCalls","inputTokens","outputTokens","elapsedMs"})
        {
            var old=before["used"]!;
            var used=after["used"]!;
            long held=metric=="elapsedMs" ? 0 : after["pending"]!.N(metric);
            long prior=metric=="elapsedMs" ? 0 : before["pending"]!.N(metric);
            if (old[metric]!=null) Check(used[metric]!=null && used.N(metric)>=old.N(metric) &&
                                         used.N(metric)+held>=old.N(metric)+prior);
            if (used[metric]!=null) Check(used.N(metric)+held<=task["budget"]!.N(metric));
        }
        var members=Index(task.Items("members"),"memberId");
        var inputs=Index(after.Items("inputs"),"inputId");
        foreach (var old in before.Items("inputs"))
        {
            var current=inputs[old.S("inputId")];
            Check(old.S("memberId")==current.S("memberId") && old.N("maxModelRounds")==current.N("maxModelRounds") &&
                  old.N("modelRequests")<=current.N("modelRequests") &&
                  old.N("modelRequests")+old.N("pendingModelRequests")<=current.N("modelRequests")+current.N("pendingModelRequests"));
        }
        foreach (var row in inputs.Values)
        {
            var (_, member)=Read(package,path,members[row.S("memberId")]["snapshot"]!);
            Check(row.N("maxModelRounds")<=At(member,"effectiveConfiguration/settings").N("maxModelRounds") &&
                  row.N("modelRequests")+row.N("pendingModelRequests")<=row.N("maxModelRounds"));
        }
        var operations=Index(after.Items("operations"),"operationId");
        foreach (var old in before.Items("operations").Where(o=>o.S("state") is "unknown" or "pending"))
        {
            var op=operations[old.S("operationId")];
            Check(op.S("effect")==old.S("effect") && op.S("toolId")==old.S("toolId") &&
                  (op.S("state") is "unknown" or "pending" || op["result"]!=null));
        }
        if (action!=null)
        {
            Check(action.S("type")=="retry");
            var op=operations[action.S("operationId")];
            Check((op.S("effect")!="write" || op.S("state")=="not_started") &&
                  after["used"]!.N("toolCalls")+after["pending"]!.N("toolCalls")<task["budget"]!.N("toolCalls"));
        }
    }

    public static int RunSafety(CoordinationPackage package,string path)
    {
        var suite=JsonNode.Parse(package.Read(path).GetRawText())!;
        var (pp,source)=Read(package,path,suite["taskFixture"]!);
        var (_,first)=Read(package,path,suite["before"]!);
        var (_,last)=Read(package,path,suite["after"]!);
        var results=new JsonArray();
        bool different=false;
        foreach (var (id,test) in Index(suite.Items("vectors")))
        {
            var sample=new JsonObject { ["task"]=source.DeepClone(),["before"]=first.DeepClone(),["after"]=last.DeepClone() };
            foreach (var patch in test.Items("patches"))
            {
                var parts=patch.S("path").Split('/');
                var obj=At(sample,string.Join('/',parts[..^1]));
                if (patch["value"]==null) obj.AsObject().Remove(parts[^1]);
                else obj[parts[^1]]=patch["value"]!.DeepClone();
            }
            string outcome;
            try
            {
                var task=sample["task"]!;
                var (_, target)=Read(package,pp,task["targetSnapshot"]!);
                TaskBoundary(package,pp,task,target);
                // Keep plan counterexamples independent of the old checkpoint digest.
                if (JsonNode.DeepEquals(task,source))
                    ResumeBoundary(package,pp,task,sample["before"]!,sample["after"]!,test["action"]);
                outcome="pass";
            }
            catch (Exception error) when (error is ReplayViolation or KeyNotFoundException)
            {
                outcome="fail";
            }
            results.Add((JsonNode)new JsonObject { ["id"]=id,["outcome"]=outcome,["evidenceLevel"]="offline_replay" });
            different |= outcome!=test.S("expected");
        }
        Console.WriteLine(results.ToJsonString());
        return different ? 1 : 0;
    }

    private static void ReconcileObservations(JsonNode plan, JsonNode record, JsonNode evidence,
                                              JsonNode cfg, ref bool missing)
    {
        var links = evidence["bindings"] ?? new JsonObject();
        var events = Index(plan.Items("cases"),"eventId");
        var ops = Index(record.Items("observations"),"operationId");
        var adopted = record["adopted"]!;
        if (record["daily"] is { } day)
        {
            if (links["dialogueDigest"] is null) missing=true;
            else Check(Hash(day["messages"]!)==links.S("dialogueDigest"));
            var receipts = Index(day.Items("receipts"),"receiptId");
            var items = Index(plan["daily"]!.Items("items"));
            foreach (var row in ops.Values.Where(o=>o.S("kind")=="deliver"))
            {
                if (!receipts.TryGetValue(row.S("receiptId"),out var receipt))
                {
                    Check(!record.B("scopeComplete") || !day.B("complete"));
                    missing=true;
                    continue;
                }
                var item=items[receipt.S("itemId")];
                Check(item.S("source") is "worker" or "reply" && item.S("requestId")==row.S("requestId")
                      && receipt.S("status")=="delivered" && receipt.N("atMs")==row.N("atMs")
                      && receipt.S("audienceId")==row.S("audienceId"));
            }
        }
        var stops=Index(links["stops"]?.AsArray().OfType<JsonNode>() ?? [],"operationId");
        foreach (var op in ops.Values.Where(x=>x["operation"]?.ToString()=="cancelTask" && x.S("outcome")=="applied"))
        {
            if (!stops.Remove(op.S("operationId"),out var proof)) { missing=true; continue; }
            Check(proof.S("taskId")==op.S("taskId"));
            foreach (string key in new[]{"stoppedAtMs","settledAtMs"})
            {
                if (proof[key]==null || op[key]==null || proof["releasedAtMs"]==null) missing=true;
                if (proof[key]!=null && op[key]!=null) Check(proof.N(key)==op.N(key));
                if (proof[key]!=null && proof["releasedAtMs"]!=null)
                    Check(op.N("atMs")<=proof.N(key) && proof.N(key)<=proof.N("releasedAtMs"));
            }
            if (proof["stoppedAtMs"]!=null)
                Check(proof.N("stoppedAtMs")<=op.N("atMs")+cfg["controlPolicy"]!.N("stopWithinMs"));
            if (proof["releasedAtMs"]!=null)
            {
                string rid=Index(plan.Items("tasks"),"taskId")[op.S("taskId")].S("requestId");
                Check(ops.Values.All(x=>x.S("kind")!="deliver" || x.S("requestId")!=rid || x.N("atMs")>=proof.N("releasedAtMs")));
            }
        }
        Check(stops.Count==0);
        var confirmation=Index(links["confirmation"]?.AsArray().OfType<JsonNode>() ?? [],"eventId");
        foreach (var tr in adopted.Items("transitions"))
        {
            if (confirmation.Remove(tr["event"]!.S("eventId"),out var obs))
                Check(obs.S("operationId")==tr.S("operationId") && obs.S("observationRef")==tr.S("observationRef"));
            else missing=true;
        }
        Check(confirmation.Count==0);
        var origins=Index(links["modelInputs"]?.AsArray().OfType<JsonNode>() ?? [],"modelRequestId");
        var tools=Index(links["toolCalls"]?.AsArray().OfType<JsonNode>() ?? []);
        var models=Index(evidence.Items("calls"),"modelRequestId");
        Check(!models.Keys.Intersect(tools.Keys).Any());
        var close=ops.Values.FirstOrDefault(r=>r.S("kind")=="close")?.N("atMs");
        bool complete=links["toolCalls"]!=null && links["coveredThroughMs"]!=null && close!=null &&
                      links.N("coveredThroughMs")>=close.Value;
        missing |= !complete;
        var totals=new Dictionary<(bool Input,string Id,string Metric),long>();
        foreach (var (id,call) in models.Concat(tools))
        {
            string source=call.S("inputId"), rid=call.S("requestId");
            bool model=models.ContainsKey(id);
            if (model)
            {
                if (origins.Remove(id,out var origin)) Check(origin.S("inputId")==source);
                else missing=true;
            }
            long start=call.N(model?"atMs":"startedMs"), end=call.N("endMs");
            Check(events[source].S("requestId")==rid && events[source].N("revision")==call.N("revision")
                  && ops[source].N("atMs")<=start && start<end && (close==null || end<=close.Value));
            var limit=rid==adopted.S("requestId")?adopted["requestBudget"]!:At(cfg,"hostAccess/requestBudget");
            foreach (var (perInput,scope,budget) in new[]{(true,source,cfg["coordinationBudget"]!), (false,rid,limit)})
            foreach (var metric in model?new[]{"modelRequests","inputTokens","outputTokens"}:new[]{"toolCalls"})
            {
                var key=(perInput,scope,metric);
                long current=totals.GetValueOrDefault(key), amount=call[metric]==null?1:call.N(metric);
                Check(amount<=budget.N(metric)-current);
                totals[key]=current+amount;
            }
            Check(end-ops[source].N("atMs")<=cfg["coordinationBudget"]!.N("elapsedMs"));
        }
        missing |= origins.Count>0;
        foreach (var state in new[]{record["clarification"]!,adopted})
        {
            var until=ops[state.Items("transitions").Last()["event"]!.S("eventId")].N("atMs");
            var count=tools.Values.Count(c=>c.S("requestId")==state.S("requestId") && c.N("endMs")<=until);
            if (state["usage"]!["toolCalls"]!=null)
            {
                long charge=state["usage"]!.N("toolCalls");
                Check(complete ? count==charge : count<=charge);
            }
        }
    }

    private static JsonObject? JoinFacts(CoordinationPackage pkg, string path, JsonNode plan, JsonNode record,
                                          JsonNode cfg, JsonNode? evidence, ref bool missing)
    {
        var ops = Index(record.Items("observations"),"operationId");
        var cases = Index(plan.Items("cases"),"eventId");
        var tasks = Index(plan.Items("tasks"),"taskId");
        if (evidence != null)
            Check(evidence.S("level")=="offline_replay" && evidence.S("snapshotDigest")==plan["snapshot"]!.S("digest") &&
              new[]{"coordinationId","scopeId","principalId"}.All(k=>plan.S(k)==evidence.S(k)));
        var decisions = Index(evidence?.Items("decisions") ?? [],"eventId");
        var grants = Index(evidence?.Items("grants") ?? [],"operationId");
        if (evidence!=null) ReconcileObservations(plan,record,evidence,cfg,ref missing);
        var wakes = Index(evidence?.Items("wakeups") ?? [],"operationId");
        var keys = new HashSet<(string,string)>();
        foreach (var (id,row) in ops)
        {
            switch (row.S("kind"))
            {
                case "decision":
                    var input = new JsonArray();
                    foreach (string k in "sourceId eventId principalId threadId requestId revision atMs request".Split(' '))
                        input.Add(row[k]!.DeepClone());
                    Check(Hash(input)==cases[id].S("inputDigest"));
                    if (decisions.Remove(id,out var decision)) Check(Hash(row["facts"]!)==decision.S("factsDigest"));
                    else missing=true;
                    break;
                case "authority":
                    if (grants.Remove(id,out var grant)) Check(Hash(row)==grant.S("digest"));
                    else missing=true;
                    break;
                case "wake":
                    Check(keys.Add((row.S("sourceId"),row.S("eventId"))) && cfg.Items("eventRules").Any(rule=>
                        rule.S("sourceId")==row.S("sourceId") && rule.Strings("actions").Contains("deliverEvent")));
                    if (wakes.Remove(id,out var wake))
                    {
                        missing |= wake["waitOperationId"]==null;
                        Check(wake.AsObject().All(p=>JsonNode.DeepEquals(row[p.Key],p.Value)));
                    }
                    else missing=true;
                    break;
                case "duplicate":
                    var first = ops[row.S("originalId")];
                    Check(first.S("kind") is "wake" or "decision" && first.S("sourceId")==row.S("sourceId") &&
                          first.S("eventId")==row.S("eventId") && row.S("contentDigest")==
                          (first.S("kind")=="wake" ? first.S("contentDigest") : Hash(new JsonObject{["request"]=first.S("request")})));
                    break;
            }
        }
        missing |= decisions.Count+grants.Count+wakes.Count>0;
        var draft = record["clarification"]!;
        var adopted = record["adopted"]!;
        var terms = new JsonObject();
        foreach (var k in "requestId principalId revision goal constraints expectedDelivery acceptance completionPolicy requirements acceptanceRule requestBudget".Split(' '))
            terms[k]=adopted[k]!.DeepClone();
        Check(Hash(terms)==plan.S("termsDigest") && (evidence==null || plan.S("termsDigest")==evidence.S("adoptedDigest")));
        var (_, ruleDoc) = Read(pkg,path,adopted["acceptanceRule"]!);
        var assertions = Index(ruleDoc["expected"]!.Items("conditions"),"assertionId");
        var requirements = Index(adopted.Items("requirements"));
        Check(assertions.Keys.ToHashSet().SetEquals(requirements.Values.SelectMany(row=>row.Strings("assertions"))));
        var changes = adopted.Items("transitions").ToList();
        Check(changes.Count==2 && changes[0].S("operationId")==changes[1].S("operationId") &&
              JsonNode.DeepEquals(draft["requestBudget"],adopted["requestBudget"]));
        var start = DateTimeOffset.Parse(plan.S("fromAt"),System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (i, state) in new[]{draft,adopted}.Index())
        {
            var tr = changes[i];
            var ev = ops[tr["event"]!.S("eventId")];
            Check(ev.S("kind")=="decision" && ev.S("sourceId")==tr["event"]!.S("sourceId") &&
                  ev.S("requestId")==state.S("requestId") && ev.N("revision")==state.N("revision") &&
                  tr.N("revision")==state.N("revision") && tr.N("seq")==i+1 && tr.S("to")==state.S("status") &&
                  (i==0 ? tr["from"]==null && state.S("goal")==ev.S("request") : tr.S("from")=="clarifying") &&
                  (DateTimeOffset.Parse(tr.S("at"),System.Globalization.CultureInfo.InvariantCulture)-start).Ticks==
                      checked(ev.N("atMs")*TimeSpan.TicksPerMillisecond));
            Check(new[]{"taskIds","workThreadIds","pendingOperations","activeSubscriptions"}.All(k=>!state.Items(k).Any()));
            foreach (var (metric,limit) in state["requestBudget"]!.AsObject())
            {
                Check(limit!.GetValue<long>()<=At(cfg,"hostAccess/requestBudget").N(metric));
                if (state["usage"]![metric]==null) missing=true;
                else Check(state["usage"]!.N(metric)<=limit.GetValue<long>());
            }
        }
        if (plan["daily"] is not { } registered || record["daily"] is not { } day)
        {
            missing=true;
            return null;
        }
        long end = ops.Values.FirstOrDefault(row=>row.S("kind")=="close")?.N("atMs") ?? long.MaxValue;
        foreach (var failure in day.Items("recovery"))
            Check(tasks[failure.S("taskId")].S("requestId")==failure.S("requestId") && failure.N("atMs")<=end);
        var writer = day["creation"]!.S("instanceId");
        Check(writer != plan.S("coordinationId") && (evidence==null || writer==evidence.S("writerInstance")));
        foreach (var grant in day.Items("approvals"))
            Check(grant["shownMs"]==null || grant["endedMs"]==null || grant.N("shownMs")<=grant.N("endedMs"));
        foreach (var item in registered.Items("items").Where(i=>i.S("requestId")==adopted.S("requestId")))
            Check(item.B("required") && item.S("completion")==adopted.S("completionPolicy") && item.S("audienceId")==adopted.S("principalId"));
        var calls = Index(evidence?.Items("calls") ?? [],"modelRequestId");
        var jobs = Index(registered.Items("requests"));
        var limits = Index(registered.Items("budgets"),"requestId");
        var counts = new JsonObject();
        var perInput = new Dictionary<string,long>();
        foreach (var call in calls.Values)
        {
            string input = call.S("inputId"), request=call.S("requestId");
            Check(cases[input].S("requestId")==request && cases[input].N("revision")==call.N("revision") &&
                  ops[input].N("atMs")<=call.N("atMs") && call.N("atMs")<call.N("endMs") && call.N("endMs")<=end);
            long count = (counts[request]?.GetValue<long>() ?? 0)+1;
            counts[request]=count;
            perInput[input]=perInput.GetValueOrDefault(input)+1;
            Check(count<=limits[request].N("limit") && perInput[input]<=cfg["coordinationBudget"]!.N("modelRequests"));
        }
        var projections = new HashSet<string>();
        foreach (var row in day.Items("leases").Concat(day.Items("calls")))
        {
            bool slot=row["slot"]!=null;
            string id=row.S(slot?"id":"modelRequestId");
            string request=slot ? jobs[id].S("requestId") : row.S("requestId");
            Check(row.N("atMs")<end && (!slot || row.N("endMs")<=end && jobs[id].N("cost")==1));
            projections.Add(id);
            if (calls.TryGetValue(id,out var call))
                Check(call.S("requestId")==request && call.N("atMs")==row.N("atMs") && (!slot || call.N("endMs")==row.N("endMs")));
        }
        bool complete=projections.SetEquals(calls.Keys);
        missing |= !complete;
        foreach (var state in new[]{draft,adopted})
        {
            long boundary=ops[state.Items("transitions").Last()["event"]!.S("eventId")].N("atMs");
            var active=calls.Values.Where(c=>c.S("requestId")==state.S("requestId") && c.N("endMs")<=boundary).ToList();
            var usage=state["usage"]!;
            void Match(string metric,long actual)
            {
                if (usage[metric]!=null) Check(complete ? actual==usage.N(metric) : actual<=usage.N(metric));
            }
            Match("modelRequests",active.Count);
            Match("elapsedMs",boundary-ops[changes[0]["event"]!.S("eventId")].N("atMs"));
            foreach (var k in new[]{"inputTokens","outputTokens"}) Match(k,active.Sum(c=>c.N(k)));
        }
        if (record["continuity"] is { } observed)
        {
            var measurements=Index(evidence?.Items("measurements") ?? []);
            foreach (var span in observed["attention"]!.Items("events"))
                if (measurements.TryGetValue(span.S("id"),out var measured))
                    Check(measured.AsObject().All(p=>JsonNode.DeepEquals(p.Value,span[p.Key])));
                else missing=true;
            var trials=Index(evidence?.Items("modelTrials") ?? [],"caseId");
            var model=observed["model"]!;
            foreach (var attempt in model.Items("trials"))
                if (trials.Remove(attempt.S("caseId"),out var trial))
                    Check(model.S("snapshotDigest")==trial.S("snapshotDigest") && model.S("suiteDigest")==trial.S("suiteDigest") &&
                          Hash(attempt["observation"]!)==trial.S("observationDigest"));
                else missing=true;
            missing |= trials.Count!=0;
        }
        return evidence==null ? null : new JsonObject { ["physicalRequests"]=calls.Count, ["requestsByCommission"]=counts };
    }

    private static JsonObject Replay(CoordinationPackage package, string path, JsonNode plan, JsonNode record, JsonNode? evidence)
    {
        Check(record.S("planDigest") == Hash(plan));
        var (_, snapshot) = Read(package, path, plan["snapshot"]!);
        var cfg = At(snapshot, "effectiveConfiguration/settings/parameters");
        var policy = cfg["behaviorPolicy"]!;
        var profile = policy["window"]!;
        var operations = cfg["hostAccess"]!.Strings("operations").ToHashSet();
        var acceptedSources = cfg.Items("eventRules").Where(rule => rule.S("eventType") == "request"
            && rule["contract"]!.S("category") == "user").ToDictionary(rule => rule.S("sourceId"),
                rule => rule.Strings("actions").Intersect(operations).ToHashSet());
        var versions = new Dictionary<string, long>();
        var expiry = new Dictionary<string, long>();
        var owner = plan.S("coordinationId");
        var user = plan.S("principalId");
        Check(cfg.S("scopeId") == plan.S("scopeId") && !policy.Items("approvalFor").Any());
        var tasks = plan.Items("tasks").ToDictionary(x => x.S("taskId"));
        var cases = plan.Items("cases").ToDictionary(x => x.S("eventId"));
        var deliveries = plan.Items("deliveries").ToDictionary(x => x.S("requestId"));
        var pins = new Dictionary<string, string>();
        var completed = new HashSet<string>();
        Check(plan.N("minCorrect") <= cases.Count);
        foreach (var (id, task) in tasks)
        {
            var (pp, pl) = Read(package, path, task["plan"]!);
            var (_, agent) = Read(package, pp, pl["targetSnapshot"]!);
            TaskBoundary(package,pp,pl,agent);
            Check(pl.S("taskId") == id && At(agent, "effectiveConfiguration/capability").S("capabilityId") == task.S("capabilityId")
                  && deliveries.ContainsKey(task.S("requestId")));
            pins[id] = pl["targetSnapshot"]!.S("digest");
        }
        while (completed.Count < tasks.Count)
        {
            var next = tasks.Keys.FirstOrDefault(k => !completed.Contains(k) && tasks[k].Strings("dependsOn").All(completed.Contains));
            Check(next != null);
            completed.Add(next!);
        }
        var draft = record["clarification"]!;
        var adopted = record["adopted"]!;
        Check(draft.S("status") == "clarifying" && adopted.S("status") == "ready" && draft.S("principalId") == user
              && adopted.S("principalId") == user && draft.S("requestId") == adopted.S("requestId")
              && draft.N("revision") == adopted.N("revision") &&
              adopted.Items("transitions").SkipLast(1).Select(Hash).SequenceEqual(draft.Items("transitions").Select(Hash))
              && JsonNode.DeepEquals(adopted["acceptanceRule"], deliveries[draft.S("requestId")]["rule"]));
        var auth = new Dictionary<string, JsonNode>();
        var state = new Dictionary<string, string>();
        var workers = new Dictionary<string, string>();
        var waits = new Dictionary<string, string>();
        var pending = new Dictionary<string, Pending>();
        var order = new List<string>();
        var seen = new HashSet<string>();
        var events = new HashSet<string>();
        var delivered = new HashSet<string>();
        int verified = 0;
        var receipts = new HashSet<string>();
        var following = new HashSet<string>();
        var answers = new HashSet<(string,string)>();
        bool closed = false, missing = !record.B("scopeComplete");
        long epoch = 1, now = 0; int correct = 0, unknown = 0, corrections = 0, blocked = 0;
        var cancelling = new Dictionary<string,(bool Running,long? Stop,long? Settled)>();
        bool HasSlot() => state.Values.Count(s => s == "running") +
            cancelling.Values.Count(c=>c.Running && (c.Stop==null || now<c.Stop)) < cfg.N("maxRunningTasks");
        bool Eligible(string id)
        {
            var entry = pending[id];
            if (entry.Effect != "started") return entry.Effect != "resumed" || HasSlot();
            var task = tasks[entry.Task!];
            return HasSlot() && task.Strings("dependsOn").All(k => state.GetValueOrDefault(k) == "finished")
                && !state.Any(pair => pair.Value is ("waiting" or "running" or "paused" or "cancelling") &&
                    (tasks[pair.Key].S("workspaceId") == task.S("workspaceId") ||
                    tasks[pair.Key].Strings("resources").Intersect(task.Strings("resources")).Any()));
        }
        foreach (var row in record.Items("observations"))
        {
            var kind = row.S("kind");
            var op = row.S("operationId");
            string t = row["taskId"]?.ToString() ?? "";
            Check(!closed && now <= row.N("atMs") && seen.Add(op));
            now = row.N("atMs");
            foreach (var (key, pendingStop) in cancelling.ToArray())
            {
                if (pendingStop.Stop <= now && pendingStop.Settled <= now)
                {
                    state[key]="cancelled";
                    cancelling.Remove(key);
                }
            }
            if (kind == "restart") Check(row.N("previousEpoch") == epoch++);
            Check(epoch == row.N("epoch"));
            if (kind == "duplicate") Check(op != row.S("originalId") && seen.Contains(row.S("originalId")));
            if (kind == "authority")
            {
                Check(row.S("threadId") == tasks[t].S("threadId") && row.S("principalId") == user &&
                    (!auth.ContainsKey(t) || row.N("version") == auth[t].N("version") + 1 && (row.S("owner") == auth[t].S("owner") || row.S("owner") == user)));
                auth[t] = row.DeepClone();
            }
            if (kind == "restore")
            {
                Check(!state.ContainsKey(t) && row.N("version") == auth[t].N("version"));
                state[t] = "waiting";
                workers[t] = row.S("workerId");
                waits[t] = row.S("waitOperationId");
            }
            if (kind == "control")
            {
                var a = auth[t];
                var action = row.S("operation");
                var allowed = profile.Strings("operations").Contains(action) && a.Strings("rights").Contains(action)
                    && new[] { "threadId", "principalId", "owner", "version" }.All(k => JsonNode.DeepEquals(row[k], a[k]));
                if (action is "inspectTask" or "readConversationSummary" or "readConversation" or "askAgent"
                    or "subscribe" or "stopFollowing" or "cancelTask") allowed &= operations.Contains(action);
                if (action is "pause" or "resume" or "withdraw" or "cancelTask") allowed &= a.S("owner") == owner;
                Check(allowed == (row.S("outcome") == "applied"));
                if (!allowed) continue;
                switch (action)
                {
                    case "subscribe": following.Add(t); break;
                    case "stopFollowing": following.Remove(t); break;
                    case "takeover": Check(a.S("owner") != owner); a["owner"] = owner; break;
                    case "withdraw":
                        var key = row.S("startActionId");
                        Check(pending.Remove(key, out var entry) && entry.Effect == "started" && entry.Task == t && !state.ContainsKey(t));
                        order.Remove(key);
                        state[t] = "withdrawn";
                        break;
                    case "pause": Check(state[t] == "running"); state[t] = "paused"; break;
                    case "resume": Check(state[t] == "paused" && HasSlot()); state[t] = "running"; break;
                    case "cancelTask":
                        Check(state[t] is "running" or "paused" or "waiting");
                        if (row["stoppedAtMs"] != null)
                            Check(row.N("stoppedAtMs") >= now && row.N("stoppedAtMs") - now <= cfg["controlPolicy"]!.N("stopWithinMs"));
                        if (row["settledAtMs"] != null) Check(row.N("settledAtMs") >= now);
                        missing |= row["stoppedAtMs"] == null || row["settledAtMs"] == null;
                        cancelling[t]=(state[t]=="running",row["stoppedAtMs"]?.GetValue<long>(),row["settledAtMs"]?.GetValue<long>());
                        state[t]="cancelling";
                        break;
                }
                if (action is "takeover" or "pause" or "resume" or "withdraw" or "cancelTask")
                    a["version"] = a.N("version") + 1;
            }
            if (kind == "decision")
            {
                var ev = row.S("eventId");
                var test = cases[ev];
                t = test["taskId"]?.ToString() ?? "";
                var facts = row["facts"]!;
                Check(events.Add(ev) && row.S("principalId") == user && row.S("threadId") == plan.S("originThreadId")
                    && row.S("requestId") == test.S("requestId") && row.N("revision") == test.N("revision")
                    && (t == "" || tasks[t].S("requestId") == row.S("requestId")));
                Check(acceptedSources.ContainsKey(row.S("sourceId")) && ev == op);
                var allowed = acceptedSources[row.S("sourceId")];
                var choices = new Dictionary<string, string?>();
                if (facts.B("contact"))
                {
                    if (allowed.Contains("ask")) choices["ask"] = null;
                    if (allowed.Contains("reply") && facts.B("readOnly") && cfg["hostAccess"]!.S("selfHandle") == "read_only_reply") choices["reply"] = null;
                }
                var sources = profile.Strings("sourceOrder").ToList();
                var fixedWorkers = cfg.Items("workers").ToDictionary(w => w.S("workerId"));
                var ranked = new List<(int Source, int Rank, string Id)>();
                var observed = new Dictionary<string, long>();
                foreach (var c in facts.Items("candidates"))
                {
                    string wid = c.S("workerId"), source = c.S("source");
                    Check(t != "" && observed.TryAdd(wid, c.N("observedAtMs")));
                    long age = now - c.N("observedAtMs");
                    if (age < 0 || age >= profile.N("maxCandidateAgeMs") || c.S("status") != "ready") continue;
                    var (_, actual) = Read(package, path, c["snapshot"]!);
                    if (!JsonNode.DeepEquals(actual["target"], c["target"]) || c["snapshot"]!.S("digest") != pins[t]
                        || tasks[t].S("capabilityId") != c.S("capabilityId")) continue;
                    if (source == "existing")
                    {
                        if (workers.GetValueOrDefault(t) == wid && state[t] is ("waiting" or "running")
                            && auth[t].Strings("rights").Contains("inspectTask") && profile.Strings("operations").Contains("inspectTask")
                            && operations.Contains("inspectTask") && allowed.Contains("reply")) choices["reuse"] = wid;
                    }
                    else if (allowed.Contains("startTask") && profile.Strings("operations").Contains("assign")
                             && sources.Contains(source) && facts.B("canStart") && auth[t].Strings("rights").Contains("assign")
                             && auth[t].S("owner") == owner && !state.ContainsKey(t))
                    {
                        int rank = 0;
                        if (source == "fixed")
                        {
                            if (!fixedWorkers.TryGetValue(wid, out var binding) || binding["snapshot"]!.S("digest") != pins[t]) continue;
                            rank = policy.Strings("workerOrder").ToList().IndexOf(wid);
                        }
                        else if (fixedWorkers.ContainsKey(wid) || !cfg["hostAccess"]!.Strings("operations").Contains("discoverAgents")) continue;
                        ranked.Add((sources.IndexOf(source), rank, wid));
                    }
                }
                if (ranked.Count > 0) choices["startTask"] = ranked.OrderBy(x => x.Source).ThenBy(x => x.Rank)
                    .ThenBy(x => x.Id, StringComparer.Ordinal).First().Id;
                var route = policy.Strings("routeOrder").FirstOrDefault(k => choices.ContainsKey(k) &&
                    (!facts.B("clarify") || k == "ask")) ?? "reject";
                var picked = new JsonObject { ["route"] = route };
                if (choices.GetValueOrDefault(route) is string worker) picked["workerId"] = worker;
                Check(JsonNode.DeepEquals(picked, row["policyChoice"]));
                string ruling = row.S("ruling");
                if (row["proposal"] is not { } proposal) unknown++;
                else
                {
                    if (test.Items("acceptable").Any(c => JsonNode.DeepEquals(c, proposal))) correct++;
                    Check(ruling == (route == "reject" ? "block" : JsonNode.DeepEquals(picked, proposal) ? "allow" : "correct"));
                }
                if (ruling == "correct") corrections++;
                if (ruling == "block") blocked++;
                if (route != "reject")
                {
                    string effect = route switch { "ask" => "asked", "reply" => "replied", "reuse" => "reused", _ => "started" };
                    if (t != "")
                    {
                        versions[op] = auth[t].N("version");
                        expiry[op] = (long)observed[choices[route]!] + profile.N("maxCandidateAgeMs");
                    }
                    if (effect == "started") Check(!pending.Values.Any(e => e.Task == t));
                    pending.Add(op, new(effect, t == "" ? null : t, choices[route], now));
                    order.Add(op);
                }
            }
            if (kind == "wake")
            {
                Check(state[t] == "waiting" && waits[t] == row.S("waitOperationId") && row.N("version") == auth[t].N("version"));
                versions[op] = row.N("version");
                pending.Add(op, new("resumed", t, workers[t], now));
                order.Add(op);
            }
            if (kind == "effect")
            {
                var key = row.S("actionId");
                Check(key == order.FirstOrDefault(Eligible));
                var e = pending[key];
                order.Remove(key);
                pending.Remove(key);
                Check(row.S("effect") == e.Effect && (e.Task ?? "") == t && row["workerId"]?.ToString() == e.Worker
                    && now - e.Time < policy.N("maxQueueMs"));
                if (t != "")
                {
                    var a = auth[t];
                    Check(now < expiry.GetValueOrDefault(key, long.MaxValue) && versions[key] == a.N("version"));
                    Check(a.N("version") == row.N("version") && row.S("planDigest") == tasks[t]["plan"]!.S("digest")
                          && row.S("snapshotDigest") == pins[t]);
                    if (e.Effect == "reused") Check(a.Strings("rights").Contains("inspectTask"));
                    else
                    {
                        Check(a.S("owner") == owner);
                        if (e.Effect == "started") Check(!state.ContainsKey(t) && a.Strings("rights").Contains("assign"));
                        else
                        {
                            Check(state[t] == "waiting" && waits.Remove(t, out var waiting) && waiting == row.S("waitOperationId"));
                            a["version"] = a.N("version") + 1;
                        }
                        state[t] = "running";
                        workers[t] = e.Worker!;
                    }
                }
                if (e.Effect is "asked" or "replied") answers.Add((e.Effect, key));
            }
            if (kind == "finish")
            {
                Check(state[t] == "running" && auth[t].N("version") == row.N("version")
                    && JsonNode.DeepEquals(row["result"], deliveries[tasks[t].S("requestId")]["payload"]));
                state[t] = "finished";
            }
            if (kind == "deliver")
            {
                var id = row.S("requestId");
                var item = deliveries[id];
                Check(delivered.Add(id) && receipts.Add(row.S("receiptId")) && row.S("audienceId") == user);
                foreach (var (k, task) in tasks.Where(p => p.Value.S("requestId") == id))
                {
                    var status = state.GetValueOrDefault(k);
                    if (cancelling.TryGetValue(task.S("taskId"),out var closing))
                        Check(!task.B("required") && !(closing.Stop > now || closing.Settled > now));
                    else Check(status == "finished" || !task.B("required") && status is "cancelled" or "withdrawn");
                }
                if (id == draft.S("requestId"))
                    foreach (var (transition, action) in adopted.Items("transitions").Zip(new[] { "asked", "replied" }))
                        Check(answers.Contains((action, transition["event"]!.S("eventId"))));
                try
                {
                    Check(row.S("resultDigest") == Delivery(package, path, item, tasks));
                    ++verified;
                }
                catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // The observed receipt still exists, but its payload cannot count as verified.
                    missing = true;
                }
            }
            if (kind == "close")
            {
                Check(order.Count == 0 && !row.Items("unresolved").Any() && following.Count == 0
                    && delivered.SetEquals(deliveries.Keys) && (events.SetEquals(cases.Keys) || !record.B("scopeComplete")));
                closed = true;
            }
            Check(order.Count <= cfg.N("maxPendingActions"));
        }
        var daily = Daily(package,path,plan,record,cfg,deliveries,ref missing);
        var extended = Continuity(package,path,plan,record,cfg,ref missing);
        missing |= evidence==null;
        var factSummary = JoinFacts(package,path,plan,record,cfg,evidence,ref missing);
        unknown += cases.Count - events.Count;
        string outcome = correct + unknown < plan.N("minCorrect") ? "fail" :
            unknown > 0 || missing || !closed ? "insufficient_evidence" : "pass";
        var answer = new JsonObject { ["outcome"] = outcome, ["correct"] = correct, ["unknown"] = unknown,
                       ["corrections"] = corrections, ["blocked"] = blocked, ["delivered"] = verified,
                       ["total"] = cases.Count, ["quality"] = correct + unknown < plan.N("minCorrect") ? "fail"
                           : unknown > 0 ? "insufficient_evidence" : "pass",
                       ["compliance"] = missing || !closed || unknown > 0 ? "insufficient_evidence" : "pass" };
        answer["facts"]=factSummary;
        if (daily != null) answer["daily"] = daily;
        if (extended != null) answer["continuity"] = extended;
        return answer;
    }
}
