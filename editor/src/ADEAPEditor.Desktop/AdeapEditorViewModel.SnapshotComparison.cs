using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    public bool CanCompareSnapshots => !_disposed && !IsBusy && _package?.ComparableSnapshots.Length >= 2;
    public bool CanOpenComparisonMenu => CanCompare || CanCompareSnapshots;

    internal SnapshotComparison? GetSnapshotComparison()
    {
        if (!CanCompareSnapshots || _package is not { } package) return null;

        var choices = package.ComparableSnapshots
            .Select(candidate =>
            {
                var (snapshot, document) = candidate;
                JsonElement value = document.Value!.Value;
                string label = snapshot.Snapshot.IsEffectiveVerified
                    ? snapshot.DisplayName : Format(MessagePrefix + "DiffUnverifiedSnapshot", snapshot.DisplayName);
                return (
                    Item: new SnapshotComparisonItem(label, document.RelativePath, document.Snapshot.Source,
                        value.GetProperty("effectiveConfiguration")),
                    CreatedAt: value.GetProperty("createdAt").TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.MinValue,
                    snapshot.Snapshot.IsCurrent);
            })
            .OrderBy(choice => choice.CreatedAt)
            .ThenBy(choice => choice.Item.RelativePath, StringComparer.Ordinal)
            .ToArray();

        int current = Array.FindIndex(choices, choice => choice.IsCurrent);
        int right = current >= 0 ? current : choices.Length - 1;
        int left = right > 0 ? right - 1 : choices.Length - 1;
        var items = Array.AsReadOnly(choices.Select(choice => choice.Item).ToArray());
        return new(items, items[left], items[right]);
    }

    private static (AdeapPackageSnapshotViewModel Snapshot, AdeapPackageDocument Document)[] FindComparableSnapshots(
        AdeapAgentPackage package, IReadOnlyList<AdeapPackageSnapshotViewModel> snapshots)
    {
        if (snapshots.Count == 0) return [];
        var byPath = package.Documents
            .Where(document => document.Kind == "AgentSnapshot" && document.Validation.IsValid && document.Value is not null)
            .ToDictionary(document => document.Snapshot.FilePath, ReferencePathComparer);
        return snapshots.Where(snapshot => byPath.ContainsKey(snapshot.Snapshot.Path))
            .Select(snapshot => (snapshot, byPath[snapshot.Snapshot.Path]))
            .ToArray();
    }
}

internal sealed record SnapshotComparison(
    IReadOnlyList<SnapshotComparisonItem> Items, SnapshotComparisonItem Left, SnapshotComparisonItem Right);

internal sealed record SnapshotComparisonItem(
    string Label, string RelativePath, string FullJson, JsonElement EffectiveConfiguration)
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    internal string ReadText(bool fullJson)
    {
        if (fullJson) return FullJson;
        // Canonical ordering removes presentation-only differences while keeping array order.
        using var normalized = JsonDocument.Parse(AdeapJsonDigest.Canonicalize(EffectiveConfiguration));
        return JsonSerializer.Serialize(normalized.RootElement, IndentedJson);
    }
}
