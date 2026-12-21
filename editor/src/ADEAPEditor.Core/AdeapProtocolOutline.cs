using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AdeapEditor.Core;

internal enum ProtocolSectionCategory
{
    Identity, Capability, Model, Prompt, Tools, Parameters, Members, Policy, Version, Evidence,
}

internal sealed record ProtocolSection(string Pointer, string Key, ProtocolSectionCategory Category,
    int Offset, int Length, int EndOffset, int Level);

/// <summary>Finds navigable ADEAP fields in the current JSON buffer, including complete fields in incomplete drafts.</summary>
internal static class AdeapProtocolOutline
{
    private sealed record SectionSpec(string Pointer, string Key, ProtocolSectionCategory Category, bool CoordinationOnly = false);
    private sealed class FieldSpan(int start, int keyEnd)
    {
        internal int Start { get; } = start;
        internal int KeyEnd { get; } = keyEnd;
        internal int End { get; set; } = keyEnd;
    }

    private readonly record struct Scope(string? ObjectPath, FieldSpan? Field);

    private static readonly SectionSpec[] Envelope =
    [
        new("/protocolVersion", "SectionVersion", ProtocolSectionCategory.Version),
        new("/kind", "SectionKind", ProtocolSectionCategory.Identity),
    ];

    private static readonly SectionSpec[] Capability =
    [
        new("/capability", "SectionCapability", ProtocolSectionCategory.Capability),
        new("/capability/inputSchema", "SectionInputSchema", ProtocolSectionCategory.Capability),
        new("/capability/outputSchema", "SectionOutputSchema", ProtocolSectionCategory.Capability),
    ];

    private static readonly SectionSpec[] AgentSettings =
    [
        new("/model", "SectionModel", ProtocolSectionCategory.Model),
        new("/model/parameters", "SectionModelParameters", ProtocolSectionCategory.Model),
        new("/prompt", "SectionPrompt", ProtocolSectionCategory.Prompt),
        new("/prompt/renderer", "SectionRenderer", ProtocolSectionCategory.Prompt),
        new("/prompt/templates", "SectionTemplates", ProtocolSectionCategory.Prompt),
        new("/tools", "SectionTools", ProtocolSectionCategory.Tools),
        new("/maxModelRounds", "SectionRounds", ProtocolSectionCategory.Policy),
        new("/parameters", "SectionParameters", ProtocolSectionCategory.Parameters),
        new("/parameters/purposes", "SectionMemoryPurposes", ProtocolSectionCategory.Policy),
        new("/parameters/workflow", "SectionWorkflow", ProtocolSectionCategory.Policy, CoordinationOnly: true),
        new("/parameters/scopeId", "SectionCoordinationScope", ProtocolSectionCategory.Identity, CoordinationOnly: true),
        new("/parameters/eventRules", "SectionEventRules", ProtocolSectionCategory.Policy, CoordinationOnly: true),
        new("/parameters/workers", "SectionWorkers", ProtocolSectionCategory.Members, CoordinationOnly: true),
        new("/parameters/hostAccess", "SectionHostAccess", ProtocolSectionCategory.Policy, CoordinationOnly: true),
        new("/parameters/coordinationBudget", "SectionBudget", ProtocolSectionCategory.Policy, CoordinationOnly: true),
    ];

    private static readonly SectionSpec[] GroupSettings =
    [
        new("/members", "SectionMembers", ProtocolSectionCategory.Members),
        new("/policy", "SectionPolicy", ProtocolSectionCategory.Policy),
        new("/policy/execution", "SectionExecution", ProtocolSectionCategory.Policy),
        new("/policy/execution/reviewRule", "SectionCheckerRule", ProtocolSectionCategory.Policy),
    ];

    private static readonly SectionSpec Target = new("/target", "SectionTarget", ProtocolSectionCategory.Identity);
    private static readonly SectionSpec Definition = new("/definition", "SectionDefinition", ProtocolSectionCategory.Version);
    private static readonly SectionSpec Name = new("/name", "SectionName", ProtocolSectionCategory.Identity);

    private static readonly SectionSpec[] EffectiveConfiguration =
    [
        ..Capability,
        new("/agentType", "SectionAgentType", ProtocolSectionCategory.Identity),
        new("/responsibilities", "SectionResponsibilities", ProtocolSectionCategory.Capability),
        new("/settings", "SectionSettings", ProtocolSectionCategory.Version),
        ..AgentSettings.Select(spec => spec with { Pointer = "/settings" + spec.Pointer }),
        ..GroupSettings.Select(spec => spec with { Pointer = "/settings" + spec.Pointer }),
        new("/settings/prompt/templateIds", "SectionTemplateIds", ProtocolSectionCategory.Prompt),
    ];

    // ADEAP sections are declared explicitly. A similarly named property inside an open business object
    // is data belonging to that object, not an independent protocol module.
    private static readonly IReadOnlyDictionary<string, SectionSpec[]> SectionsByKind = new Dictionary<string, SectionSpec[]>(StringComparer.Ordinal)
    {
        ["AgentDefinition"] = [..Envelope, new("/agentId", "SectionAgentId", ProtocolSectionCategory.Identity), Name,
            new("/agentType", "SectionAgentType", ProtocolSectionCategory.Identity), ..Capability,
            new("/responsibilities", "SectionResponsibilities", ProtocolSectionCategory.Capability), ..AgentSettings,
            new("/prompt/rendererId", "SectionRendererId", ProtocolSectionCategory.Prompt),
            new("/prompt/templateIds", "SectionTemplates", ProtocolSectionCategory.Prompt)],
        ["AgentGroupDefinition"] = [..Envelope, new("/groupId", "SectionGroupId", ProtocolSectionCategory.Identity), Name,
            ..Capability, ..GroupSettings],
        ["SpecRevision"] = [..Envelope, new("/specId", "SectionSpec", ProtocolSectionCategory.Identity),
            new("/revision", "SectionSpec", ProtocolSectionCategory.Version),
            new("/normativeDocumentDigest", "SectionProtocolDigest", ProtocolSectionCategory.Version),
            new("/schemaDigest", "SectionSchemaDigest", ProtocolSectionCategory.Version)],
        ["AgentManifest"] = [..Envelope, Target, Definition,
            new("/spec", "SectionSpec", ProtocolSectionCategory.Version),
            new("/currentSnapshot", "SectionCurrentSnapshot", ProtocolSectionCategory.Version),
            new("/snapshots", "SectionSnapshots", ProtocolSectionCategory.Version)],
        ["AgentSnapshot"] = [..Envelope, Target, new("/snapshotId", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/effectiveConfiguration", "SectionEffectiveConfiguration", ProtocolSectionCategory.Version),
            new("/sourceArchive", "SectionSourceArchive", ProtocolSectionCategory.Version),
            ..EffectiveConfiguration.Select(spec => spec with { Pointer = "/effectiveConfiguration" + spec.Pointer }),
            new("/createdAt", "SectionCreatedAt", ProtocolSectionCategory.Version)],
        ["EffectiveConfiguration"] = EffectiveConfiguration,
        ["PromptRenderer"] = [new("/rendererId", "SectionRendererId", ProtocolSectionCategory.Prompt),
            new("/version", "SectionVersion", ProtocolSectionCategory.Version),
            new("/implementationDigest", "SectionImplementationDigest", ProtocolSectionCategory.Version),
            new("/rules", "SectionRendererRules", ProtocolSectionCategory.Prompt)],
        ["PromptTemplates"] = [new("/templates", "SectionTemplates", ProtocolSectionCategory.Prompt)],
        ["CheckerConfiguration"] = [new("/pointer", "SectionCheckerRule", ProtocolSectionCategory.Policy),
            new("/expected", "SectionResults", ProtocolSectionCategory.Evidence),
            new("/invocation", "SectionCheckerRule", ProtocolSectionCategory.Policy),
            new("/requiredTests", "SectionChecks", ProtocolSectionCategory.Policy)],
        ["SnapshotChange"] = [..Envelope, Target, new("/before", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/after", "SectionCurrentSnapshot", ProtocolSectionCategory.Version),
            new("/changes", "SectionSettings", ProtocolSectionCategory.Parameters)],
        ["TaskPlan"] = [..Envelope, new("/targetSnapshot", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/input", "SectionInputs", ProtocolSectionCategory.Parameters),
            new("/initialState", "SectionInputs", ProtocolSectionCategory.Parameters),
            new("/members", "SectionMembers", ProtocolSectionCategory.Members),
            new("/delegations", "SectionMembers", ProtocolSectionCategory.Members),
            new("/budget", "SectionBudget", ProtocolSectionCategory.Policy),
            new("/requiredChecks", "SectionChecks", ProtocolSectionCategory.Policy),
            new("/checkRules", "SectionCheckerRule", ProtocolSectionCategory.Policy)],
        ["TaskCheckpoint"] = [..Envelope, new("/planDigest", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/snapshotDigest", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/inputs", "SectionInputs", ProtocolSectionCategory.Parameters),
            new("/operations", "SectionEvidence", ProtocolSectionCategory.Evidence),
            new("/artifacts", "SectionArtifacts", ProtocolSectionCategory.Evidence),
            new("/state", "SectionResults", ProtocolSectionCategory.Evidence)],
        ["TaskResult"] = [..Envelope, new("/plan", "SectionInputs", ProtocolSectionCategory.Version),
            new("/snapshot", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/output", "SectionResults", ProtocolSectionCategory.Evidence),
            new("/artifacts", "SectionArtifacts", ProtocolSectionCategory.Evidence),
            new("/checks", "SectionChecks", ProtocolSectionCategory.Policy),
            new("/submission", "SectionSubmission", ProtocolSectionCategory.Evidence),
            new("/usage", "SectionUsage", ProtocolSectionCategory.Policy),
            new("/evidence", "SectionEvidence", ProtocolSectionCategory.Evidence),
            new("/run", "SectionEvidence", ProtocolSectionCategory.Evidence)],
        ["RunRecord"] = [..Envelope, new("/model", "SectionModel", ProtocolSectionCategory.Model),
            new("/budget", "SectionBudget", ProtocolSectionCategory.Policy),
            new("/usage", "SectionUsage", ProtocolSectionCategory.Policy),
            new("/participants", "SectionMembers", ProtocolSectionCategory.Members),
            new("/dispatchClosure", "SectionDispatchClosure", ProtocolSectionCategory.Evidence),
            new("/submission", "SectionSubmission", ProtocolSectionCategory.Evidence),
            new("/failureReason", "SectionResults", ProtocolSectionCategory.Evidence)],
        ["CoordinationRecord"] = [..Envelope, new("/coordinationId", "SectionCoordinationId", ProtocolSectionCategory.Identity),
            new("/scopeId", "SectionCoordinationScope", ProtocolSectionCategory.Identity),
            new("/snapshot", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/ownerGroupSnapshot", "SectionOwnerGroupSnapshot", ProtocolSectionCategory.Version),
            new("/tasks", "SectionCoordinationTasks", ProtocolSectionCategory.Members),
            new("/trace", "SectionCoordinationTrace", ProtocolSectionCategory.Evidence),
            new("/coverage", "SectionCoordinationCoverage", ProtocolSectionCategory.Evidence)],
        ["CoordinationWorkerObservation"] = [new("/coordinationId", "SectionCoordinationId", ProtocolSectionCategory.Identity),
            new("/workspaceId", "SectionWorkspace", ProtocolSectionCategory.Identity),
            new("/artifact", "SectionArtifacts", ProtocolSectionCategory.Evidence)],
        ["CheckReceipt"] = [..Envelope, new("/checkerId", "SectionCheckerRule", ProtocolSectionCategory.Policy),
            new("/evidence", "SectionEvidence", ProtocolSectionCategory.Evidence)],
        ["EvalSuite"] = [..Envelope, new("/cases", "SectionEvaluation", ProtocolSectionCategory.Policy)],
        ["EvaluationRegistration"] = [..Envelope, new("/spec", "SectionSpec", ProtocolSectionCategory.Version),
            new("/lockedAt", "SectionRegistration", ProtocolSectionCategory.Evidence),
            new("/observation", "SectionEvidence", ProtocolSectionCategory.Evidence),
            new("/suite", "SectionEvaluation", ProtocolSectionCategory.Policy),
            new("/policy", "SectionPolicy", ProtocolSectionCategory.Policy),
            new("/snapshot", "SectionSnapshotId", ProtocolSectionCategory.Version)],
        ["EvalReport"] = [..Envelope, new("/suite", "SectionEvaluation", ProtocolSectionCategory.Policy),
            new("/registration", "SectionRegistration", ProtocolSectionCategory.Evidence),
            new("/pairedPlan", "SectionPairedPlan", ProtocolSectionCategory.Policy),
            new("/snapshot", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/trials", "SectionResults", ProtocolSectionCategory.Evidence)],
        ["AcceptancePolicy"] = [..Envelope, new("/suite", "SectionEvaluation", ProtocolSectionCategory.Policy),
            new("/requiredChecks", "SectionChecks", ProtocolSectionCategory.Policy),
            new("/hardChecks", "SectionChecks", ProtocolSectionCategory.Policy)],
        ["EvalDecision"] = [..Envelope, new("/purpose", "SectionPurpose", ProtocolSectionCategory.Policy), new("/report", "SectionEvidence", ProtocolSectionCategory.Evidence),
            new("/policy", "SectionPolicy", ProtocolSectionCategory.Policy),
            new("/decision", "SectionResults", ProtocolSectionCategory.Evidence)],
        ["PairedPlan"] = [..Envelope, new("/spec", "SectionSpec", ProtocolSectionCategory.Version), new("/baseline", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/candidate", "SectionSnapshotId", ProtocolSectionCategory.Version),
            new("/suite", "SectionEvaluation", ProtocolSectionCategory.Policy),
            new("/pairs", "SectionInputs", ProtocolSectionCategory.Parameters),
            new("/model", "SectionModel", ProtocolSectionCategory.Model),
            new("/budget", "SectionBudget", ProtocolSectionCategory.Policy),
            new("/requiredChecks", "SectionChecks", ProtocolSectionCategory.Policy)],
        ["PairedReport"] = [..Envelope, new("/pairs", "SectionResults", ProtocolSectionCategory.Evidence),
            new("/quality", "SectionEvaluation", ProtocolSectionCategory.Evidence),
            new("/resources", "SectionUsage", ProtocolSectionCategory.Policy),
            new("/decision", "SectionResults", ProtocolSectionCategory.Evidence)],
    };

    private static readonly HashSet<string> Tracked = SectionsByKind.Values.SelectMany(specs => specs)
        .Select(spec => spec.Pointer).ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> TrackedParents = Tracked.SelectMany(Ancestors).ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<ProtocolSection> Build(string text, string? documentKind = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        var map = new Dictionary<string, FieldSpan>(StringComparer.Ordinal);
        var stack = new Stack<Scope>();
        string? foundKind = null;
        string? foundAgentType = null;
        string? pendingPath = null;
        FieldSpan? pendingField = null;
        int lastEnd = 0;
        var reader = new Utf8JsonReader(utf8);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return [];
            stack.Push(new Scope("", null));
            int tokens = 0;
            while (reader.Read() && stack.Count > 0)
            {
                if ((tokens++ & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                int end = (int)reader.BytesConsumed;
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        pendingPath = null;
                        pendingField = null;
                        if (stack.Peek().ObjectPath is { } prefix && ReadString(ref reader) is { } key)
                        {
                            string pointer = prefix + "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                            if (Tracked.Contains(pointer) || TrackedParents.Contains(pointer)) pendingPath = pointer;
                            if (Tracked.Contains(pointer) && !map.ContainsKey(pointer))
                            {
                                int start = (int)reader.TokenStartIndex;
                                pendingField = new FieldSpan(start, start + reader.ValueSpan.Length + 2);
                                map.Add(pointer, pendingField);
                            }
                        }
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        if (stack.Pop().Field is { } closed) closed.End = end;
                        break;
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        string? path = reader.TokenType == JsonTokenType.StartObject && pendingPath is { } parent &&
                                       TrackedParents.Contains(parent) ? parent : null;
                        stack.Push(new Scope(path, pendingField));
                        pendingPath = null;
                        pendingField = null;
                        break;
                    default:
                        if (pendingField is not null) pendingField.End = end;
                        if (pendingPath == "/kind" && reader.TokenType == JsonTokenType.String && foundKind is null)
                            foundKind = ReadString(ref reader);
                        if (pendingPath is "/agentType" or "/effectiveConfiguration/agentType" &&
                            reader.TokenType == JsonTokenType.String && foundAgentType is null)
                            foundAgentType = ReadString(ref reader);
                        pendingPath = null;
                        pendingField = null;
                        break;
                }
                lastEnd = end;
            }
        }
        catch (JsonException)
        {
            // Keep only real tokens from this buffer. An open value extends to the last readable token.
            foreach (Scope scope in stack)
                if (scope.Field is { } unfinished) unfinished.End = Math.Max(unfinished.KeyEnd, lastEnd);
        }

        string? kind = foundKind ?? documentKind;
        if (kind is null || !SectionsByKind.TryGetValue(kind, out var specs)) return [];
        cancellationToken.ThrowIfCancellationRequested();
        var fields = specs.Where(spec => (!spec.CoordinationOnly || foundAgentType == "super-agent") && map.ContainsKey(spec.Pointer))
            .Select(spec => (Spec: spec, Span: map[spec.Pointer]))
            .OrderBy(field => field.Span.Start).ToArray();
        var offsets = ToUtf16(utf8, fields.SelectMany(field => new[] { field.Span.Start, field.Span.KeyEnd, field.Span.End }));
        return fields.Select(field => new ProtocolSection(field.Spec.Pointer, field.Spec.Key, field.Spec.Category,
            offsets[field.Span.Start], offsets[field.Span.KeyEnd] - offsets[field.Span.Start], offsets[field.Span.End],
            field.Spec.Pointer.Count(c => c == '/') - 1)).ToArray();
    }

    private static Dictionary<int, int> ToUtf16(byte[] utf8, IEnumerable<int> offsets)
    {
        var result = new Dictionary<int, int>();
        int bytes = 0, characters = 0;
        foreach (int offset in offsets.Distinct().Order())
        {
            characters += Encoding.UTF8.GetCharCount(utf8.AsSpan(bytes, offset - bytes));
            result.Add(offset, characters);
            bytes = offset;
        }
        return result;
    }

    private static string? ReadString(ref Utf8JsonReader reader)
    {
        try { return reader.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static IEnumerable<string> Ancestors(string pointer)
    {
        int end = pointer.LastIndexOf('/');
        while (end > 0)
        {
            yield return pointer[..end];
            end = pointer.LastIndexOf('/', end - 1);
        }
    }
}
