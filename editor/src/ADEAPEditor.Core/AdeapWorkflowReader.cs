using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdeapEditor.Core;

internal sealed record AdeapWorkflowPlanData(string Path, string Digest, string SnapshotPath, JsonElement Plan, JsonElement Execution,
    IReadOnlyDictionary<string, string> MemberNames, AdeapWorkflowRunData? Run, bool RunUnavailable);

internal sealed record AdeapWorkflowRunData(string Path, JsonElement Record, IReadOnlyList<AdeapWorkflowEventData> Events);

internal sealed record AdeapWorkflowEventData(JsonElement Record, JsonElement? Receipt);

/// <summary>Loads recorded workflow inputs without executing plans or assigning an acceptance verdict.</summary>
internal sealed class AdeapWorkflowReader(string root, CancellationToken token)
{
    private const int MaxDiscoveryFiles = 512;
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const int MaxReadBytes = 24 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly AdeapDocumentValidator _validator = new();
    private readonly Dictionary<string, LocalJson?> _loaded = new(PathComparer);
    private int _readBytes;

    internal async Task<IReadOnlyList<AdeapWorkflowPlanData>> ReadAsync(AdeapAgentPackage package, AdeapPackageSnapshot snapshot)
    {
        var version = package.Documents.FirstOrDefault(item => PathComparer.Equals(item.Snapshot.FilePath, snapshot.Path));
        if (!snapshot.IsEffectiveVerified || version is not { Value: { } frozen, Digest: { } snapshotDigest })
            return [];
        string tasks = Path.Combine(root, "tasks");
        if (!Directory.Exists(tasks)) return [];
        if (AdeapAgentPackageLoader.HasReparsePoint(tasks)) throw new IOException();

        var files = new List<LocalJson>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        int candidates = 0;
        foreach (string path in Directory.EnumerateFiles(tasks, "*.json", options))
        {
            token.ThrowIfCancellationRequested();
            if (++candidates > MaxDiscoveryFiles) throw new IOException();
            if (await ReadDocumentAsync(path).ConfigureAwait(false) is { Kind: "TaskPlan" or "TaskResult" } file)
                files.Add(file);
        }

        JsonElement config = Field(frozen, "effectiveConfiguration");
        JsonElement settings = Field(config, "settings");
        JsonElement policy = Field(settings, "policy");
        bool isGroup = Text(Field(frozen, "target"), "kind") == "group";
        JsonElement[] pinnedMembers = Items(settings, "members")
            .Where(member => Text(member, "role") != AdeapAgentPackageLoader.CoordinatorRole).ToArray();
        string configurationDigest = AdeapJsonDigest.Compute(config);
        var loadedSnapshots = package.Documents.Where(item => item.Kind == "AgentSnapshot")
            .ToDictionary(item => item.Snapshot.FilePath, PathComparer);
        var namesByIdentity = package.Documents.Where(item => item.Kind == "AgentDefinition" && item.Validation.IsValid)
            .Select(item => (Id: Text(item.Value ?? default, "agentId"), Name: Text(item.Value ?? default, "name")))
            .Where(item => item.Id.Length != 0 && item.Name.Length != 0)
            .ToLookup(item => item.Id, item => item.Name, StringComparer.Ordinal);
        var result = new List<AdeapWorkflowPlanData>();
        foreach (LocalJson plan in files.Where(item => item.Kind == "TaskPlan").OrderBy(item => item.Path, PathComparer))
        {
            token.ThrowIfCancellationRequested();
            JsonElement planValue = plan.Value;
            if (ReferencePath(plan, "targetSnapshot") is not { } target || !PathComparer.Equals(target, snapshot.Path) ||
                Text(Field(planValue, "targetSnapshot"), "digest") != snapshotDigest || !IsValid(plan))
                continue;

            var memberNames = new Dictionary<string, string>(StringComparer.Ordinal);
            bool membersValid = true;
            foreach (JsonElement member in Items(planValue, "members"))
            {
                string memberId = Text(member, "memberId");
                JsonElement snapshotRef = Field(member, "snapshot");
                string? memberPath = Resolve(plan.Path, snapshotRef);
                JsonElement pinnedRef = isGroup
                    ? Field(pinnedMembers.FirstOrDefault(pinned => Text(pinned, "memberId") == memberId), "snapshot")
                    : Field(planValue, "targetSnapshot");
                string pinnedPath = isGroup ? snapshot.Path : plan.Path;
                if (memberPath is null || !PathComparer.Equals(memberPath, Resolve(pinnedPath, pinnedRef)) ||
                    Text(snapshotRef, "digest") != Text(pinnedRef, "digest") ||
                    !loadedSnapshots.TryGetValue(memberPath, out var memberSnapshot) ||
                    memberSnapshot.Digest != Text(snapshotRef, "digest") || !memberNames.TryAdd(memberId,
                        namesByIdentity[Text(Field(memberSnapshot.Value ?? default, "target"), "id")].FirstOrDefault() ?? memberId))
                {
                    membersValid = false;
                    break;
                }
            }
            if (!membersValid || !memberNames.ContainsKey(Text(planValue, "submitBy")) ||
                (Text(planValue, "reviewer") is { Length: > 0 } reviewer && !memberNames.ContainsKey(reviewer)) ||
                Items(planValue, "delegations").Any(item => !memberNames.ContainsKey(Text(item, "from")) ||
                    !memberNames.ContainsKey(Text(item, "to"))))
                continue;

            var (run, unavailable) = await FindRunAsync(plan, files, snapshot.Path, snapshotDigest, configurationDigest)
                .ConfigureAwait(false);
            result.Add(new(plan.Path, plan.Digest, snapshot.Path, planValue, Field(policy, "execution"), memberNames, run, unavailable));
        }
        return result;
    }

    private async Task<(AdeapWorkflowRunData? Run, bool Unavailable)> FindRunAsync(LocalJson plan,
        IReadOnlyList<LocalJson> files, string snapshotPath, string snapshotDigest, string configurationDigest)
    {
        string taskId = Text(plan.Value, "taskId");
        bool unavailable = false;
        AdeapWorkflowRunData? latest = null;
        foreach (LocalJson result in files.Where(item => item.Kind == "TaskResult"))
        {
            token.ThrowIfCancellationRequested();
            string? planPath = ReferencePath(result, "plan");
            bool samePlan = PathComparer.Equals(planPath, plan.Path);
            bool sameTask = Text(result.Value, "taskId") == taskId;
            if (!samePlan && !sameTask) continue;
            if (!samePlan || !sameTask || Text(Field(result.Value, "plan"), "digest") != plan.Digest ||
                !PathComparer.Equals(ReferencePath(result, "snapshot"), snapshotPath) ||
                Text(Field(result.Value, "snapshot"), "digest") != snapshotDigest ||
                Text(result.Value, "actualConfigurationDigest") != configurationDigest || !IsValid(result) ||
                await ReadReferenceAsync(result, Field(result.Value, "run"), "RunRecord").ConfigureAwait(false) is not { } run ||
                Text(run.Value, "taskId") != taskId || Text(run.Value, "planDigest") != plan.Digest ||
                Text(run.Value, "snapshotDigest") != snapshotDigest ||
                Text(run.Value, "actualConfigurationDigest") != configurationDigest ||
                Text(run.Value, "inputDigest") != AdeapJsonDigest.Compute(Field(plan.Value, "input")) ||
                Text(run.Value, "initialStateDigest") != Text(Field(plan.Value, "initialState"), "digest") ||
                Text(run.Value, "outputDigest") != AdeapJsonDigest.Compute(Field(result.Value, "output")) ||
                !JsonElement.DeepEquals(Field(run.Value, "submission"), Field(result.Value, "submission")) ||
                Text(run.Value, "artifactSetDigest") != ArtifactSetDigest(result.Value))
            {
                unavailable = true;
                continue;
            }

            if (latest is not null && CompletedAt(latest.Record) >= CompletedAt(run.Value)) continue;
            var events = new List<AdeapWorkflowEventData>();
            foreach (JsonElement entry in Items(Field(run.Value, "workflowReview"), "events"))
            {
                LocalJson? receipt = await ReadReferenceAsync(run, Field(entry, "receipt"), "CheckReceipt").ConfigureAwait(false);
                events.Add(new(entry, receipt is not null && Text(receipt.Value, "taskId") == taskId &&
                    Text(receipt.Value, "artifactSetDigest") == ArtifactSetDigest(entry) &&
                    (Text(entry, "kind") != "review" || Text(receipt.Value, "checkId") == "workflow-review")
                    ? receipt.Value : null));
            }
            latest = new(run.Path, run.Value, events);
        }
        return (latest, unavailable && latest is null);
    }

    private async Task<LocalJson?> ReadReferenceAsync(LocalJson containing, JsonElement reference, string expectedKind)
    {
        string? path = Resolve(containing.Path, reference);
        if (path is null || await ReadDocumentAsync(path).ConfigureAwait(false) is not { } target ||
            target.Kind != expectedKind || target.Digest != Text(reference, "digest") || !IsValid(target))
            return null;
        return target;
    }

    private static DateTimeOffset CompletedAt(JsonElement record) =>
        DateTimeOffset.TryParse(Text(record, "completedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time : DateTimeOffset.MinValue;

    private static string ArtifactSetDigest(JsonElement record)
    {
        var ordered = Items(record, "artifacts").OrderBy(artifact => Utf8.GetBytes(Text(artifact, "path")),
            Comparer<byte[]>.Create((left, right) => left.AsSpan().SequenceCompareTo(right))).ToArray();
        return AdeapJsonDigest.Compute(JsonSerializer.SerializeToElement(ordered));
    }

    private bool IsValid(LocalJson file) => _validator.Validate(file.Source, token) is { IsValid: true } result &&
        result.Kind == file.Kind;

    private string? ReferencePath(LocalJson source, string field) => Resolve(source.Path, Field(source.Value, field));

    private string? Resolve(string containing, JsonElement reference) =>
        AdeapAgentPackageLoader.ResolveLocalReference(root, containing, Text(reference, "uri")).Path;

    private async Task<LocalJson?> ReadDocumentAsync(string path)
    {
        if (_loaded.TryGetValue(path, out LocalJson? existing)) return existing;
        token.ThrowIfCancellationRequested();
        LocalJson? result;
        try
        {
            if (AdeapAgentPackageLoader.HasReparsePoint(path)) return _loaded[path] = null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous);
            long size = stream.Length;
            if (size > MaxFileBytes) return _loaded[path] = null;
            if (size > MaxReadBytes - _readBytes) throw new IOException();
            _readBytes += (int)size;
            var bytes = new byte[(int)size];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            int offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            string source = Utf8.GetString(bytes, offset, bytes.Length - offset);
            using var parsed = JsonDocument.Parse(source);
            JsonElement value = parsed.RootElement;
            string digest = AdeapJsonDigest.Compute(value);
            string kind = Text(value, "kind");
            result = kind.Length == 0 ? null : new(path, source, value.Clone(), kind, digest);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or
            EndOfStreamException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
        {
            result = null;
        }
        return _loaded[path] = result;
    }

    internal static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string Text(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";

    internal static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    private sealed record LocalJson(string Path, string Source, JsonElement Value, string Kind, string Digest);
}
