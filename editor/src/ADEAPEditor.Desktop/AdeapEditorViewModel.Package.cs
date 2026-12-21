using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private PackageDisplay? _package;
    private AdeapPackageFileViewModel? _selectedPackageFile;
    private AdeapPackageSnapshotViewModel? _selectedPackageSnapshot;
    private SnapshotPreview? _preview;
    private long _previewVersion;

    internal string? DevelopmentManifest => _package?.Data.ManifestPath;
    public bool HasLiveRunner => true;
    public bool CanEvaluate => HasLiveRunner && CanOpen && !HasConflict && DevelopmentManifest is { } path &&
        _package?.Data.Documents.FirstOrDefault(d => d.Snapshot.FilePath == path)?.Value is { } manifest &&
        DevelopmentService.Supports(manifest);

    public bool HasPackage => _package is not null;
    public IReadOnlyList<AdeapPackageFileViewModel> PackageFiles => _package?.Files ?? [];
    public IReadOnlyList<AdeapPackageSnapshotViewModel> PackageSnapshots => _package?.Snapshots ?? [];
    public bool HasPackageIssues => _package?.Issues.Count > 0;
    public IReadOnlyList<string> PackageIssues => _package?.Issues.Select(issue => Format("Localization.Adeap.ReferenceIssue",
        Path.GetRelativePath(_package.Data.RootPath, issue.FromPath), issue.JsonPointer, issue.Uri,
        _localize(ReferenceStatusKey(issue.Status)))).ToArray() ?? [];

    public string PackageSummary => _package is not { } display ? "" :
        display.Issues.Count == 0 ? Format("Localization.Adeap.PackageFileCount", display.Files.Count) :
        Format("Localization.Adeap.PackageSummary", display.Files.Count, display.Issues.Count);

    public AdeapPackageFileViewModel? SelectedPackageFile
    {
        get => _selectedPackageFile;
        set
        {
            if (value is null || !CanOpen || ReferenceEquals(value, _selectedPackageFile) || !PackageFiles.Contains(value)) return;
            EditorVisit? previous = CurrentVisit();
            _activeAnchor = null;
            SelectPackageFile(value);
            PackageFileSelected?.Invoke();
            StoreVisit(previous);
        }
    }
    internal event Action? PackageFileSelected;

    public AdeapPackageSnapshotViewModel? SelectedPackageSnapshot
    {
        get => _selectedPackageSnapshot;
        set
        {
            if (value is null || !PackageSnapshots.Contains(value) || ReferenceEquals(value, _selectedPackageSnapshot)) return;
            EditorVisit? previous = CurrentVisit();
            _activeAnchor = null;
            _selectedPackageSnapshot = value;
            OnPropertyChanged();
            LoadSnapshotPreview();
            RefreshWorkflowPlans();
            StoreVisit(previous);
        }
    }

    public string EffectiveConfigurationText => _preview?.Configuration ?? "";
    public string EffectiveConfigurationOverview => _preview?.Overview is { } values
        ? Format("Localization.Adeap." + values.Key, values.Arguments) : "";
    public string PromptMaterialsText => _preview?.PromptMaterials ?? "";
    public string EffectiveViewStatus => _selectedPackageSnapshot is null ? _localize("Localization.Adeap.EffectiveNoSnapshot") :
        _preview is null ? _localize("Localization.Adeap.Busy") :
        _preview.Configuration.Length == 0 ? _localize("Localization.Adeap.EffectiveMissing") :
        Format(_preview.IsVerified ? "Localization.Adeap.EffectiveRecorded" : "Localization.Adeap.EffectiveUnverified", _preview.ConfigurationPath);
    public string PromptViewStatus => _selectedPackageSnapshot is not null && _preview is null ? _localize("Localization.Adeap.Busy") :
        string.IsNullOrEmpty(PromptMaterialsText) ? _localize("Localization.Adeap.PromptNoMaterials") :
        _localize(_preview!.IsVerified ? "Localization.Adeap.PromptRecorded" : "Localization.Adeap.PromptUnverified");
    internal Task PreviewTask { get; private set; } = Task.CompletedTask;

    public Task OpenPackageAsync(string path) => OpenPathAsync(path);

    private bool CanRefreshPackage => HasPackage && CanOpen;

    [RelayCommand(CanExecute = nameof(CanRefreshPackage))]
    private async Task RefreshPackageAsync()
    {
        if (!CanRefreshPackage) return;
        IsBusy = true;
        try
        {
            await ReloadPackageAsync(_lifetime.Token, DocumentPath);
            if (!_disposed) SetNotice(Notice.None);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { if (!_disposed) SetFailure(error); }
        finally { if (!_disposed) IsBusy = false; }
    }

    internal async Task ReloadAfterPublicationAsync()
    {
        await RefreshPackageAsync();
        if (PackageSnapshots.FirstOrDefault(item => item.Snapshot.IsCurrent) is { } current)
            SelectedPackageSnapshot = current;
    }

    private Task<PackageDisplay> ReadPackageAsync(string path, CancellationToken token, string? root = null, bool coordination = false) =>
        Task.Run(async () =>
        {
            var loader = new AdeapAgentPackageLoader();
            AdeapAgentPackage package = coordination ? await loader.OpenCoordinationAsync(path, root, token) :
                await loader.OpenAsync(path, root, token);
            var issues = package.References.Where(reference => reference.Status != AdeapReferenceStatus.Verified).ToArray();
            var fileIssueCounts = issues
                .SelectMany(issue => issue.TargetPath is { } target && !ReferencePathComparer.Equals(target, issue.FromPath)
                    ? new[] { issue.FromPath, target } : [issue.FromPath])
                .CountBy(path => path, ReferencePathComparer).ToDictionary(pair => pair.Key, pair => pair.Value, ReferencePathComparer);
            var files = package.Documents.Select(document => new AdeapPackageFileViewModel(document,
                fileIssueCounts.GetValueOrDefault(document.Snapshot.FilePath), _localize)).ToArray();
            var snapshots = package.Snapshots.Select(snapshot => new AdeapPackageSnapshotViewModel(snapshot, _localize)).ToArray();
            var entry = files.FirstOrDefault(file => file.Document.Snapshot.FilePath == package.DefinitionPath) ??
                        files.First();
            return new PackageDisplay(package, files, snapshots, issues, entry);
        }, token);

    private async Task ReloadPackageAsync(CancellationToken token, string? selectPath = null)
    {
        if (_package is not { } display) return;
        string? manifest = display.Data.ManifestPath;
        bool openedManifest = manifest is not null && (ReferencePathComparer.Equals(_entryPath, manifest) ||
            ReferencePathComparer.Equals(_entryPath, Path.GetDirectoryName(manifest)));
        bool canUseManifest = display.Data.Documents.Any(document => document.Snapshot.FilePath == manifest &&
            document.Kind == "AgentManifest" && document.Validation.IsValid) &&
            (openedManifest || display.Data.DefinitionPath is null || display.Data.References.Any(reference =>
                reference.FromPath == manifest && reference.JsonPointer == "/definition" && reference.Status == AdeapReferenceStatus.Verified));
        bool coordination = display.EntryFile.Document.Kind == "CoordinationRecord";
        string? entry = coordination ? display.EntryFile.Document.Snapshot.FilePath :
            canUseManifest ? manifest : display.Data.DefinitionPath;
        if (entry is null) return;
        PackageDisplay replacement = await ReadPackageAsync(entry, token, display.Data.RootPath, coordination);
        if (!_disposed) ApplyPackage(replacement, selectPath ?? DocumentPath, _selectedPackageSnapshot?.Snapshot.Path);
    }

    private void ApplyPackage(PackageDisplay? display, string? selectPath = null, string? snapshotPath = null)
    {
        _package = display;
        _selectedPackageFile = null;
        RebuildPackageTree();
        _selectedPackageSnapshot = display?.Snapshots.FirstOrDefault(candidate => candidate.Snapshot.Path == snapshotPath)
            ?? display?.Snapshots.FirstOrDefault(candidate => candidate.Snapshot.IsCurrent)
            ?? display?.Snapshots.FirstOrDefault();
        OnPropertyChanged(nameof(HasPackage));
        OnPropertyChanged(nameof(CanEvaluate));
        OnPropertyChanged(nameof(PackageFiles));
        OnPropertyChanged(nameof(PackageSnapshots));
        OnPropertyChanged(nameof(SelectedPackageSnapshot));
        RefreshPackageLocalization();
        if (display is not null)
            SelectPackageFile(display.Files.FirstOrDefault(file => file.Document.Snapshot.FilePath == selectPath) ?? display.EntryFile);
        else
        {
            SynchronizePackageTreeSelection();
            OnPropertyChanged(nameof(SelectedPackageFile));
        }
        LoadSnapshotPreview();
        RefreshWorkflowPlans();
        if (UsePackageSearch) RefreshSearch();
    }

    private void SelectPackageFile(AdeapPackageFileViewModel file)
    {
        _selectedPackageFile = file;
        SynchronizePackageTreeSelection();
        OnPropertyChanged(nameof(SelectedPackageFile));
        ApplySnapshot(file.Document.Snapshot, file);
    }

    private void LoadSnapshotPreview()
    {
        long version = ++_previewVersion;
        _preview = null;
        NotifyPreview();
        PreviewTask = _package is { } display && _selectedPackageSnapshot is { } snapshot
            ? LoadSnapshotPreviewAsync(display.Data, snapshot.Snapshot, version, _lifetime.Token)
            : Task.CompletedTask;
    }

    private async Task LoadSnapshotPreviewAsync(AdeapAgentPackage package, AdeapPackageSnapshot snapshot, long version, CancellationToken token)
    {
        try
        {
            SnapshotPreview preview = await Task.Run(() =>
            {
                SnapshotPreview result = SnapshotPreview.Read(package, snapshot);
                return result with
                {
                    Sections = BuildOutline(result.Configuration, "EffectiveConfiguration", token),
                    Links = BuildLinks(result.Configuration, result.ConfigurationFilePath, package, token, "/effectiveConfiguration"),
                };
            }, token).ConfigureAwait(false);
            await _dispatch(() =>
            {
                if (_disposed || version != _previewVersion) return;
                _preview = preview;
                NotifyPreview();
                if (!UsePackageSearch && _activeTab is 1 or 2) RefreshSearch();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void NotifyPreview()
    {
        OnPropertyChanged(nameof(EffectiveConfigurationText));
        OnPropertyChanged(nameof(EffectiveConfigurationOverview));
        OnPropertyChanged(nameof(EffectiveViewStatus));
        OnPropertyChanged(nameof(PromptMaterialsText));
        OnPropertyChanged(nameof(PromptViewStatus));
        OnPropertyChanged(nameof(EffectiveSections));
        SynchronizeEffectiveModules();
        if (_activeTab == 1) NotifyReferenceLinks();
        if (_activeTab == 1) NotifyFileOverview();
    }

    private void RefreshPackageLocalization()
    {
        OnPropertyChanged(nameof(PackageSummary));
        OnPropertyChanged(nameof(PackageIssues));
        OnPropertyChanged(nameof(HasPackageIssues));
        foreach (var file in PackageFiles) file.RefreshLocalization();
        foreach (var snapshot in PackageSnapshots) snapshot.RefreshLocalization();
        RefreshPackageTreeLocalization();
        RefreshDependencyGraph();
        RefreshWorkflowLocalization();
        NotifyPreview();
    }

    private static string ReferenceStatusKey(AdeapReferenceStatus status) => "Localization.Adeap.Reference" + status;

    private sealed record PackageDisplay(AdeapAgentPackage Data, IReadOnlyList<AdeapPackageFileViewModel> Files,
        IReadOnlyList<AdeapPackageSnapshotViewModel> Snapshots, IReadOnlyList<AdeapPackageReference> Issues, AdeapPackageFileViewModel EntryFile)
    {
        public (AdeapPackageSnapshotViewModel Snapshot, AdeapPackageDocument Document)[] ComparableSnapshots { get; } =
            FindComparableSnapshots(Data, Snapshots);
    }

    private sealed record PreviewOverview(string Key, object?[] Arguments);

    private sealed record SnapshotPreview(string Configuration, string ConfigurationPath, string PromptMaterials,
        PreviewOverview? Overview, bool IsVerified)
    {
        public IReadOnlyList<EditorOutlineItem> Sections { get; init; } = [];
        public IReadOnlyList<EditorReferenceLink> Links { get; init; } = [];
        public string ConfigurationFilePath { get; init; } = "";
        private static readonly JsonSerializerOptions JsonFormatting = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };

        public static SnapshotPreview Read(AdeapAgentPackage package, AdeapPackageSnapshot snapshot)
        {
            var byPath = package.Documents.ToDictionary(document => document.Snapshot.FilePath, ReferencePathComparer);
            if (!byPath.TryGetValue(snapshot.Path, out var frozen) || frozen.Value is not { ValueKind: JsonValueKind.Object } file ||
                !file.TryGetProperty("effectiveConfiguration", out var effective) || effective.ValueKind != JsonValueKind.Object)
                return new("", "", "", null, false);

            var references = package.References.ToLookup(reference => reference.FromPath, ReferencePathComparer);
            var visited = new HashSet<string>(ReferencePathComparer);
            var pending = new Stack<string>();
            pending.Push(snapshot.Path);
            var promptArtifacts = new List<(string Path, JsonElement Value)>();
            while (pending.TryPop(out string? current) && current is not null)
            {
                if (!visited.Add(current) || !byPath.TryGetValue(current, out var document)) continue;
                if (document.Kind is "PromptRenderer" or "PromptTemplates" && document.Value is { } raw)
                    promptArtifacts.Add((document.RelativePath, raw));
                foreach (var reference in references[current])
                {
                    if (reference.JsonPointer != "/sourceArchive" && reference.TargetPath is { } target) pending.Push(target);
                }
            }

            string promptText = promptArtifacts.Count == 0 ? "" : string.Join("\n\n", promptArtifacts
                .OrderBy(artifact => artifact.Path, StringComparer.Ordinal)
                .Select(artifact => artifact.Path + "\n" + JsonSerializer.Serialize(artifact.Value, JsonFormatting)));
            return new(JsonSerializer.Serialize(effective, JsonFormatting), frozen.RelativePath, promptText, DescribeSettings(effective),
                snapshot.IsEffectiveVerified)
            {
                ConfigurationFilePath = snapshot.Path
            };
        }

        private static PreviewOverview? DescribeSettings(JsonElement? value)
        {
            if (value is not { ValueKind: JsonValueKind.Object } file || !file.TryGetProperty("settings", out var settings)
                || settings.ValueKind != JsonValueKind.Object)
                return null;
            if (settings.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array)
            {
                var groups = members.EnumerateArray().ToLookup(
                    member => Text(member, "role") == AdeapAgentPackageLoader.CoordinatorRole,
                    member => Text(member, "memberId"));
                string[] executionMembers = groups[false].ToArray();
                return groups[true].Any()
                    ? new("EffectiveCoordinatedGroupOverview", [executionMembers.Length, string.Join(", ", executionMembers), string.Join(", ", groups[true])])
                    : new("EffectiveGroupOverview", [executionMembers.Length, string.Join(", ", executionMembers)]);
            }
            if (!settings.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object ||
                !model.TryGetProperty("binding", out var binding)) return null;
            int tools = settings.TryGetProperty("tools", out var toolList) && toolList.ValueKind == JsonValueKind.Array
                ? toolList.GetArrayLength() : 0;
            return new("EffectiveAgentOverview", [Text(model, "modelId"), Text(binding, "resourceId"), Text(binding, "version"),
                tools, Text(settings, "maxModelRounds")]);
        }

        private static string Text(JsonElement item, string property) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value.ToString() : "";
    }
}
