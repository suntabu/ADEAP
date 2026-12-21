using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AdeapEditor.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private PackageTreeDisplay? _packageTree;

    public IReadOnlyList<AdeapPackageTreeNode> PackageTree => _packageTree?.Roots ?? [];
    public string PackageContextTitle => _packageTree?.Title() ?? "";
    public string SelectedPackageFileContext => SelectedPackageTreeNode?.Context ?? "";
    public bool IsSelectedPackageSourceArchive => SelectedPackageTreeNode?.IsSourceArchive == true;

    public AdeapPackageTreeNode? SelectedPackageTreeNode
    {
        get => _packageTree is { } tree && _selectedPackageFile is { } file
            ? tree.Files.GetValueOrDefault(file.Document.Snapshot.FilePath) : null;
        set
        {
            if (value?.File is { } file)
                SelectedPackageFile = file;
        }
    }

    private void RebuildPackageTree()
    {
        if (_package is not { } package)
            _packageTree = null;
        else
        {
            string identity = package.EntryFile.Document.Snapshot.FilePath;
            var expansion = _packageTree is { } previous && ReferencePathComparer.Equals(previous.Identity, identity)
                ? previous.Roots.SelectMany(node => node.DescendantsAndSelf())
                    .Where(node => node.Children.Count > 0).ToDictionary(node => node.Key, node => node.IsExpanded)
                : new Dictionary<string, bool>();
            _packageTree = new PackageTreeBuilder(package, expansion, _localize).Build(identity);
        }

        OnPropertyChanged(nameof(PackageTree));
        OnPropertyChanged(nameof(PackageContextTitle));
    }

    private void SynchronizePackageTreeSelection()
    {
        for (AdeapPackageTreeNode? ancestor = SelectedPackageTreeNode?.Parent; ancestor is not null; ancestor = ancestor.Parent)
            ancestor.IsExpanded = true;
        OnPropertyChanged(nameof(SelectedPackageTreeNode));
        OnPropertyChanged(nameof(SelectedPackageFileContext));
        OnPropertyChanged(nameof(IsSelectedPackageSourceArchive));
    }

    private void RefreshPackageTreeLocalization()
    {
        foreach (AdeapPackageTreeNode node in PackageTree.SelectMany(root => root.DescendantsAndSelf()))
            node.RefreshLocalization();
        OnPropertyChanged(nameof(PackageContextTitle));
        OnPropertyChanged(nameof(SelectedPackageFileContext));
    }

    private sealed record PackageTreeDisplay(string Identity, Func<string> Title, IReadOnlyList<AdeapPackageTreeNode> Roots,
        IReadOnlyDictionary<string, AdeapPackageTreeNode> Files);

    private sealed class PackageTreeBuilder(PackageDisplay package, IReadOnlyDictionary<string, bool> expansion,
        Func<string, string> localize)
    {
        private readonly ILookup<string, AdeapPackageReference> _references =
            package.Data.References.Where(reference => reference.TargetPath is not null)
                .ToLookup(reference => reference.FromPath, ReferencePathComparer);
        private readonly Dictionary<string, AdeapPackageFileViewModel> _files =
            package.Files.ToDictionary(file => file.Document.Snapshot.FilePath, ReferencePathComparer);
        private readonly Dictionary<string, AdeapPackageTreeNode> _placed = new(ReferencePathComparer);

        public PackageTreeDisplay Build(string identity)
        {
            AdeapPackageFileViewModel? definition = FindFile(package.Data.DefinitionPath);
            AdeapPackageFileViewModel? manifest = FindFile(package.Data.ManifestPath);
            bool group = definition?.Kind == "AgentGroupDefinition" ||
                manifest?.Document.Value is { } manifestValue && Text(Property(manifestValue, "target"), "kind") == "group";
            string? name = ConfiguredName(definition);
            string? directory = Path.GetDirectoryName(identity);
            name ??= directory is null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            string Owner() => string.IsNullOrEmpty(name) ? Localize("PackageFiles") : name;

            var roots = new List<AdeapPackageTreeNode>();
            var configuration = new List<AdeapPackageTreeNode>();
            AddFile(configuration, definition, Owner, role: definition?.Document.Snapshot.CanEdit == true
                ? "PackageTreeEditableDefinition" : null);
            AddFile(configuration, manifest, Owner);
            var snapshots = package.Data.Snapshots.OrderByDescending(snapshot => snapshot.IsCurrent).ToArray();
            foreach (var snapshot in snapshots)
                AddSnapshot(configuration, Owner, snapshot.Path, snapshot.SnapshotId, snapshot.IsCurrent
                    ? "PackageTreeCurrentSnapshot" : "PackageTreeHistoricalSnapshot");
            AddBranch(roots, "configuration", () => Localize(group ? "PackageTreeGroupConfiguration" : "PackageTreeAgentConfiguration"),
                configuration, expanded: true);

            if (group)
                AddMembers(roots, definition, snapshots);

            var resources = new List<AdeapPackageTreeNode>();
            foreach (var file in package.Files.Where(file => file.Kind is "PromptRenderer" or "PromptTemplates" or "CheckerConfiguration" or "SpecRevision"))
                AddFile(resources, file, () => Localize("PackageTreeResources"),
                    role: file.Kind == "CheckerConfiguration" ? "PackageTreeReviewRule" : null);
            AddBranch(roots, "resources", () => Localize("PackageTreeResources"), resources, expanded: false);

            var other = new List<AdeapPackageTreeNode>();
            foreach (var file in package.Files)
                AddFile(other, file, Owner);
            AddBranch(roots, "other", () => Localize("PackageTreeOtherFiles"), other, expanded: true);
            return new PackageTreeDisplay(identity, Owner, roots, _placed);
        }

        private void AddMembers(List<AdeapPackageTreeNode> roots, AdeapPackageFileViewModel? definition,
            IReadOnlyList<AdeapPackageSnapshot> snapshots)
        {
            var live = MemberReferences(definition?.Document.Snapshot.FilePath, "/members/", "agent");
            var frozen = snapshots.SelectMany(snapshot =>
                MemberReferences(snapshot.Path, "/effectiveConfiguration/settings/members/", "snapshot"))
                .ToLookup(reference => reference.Label!, StringComparer.Ordinal);
            var members = new List<AdeapPackageTreeNode>();

            foreach (string memberId in live.Select(reference => reference.Label!)
                .Concat(frozen.Select(group => group.Key)).Distinct(StringComparer.Ordinal))
            {
                var liveReference = live.FirstOrDefault(reference => reference.Label == memberId);
                var liveFile = FindFile(liveReference?.TargetPath);
                string memberName = ConfiguredName(liveFile) ??
                    frozen[memberId].Select(reference => ConfiguredName(FindFile(Target(reference.TargetPath, "/sourceArchive"))))
                        .FirstOrDefault(name => name is not null) ?? memberId;
                bool isCoordinator = liveReference?.IsCoordinatorMember ?? frozen[memberId].Any(reference => reference.IsCoordinatorMember);
                string Owner() => isCoordinator ? string.Format(Localize("PackageTreeCoordinatorMember"), memberName) : memberName;
                var files = new List<AdeapPackageTreeNode>();
                AddFile(files, liveFile, Owner, role: liveFile?.Document.Snapshot.CanEdit == true ? "PackageTreeEditableDefinition" : null);
                foreach (var reference in frozen[memberId])
                {
                    var snapshotFile = FindFile(reference.TargetPath);
                    if (snapshotFile is not null)
                        AddSnapshot(files, Owner, reference.TargetPath, ReadText(snapshotFile, "snapshotId") ?? snapshotFile.FileName,
                            "PackageTreeSnapshot");
                }
                AddBranch(members, "member:" + memberId, Owner, files, expanded: true);
            }

            AddBranch(roots, "members", () => Localize("PackageTreeMembers"), members, expanded: true);
        }

        private void AddSnapshot(List<AdeapPackageTreeNode> branches, Func<string> owner, string? path, string snapshotId,
            string title)
        {
            if (FindFile(path) is not { Kind: "AgentSnapshot" } snapshot ||
                _placed.ContainsKey(snapshot.Document.Snapshot.FilePath)) return;
            var archives = new List<AdeapPackageTreeNode>();
            if (FindFile(Target(path, "/sourceArchive")) is { Kind: "AgentDefinition" or "AgentGroupDefinition", Document.Snapshot.CanEdit: false } archive)
                AddFile(archives, archive, owner, snapshotId, "PackageTreeSourceArchive");
            AddFile(branches, snapshot, owner, role: title, titleArgument: snapshotId, attachments: archives);
        }

        private IEnumerable<AdeapPackageReference> MemberReferences(string? path, string prefix, string field) =>
            path is null ? [] : _references[path].Where(reference => reference.Status == AdeapReferenceStatus.Verified &&
                !string.IsNullOrWhiteSpace(reference.Label) &&
                reference.JsonPointer.StartsWith(prefix, StringComparison.Ordinal) &&
                reference.JsonPointer.EndsWith("/" + field, StringComparison.Ordinal));

        private string? Target(string? path, string pointer) => path is null ? null :
            _references[path].FirstOrDefault(reference => reference.JsonPointer == pointer &&
                reference.Status == AdeapReferenceStatus.Verified)?.TargetPath;

        private AdeapPackageFileViewModel? FindFile(string? path) => path is null ? null : _files.GetValueOrDefault(path);

        private void AddFile(List<AdeapPackageTreeNode> children, AdeapPackageFileViewModel? file, Func<string> owner,
            string? snapshotId = null, string? role = null, string? titleArgument = null,
            IReadOnlyList<AdeapPackageTreeNode>? attachments = null)
        {
            if (file is null || _placed.ContainsKey(file.Document.Snapshot.FilePath)) return;
            string Title() => role is null ? file.FileTypeLabel :
                titleArgument is null ? Localize(role) : string.Format(Localize(role), titleArgument);
            var node = new AdeapPackageTreeNode(file.Document.Snapshot.FilePath, Title, attachments ?? [], file,
                isExpanded: expansion.GetValueOrDefault(file.Document.Snapshot.FilePath, false),
                context: () => snapshotId is null ? $"{owner()} · {Title()}" : $"{owner()} · {snapshotId} · {Title()}",
                isSourceArchive: role == "PackageTreeSourceArchive");
            _placed.Add(file.Document.Snapshot.FilePath, node);
            children.Add(node);
        }

        private void AddBranch(List<AdeapPackageTreeNode> branches, string key, Func<string> title,
            IReadOnlyList<AdeapPackageTreeNode> children, bool expanded)
        {
            if (children.Count != 0)
                branches.Add(new AdeapPackageTreeNode(key, title, children, isExpanded: expansion.GetValueOrDefault(key, expanded)));
        }

        private string Localize(string key) => localize(MessagePrefix + key);

        private static string? ConfiguredName(AdeapPackageFileViewModel? file) => ReadText(file, "name");

        private static string? ReadText(AdeapPackageFileViewModel? file, string property) =>
            file?.Document.Value is { } document ? Text(document, property) : null;

        private static string? Text(JsonElement value, string property) =>
            Property(value, property) is { ValueKind: JsonValueKind.String } field && field.GetString() is { Length: > 0 } text
                ? text : null;

        private static JsonElement Property(JsonElement value, string property) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) ? field : default;
    }
}

public sealed class AdeapPackageTreeNode : ObservableObject
{
    private readonly Func<string> _title;
    private readonly Func<string>? _context;
    private bool _isExpanded;

    internal AdeapPackageTreeNode(string key, Func<string> title, IReadOnlyList<AdeapPackageTreeNode> children,
        AdeapPackageFileViewModel? file = null, bool isExpanded = false, Func<string>? context = null, bool isSourceArchive = false)
    {
        Key = key;
        _title = title;
        _context = context;
        _isExpanded = isExpanded;
        Children = children;
        File = file;
        IsSourceArchive = isSourceArchive;
        HasIssues = file?.HasIssues == true || children.Any(child => child.HasIssues);
        foreach (var child in children)
            child.Parent = this;
    }

    internal string Key { get; }
    internal AdeapPackageTreeNode? Parent { get; private set; }
    internal string Context => _context?.Invoke() ?? "";
    internal bool IsSourceArchive { get; }

    public string Title => _title();
    public string Tooltip => File is null ? Title : string.Join(Environment.NewLine,
        new[] { File.RelativePath, Context, File.Kind, File.StatusText }.Where(text => text.Length > 0));
    public bool IsFile => File is not null;
    public bool HasIssues { get; }
    public AdeapPackageFileViewModel? File { get; }
    public IReadOnlyList<AdeapPackageTreeNode> Children { get; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    internal IEnumerable<AdeapPackageTreeNode> DescendantsAndSelf()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var node in child.DescendantsAndSelf())
                yield return node;
    }

    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Tooltip));
    }
}
