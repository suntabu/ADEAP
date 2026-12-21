using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed class AdeapPackageFileViewModel : ObservableObject
{
    private const string MessagePrefix = "Localization.Adeap.";
    private readonly int _referenceIssues;
    private readonly Func<string, string> _localize;
    private readonly string _fileTypeKey;

    internal AdeapPackageFileViewModel(AdeapPackageDocument document, int referenceIssues,
        Func<string, string> localize)
    {
        Document = document;
        _referenceIssues = referenceIssues;
        _localize = localize;
        FileName = Path.GetFileName(document.RelativePath);
        _fileTypeKey = AdeapEditorViewModel.ResolveFileKind(document.Kind);
        DiagnosticRows = document.Validation.Diagnostics.Select(item => new AdeapDiagnosticViewModel(item, localize)).ToArray();
    }

    internal AdeapPackageDocument Document { get; }
    internal IReadOnlyList<AdeapDiagnosticViewModel> DiagnosticRows { get; }
    public string RelativePath => Document.RelativePath;
    public string Kind => Document.Kind;
    public string FileName { get; }
    public string FileTypeLabel => _localize(MessagePrefix + "File" + _fileTypeKey + "Title");
    public IBrush FileTypeBrush => ProtocolJsonEditor.GetSectionBrush(_fileTypeKey switch
    {
        "AgentDefinition" => "Capability",
        "AgentGroupDefinition" => "Members",
        "AgentSnapshot" or "EffectiveConfiguration" or "SnapshotChange" => "Version",
        "PromptRenderer" or "PromptTemplates" => "Prompt",
        "TaskPlan" or "EvalSuite" or "AcceptancePolicy" or "PairedPlan" or "CheckerConfiguration" => "Policy",
        "TaskCheckpoint" or "TaskResult" or "RunRecord" or "CheckReceipt" or "EvalReport" or "EvalDecision" or "PairedReport" => "Evidence",
        _ => "Identity",
    });
    public bool HasIssues => !Document.Validation.IsValid || _referenceIssues > 0;
    public string StatusText
    {
        get
        {
            string structure = Document.Validation.IsValid ? "" : _localize(MessagePrefix + "PackageSchemaInvalid");
            if (_referenceIssues == 0) return structure;
            string references = string.Format(_localize(MessagePrefix + "DocumentLinkIssues"), _referenceIssues);
            return structure.Length == 0 ? references : structure + " · " + references;
        }
    }

    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(FileTypeLabel));
        OnPropertyChanged(nameof(StatusText));
    }
}

public sealed class AdeapPackageSnapshotViewModel : ObservableObject
{
    private readonly Func<string, string> _localize;
    internal AdeapPackageSnapshotViewModel(AdeapPackageSnapshot snapshot, Func<string, string> localize)
    {
        Snapshot = snapshot;
        _localize = localize;
    }

    internal AdeapPackageSnapshot Snapshot { get; }
    public string DisplayName => Snapshot.IsCurrent
        ? string.Format(_localize("Localization.Adeap.SnapshotCurrent"), Snapshot.SnapshotId)
        : Snapshot.SnapshotId;

    internal void RefreshLocalization() => OnPropertyChanged(nameof(DisplayName));
}
