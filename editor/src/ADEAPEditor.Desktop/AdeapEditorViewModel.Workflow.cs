using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdeapEditor.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using static AdeapEditor.Core.AdeapWorkflowReader;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private IReadOnlyList<EditorWorkflowPlan> _workflowPlans = [];
    private EditorWorkflowPlan? _selectedWorkflowPlan;
    private long _workflowLoadVersion;
    private bool _loadingWorkflow;
    private bool _workflowLoadFailed;

    public IReadOnlyList<EditorWorkflowPlan> WorkflowPlans => _workflowPlans;

    public EditorWorkflowPlan? SelectedWorkflowPlan
    {
        get => _selectedWorkflowPlan;
        set
        {
            if (value is null || !_workflowPlans.Contains(value) || ReferenceEquals(value, _selectedWorkflowPlan)) return;
            _selectedWorkflowPlan = value;
            NotifyWorkflowSelection();
        }
    }

    public string WorkflowPlanStatus => _loadingWorkflow ? _localize(MessagePrefix + "Busy") :
        _workflowLoadFailed ? _localize(MessagePrefix + "WorkflowLoadFailed") :
        _selectedWorkflowPlan is null ? _localize(MessagePrefix + "WorkflowNoPlans") : "";

    public string WorkflowActualStatus => _loadingWorkflow ? _localize(MessagePrefix + "Busy") :
        _workflowLoadFailed ? _localize(MessagePrefix + "WorkflowLoadFailed") :
        _selectedWorkflowPlan is { HasRun: true } ? "" :
        _localize(MessagePrefix + (_selectedWorkflowPlan?.RunUnavailable == true ? "WorkflowRunUnavailable" : "WorkflowNoRun"));

    internal Task WorkflowLoadTask { get; private set; } = Task.CompletedTask;

    internal async Task<bool> OpenWorkflowNodeAsync(EditorWorkflowNode node)
    {
        if (_disposed || IsBusy || _movingInHistory || _activeTab != WorkflowGraphTab ||
            node.SourceLocation is not { } source || _selectedWorkflowPlan?.PlanGraph.Nodes.Contains(node) != true)
            return false;
        if (IsDirty)
        {
            SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceDirtyBlocked");
            return false;
        }

        EditorVisit? previous = CurrentVisit();
        if (source.PlanDigest is { } digest)
        {
            if (!await OpenEntryAsync(source.FilePath, recordNavigation: false, expectedPlanDigest: digest)) return false;
        }
        else if (!ReferencePathComparer.Equals(DocumentPath, source.FilePath))
        {
            var snapshot = PackageFiles.FirstOrDefault(file => ReferencePathComparer.Equals(file.Document.Snapshot.FilePath, source.FilePath));
            if (snapshot is null)
            {
                SetNotice(Notice.Failed, failureKey: MessagePrefix + "NavigationUnavailable");
                return false;
            }
            SelectPackageFile(snapshot);
        }
        return await CompleteSourceJumpAsync(previous, source.Pointer);
    }

    private void RefreshWorkflowPlans()
    {
        if (_disposed) return;
        long version = ++_workflowLoadVersion;
        string? preferredPath = _selectedWorkflowPlan?.PlanPath;
        _workflowLoadFailed = false;
        if (_package is not { } display || _selectedPackageSnapshot is not { } snapshot)
        {
            WorkflowLoadTask = Task.CompletedTask;
            _loadingWorkflow = false;
            SetWorkflowPlans([], preferredPath);
            return;
        }

        _loadingWorkflow = true;
        SetWorkflowPlans([], preferredPath);
        WorkflowLoadTask = LoadWorkflowPlansAsync(display.Data, snapshot.Snapshot, preferredPath, version, _lifetime.Token);
    }

    private async Task LoadWorkflowPlansAsync(AdeapAgentPackage package, AdeapPackageSnapshot snapshot, string? preferredPath,
        long version, CancellationToken token)
    {
        try
        {
            var records = await Task.Run(() => new AdeapWorkflowReader(package.RootPath, token).ReadAsync(package, snapshot), token)
                .ConfigureAwait(false);
            var plans = records.Select(record => new EditorWorkflowPlan(record, snapshot.SnapshotId, _localize)).ToArray();
            await _dispatch(() =>
            {
                if (_disposed || version != _workflowLoadVersion) return;
                _loadingWorkflow = false;
                SetWorkflowPlans(plans, preferredPath);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await _dispatch(() =>
            {
                if (_disposed || version != _workflowLoadVersion) return;
                _loadingWorkflow = false;
                _workflowLoadFailed = true;
                NotifyWorkflowSelection();
            }).ConfigureAwait(false);
        }
    }

    private void SetWorkflowPlans(IReadOnlyList<EditorWorkflowPlan> plans, string? preferredPath)
    {
        _workflowPlans = plans;
        _selectedWorkflowPlan = plans.FirstOrDefault(plan => ReferencePathComparer.Equals(plan.PlanPath, preferredPath)) ??
            plans.FirstOrDefault();
        OnPropertyChanged(nameof(WorkflowPlans));
        NotifyWorkflowSelection();
    }

    private void RefreshWorkflowLocalization()
    {
        foreach (EditorWorkflowPlan plan in _workflowPlans) plan.RefreshLocalization();
        NotifyWorkflowSelection();
    }

    private void NotifyWorkflowSelection()
    {
        OnPropertyChanged(nameof(SelectedWorkflowPlan));
        OnPropertyChanged(nameof(WorkflowPlanStatus));
        OnPropertyChanged(nameof(WorkflowActualStatus));
    }
}

public sealed record EditorWorkflowGraph(IReadOnlyList<EditorWorkflowNode> Nodes, IReadOnlyList<EditorWorkflowEdge> Edges);
public sealed record EditorWorkflowNode(string Id, string Title, string Detail, string Kind, int Stage)
{
    internal EditorWorkflowLocation? SourceLocation { get; init; }
}
internal sealed record EditorWorkflowLocation(string FilePath, string Pointer, string? PlanDigest = null);
public sealed record EditorWorkflowEdge(string FromId, string ToId, string Label, bool IsReturn = false);

public sealed class EditorWorkflowPlan : ObservableObject
{
    private const string Prefix = "Localization.Adeap.";
    private const string ExecutionPointer = "/effectiveConfiguration/settings/policy/execution";
    private readonly AdeapWorkflowPlanData _data;
    private readonly string _snapshotId;
    private readonly Func<string, string> _localize;
    private EditorWorkflowGraph? _planGraph;
    private EditorWorkflowGraph? _actualGraph;

    internal EditorWorkflowPlan(AdeapWorkflowPlanData data, string snapshotId, Func<string, string> localize)
    {
        _data = data;
        _snapshotId = snapshotId;
        _localize = localize;
    }

    public string PlanPath => _data.Path;
    public string TaskId => Text(_data.Plan, "taskId");
    public string DisplayName => Text(Field(_data.Plan, "input"), "requirement") is { Length: > 0 } title ? title : TaskId;
    internal bool HasRun => _data.Run is not null;
    internal bool RunUnavailable => _data.RunUnavailable;
    public EditorWorkflowGraph PlanGraph => _planGraph ??= BuildPlanGraph();
    public EditorWorkflowGraph? ActualGraph => _data.Run is { } run ? _actualGraph ??= BuildRunGraph(run) : null;

    internal void RefreshLocalization()
    {
        _planGraph = null;
        _actualGraph = null;
        OnPropertyChanged(nameof(PlanGraph));
        OnPropertyChanged(nameof(ActualGraph));
    }

    private EditorWorkflowGraph BuildPlanGraph()
    {
        JsonElement plan = _data.Plan, execution = _data.Execution;
        string submitter = Text(plan, "submitBy");
        var nodes = new List<EditorWorkflowNode>
        {
            new("plan", Label("WorkflowPlanStepLock"), JoinLines(TaskId, Label("WorkflowPlanSnapshot", _snapshotId)), "plan", 0),
        };
        var edges = new List<EditorWorkflowEdge>();
        string[] work = Items(plan, "delegations").Select((delegation, index) =>
        {
            string id = $"delegation-{index}";
            string title = Label("WorkflowPlanStepDelegation", MemberName(Text(delegation, "from")), MemberName(Text(delegation, "to")));
            nodes.Add(new(id, title, JoinLines(Text(delegation, "objective"), Scope(delegation)), "delegation", 1)
            {
                SourceLocation = new(_data.Path, FormattableString.Invariant($"/delegations/{index}"), _data.Digest),
            });
            edges.Add(new("plan", id, ""));
            return id;
        }).ToArray();
        if (work.Length == 0)
        {
            nodes.Add(new("direct", Label("WorkflowPlanStepDirect", MemberName(submitter)), "", "delegation", 1));
            edges.Add(new("plan", "direct", ""));
            work = ["direct"];
        }

        string[] nextFrom = work;
        int stage = 2;
        var gates = new List<string>();
        string strategy = Text(execution, "review");
        if (strategy == "always" || strategy == "on_delegation" && work[0] != "direct")
        {
            string reviewer = Text(plan, "reviewer") is { Length: > 0 } named ? named : submitter;
            string rule = Text(Field(Field(execution, "reviewRule"), "configuration"), "uri");
            AddGate("review", Label("WorkflowPlanStepReview", MemberName(reviewer)), rule,
                new(_data.SnapshotPath, ExecutionPointer + "/review"));
        }

        string[] checks = Strings(plan, "requiredChecks");
        if (checks.Length != 0)
            AddGate("public-check", Label("WorkflowPlanStepChecks"), string.Join(" · ", checks));

        nodes.Add(new("submission", Label("WorkflowPlanStepSubmit", MemberName(submitter)), "", "submission", stage));
        foreach (string predecessor in nextFrom)
            edges.Add(new(predecessor, "submission", gates.Count == 0 ? "" : Label("WorkflowPlanEdgePass")));

        if (gates.Count != 0)
        {
            int rounds = Number(execution, "maxReworkRounds");
            if (rounds > 0)
            {
                nodes.Add(new("rework", Label("WorkflowPlanStepRework"), Label("WorkflowReworkLimit", rounds), "rework", stage)
                {
                    SourceLocation = new(_data.SnapshotPath, ExecutionPointer + "/maxReworkRounds"),
                });
                foreach (string gate in gates) edges.Add(new(gate, "rework", Label("WorkflowPlanEdgeRework")));
                edges.Add(new("rework", gates[0], "", IsReturn: true));
            }
            nodes.Add(new("stop", Label("WorkflowPlanStepStop"), "", "stop", stage));
            foreach (string gate in gates)
                edges.Add(new(gate, "stop", Label(rounds > 0 ? "WorkflowPlanEdgeStop" : "WorkflowPlanEdgeFail")));
        }
        return new(nodes, edges);

        void AddGate(string id, string title, string detail, EditorWorkflowLocation? source = null)
        {
            nodes.Add(new(id, title, detail, id, stage++) { SourceLocation = source });
            foreach (string predecessor in nextFrom)
                edges.Add(new(predecessor, id, gates.Count == 0 ? "" : Label("WorkflowPlanEdgePass")));
            gates.Add(id);
            nextFrom = [id];
        }
    }

    private EditorWorkflowGraph BuildRunGraph(AdeapWorkflowRunData run)
    {
        var nodes = new List<EditorWorkflowNode>();
        var edges = new List<EditorWorkflowEdge>();
        JsonElement record = run.Record;
        bool admitted = Field(record, "admitted").ValueKind == JsonValueKind.True;
        Add(Label(admitted ? "WorkflowRunAccepted" : "WorkflowRunNotAdmitted"),
            JoinLines(admitted ? Text(record, "acceptedAt") : "", Label("WorkflowRunMode", Text(record, "mode"))), "observed");
        if (Text(record, "startedAt") is { Length: > 0 } started)
            Add(Label("WorkflowRunStarted"), started, "observed");
        else if (Field(record, "notStarted").ValueKind == JsonValueKind.True)
            Add(Label("WorkflowRunNotStarted"), "", "observed");
        string participants = string.Join("\n", Items(record, "participants").Select(member =>
            $"{MemberName(Text(member, "memberId"))} · {Text(member, "instanceId")}"));
        if (participants.Length != 0) Add(Label("WorkflowRunParticipants"), participants, "observed");
        int round = 0;
        foreach (AdeapWorkflowEventData entry in run.Events)
        {
            JsonElement value = entry.Record;
            JsonElement reviewer = Field(value, "reviewer");
            bool isReview = Text(value, "kind") == "review";
            string title = isReview ? Label("WorkflowRunReview", MemberName(Text(reviewer, "memberId"))) :
                Label("WorkflowRunPublicCheck");
            string check = entry.Receipt is { } receipt
                ? Label("WorkflowRunReceiptStatus", Text(receipt, "checkId"), Text(receipt, "status"))
                : Label("WorkflowRunReceiptUnavailable");
            string files = string.Join(" · ", Items(value, "artifacts").Select(file => Text(file, "path")));
            Add(title, JoinLines(Text(reviewer, "instanceId"), check, files), isReview ? "review" : "public-check");
            if (Field(value, "rework") is { ValueKind: JsonValueKind.Object } rework)
            {
                string members = string.Join(" · ", Strings(rework, "members").Select(MemberName));
                Add(Label("WorkflowRunRework", ++round), JoinLines(Text(rework, "diagnostic"), members, Scope(rework)), "rework");
            }
        }
        JsonElement workflow = Field(record, "workflowReview");
        string rounds = workflow.ValueKind == JsonValueKind.Object ? Label("WorkflowRunRounds", Number(workflow, "reworkRounds")) : "";
        bool terminalObserved = Field(record, "terminalObserved").ValueKind == JsonValueKind.True;
        Add(Label(terminalObserved ? "WorkflowRunFinished" : "WorkflowRunTerminalUnavailable"),
            JoinLines(terminalObserved ? Text(record, "completedAt") : "", rounds,
            Label("WorkflowRunOutcome", Text(Field(record, "submission"), "status"))), "submission");
        return new(nodes, edges);

        void Add(string title, string detail, string kind)
        {
            string id = $"run-{nodes.Count}";
            if (nodes.Count != 0) edges.Add(new(nodes[^1].Id, id, ""));
            nodes.Add(new(id, title, detail, kind, nodes.Count));
        }
    }

    private string Scope(JsonElement item)
    {
        string[] scope = Strings(item, "writeScope");
        return scope.Length == 0 ? Label("WorkflowPlanReadOnly") : Label("WorkflowPlanScope", string.Join(" · ", scope));
    }

    private string MemberName(string id) => _data.MemberNames.GetValueOrDefault(id, id);
    private string Label(string key, params object[] args) => args.Length == 0 ? _localize(Prefix + key) :
        string.Format(_localize(Prefix + key), args);
    private static string JoinLines(params string[] lines) => string.Join("\n", lines.Where(line => line.Length != 0));
    private static int Number(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out int value) ? value : 0;
    private static string[] Strings(JsonElement item, string key) =>
        Items(item, key).Select(value => value.GetString() ?? "").Where(value => value.Length != 0).ToArray();
}
