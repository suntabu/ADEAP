using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AdeapEditor.Desktop;

public partial class DevelopmentWindow : Window
{
    private readonly IDevelopmentService _service;
    private JsonElement[] _candidates = [];
    private JsonElement[] _batches = [];
    private JsonElement[] _previous = [];
    private string _root = "";
    private string _current = "";
    private string? _previousDefault;
    private string _revision = "";
    private Dictionary<string, string> _published = [];
    private (string Action, string Target)? _pending;
    internal bool ManifestChanged { get; private set; }
    private bool _loading;
    private bool _running;
    private bool _bindingInitialized;
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private string Display(string id) => _names.GetValueOrDefault(id, id);
    private static string Attribute(JsonElement item, string key) =>
        item.TryGetProperty("presentation", out var data) && data.TryGetProperty(key, out var value)
            ? value.GetString() ?? "" : "";

    private static bool Simulated(JsonElement batch) =>
        batch.TryGetProperty("binding", out var binding) && binding.ValueKind == JsonValueKind.Object &&
        binding.TryGetProperty("provider", out var provider) && provider.GetString() == "simulation";

    private static string Caption(string id, string name) =>
        string.IsNullOrWhiteSpace(name) ? id : name + " · " + (id.StartsWith("draft-") ? id[6..Math.Min(id.Length, 14)] : id);

    private void UpdatePair()
    {
        bool selected = Selected(Candidates, _candidates);
        string note = selected ? Attribute(_candidates[Candidates.SelectedIndex], "note") : "";
        PairNote.IsVisible = note.Length > 0;
        PairNote.Text = note;
        string? baseline = selected ? Text(_candidates[Candidates.SelectedIndex], "baseline") : null;
        string chosen = Baseline.SelectedItem as string ?? _current;
        _singlePlan = _baselineChoices.TryGetValue(chosen, out var ids) && _draftChoices != null && !ids.SetEquals(_draftChoices);
        Plan.Text = _singlePlan ? T("PlanSingle") : string.Format(T("PlanPair"), Display(chosen));
        bool single = selected && _candidates[Candidates.SelectedIndex].TryGetProperty("candidateOnly", out var only)
            && only.GetBoolean();
        SingleHint.IsVisible = single;
        Run.Content = T(single ? "RunSingle" : "Run");
        RunPair.Text = selected ? string.Format(T(single ? "SinglePair" : "RunPair"), Display(baseline!),
            Display(Text(_candidates[Candidates.SelectedIndex], "candidate"))) : T("NoPair");
        string[] changed = selected && _candidates[Candidates.SelectedIndex].TryGetProperty("changedSources", out var files)
            ? files.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
        DraftWarning.IsVisible = changed.Length > 0;
        if (DraftWarning.IsVisible)
        {
            DraftMessage.Text = string.Format(T("DraftChanged"), string.Join(", ", changed.Take(2)), changed.Length);
            ToolTip.SetTip(DraftMessage, string.Join("\n", changed));
        }
        Run.IsEnabled = selected && (!DraftWarning.IsVisible || UseSaved.IsChecked == true);
    }

    private void OnBaseChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        ClearPending();
        Saved.IsExpanded = false;
        Candidates.SelectedIndex = -1;
        UseSaved.IsChecked = false;
        UpdateActions();
        Status.Text = T("Ready");
    }

    private bool _restored;
    private bool _singlePlan;
    private readonly Dictionary<string, HashSet<string>> _baselineChoices = new(StringComparer.Ordinal);
    private string[]? _draftChoices;

    private void ShowHistory(bool show)
    {
        ClearPending();
        Setup.IsVisible = !show;
        HistoryPage.IsVisible = show;
        SetupTab.Classes.Set("accent", !show);
        ResultsTab.Classes.Set("accent", show);
        ScorePanel.IsVisible = show && Selected(Batches, _batches);
        PageScroll.ScrollToHome();
    }

    private void OnSetup(object? sender, RoutedEventArgs args)
    {
        ShowHistory(false);
        Status.Text = T("Ready");
    }

    private void OnResults(object? sender, RoutedEventArgs args)
    {
        ShowHistory(true);
        Status.Text = T("Cached");
    }

    public DevelopmentWindow() : this(string.Empty) { }

    internal DevelopmentWindow(string manifest) : this(new DevelopmentService(manifest)) { }

    internal DevelopmentWindow(IDevelopmentService service)
    {
        InitializeComponent();
        _service = service;
        ShowHistory(false);
        UseSaved.IsCheckedChanged += (_, _) => { if (!_loading) UpdatePair(); };
        OfflineMode.IsCheckedChanged += (_, _) => ModelFields.IsVisible = ModelHint.IsVisible = OfflineMode.IsChecked != true;
        Unity.Text = Environment.GetEnvironmentVariable("ADEAP_UNITY_EDITOR");
        Opened += async (_, _) => await Perform("Loading", async () =>
        {
            await Reload();
            return T("Ready");
        });
        Closing += (_, e) =>
        {
            if (!_running) return;
            e.Cancel = true;
            Status.Text = T(Busy.Tag as string ?? "Running");
        };
    }

    private static string T(string name) => L10n.T("Localization.Adeap.Dev" + name);
    private static string Text(JsonElement obj, string key) => obj.GetProperty(key).GetString()!;
    private static string Date(JsonElement item) => item.GetProperty("created").GetDateTimeOffset()
        .ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    private static string Label(JsonElement item) => Date(item) + "   ·   " + Text(item, "id")[..8];
    private static bool Selected(ComboBox box, JsonElement[] items) =>
        box.SelectedIndex >= 0 && box.SelectedIndex < items.Length;

    private async Task Perform(string operation, Func<Task<string>> work)
    {
        if (_loading) return;
        _loading = true;
        ClearPending();
        _running = operation is "Running" or "Simulating" or "Writing";
        Busy.Tag = operation;
        Toolbar.IsEnabled = BodyPanel.IsEnabled = false;
        if (operation is "Running" or "Simulating") ScorePanel.IsVisible = false;
        Busy.IsVisible = true;
        Status.Text = T(operation);
        try
        {
            Status.Text = await work();
        }
        catch (Exception error)
        {
            string key = "Localization.Adeap.DevError." + error.Message;
            string message = L10n.T(key);
            Status.Text = message == key ? T("Error") + "  " + error.Message : message;
        }
        finally
        {
            _loading = _running = false;
            Toolbar.IsEnabled = BodyPanel.IsEnabled = true;
            Busy.IsVisible = false;
            UpdateActions();
        }
    }

    private async Task Reload(string? select = null, string? batch = null, string? highlight = null)
    {
        var index = await _service.InvokeAsync("list");
        _root = Text(index, "root");
        if (index.TryGetProperty("suite", out var suite))
        {
            string suiteTitle = T("Suite" + Text(suite, "title"));
            Heading.Text = index.TryGetProperty("projectName", out var name)
                ? name.GetString() + "   ·   " + suiteTitle : suiteTitle;
            ToolTip.SetTip(Heading, Heading.Text);
            UnityResource.IsVisible = suite.GetProperty("resources").EnumerateArray()
                .Any(value => value.GetString() == "ADEAP_UNITY_EDITOR");
            if (!_bindingInitialized)
            {
                _bindingInitialized = true;
                DecisionOptions.IsVisible = Text(suite, "title") == "Decision";
                OfflineMode.IsChecked = DecisionOptions.IsVisible;
                ModelEndpoint.Text = Text(suite, "endpoint");
                ModelAlias.Text = Text(suite, "model");
                ModelVersion.Text = suite.TryGetProperty("version", out var version) ? version.GetString() : "";
                if (suite.TryGetProperty("brief", out var brief) && brief.ValueKind == JsonValueKind.String)
                {
                    BriefSection.IsVisible = true;
                    Brief.Text = brief.GetString();
                }
                Bindings.IsExpanded = true;
            }
            Bindings.Header = T("Resources");
        }
        _baselineChoices.Clear();
        if (index.TryGetProperty("baselineChoices", out var choices))
            foreach (var row in choices.EnumerateObject())
                _baselineChoices[row.Name] = row.Value.EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        _draftChoices = index.TryGetProperty("choiceIds", out var ids)
            ? ids.EnumerateArray().Select(x => x.GetString()!).ToArray() : null;
        string? priorBase = Baseline.SelectedItem as string;
        string current = Text(index, "current");
        if (_current != current) priorBase = null;
        _current = current;
        _revision = Text(index, "revision");
        _previousDefault = index.GetProperty("previous").GetString();
        _published = index.GetProperty("published").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!);
        UseSaved.IsChecked = false;
        _candidates = index.GetProperty("candidates").EnumerateArray().ToArray();
        _names.Clear();
        foreach (var candidate in _candidates)
        {
            string id = Text(candidate, "candidate");
            _names[id] = Caption(id, Attribute(candidate, "snapshotName"));
        }
        var template = new FuncDataTemplate<string>((key, _) => new TextBlock
            { Text = key == null ? "" : Display(key), TextTrimming = TextTrimming.CharacterEllipsis });
        Published.ItemTemplate = Baseline.ItemTemplate = template;
        Published.ItemsSource = _published.Keys.ToArray();
        Published.SelectedItem = highlight != null && _published.ContainsKey(highlight) ? highlight : _current;
        CurrentLabel.Text = string.Format(T("Current"), Display(_current), _published[_current][7..19]);
        ToolTip.SetTip(CurrentLabel, _published[_current]);
        ToolTip.SetTip(Rollback, _previousDefault == null ? T("NoRollback") : string.Format(T("Previous"), Display(_previousDefault)));
        Baseline.ItemsSource = index.GetProperty("choices").EnumerateArray().Select(x => x.GetString()).ToArray();
        if (priorBase == null && Baseline.SelectedItem == null && !_restored &&
            RestoreChoice is { } choice && choice.DefaultId == current &&
            _published.TryGetValue(choice.Id, out var hash) && hash == choice.Digest)
            priorBase = choice.Id;
        _restored = true;
        Baseline.SelectedItem = priorBase ?? current;
        Candidates.ItemsSource = _candidates.Select(x =>
            Display(Text(x, "candidate")) + "   ·   " + Date(x)).ToArray();
        Candidates.SelectedIndex = select == null ? 0 : Array.FindIndex(_candidates, x => Text(x, "id") == select);
        _batches = index.GetProperty("history").EnumerateArray().ToArray();
        Batches.ItemsSource = _batches.Select(Describe).ToArray();
        Batches.SelectedIndex = batch == null ? 0 : Array.FindIndex(_batches, x => Text(x, "id") == batch);
        RefreshPrior();
    }

    private static string Describe(JsonElement item)
    {
        string project = Attribute(item, "projectName");
        if (project.Length == 0) project = item.TryGetProperty("title", out var title)
            ? T("Suite" + title.GetString()) : T("Window");
        string id = Text(item.GetProperty("results").GetProperty("candidate"), "label");
        string mode = Simulated(item) ? T("Simulated") :
            item.TryGetProperty("binding", out var binding) && binding.ValueKind == JsonValueKind.Object
                ? Text(binding, "alias") + " / " + Text(binding, "version") : "";
        if (!item.GetProperty("results").TryGetProperty("baseline", out _))
            mode = T("SingleMode") + " · " + mode;
        return string.Join("   ·   ", project, Caption(id, Attribute(item, "snapshotName")), mode, Label(item));
    }

    private void UpdateActions()
    {
        Prepare.IsEnabled = Evaluate.IsEnabled = Baseline.SelectedIndex >= 0;
        Saved.IsVisible = _candidates.Length > 0;
        ResultsTab.IsEnabled = _batches.Length > 0;
        int fromResult = ResultCandidate();
        UseResult.IsVisible = fromResult >= 0;
        if (fromResult >= 0)
            UseResult.Content = T(_published.ContainsValue(Text(_candidates[fromResult], "digest")) ? "UseResult" : "PublishBase");
        Inspect.IsEnabled = Selected(Candidates, _candidates);
        UpdatePair();
        bool published = Selected(Candidates, _candidates) &&
            _published.ContainsValue(Text(_candidates[Candidates.SelectedIndex], "digest"));
        Publish.IsEnabled = Inspect.IsEnabled && !published;
        Publish.Content = T(published ? "AlreadyPublished" : "Publish");
        SwitchDefault.IsEnabled = Published.SelectedItem is string name && name != _current;
        Rollback.IsEnabled = _previousDefault != null;
        Rescore.IsEnabled = Selected(Batches, _batches);
        Deliveries.IsEnabled = Rescore.IsEnabled && _batches[Batches.SelectedIndex].TryGetProperty("format", out var fmt)
            && fmt.GetString() == "task-suite/1";
        Prior.IsEnabled = _previous.Length > 0;
        Clear.IsEnabled = Selected(Prior, _previous);
    }

    private async Task<string> PrepareDraft(string version)
    {
        string name = SnapshotName.Text?.Trim() ?? "";
        string note = ChangeNote.Text?.Trim() ?? "";
        var pair = name.Length == 0 && note.Length == 0
            ? await _service.InvokeAsync("prepare", version)
            : await _service.InvokeAsync("prepare-named", JsonSerializer.Serialize(new { baseline = version, name, note }));
        SnapshotName.Text = ChangeNote.Text = "";
        return Text(pair, "id");
    }

    private async void OnPrepare(object? sender, RoutedEventArgs args)
    {
        if (Baseline.SelectedItem is not string version) return;
        await Perform("Preparing", async () =>
        {
            await Reload(await PrepareDraft(version));
            Saved.IsExpanded = true;
            return T("Prepared");
        });
    }

    private async void OnInspect(object? sender, RoutedEventArgs args)
    {
        if (!Selected(Candidates, _candidates)) return;
        var item = _candidates[Candidates.SelectedIndex];
        await Perform("Loading", async () =>
        {
            var pair = await _service.InvokeAsync("inspect", Text(item, "id"));
            var diff = new SnapshotComparisonItem[] {
                new(Display(Text(item,"baseline")), "", "", pair.GetProperty("baseline")),
                new(Display(Text(item,"candidate")), "", "", pair.GetProperty("candidate"))
            };
            var window = new EditorDiffWindow(diff[0].Label, diff[0].ReadText(false),
                diff[1].Label, diff[1].ReadText(false)) { Title = T("Inspect") };
            await window.ShowDialog(this);
            return T("Ready");
        });
    }

    private async void EditCases(object? sender, RoutedEventArgs args)
    {
        await Perform("Loading", async () =>
        {
            var data = await _service.InvokeAsync("cases");
            return await new CaseEditorWindow(data, _service).ShowDialog<bool>(this) ? T("CasesSaved") : T("Ready");
        });
    }

    private async void OnRun(object? sender, RoutedEventArgs args) => await EvaluateAsync(false);
    private async void OnEvaluate(object? sender, RoutedEventArgs args) => await EvaluateAsync(true);

    private async Task EvaluateAsync(bool fresh)
    {
        if (!fresh && (!Selected(Candidates, _candidates) || !Run.IsEnabled)) return;
        if (Baseline.SelectedItem is not string version) return;
        bool saved = !fresh && DraftWarning.IsVisible && UseSaved.IsChecked == true;
        var files = new Dictionary<string, string>();
        if (UnityResource.IsVisible) files["ADEAP_UNITY_EDITOR"] = Unity.Text?.Trim() ?? "";
        if (files.Values.Any(string.IsNullOrWhiteSpace))
        {
            Bindings.IsExpanded = true;
            Status.Text = T("Missing");
            return;
        }
        if (OfflineMode.IsChecked != true)
        {
            if (DecisionOptions.IsVisible) files["ADEAP_DECISION_MODE"] = "live";
            files["ADEAP_MODEL_ENDPOINT"] = ModelEndpoint.Text?.Trim() ?? "";
            files["ADEAP_MODEL_ALIAS"] = ModelAlias.Text?.Trim() ?? "";
            files["ADEAP_MODEL_VERSION"] = ModelVersion.Text?.Trim() ?? "";
            if (files.Values.Any(string.IsNullOrWhiteSpace))
            {
                Bindings.IsExpanded = true;
                Status.Text = T("Error.invalid_model_binding");
                return;
            }
        }
        if (BriefSection.IsVisible)
        {
            if (string.IsNullOrWhiteSpace(Brief.Text))
            {
                Bindings.IsExpanded = true;
                Status.Text = T("Error.invalid_brief");
                return;
            }
            files["ADEAP_TASK_BRIEF"] = Brief.Text.Trim();
        }
        string? existing = CandidateId;
        await Perform(OfflineMode.IsChecked == true ? "Simulating" : "Running", async () =>
        {
            string id = fresh ? await PrepareDraft(version) : existing!;
            if (fresh)
            {
                bool planned = _singlePlan;
                await Reload(id);
                if (CandidateId != id || planned != SingleHint.IsVisible) return T("PlanChanged");
            }
            JsonElement report;
            try
            {
                report = await _service.InvokeAsync(saved ? "run-snapshot" : "run", id, files);
            }
            catch (InvalidOperationException error) when (error.Message == "draft_changed")
            {
                await Reload(id, BatchId);
                return T("Error.draft_changed");
            }
            await Reload(id, Text(report, "id"));
            ShowHistory(true);
            return State(report);
        });
    }

    private static string State(JsonElement report)
    {
        var results = report.GetProperty("results").EnumerateObject().Select(p => p.Value).ToArray();
        if (results.Any(row => Text(row, "state") == "disagreement")) return T("Mismatch");
        if (results.Any(row => Text(row, "state") == "insufficient_evidence")) return T("Incomplete");
        if (!results.All(row => row.GetProperty("agreed").GetBoolean())) return T("Unverified");
        return T(report.TryGetProperty("format", out _) ? "Scored" : "Verified");
    }

    internal static string DeliverySummary(JsonElement data)
    {
        var right = data.GetProperty("candidate");
        if (!data.TryGetProperty("baseline", out var left))
        {
            var rows = right.EnumerateObject().ToArray();
            if (rows.Length == 0 || rows.Any(r => r.Value.ValueKind != JsonValueKind.Object ||
                !r.Value.TryGetProperty("verdict", out _))) return T("NoDeliveryComparison");
            return string.Format(T("SingleSummary"), rows.Length,
                rows.Count(r => Text(r.Value, "verdict") == "fail"));
        }
        int count = 0, changed = 0, improved = 0, regressed = 0;
        foreach (var item in left.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.Object ||
                !right.TryGetProperty(item.Name, out var other) || other.ValueKind != JsonValueKind.Object ||
                !item.Value.TryGetProperty("verdict", out var before) || !other.TryGetProperty("verdict", out var after))
                return T("NoDeliveryComparison");
            count++;
            if (JsonElement.DeepEquals(item.Value, other)) continue;
            changed++;
            if (before.GetString() == "fail" && after.GetString() == "pass") improved++;
            if (before.GetString() == "pass" && after.GetString() == "fail") regressed++;
        }
        return count == 0 || right.EnumerateObject().Count() != count ? T("NoDeliveryComparison")
            : string.Format(T("DeliverySummary"), changed, count, improved, regressed);
    }

    private async void OnDeliveries(object? sender, RoutedEventArgs args)
    {
        if (BatchId is not string id) return;
        await Perform("Checking", async () =>
        {
            var result = await _service.InvokeAsync("deliveries", id);
            await Reload(CandidateId, id);
            var view = await Task.Run(() => DeliveryComparison.From(result, DeliverySummary(result)));
            var window = new EditorDiffWindow(view.Paired ? T("BaselineColumn") : T("TestCase"), "",
                T("Candidate"), "") { Title = T("Deliveries") };
            window.SetDeliveries(view);
            await window.ShowDialog(this);
            return State(_batches[Batches.SelectedIndex]);
        });
    }

    private async void OnRescore(object? sender, RoutedEventArgs args)
    {
        if (!Selected(Batches, _batches)) return;
        int index = Batches.SelectedIndex;
        await Perform("Checking", async () =>
        {
            var updated = await _service.InvokeAsync("rescore", Text(_batches[index], "id"));
            _batches[index] = updated;
            Draw();
            return State(updated);
        });
    }

    private void OnCandidate(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        UseSaved.IsChecked = false;
        UpdateActions();
        ClearPending();
        Status.Text = T("Ready");
    }

    private void OnBatch(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        ClearPending();
        RefreshPrior();
        Status.Text = T("Cached");
    }

    private void RefreshPrior()
    {
        _previous = [];
        if (Selected(Batches, _batches))
        {
            var chosen = _batches[Batches.SelectedIndex];
            _previous = _batches.Where(x => Text(x, "context") == Text(chosen, "context")
                && x.GetProperty("created").GetDateTimeOffset() < chosen.GetProperty("created").GetDateTimeOffset()).ToArray();
        }
        Prior.ItemsSource = _previous.Select(Describe).ToArray();
        Prior.SelectedIndex = -1;
        Draw();
        UpdateActions();
    }

    private void OnPrior(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        Draw();
        UpdateActions();
    }

    private void OnClear(object? sender, RoutedEventArgs args) => Prior.SelectedIndex = -1;

    private static string ScoreText(JsonElement arm)
    {
        var cases = arm.GetProperty("cases").EnumerateObject().ToArray();
        int unknown = cases.Count(item => item.Value.GetString() == "unknown");
        if (unknown != 0) return string.Format(T("UnknownCount"), unknown);
        if (cases.Length == 0 || (arm.TryGetProperty("agreed", out var agreed) ? !agreed.GetBoolean() : Text(arm, "state") != "verified")) return T("NoScore");
        int passed = cases.Count(item => item.Value.GetString() == "pass");
        return $"{passed}/{cases.Length}  {(double)passed / cases.Length:P0}";
    }

    private void Draw()
    {
        Metrics.Children.Clear();
        Metrics.RowDefinitions.Clear();
        EvidenceInfo.IsVisible = false;
        Empty.IsVisible = !Selected(Batches, _batches);
        Location.Text = _root;
        ScorePanel.IsVisible = HistoryPage.IsVisible && !Empty.IsVisible;
        BatchInfo.IsVisible = !Empty.IsVisible;
        if (Empty.IsVisible) return;
        var batch = _batches[Batches.SelectedIndex];
        var results = batch.GetProperty("results");
        ScoreLabel.Text = string.Format(T("SelectedBatch"), Text(batch, "id")[..8],
            Display(Text(results.GetProperty("candidate"), "label")));
        ToolTip.SetTip(ScoreLabel, Describe(batch));
        bool paired = results.TryGetProperty("baseline", out var baseline);
        var candidate = results.GetProperty("candidate");
        Score.Text = paired ? string.Format(T("RunScores"), ScoreText(baseline), ScoreText(candidate))
            : string.Format(T("SingleScore"), ScoreText(candidate));
        BatchInfo.Text = (paired ? string.Format(T("RunPair"), Display(Text(baseline, "label")),
            Display(Text(candidate, "label"))) : T("SingleMode") + "  " + Display(Text(candidate, "label"))) + (Attribute(batch, "note") is { Length: > 0 } note ? "\n" + note : "");
        Location.Text = System.IO.Path.Combine(_root, "batches", Text(batch, "id"));
        List<JsonElement> columns = paired ? [baseline, candidate] : [candidate];
        if (Selected(Prior, _previous))
            columns.Add(_previous[Prior.SelectedIndex].GetProperty("results").GetProperty("candidate"));

        EvidenceInfo.IsVisible = columns.Any(x => x.TryGetProperty("rawVerified", out _));

        void Row(string title, Func<JsonElement, string> format, bool bold = false, bool literal = false)
        {
            int row = Metrics.RowDefinitions.Count;
            Metrics.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int index = 0; index <= columns.Count; index++)
            {
                var cell = new TextBlock
                {
                    Text = index == 0 ? (literal ? title : T(title)) : format(columns[index-1]),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal
                };
                ToolTip.SetTip(cell, cell.Text);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, index);
                Metrics.Children.Add(cell);
            }
        }
        Metrics.ColumnDefinitions = new ColumnDefinitions("145," + string.Join(",", Enumerable.Repeat("*", columns.Count)));
        int column = paired ? 0 : 1;
        string[] labels = [T("BaselineColumn"), T("Candidate"), T("PriorCandidate")];
        Row("Metric", _ => labels[column++], true);
        Row("Snapshot", x => Text(x, "snapshot")[7..19]);
        if (columns[0].TryGetProperty("actual", out _))
            Row("Actual", x => Text(x, "actual")[7..19]);
        Row("Evidence", x => T(x.TryGetProperty("rawVerified", out var raw) && raw.ValueKind == JsonValueKind.True
            ? "RawVerified" : Text(x, "state")));
        Row("Rate", ScoreText, true);
        bool portable = batch.TryGetProperty("format", out _);
        foreach (var entry in columns[0].GetProperty("cases").EnumerateObject())
        {
            string key = entry.Name;
            Row(key, x =>
            {
                string result = T(Text(x.GetProperty("cases"), key));
                if (!x.TryGetProperty("routes", out var routes)) return result;
                var route = routes.GetProperty(key);
                return result + "   " + Text(route, "actual") + "   /   " + T("Expected") + Text(route, "expected");
            }, literal: portable);
        }
        if (!portable) Row("Stop", x => T(Text(x, "termination")));
        foreach (string key in new[] { "rework", "elapsedMs", "modelRequests", "toolCalls", "inputTokens", "outputTokens" })
            Row(key == "modelRequests" && Simulated(batch) ? "Simulations" : key, x => x.TryGetProperty(key, out var value) ? value.GetInt64().ToString("N0") : "—");
    }

    private async void Browse(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string name }) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
        if (files.Count == 1 && files[0].TryGetLocalPath() is { } path)
            this.FindControl<TextBox>(name)!.Text = path;
    }
}
