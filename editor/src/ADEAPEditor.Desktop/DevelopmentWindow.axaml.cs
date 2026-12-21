using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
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

    public DevelopmentWindow() : this(string.Empty) { }

    internal DevelopmentWindow(string manifest) : this(new DevelopmentService(manifest)) { }

    internal DevelopmentWindow(IDevelopmentService service)
    {
        InitializeComponent();
        _service = service;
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
        _running = operation is "Running" or "Writing";
        Busy.Tag = operation;
        BodyPanel.IsEnabled = false;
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
            BodyPanel.IsEnabled = true;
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
            Heading.Text = T("Suite" + Text(suite, "title"));
            UnityResource.IsVisible = suite.GetProperty("resources").EnumerateArray()
                .Any(value => value.GetString() == "ADEAP_UNITY_EDITOR");
            if (!_bindingInitialized)
            {
                _bindingInitialized = true;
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
        string? priorBase = Baseline.SelectedItem as string;
        string current = Text(index, "current");
        if (_current != current) priorBase = null;
        _current = current;
        _revision = Text(index, "revision");
        _previousDefault = index.GetProperty("previous").GetString();
        _published = index.GetProperty("published").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!);
        Published.ItemsSource = _published.Keys.ToArray();
        Published.SelectedItem = highlight != null && _published.ContainsKey(highlight) ? highlight : _current;
        CurrentLabel.Text = string.Format(T("Current"), _current, _published[_current][7..19]);
        ToolTip.SetTip(CurrentLabel, _published[_current]);
        ToolTip.SetTip(Rollback, _previousDefault == null ? T("NoRollback") : string.Format(T("Previous"), _previousDefault));
        Baseline.ItemsSource = index.GetProperty("choices").EnumerateArray().Select(x => x.GetString()).ToArray();
        Baseline.SelectedItem = priorBase ?? Text(index, "current");
        _candidates = index.GetProperty("candidates").EnumerateArray().ToArray();
        Candidates.ItemsSource = _candidates.Select(x =>
            Text(x, "baseline") + " → " + Text(x, "candidate") + "   ·   " + Date(x)).ToArray();
        Candidates.SelectedIndex = select == null ? 0 : Array.FindIndex(_candidates, x => Text(x, "id") == select);
        _batches = index.GetProperty("history").EnumerateArray().ToArray();
        Batches.ItemsSource = _batches.Select(Describe).ToArray();
        Batches.SelectedIndex = batch == null ? 0 : Array.FindIndex(_batches, x => Text(x, "id") == batch);
        RefreshPrior();
    }

    private static string Describe(JsonElement item) => Label(item) + "   ·   " +
        Text(item.GetProperty("results").GetProperty("candidate"), "label") + "   ·   " +
        (item.TryGetProperty("title", out var title) ? T("Suite" + title.GetString()) : T("Window")) +
        (item.TryGetProperty("binding", out var binding) && binding.ValueKind == JsonValueKind.Object
            ? "   ·   " + Text(binding, "alias") + " / " + Text(binding, "version") : "");

    private void UpdateActions()
    {
        Prepare.IsEnabled = Baseline.SelectedIndex >= 0;
        Run.IsEnabled = Inspect.IsEnabled = Selected(Candidates, _candidates);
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

    private async void OnPrepare(object? sender, RoutedEventArgs args)
    {
        if (Baseline.SelectedItem is not string version) return;
        await Perform("Preparing", async () =>
        {
            var pair = await _service.InvokeAsync("prepare", version);
            await Reload(Text(pair, "id"));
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
                new(Text(item,"baseline"), "", "", pair.GetProperty("baseline")),
                new(Text(item,"candidate"), "", "", pair.GetProperty("candidate"))
            };
            var window = new EditorDiffWindow(diff[0].Label, diff[0].ReadText(false),
                diff[1].Label, diff[1].ReadText(false)) { Title = T("Inspect") };
            await window.ShowDialog(this);
            return T("Ready");
        });
    }

    private async void OnRun(object? sender, RoutedEventArgs args)
    {
        if (!Selected(Candidates, _candidates)) return;
        var files = new Dictionary<string, string>();
        if (UnityResource.IsVisible) files["ADEAP_UNITY_EDITOR"] = Unity.Text?.Trim() ?? "";
        if (files.Values.Any(string.IsNullOrWhiteSpace))
        {
            Bindings.IsExpanded = true;
            Status.Text = T("Missing");
            return;
        }
        files["ADEAP_MODEL_ENDPOINT"] = ModelEndpoint.Text?.Trim() ?? "";
        files["ADEAP_MODEL_ALIAS"] = ModelAlias.Text?.Trim() ?? "";
        files["ADEAP_MODEL_VERSION"] = ModelVersion.Text?.Trim() ?? "";
        if (files.Values.Any(string.IsNullOrWhiteSpace))
        {
            Bindings.IsExpanded = true;
            Status.Text = T("Error.invalid_model_binding");
            return;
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
        string id = Text(_candidates[Candidates.SelectedIndex], "id");
        await Perform("Running", async () =>
        {
            var report = await _service.InvokeAsync("run", id, files);
            await Reload(id, Text(report, "id"));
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

    private async void OnDeliveries(object? sender, RoutedEventArgs args)
    {
        if (BatchId is not string id) return;
        await Perform("Checking", async () =>
        {
            var result = await _service.InvokeAsync("deliveries", id);
            await Reload(CandidateId, id);
            string Format(string side) => new SnapshotComparisonItem("", "", "", result.GetProperty(side)).ReadText(false);
            var window = new EditorDiffWindow(T("BaselineColumn"), Format("baseline"), T("Candidate"), Format("candidate"))
                { Title = T("Deliveries") };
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
            RefreshPrior();
            return State(updated);
        });
    }

    private void OnCandidate(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        UpdateActions();
        ClearPending();
        Status.Text = T("Ready");
    }

    private void OnBatch(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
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
        Prior.SelectedIndex = _previous.Length > 0 ? 0 : -1;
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

    private void Draw()
    {
        Metrics.Children.Clear();
        Metrics.RowDefinitions.Clear();
        Empty.IsVisible = !Selected(Batches, _batches);
        Location.Text = _root;
        if (Empty.IsVisible) return;
        var batch = _batches[Batches.SelectedIndex];
        var results = batch.GetProperty("results");
        Location.Text = System.IO.Path.Combine(_root, "batches", Text(batch, "id"));
        List<JsonElement> columns = [results.GetProperty("baseline"), results.GetProperty("candidate")];
        if (Selected(Prior, _previous))
            columns.Add(_previous[Prior.SelectedIndex].GetProperty("results").GetProperty("candidate"));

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
        int column = 0;
        string[] labels = [T("BaselineColumn"), T("Candidate"), T("PriorCandidate")];
        Row("Metric", _ => labels[column++], true);
        Row("Snapshot", x => Text(x, "snapshot")[7..19]);
        if (columns[0].TryGetProperty("actual", out _))
            Row("Actual", x => Text(x, "actual")[7..19]);
        Row("Evidence", x => T(x.TryGetProperty("rawVerified", out var raw) && raw.ValueKind == JsonValueKind.True
            ? "RawVerified" : Text(x, "state")));
        Row("Rate", x =>
        {
            var cases = x.GetProperty("cases").EnumerateObject().ToArray();
            int passed = cases.Count(c => c.Value.GetString() == "pass");
            return cases.Any(c => c.Value.GetString() == "unknown") ? "—" :
                $"{passed}/{cases.Length}   {(double)passed / cases.Length:P0}";
        }, true);
        bool portable = batch.TryGetProperty("format", out _);
        foreach (var entry in columns[0].GetProperty("cases").EnumerateObject())
        {
            string key = entry.Name;
            Row(key, x => T(Text(x.GetProperty("cases"), key)), literal: portable);
        }
        if (!portable) Row("Stop", x => T(Text(x, "termination")));
        foreach (string key in new[] { "rework", "elapsedMs", "modelRequests", "toolCalls", "inputTokens", "outputTokens" })
            Row(key, x => x.TryGetProperty(key, out var value) ? value.GetInt64().ToString("N0") : "—");
    }

    private async void Browse(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string name }) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
        if (files.Count == 1 && files[0].TryGetLocalPath() is { } path)
            this.FindControl<TextBox>(name)!.Text = path;
    }
}
