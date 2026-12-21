using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private const int NavigationLimit = 100;
    private readonly List<EditorVisit> _backVisits = [];
    private readonly List<EditorVisit> _forwardVisits = [];
    private string? _entryPath;
    private string? _activeAnchor;
    private bool _movingInHistory;

    internal event Action<int>? TabRequested;
    internal event Action<int, int>? ReferenceJumpRequested;

    private EditorVisit? CurrentVisit() => _entryPath is { } entry && HasDocument
        ? new(entry, DocumentPath, _activeTab, _selectedPackageSnapshot?.Snapshot.Path, SelectedModule?.Pointer, _activeAnchor,
            _activeTab == WorkflowGraphTab ? _selectedWorkflowPlan?.PlanPath : null)
        : null;

    private bool CanNavigateBack => CanRestoreFrom(_backVisits);
    private bool CanNavigateForward => CanRestoreFrom(_forwardVisits);

    private bool CanRestoreFrom(List<EditorVisit> visits) => !_disposed && !IsBusy &&
        !_movingInHistory && !HasStructuredChanges && visits.Count != 0 &&
        (!IsDirty || (ReferencePathComparer.Equals(visits[^1].EntryPath, _entryPath) &&
                      ReferencePathComparer.Equals(visits[^1].FilePath, DocumentPath)));

    [RelayCommand(CanExecute = nameof(CanNavigateBack))]
    private Task NavigateBackAsync() => TraverseHistoryAsync(_backVisits, _forwardVisits);

    [RelayCommand(CanExecute = nameof(CanNavigateForward))]
    private Task NavigateForwardAsync() => TraverseHistoryAsync(_forwardVisits, _backVisits);

    private async Task TraverseHistoryAsync(List<EditorVisit> from, List<EditorVisit> to)
    {
        if (!CanRestoreFrom(from) || CurrentVisit() is not { } previous) return;
        EditorVisit requested = from[^1];
        _movingInHistory = true;
        NotifyDocumentState();
        try
        {
            if (!await RestoreVisitAsync(requested)) return;
            from.RemoveAt(from.Count - 1);
            Push(to, previous);
        }
        finally
        {
            _movingInHistory = false;
            if (!_disposed) NotifyDocumentState();
        }
    }

    private async Task<bool> RestoreVisitAsync(EditorVisit visit)
    {
        if (!ReferencePathComparer.Equals(visit.EntryPath, _entryPath))
        {
            if (!await OpenEntryAsync(visit.EntryPath, recordNavigation: false, requestedDocumentPath: visit.FilePath))
                return false;
        }
        else if (!ReferencePathComparer.Equals(visit.FilePath, DocumentPath))
        {
            if (PackageFiles.FirstOrDefault(file => ReferencePathComparer.Equals(file.Document.Snapshot.FilePath, visit.FilePath)) is not { } file)
            {
                SetNotice(Notice.Failed, failureKey: MessagePrefix + "NavigationUnavailable");
                return false;
            }
            SelectPackageFile(file);
        }

        if (visit.SnapshotPath is { } snapshotPath &&
            PackageSnapshots.FirstOrDefault(snapshot => snapshot.Snapshot.Path == snapshotPath) is { } snapshot)
            SelectedPackageSnapshot = snapshot;
        RequestTab(visit.Tab);
        await (visit.Tab == 1 ? PreviewTask : OutlineTask);
        if (visit.WorkflowPlanPath is not null) await WorkflowLoadTask;
        if (_disposed || !ReferencePathComparer.Equals(DocumentPath, visit.FilePath) || _activeTab != visit.Tab) return false;
        if (visit.WorkflowPlanPath is { } workflowPath &&
            WorkflowPlans.FirstOrDefault(plan => ReferencePathComparer.Equals(plan.PlanPath, workflowPath)) is { } workflowPlan)
            SelectedWorkflowPlan = workflowPlan;

        if (visit.Module is { } module && ModuleSections.FirstOrDefault(section => section.Pointer == module) is { } section)
        {
            if (ReferenceEquals(SelectedModule, section) && visit.Tab is 0 or 1)
                ModuleJumpRequested?.Invoke(section);
            else
                SelectedModule = section;
        }
        _activeAnchor = null;
        if (visit.Anchor is { } anchor)
        {
            if (await RevealReferenceAsync(anchor)) _activeAnchor = anchor;
        }
        return true;
    }

    private async Task<bool> CompleteSourceJumpAsync(EditorVisit? previous, string? pointer, string? fallbackPointer = null)
    {
        _activeAnchor = null;
        RequestTab(0);
        if (pointer is not null)
        {
            if (await RevealReferenceAsync(pointer))
                _activeAnchor = pointer;
            else if (fallbackPointer is not null && await RevealReferenceAsync(fallbackPointer))
                _activeAnchor = fallbackPointer;
            else
            {
                SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceJumpError");
                StoreVisit(previous);
                return false;
            }
        }
        if (_notice == Notice.Failed) SetNotice(Notice.None);
        StoreVisit(previous);
        return true;
    }

    private void StoreVisit(EditorVisit? previous)
    {
        if (_movingInHistory || previous is null || CurrentVisit() is not { } current || previous == current) return;
        Push(_backVisits, previous);
        _forwardVisits.Clear();
        NotifyHistory();
    }

    private static void Push(List<EditorVisit> stack, EditorVisit visit)
    {
        if (stack.Count >= NavigationLimit) stack.RemoveAt(0);
        stack.Add(visit);
    }

    private void RequestTab(int tab)
    {
        SetActiveTab(tab);
        TabRequested?.Invoke(tab);
    }

    private void NotifyHistory()
    {
        NavigateBackCommand.NotifyCanExecuteChanged();
        NavigateForwardCommand.NotifyCanExecuteChanged();
    }

    private sealed record EditorVisit(string EntryPath, string FilePath, int Tab, string? SnapshotPath, string? Module, string? Anchor,
        string? WorkflowPlanPath);
}
