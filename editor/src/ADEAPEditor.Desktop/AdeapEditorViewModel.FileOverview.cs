using System;
using System.Collections.Generic;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private static readonly HashSet<string> DescribedFileKinds = new(StringComparer.Ordinal)
    {
        "AgentManifest", "AgentDefinition", "AgentGroupDefinition", "AgentSnapshot", "EffectiveConfiguration",
        "SnapshotChange", "TaskPlan", "TaskCheckpoint", "TaskResult", "RunRecord", "CheckReceipt",
        "CoordinationRecord", "CoordinationWorkerObservation",
        "EvalSuite", "EvalReport", "AcceptancePolicy", "EvalDecision", "PairedPlan", "PairedReport",
        "PromptRenderer", "PromptTemplates", "CheckerConfiguration", "SpecRevision"
    };

    private string? _sourceOverviewKind;

    public bool HasFileOverview => _activeTab switch
    {
        0 or 3 => HasDocument,
        1 => EffectiveConfigurationText.Length > 0,
        _ => false,
    };

    public string FileOverviewTitle => !HasFileOverview ? "" :
        ShowsSourceArchive ? _localize(MessagePrefix + "PackageTreeSourceArchive") :
        _localize(MessagePrefix + "File" + FileOverviewKind + "Title");
    public string FileOverviewHeading => !HasFileOverview ? "" :
        _activeTab == 1 && HasPackage ? Format(MessagePrefix + "PackageTreeFileContext", PackageContextTitle, FileOverviewTitle) :
        _activeTab is 0 or 3 && SelectedPackageFileContext.Length > 0 ? SelectedPackageFileContext : FileOverviewTitle;

    public string FileOverviewDescription => !HasFileOverview ? "" :
        ShowsSourceArchive
            ? _localize(MessagePrefix + "PackageTreeSourceArchiveDescription")
            : _localize(MessagePrefix + "File" + FileOverviewKind + "Description");

    private string FileOverviewKind => ResolveFileKind(_activeTab == 1 ? "EffectiveConfiguration" : _sourceOverviewKind);
    private bool ShowsSourceArchive => _activeTab is 0 or 3 && IsSelectedPackageSourceArchive;

    internal static string ResolveFileKind(string? kind) =>
        kind is not null && DescribedFileKinds.Contains(kind) ? kind : "Json";

    private void NotifyFileOverview()
    {
        OnPropertyChanged(nameof(HasFileOverview));
        OnPropertyChanged(nameof(FileOverviewTitle));
        OnPropertyChanged(nameof(FileOverviewHeading));
        OnPropertyChanged(nameof(FileOverviewDescription));
    }
}
