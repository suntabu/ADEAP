using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel : ObservableObject, IDisposable
{
    private readonly AdeapDocumentStore _store;
    private readonly Func<string, CancellationToken, AdeapValidationResult> _validate;
    private readonly Func<Action, Task> _dispatch;
    private readonly Func<string, string> _localize;
    private readonly object _validationGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _validationStop;
    private AdeapDocumentSnapshot? _snapshot;
    private AdeapValidationResult? _validation;
    private Task _validationTask = Task.CompletedTask;
    private bool _applyingSnapshot;
    private bool _disposed;
    private Exception? _operationError;
    private string _failureKey = "";
    private Notice _notice;

    private enum Notice { None, Saved, Conflict, Failed }

    public AdeapEditorViewModel()
        : this(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            async action => await Dispatcher.UIThread.InvokeAsync(action))
    {
    }

    internal AdeapEditorViewModel(AdeapDocumentStore store,
        Func<string, CancellationToken, AdeapValidationResult> validate, Func<Action, Task> dispatch,
        Func<string, string>? localize = null)
    {
        _store = store;
        _validate = validate;
        _dispatch = dispatch;
        _localize = localize ?? L10n.T;
    }

    [ObservableProperty] private string _source = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isValidating;
    [ObservableProperty] private bool _hasConflict;
    [ObservableProperty] private string _conflictSource = "";
    [ObservableProperty] private bool _isValidationCurrent;
    [ObservableProperty] private IReadOnlyList<AdeapDiagnosticViewModel> _diagnostics = [];

    public string DocumentPath => _snapshot?.FilePath ?? "";
    public string SchemaDigest => _validation?.SchemaDigest ?? "";
    public bool HasSchemaDigest => SchemaDigest.Length > 0;
    public GridLength DiagnosticsRowHeight => Diagnostics.Count == 0 ? new(0) : new(64);
    public bool HasDocument => _snapshot is not null;
    public bool IsDirty => _snapshot is not null && (Source != _snapshot.Source || HasStructuredChanges);
    public bool IsReadOnly => _snapshot?.CanEdit != true || IsBusy;
    public bool CanOpen => !_disposed && !IsBusy && !IsDirty && !_movingInHistory;
    public bool CanSave => !_disposed && !IsBusy && !_structuredBusy && _snapshot?.CanEdit == true && IsDirty && !HasConflict;
    public bool CanValidate => !_disposed && HasDocument && !IsBusy;
    public bool CanDiscardReload => !_disposed && HasDocument && !IsBusy && !_structuredBusy;
    public string ReloadLabel => _localize(MessagePrefix + (IsDirty ? "DiscardReload" : "ReloadFile"));
    public bool CanCompare => HasDocument && !IsBusy && !HasStructuredChanges;
    public long DocumentVersion { get; private set; }
    internal Task ValidationTask => _validationTask;

    public string DocumentState => IsBusy ? _localize("Localization.Adeap.Busy") :
        IsDirty ? _localize("Localization.Adeap.Modified") :
        HasDocument && IsReadOnly ? _localize("Localization.Adeap.ReadOnly") : "";

    public string ValidationStatus => !HasDocument ? _localize("Localization.Adeap.NoDocument") :
        IsValidating ? _localize("Localization.Adeap.Validating") :
        !IsValidationCurrent ? _localize("Localization.Adeap.NotValidated") :
        _validation?.IsValid == true ? _localize("Localization.Adeap.Valid") :
        Format("Localization.Adeap.IssueCount", Diagnostics.Count);

    public bool HasNotice => _notice != Notice.None;
    public bool HasOperationError => _notice is Notice.Conflict or Notice.Failed;
    public string OperationTechnicalDetails => _operationError?.ToString() ?? "";
    public bool HasOperationTechnicalDetails => _operationError is not null;
    public string OperationText => _notice switch
    {
        Notice.Saved => _localize("Localization.Adeap.Saved"),
        Notice.Conflict => _localize("Localization.Adeap.Conflict"),
        Notice.Failed => Format("Localization.Adeap.OperationFailed", _failureKey.Length > 0
            ? _localize(_failureKey) : _operationError is { } error
                ? AdeapEditorMessages.Operation(error, _localize) : _localize("Localization.Adeap.ErrorUnknown")),
        _ => "",
    };

    partial void OnSourceChanged(string value)
    {
        if (_applyingSnapshot || _disposed) return;
        if (_notice == Notice.Saved) SetNotice(Notice.None);
        NotifyDocumentState();
        ScheduleValidation(delay: true);
        RefreshNavigationForSourceChange();
    }

    partial void OnIsBusyChanged(bool value) => NotifyStructured();
    partial void OnHasConflictChanged(bool value) => NotifyDocumentState();
    partial void OnIsValidatingChanged(bool value) => OnPropertyChanged(nameof(ValidationStatus));
    partial void OnIsValidationCurrentChanged(bool value) => OnPropertyChanged(nameof(ValidationStatus));
    partial void OnDiagnosticsChanged(IReadOnlyList<AdeapDiagnosticViewModel> value) => OnPropertyChanged(nameof(DiagnosticsRowHeight));

    public Task OpenPathAsync(string path) => OpenEntryAsync(path, recordNavigation: true);

    private async Task<bool> OpenEntryAsync(string path, bool recordNavigation, string? requestedDocumentPath = null,
        string? expectedPlanDigest = null)
    {
        if (_disposed || IsBusy || IsDirty || (recordNavigation && _movingInHistory) || string.IsNullOrWhiteSpace(path))
            return false;
        EditorVisit? previous = recordNavigation ? CurrentVisit() : null;
        IsBusy = true;
        try
        {
            CancellationToken token = _lifetime.Token;
            var opened = await Task.Run(async () =>
            {
                string entry = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                string file = Path.GetFileName(entry);
                bool packageEntry = expectedPlanDigest is null &&
                    (Directory.Exists(entry) || string.Equals(file, "agent.manifest.json", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(file, "agent.definition.json", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(Path.Combine(Path.GetDirectoryName(entry)!, "agent.manifest.json"))));
                if (!packageEntry)
                {
                    var source = await _store.OpenAsync(entry, token);
                    if (expectedPlanDigest is null && IsCoordinationRecord(source.Source))
                    {
                        PackageDisplay record = await ReadPackageAsync(entry, token, coordination: true);
                        var selectedRecord = requestedDocumentPath is null ? record.EntryFile :
                            record.Files.FirstOrDefault(candidate => ReferencePathComparer.Equals(candidate.Document.Snapshot.FilePath, requestedDocumentPath)) ??
                            throw new AdeapDocumentException("document.history_file_missing");
                        return (Entry: entry, Snapshot: selectedRecord.Document.Snapshot, Package: (PackageDisplay?)record);
                    }
                    if (requestedDocumentPath is not null && !ReferencePathComparer.Equals(source.FilePath, requestedDocumentPath))
                        throw new AdeapDocumentException("document.history_file_missing");
                    if (expectedPlanDigest is not null)
                    {
                        string? digest;
                        try { digest = AdeapJsonDigest.Compute(source.Source); }
                        catch (JsonException) { digest = null; }
                        if (digest != expectedPlanDigest) throw new AdeapDocumentException("document.workflow_plan_changed");
                    }
                    return (Entry: entry, Snapshot: source, Package: (PackageDisplay?)null);
                }

                PackageDisplay display = await ReadPackageAsync(entry, token);
                AdeapPackageFileViewModel selected = requestedDocumentPath is null ? display.EntryFile :
                    display.Files.FirstOrDefault(candidate => ReferencePathComparer.Equals(candidate.Document.Snapshot.FilePath, requestedDocumentPath)) ??
                    throw new AdeapDocumentException("document.history_file_missing");
                return (Entry: entry, Snapshot: selected.Document.Snapshot, Package: (PackageDisplay?)display);
            }, token);
            if (_disposed) return false;
            _entryPath = opened.Entry;
            _activeAnchor = null;
            ApplyPackage(opened.Package, opened.Snapshot.FilePath);
            if (opened.Package is null) ApplySnapshot(opened.Snapshot);
            SetNotice(Notice.None);
            if (recordNavigation)
            {
                if (_activeTab is 1 or 2 || (opened.Package is null && _activeTab is (DependencyGraphTab or WorkflowGraphTab)))
                    RequestTab(0);
                StoreVisit(previous);
                await RecordSuccessfulOpenAsync(opened.Entry);
            }
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { if (!_disposed) SetFailure(error); }
        finally { if (!_disposed) IsBusy = false; }
        return false;
    }

    private static bool IsCoordinationRecord(string source)
    {
        try
        {
            using var document = JsonDocument.Parse(source);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("kind", out JsonElement kind) &&
                kind.ValueKind == JsonValueKind.String && kind.ValueEquals("CoordinationRecord");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave || _snapshot is null) return;
        if (!await ApplyStructuredDraftAsync() || !CanSave || _disposed) return;
        IsBusy = true;
        try
        {
            AdeapDocumentSnapshot original = _snapshot;
            string source = Source;
            CancellationToken token = _lifetime.Token;
            AdeapSaveResult result = await Task.Run(() => _store.SaveAsync(original, source, token), token);
            if (_disposed) return;
            if (result.Status == AdeapSaveStatus.Conflict)
            {
                ConflictSource = result.Snapshot.Source;
                HasConflict = true;
                SetNotice(Notice.Conflict);
            }
            else if (result.Status == AdeapSaveStatus.Saved)
            {
                ApplySnapshot(result.Snapshot);
                SetNotice(Notice.Saved);
                if (_package is not null)
                {
                    try { await ReloadPackageAsync(token); }
                    catch (Exception error) when (IsFileError(error))
                    {
                        if (!_disposed) SetNotice(Notice.Failed, error, "Localization.Adeap.PackageSavedRefreshFailed");
                    }
                }
            }
            else SetNotice(Notice.Failed, failureKey: "Localization.Adeap.ReadOnly");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { if (!_disposed) SetFailure(error); }
        finally { if (!_disposed) IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanDiscardReload))]
    private async Task DiscardReloadAsync()
    {
        if (!CanDiscardReload || _snapshot is null) return;
        IsBusy = true;
        try
        {
            string path = _snapshot.FilePath;
            CancellationToken token = _lifetime.Token;
            if (_package is not null) await ReloadPackageAsync(token, path);
            else
            {
                AdeapDocumentSnapshot snapshot = await Task.Run(() => _store.OpenAsync(path, token), token);
                if (_disposed) return;
                ApplySnapshot(snapshot);
            }
            if (!_disposed) SetNotice(Notice.None);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { if (!_disposed) SetFailure(error); }
        finally { if (!_disposed) IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanValidate))]
    private Task ValidateAsync()
    {
        if (!CanValidate) return Task.CompletedTask;
        if (_selectedPackageFile is { Document.Snapshot.CanEdit: false } file && file.Document.Snapshot.FilePath == DocumentPath)
        {
            ApplyValidation(file.Document.Validation, file.DiagnosticRows);
            return Task.CompletedTask;
        }
        ScheduleValidation(delay: false);
        return _validationTask;
    }

    private void ApplySnapshot(AdeapDocumentSnapshot snapshot, AdeapPackageFileViewModel? packageFile = null)
    {
        if (HasStructuredChanges) ReplaceStructuredFields([], null);
        if (DocumentPath != snapshot.FilePath)
        {
            _selectedStructuredSection = null;
            _sourceOverviewKind = null;
        }
        if (packageFile?.Document.Kind is { Length: > 0 } kind) _sourceOverviewKind = kind;
        _snapshot = snapshot;
        _applyingSnapshot = true;
        try { Source = snapshot.Source; }
        finally { _applyingSnapshot = false; }
        HasConflict = false;
        ConflictSource = "";
        NotifyDocumentState();
        if (packageFile is not null && !snapshot.CanEdit)
        {
            CancelValidation();
            ApplyValidation(packageFile.Document.Validation, packageFile.DiagnosticRows);
            _validationTask = Task.CompletedTask;
        }
        else ScheduleValidation(delay: false);
        RefreshSourceNavigation();
        NotifyModuleNavigation();
        NotifyFileOverview();
        if (!UsePackageSearch) RefreshSearch();
    }

    private void CancelValidation()
    {
        DocumentVersion++;
        lock (_validationGate) _validationStop?.Cancel();
    }

    private void ApplyValidation(AdeapValidationResult result, IReadOnlyList<AdeapDiagnosticViewModel> diagnostics)
    {
        _validation = result;
        if (result.Kind is { Length: > 0 } kind) _sourceOverviewKind = kind;
        Diagnostics = diagnostics;
        IsValidationCurrent = true;
        IsValidating = false;
        OnPropertyChanged(nameof(SchemaDigest));
        OnPropertyChanged(nameof(HasSchemaDigest));
        OnPropertyChanged(nameof(ValidationStatus));
        if (_activeTab is 0 or 3) NotifyFileOverview();
    }

    private void ScheduleValidation(bool delay)
    {
        long version = ++DocumentVersion;
        CancellationTokenSource stop;
        lock (_validationGate)
        {
            _validationStop?.Cancel();
            stop = _validationStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        IsValidationCurrent = false;
        IsValidating = true;
        _validationTask = ValidateSnapshotAsync(Source, version, delay, stop);
    }

    private async Task ValidateSnapshotAsync(string source, long version, bool delay, CancellationTokenSource stop)
    {
        try
        {
            if (delay) await Task.Delay(250, stop.Token).ConfigureAwait(false);
            AdeapValidationResult result = await Task.Run(() => _validate(source, stop.Token), stop.Token).ConfigureAwait(false);
            AdeapDiagnosticViewModel[] diagnostics = result.Diagnostics.Select(item => new AdeapDiagnosticViewModel(item, _localize)).ToArray();
            await _dispatch(() =>
            {
                if (_disposed || version != DocumentVersion || stop.IsCancellationRequested) return;
                ApplyValidation(result, diagnostics);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (stop.IsCancellationRequested) return;
            await _dispatch(() =>
            {
                if (_disposed || version != DocumentVersion) return;
                IsValidating = false;
                SetFailure(error);
            }).ConfigureAwait(false);
        }
        finally
        {
            lock (_validationGate)
            {
                if (ReferenceEquals(_validationStop, stop)) _validationStop = null;
                stop.Dispose();
            }
        }
    }

    private void NotifyDocumentState()
    {
        OnPropertyChanged(nameof(DocumentPath));
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(IsSourceReadOnly));
        OnPropertyChanged(nameof(CanOpen));
        OnPropertyChanged(nameof(CanEvaluate));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanValidate));
        OnPropertyChanged(nameof(CanDiscardReload));
        OnPropertyChanged(nameof(ReloadLabel));
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(CanCompareSnapshots));
        OnPropertyChanged(nameof(CanOpenComparisonMenu));
        OnPropertyChanged(nameof(CanStepSearch));
        OnPropertyChanged(nameof(CanSelectModule));
        OnPropertyChanged(nameof(DocumentState));
        SaveCommand.NotifyCanExecuteChanged();
        ValidateCommand.NotifyCanExecuteChanged();
        DiscardReloadCommand.NotifyCanExecuteChanged();
        RefreshPackageCommand.NotifyCanExecuteChanged();
        NotifyHistory();
    }

    private void SetNotice(Notice notice, Exception? error = null, string failureKey = "")
    {
        _notice = notice;
        _operationError = error;
        _failureKey = failureKey;
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasOperationError));
        OnPropertyChanged(nameof(OperationText));
        OnPropertyChanged(nameof(OperationTechnicalDetails));
        OnPropertyChanged(nameof(HasOperationTechnicalDetails));
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(DocumentState));
        OnPropertyChanged(nameof(ValidationStatus));
        OnPropertyChanged(nameof(ReloadLabel));
        OnPropertyChanged(nameof(OperationText));
        foreach (AdeapDiagnosticViewModel item in Diagnostics) item.RefreshLocalization();
        foreach (var section in SourceSections) section.RefreshLocalization();
        foreach (var section in EffectiveSections) section.RefreshLocalization();
        foreach (var field in StructuredFields) field.RefreshLabel();
        OnPropertyChanged(nameof(StructuredStatus));
        NotifySearch();
        NotifyFileOverview();
        RefreshPackageLocalization();
    }

    private string Format(string key, params object?[] arguments) => string.Format(_localize(key), arguments);
    private void SetFailure(Exception error) => SetNotice(Notice.Failed, error);
    internal void ReportOperationError(Exception error) => SetFailure(error);

    internal (string LeftLabel, string LeftText, string RightLabel, string RightText)? GetDraftDiff() =>
        !CanCompare || _snapshot is null ? null : (
            _localize(MessagePrefix + (HasConflict ? "DiskVersion" : "DiffSavedSource")),
            HasConflict ? ConflictSource : _snapshot.Source,
            _localize(MessagePrefix + "DiffDraft"), Source);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        lock (_validationGate) _validationStop?.Cancel();
        _lifetime.Dispose();
    }

    private static bool IsFileError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or JsonException or NotSupportedException;
}

public sealed class AdeapDiagnosticViewModel : ObservableObject
{
    private readonly AdeapDiagnostic _diagnostic;
    private readonly Func<string, string> _localize;
    internal AdeapDiagnosticViewModel(AdeapDiagnostic diagnostic, Func<string, string>? localize = null)
    {
        _diagnostic = diagnostic;
        _localize = localize ?? L10n.T;
    }
    public int Offset => _diagnostic.Offset;
    public int Length => _diagnostic.Length;
    public string Detail => _diagnostic.Message;
    public bool HasLibraryDiagnostic => Detail.Length > 0;
    public bool HasSchemaPath => SchemaPath.Length > 0;
    public bool HasTechnicalDetails => HasLibraryDiagnostic || HasSchemaPath;
    public string SchemaPath => _diagnostic.SchemaPath;
    public string Location => string.Format(_localize("Localization.Adeap.Location"), _diagnostic.Line, _diagnostic.Column, _diagnostic.JsonPointer);
    public string Summary => AdeapEditorMessages.Diagnostic(_diagnostic, _localize);

    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(Summary));
    }
}
