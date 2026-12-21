using System;
using System.Text.Json;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace AdeapEditor.Desktop;

public sealed partial class EditorDiffWindow : Window
{
    private static readonly IBrush Removed = Brush.Parse("#32E06464");
    private static readonly IBrush Added = Brush.Parse("#3947A875");
    private static readonly IBrush Approximate = Brush.Parse("#2FCB912F");
    private const int NavigationContextLines = 3;
    private readonly ProtocolJsonEditor _left;
    private readonly ProtocolJsonEditor _right;
    private readonly TextBlock _summary;
    private readonly TextBlock _location;
    private readonly Button _previous;
    private readonly Button _next;
    private readonly Grid _snapshotOptions;
    private readonly ComboBox _leftSnapshot;
    private readonly ComboBox _rightSnapshot;
    private readonly ComboBox _snapshotContent;
    private CancellationTokenSource? _running;
    private EditorLineDiffResult? _result;
    private int _current;
    private bool _isOpen;
    private bool _syncing;
    private DeliveryComparison? _deliveries;
    private readonly CheckBox _syncScroll;

    internal Task ComparisonTask { get; private set; } = Task.CompletedTask;

    public EditorDiffWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _left = this.FindControl<ProtocolJsonEditor>("LeftDocument")!;
        _right = this.FindControl<ProtocolJsonEditor>("RightDocument")!;
        _summary = this.FindControl<TextBlock>("DiffSummaryText")!;
        _location = this.FindControl<TextBlock>("DiffLocationText")!;
        _previous = this.FindControl<Button>("PreviousChange")!;
        _next = this.FindControl<Button>("NextChange")!;
        _snapshotOptions = this.FindControl<Grid>("SnapshotDiffOptions")!;
        _leftSnapshot = this.FindControl<ComboBox>("LeftSnapshot")!;
        _rightSnapshot = this.FindControl<ComboBox>("RightSnapshot")!;
        _snapshotContent = this.FindControl<ComboBox>("SnapshotDiffContent")!;

        _syncScroll = this.FindControl<CheckBox>("SyncScroll")!;
        _left.TextArea.TextView.ScrollOffsetChanged += (_, _) => Synchronize(_left, _right);
        _right.TextArea.TextView.ScrollOffsetChanged += (_, _) => Synchronize(_right, _left);
        _syncScroll.IsCheckedChanged += (_, _) => Synchronize(_left, _right);
        Opened += OnOpened;
        Closed += (_, _) =>
        {
            _isOpen = false;
            _running?.Cancel();
        };
    }

    public EditorDiffWindow(string leftLabel, string leftText, string rightLabel, string rightText) : this()
    {
        var leftHeading = this.FindControl<TextBlock>("LeftLabel")!;
        var rightHeading = this.FindControl<TextBlock>("RightLabel")!;
        leftHeading.Text = leftLabel;
        rightHeading.Text = rightLabel;
        ToolTip.SetTip(leftHeading, leftLabel);
        ToolTip.SetTip(rightHeading, rightLabel);
        _left.Text = leftText;
        _right.Text = rightText;
    }

    internal EditorDiffWindow(SnapshotComparison comparison) : this()
    {
        Title = L10n.T("Localization.Adeap.DiffSnapshotTitle");
        _snapshotOptions.IsVisible = true;
        this.FindControl<StackPanel>("SnapshotDiffContentOptions")!.IsVisible = true;
        this.FindControl<TextBlock>("LeftLabel")!.IsVisible = false;
        this.FindControl<TextBlock>("RightLabel")!.IsVisible = false;

        var template = new FuncDataTemplate<SnapshotComparisonItem>((item, _) =>
            new TextBlock { Text = item?.Label ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
        _leftSnapshot.ItemTemplate = template;
        _rightSnapshot.ItemTemplate = template;
        _leftSnapshot.ItemsSource = comparison.Items;
        _rightSnapshot.ItemsSource = comparison.Items;
        _leftSnapshot.SelectedItem = comparison.Left;
        _rightSnapshot.SelectedItem = comparison.Right;
        _snapshotContent.SelectedIndex = 0;
    }

    internal void SetDeliveries(DeliveryComparison view)
    {
        _deliveries = view;
        var summary = this.FindControl<TextBlock>("CaseSummary")!;
        summary.Text = view.Summary;
        summary.IsVisible = true;
        if (view.Cases.Count == 0) return;
        this.FindControl<Grid>("CaseNavigation")!.IsVisible = true;
        var picker = this.FindControl<ComboBox>("CasePicker")!;
        var failed = this.FindControl<CheckBox>("FailedOnly")!;
        var previous = this.FindControl<Button>("PreviousCase")!;
        var next = this.FindControl<Button>("NextCase")!;
        failed.IsEnabled = view.Cases.Any(row => row.Failed);
        var all = new DeliveryCase("", L10n.T("Localization.Adeap.DiffAllCases"), false);
        picker.ItemTemplate = new FuncDataTemplate<DeliveryCase>((item, _) =>
            new TextBlock { Text = item?.Label ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
        void Filter()
        {
            string? id = (picker.SelectedItem as DeliveryCase)?.Id;
            var rows = failed.IsChecked == true ? view.Cases.Where(x => x.Failed).ToArray()
                : view.Cases.Prepend(all).ToArray();
            picker.ItemsSource = rows;
            picker.SelectedItem = rows.FirstOrDefault(x => x.Id == id) ?? rows[0];
        }
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not DeliveryCase item) return;
            previous.IsEnabled = picker.SelectedIndex > 0;
            next.IsEnabled = picker.SelectedIndex < picker.ItemCount - 1;
            if (_isOpen) ShowDelivery(view, item);
        };
        failed.IsCheckedChanged += (_, _) => Filter();
        previous.Click += (_, _) => picker.SelectedIndex--;
        next.Click += (_, _) => picker.SelectedIndex++;
        Filter();
    }

    private void ShowDelivery(DeliveryComparison view, DeliveryCase? item)
    {
        _left.Text = _right.Text = "";
        _left.ScrollToHome();
        _right.ScrollToHome();
        string? id = item?.Id;
        StartComparison(() => view.Render(string.IsNullOrEmpty(id) ? null : id));
    }

    // Text is unwrapped. Map the top visible line across inserted or deleted blocks.
    private double CorrespondingLine(double line, bool fromLeft)
    {
        if (_result is not { Hunks.Count: > 0, IsCoarse: false } diff) return line;
        var hunks = diff.Hunks;
        int lo = 0, hi = hunks.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            var change = hunks[mid];
            if ((fromLeft ? change.LeftStart : change.RightStart) <= line) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return line;
        var h = hunks[lo - 1];
        int start = fromLeft ? h.LeftStart : h.RightStart;
        int mapped = fromLeft ? h.RightStart : h.LeftStart;
        int length = fromLeft ? h.LeftLength : h.RightLength;
        int other = fromLeft ? h.RightLength : h.LeftLength;
        return line >= start + length
            ? mapped + other + (line - start - length)
            : mapped + (line - start) * other / length;
    }

    private void Synchronize(ProtocolJsonEditor source, ProtocolJsonEditor target)
    {
        if (_syncing || !_isOpen || _result == null || _syncScroll.IsChecked != true) return;
        double unit = source.TextArea.TextView.DefaultLineHeight;
        if (!(unit > 0)) return;
        _syncing = true;
        try
        {
            // The outer ScrollViewer can lag one event behind the actual text viewport.
            var offset = source.TextArea.TextView.ScrollOffset;
            double line = 1 + offset.Y / unit;
            double y = (CorrespondingLine(line, source == _left) - 1) * target.TextArea.TextView.DefaultLineHeight;
            var viewport = (Avalonia.Controls.Primitives.IScrollable)target.TextArea.TextView;
            viewport.Offset = new Avalonia.Vector(offset.X, Math.Max(0, y));
        }
        finally { _syncing = false; }
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        Opened -= OnOpened;
        _isOpen = true;
        if (_deliveries != null)
        {
            ShowDelivery(_deliveries, this.FindControl<ComboBox>("CasePicker")!.SelectedItem as DeliveryCase);
            return;
        }
        if (_snapshotOptions.IsVisible)
        {
            CompareSelectedSnapshots();
            return;
        }

        string left = _left.Text ?? "";
        string right = _right.Text ?? "";
        StartComparison(() => (left, right));
    }

    private void OnSnapshotInputChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_isOpen) CompareSelectedSnapshots();
    }

    private void CompareSelectedSnapshots()
    {
        if (_leftSnapshot.SelectedItem is not SnapshotComparisonItem left ||
            _rightSnapshot.SelectedItem is not SnapshotComparisonItem right)
            return;

        bool fullJson = _snapshotContent.SelectedIndex == 1;
        ToolTip.SetTip(_leftSnapshot, left.RelativePath);
        ToolTip.SetTip(_rightSnapshot, right.RelativePath);
        // A snapshot or content selection immediately changes the headings. Clear the old text with it.
        _left.Text = "";
        _right.Text = "";
        StartComparison(() => (left.ReadText(fullJson), right.ReadText(fullJson)));
    }

    private void StartComparison(Func<(string Left, string Right)> readTexts)
    {
        _running?.Cancel();
        var running = _running = new CancellationTokenSource();
        _result = null;
        _previous.IsEnabled = false;
        _next.IsEnabled = false;
        _location.Text = "";
        _left.SetLineMarkers([]);
        _right.SetLineMarkers([]);
        _summary.Text = L10n.T("Localization.Adeap.DiffAnalyzing");
        ComparisonTask = CompareAsync(readTexts, running);
    }

    private async Task CompareAsync(Func<(string Left, string Right)> readTexts, CancellationTokenSource running)
    {
        CancellationToken token = running.Token;
        try
        {
            var comparison = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var (left, right) = readTexts();
                return (Left: left, Right: right, Result: EditorLineDiff.Compare(left, right, token));
            }, token);
            if (token.IsCancellationRequested) return;
            _left.Text = comparison.Left;
            _right.Text = comparison.Right;
            ApplyResult(comparison.Result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (JsonException)
        {
            if (!token.IsCancellationRequested) _summary.Text = L10n.T("Localization.Adeap.DiffFailed");
        }
        finally
        {
            if (ReferenceEquals(_running, running)) _running = null;
            running.Dispose();
        }
    }

    private void ApplyResult(EditorLineDiffResult result)
    {
        _result = result;
        _summary.Text = result.Hunks.Count == 0 ? L10n.T("Localization.Adeap.DiffNoChanges") :
            result.IsCoarse ? L10n.T("Localization.Adeap.DiffCoarse") :
            string.Format(L10n.T(_deliveries != null ? "Localization.Adeap.DiffBlocks" : "Localization.Adeap.DiffSummary"), result.Hunks.Count);
        if (result.Hunks.Count == 0) return;

        var left = new EditorLineMarker[result.Hunks.Count];
        var right = new EditorLineMarker[result.Hunks.Count];
        for (int i = 0; i < result.Hunks.Count; i++)
        {
            EditorDiffHunk hunk = result.Hunks[i];
            left[i] = new(hunk.LeftStart, hunk.LeftLength, result.IsCoarse ? Approximate : Removed);
            right[i] = new(hunk.RightStart, hunk.RightLength, result.IsCoarse ? Approximate : Added);
        }
        _left.SetLineMarkers(left);
        _right.SetLineMarkers(right);
        GoToChange(0);
    }

    private void OnPrevious(object? sender, RoutedEventArgs args) => GoToChange(_current - 1);
    private void OnNext(object? sender, RoutedEventArgs args) => GoToChange(_current + 1);

    private void GoToChange(int index)
    {
        if (_result is not { Hunks.Count: > 0 } result) return;
        _current = Math.Clamp(index, 0, result.Hunks.Count - 1);
        EditorDiffHunk hunk = result.Hunks[_current];
        _syncing = true;
        try
        {
            _left.ScrollTo(Math.Clamp(hunk.LeftStart - NavigationContextLines, 1, _left.Document.LineCount), 1);
            _right.ScrollTo(Math.Clamp(hunk.RightStart - NavigationContextLines, 1, _right.Document.LineCount), 1);
        }
        finally { _syncing = false; }
        _previous.IsEnabled = _current > 0;
        _next.IsEnabled = _current + 1 < result.Hunks.Count;
        _location.Text = string.Format(L10n.T("Localization.Adeap.DiffPosition"), _current + 1, result.Hunks.Count);
    }
}
