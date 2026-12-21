using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AdeapEditor.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    internal const int DependencyGraphTab = 4;
    internal const int WorkflowGraphTab = 5;

    [ObservableProperty] private IReadOnlyList<EditorDependencyNode> _dependencyNodes = [];
    [ObservableProperty] private IReadOnlyList<EditorDependencyEdge> _dependencyEdges = [];

    public bool HasDependencyGraph => DependencyNodes.Count != 0;

    private void RefreshDependencyGraph()
    {
        if (_package is not { } package)
        {
            DependencyNodes = [];
            DependencyEdges = [];
            OnPropertyChanged(nameof(HasDependencyGraph));
            return;
        }

        var fileLabels = PackageTree.SelectMany(root => root.DescendantsAndSelf()
                .Where(node => node.File is not null)
                .Select(node => (File: node.File!, Title: root.Key == "members" ? node.Context : node.Title)))
            .ToDictionary(item => item.File, item => item.Title);
        var nodes = package.Files.Select(file => new EditorDependencyNode(file.Document.Snapshot.FilePath,
            fileLabels.GetValueOrDefault(file, file.FileTypeLabel), file.RelativePath, true)
            { DisplaySubtitle = file.FileName }).ToList();
        var byPath = nodes.ToDictionary(node => node.Key, ReferencePathComparer);
        var edges = new List<EditorDependencyEdge>(package.Data.References.Count);

        foreach (AdeapPackageReference reference in package.Data.References)
        {
            if (!byPath.TryGetValue(reference.FromPath, out var source)) continue;
            string status = _localize(ReferenceStatusKey(reference.Status));
            var target = reference.TargetPath is { } path ? byPath.GetValueOrDefault(path) : null;
            if (target is null)
            {
                target = new EditorDependencyNode("unresolved:" + edges.Count,
                    reference.Uri.Length == 0 ? _localize(MessagePrefix + "DependencyUnresolved") : reference.Uri,
                    status, false);
                nodes.Add(target);
            }
            bool verified = reference.Status == AdeapReferenceStatus.Verified;
            string tooltip = verified
                ? reference.JsonPointer
                : reference.JsonPointer + Environment.NewLine + status;
            edges.Add(new EditorDependencyEdge(source.Key, target.Key, reference.JsonPointer, verified, tooltip));
        }

        DependencyNodes = nodes;
        DependencyEdges = edges;
        OnPropertyChanged(nameof(HasDependencyGraph));
    }

    internal Task<bool> OpenDependencyNodeAsync(EditorDependencyNode node) =>
        node.CanOpen && DependencyNodes.Contains(node) ? OpenDependencyLocationAsync(node.Key, null) : Task.FromResult(false);

    internal Task<bool> OpenDependencyEdgeAsync(EditorDependencyEdge edge) =>
        DependencyEdges.Contains(edge) ? OpenDependencyLocationAsync(edge.SourceKey, edge.Label) : Task.FromResult(false);

    private async Task<bool> OpenDependencyLocationAsync(string path, string? pointer)
    {
        if (_disposed || IsBusy || _movingInHistory ||
            PackageFiles.FirstOrDefault(file => ReferencePathComparer.Equals(file.Document.Snapshot.FilePath, path)) is not { } file)
            return false;

        bool changeFile = !ReferencePathComparer.Equals(path, DocumentPath);
        if (HasStructuredChanges || IsDirty && (changeFile || pointer is not null))
        {
            SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceDirtyBlocked");
            return false;
        }

        EditorVisit? previous = CurrentVisit();
        if (changeFile) SelectPackageFile(file);
        return await CompleteSourceJumpAsync(previous, pointer is null ? null : pointer + "/uri", pointer);
    }
}

public sealed record EditorDependencyNode(string Key, string Title, string Subtitle, bool CanOpen)
{
    public string DisplaySubtitle { get; init; } = Subtitle;
}

public sealed record EditorDependencyEdge(string SourceKey, string TargetKey, string Label, bool IsVerified, string Tooltip);
