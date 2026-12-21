using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    var results = new List<(string Id, string Outcome)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    bool mismatch = false;
    foreach (JsonElement vector in package.Read(vectorsPath).Entries("vectors"))
    {
        string id = vector.Text("id");
        if (!seen.Add(id))
            throw new InvalidDataException($"Repeated vector: {id}");

        string outcome = CoordinationReplay.Evaluate(package, vectorsPath, vector);
        string expected = vector.Text("expected");
        results.Add(new(id, outcome));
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
        JsonElement settings = configuration.GetProperty("settings").GetProperty("parameters");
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

    public static string Evaluate(CoordinationPackage package, string vectorsPath, JsonElement vector)
    {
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
            return replay.Run(vector);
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

        JsonElement coverage = _record.GetProperty("coverage");
        var channels = coverage.Entries("channels").Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal);
        long through = coverage.Integer("throughSeq");
        bool complete = through == seq && channels.SetEquals(["intake", "dispatch", "worker"]) &&
            coverage.GetProperty("settled").GetBoolean();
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
        return complete && !_progressEvidenceMissing ? "pass" : "insufficient_evidence";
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

    // JCS restricted to the coordination fixture's nonnegative safe integers.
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
                if (!value.TryGetInt64(out long number) || number is < 0 or > MaxSafeInteger)
                    throw new InvalidDataException("Only nonnegative safe integers are supported in this coordination fixture.");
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
