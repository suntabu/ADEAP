using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace AdeapEditor.Desktop;

public sealed partial class CaseEditorWindow : Window
{
    private readonly record struct Case(string id, string text, string expected);
    private sealed record EditorRow(Grid View, TextBox Id, TextBox Input, ComboBox Expected);
    private readonly List<EditorRow> _rows = [];
    private readonly string[] _choices = [];
    private readonly IDevelopmentService? _service;
    private readonly string _revision = "";
    internal Task JsonUpdate { get; private set; } = Task.CompletedTask;
    private int _edit;
    private bool _saving;
    private bool _confirmReset;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string T(string key) => L10n.T("Localization.Adeap." + key);

    public CaseEditorWindow()
    {
        InitializeComponent();
        Save.IsEnabled = false;
    }

    internal CaseEditorWindow(JsonElement data, IDevelopmentService service) : this()
    {
        _service = service;
        Save.IsEnabled = true;
        _revision = data.GetProperty("revision").GetString()!;
        _choices = data.GetProperty("choiceIds").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Source.Text = data.GetProperty("source").GetString();
        Closing += (_, args) => args.Cancel = _saving;
        Source.TextChanged += (_, _) => { if (!Table.IsVisible) JsonUpdate = InspectJson(); };
        Closed += (_, _) => _edit++;
        Mode(false);
        LoadTable();
    }

    private void Mode(bool table)
    {
        Table.IsVisible = Reset.IsVisible = Add.IsVisible = table;
        TableMode.Classes.Set("accent", table);
        JsonMode.Classes.Set("accent", !table);
        Source.IsVisible = !table;
        Hint.Text = T(table ? "CaseTableHint" : "DevCasesHint");
        Refresh();
        _edit++;
        if (!table) JsonUpdate = InspectJson();
    }

    private async Task InspectJson()
    {
        int revision = ++_edit;
        Count.Text = "— / 100";
        Problem.Text = "";
        await Task.Delay(120);
        if (revision != _edit || _saving) return;
        string source = Source.Text ?? "";
        try
        {
            var items = await Task.Run(() => Parse(source));
            if (revision != _edit || _saving) return;
            Count.Text = $"{items.Count} / 100";
            Validate(items);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            if (revision == _edit && !_saving)
                Problem.Text = error is FormatException ? error.Message : T("CaseJsonError") + " " + error.Message;
        }
    }

    private void Refresh()
    {
        _confirmReset = false;
        Reset.Content = T("CaseReset");
        Count.Text = $"{_rows.Count} / 100";
        Add.IsEnabled = _rows.Count < 100;
        Problem.Text = "";
    }

    private static List<Case> Parse(string source)
    {
        using var doc = JsonDocument.Parse(source, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 100)
            throw new FormatException(T("DevError.invalid_cases"));
        var result = new List<Case>();
        foreach (var row in root.EnumerateArray())
        {
            string Field(string key)
            {
                if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 3 ||
                    !row.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
                    throw new FormatException(string.Format(T("CaseShape"), result.Count + 1));
                return value.GetString()!;
            }
            result.Add(new Case(Field("id"), Field("text"), Field("expected")));
        }
        return result;
    }

    private List<Case> Values() => _rows.Select(row => new Case(
        row.Id.Text ?? "", row.Input.Text ?? "", row.Expected.SelectedItem as string ?? "")).ToList();

    private void LoadTable()
    {
        try
        {
            var cases = Parse(Source.Text ?? "");
            _rows.Clear();
            Rows.Children.Clear();
            foreach (var item in cases) Insert(item, _rows.Count);
            Mode(true);
            if (cases.Any(c => !_choices.Contains(c.expected)))
                Problem.Text = T("CaseChanged");
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            Problem.Text = T("CaseJsonError") + " " + error.Message;
        }
    }

    private void ShowTable(object? sender, RoutedEventArgs args)
    {
        if (!Table.IsVisible) LoadTable();
    }

    private void ShowJson(object? sender, RoutedEventArgs args)
    {
        if (!Table.IsVisible) return;
        Source.Text = JsonSerializer.Serialize(Values(), Json);
        Mode(false);
    }

    private void Insert(Case item, int position, bool focus = false)
    {
        if (_rows.Count >= 100) { Problem.Text = T("DevError.invalid_cases"); return; }
        var view = new Grid { ColumnDefinitions = new ColumnDefinitions("106,*,154,144"), ColumnSpacing = 8 };
        var id = new TextBox { Text = item.id };
        var input = new TextBox { Text = item.text, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            AcceptsReturn = true, MaxHeight = 110 };
        // Preserve old IDs when the draft changed. Never silently choose another answer.
        bool known = _choices.Contains(item.expected);
        var expected = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = known || item.expected.Length == 0 ? _choices : _choices.Append(item.expected).ToArray(),
            PlaceholderText = T("CaseChoose") };
        if (item.expected.Length > 0) expected.SelectedItem = item.expected;
        var copy = new Button { Content = T("CaseCopy"), Padding = new Thickness(8, 6) };
        var delete = new Button { Content = T("CaseDelete"), Padding = new Thickness(8, 6) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(copy);
        actions.Children.Add(delete);
        var row = new EditorRow(view, id, input, expected);
        copy.Click += (_, _) => Insert(new Case(NextId(), input.Text ?? "", expected.SelectedItem as string ?? ""),
            _rows.IndexOf(row) + 1, true);
        delete.Click += (_, _) =>
        {
            _rows.Remove(row);
            Rows.Children.Remove(view);
            Refresh();
        };
        id.TextChanged += (_, _) => DisarmReset();
        input.TextChanged += (_, _) => DisarmReset();
        expected.SelectionChanged += (_, _) => DisarmReset();
        foreach (Control cell in new Control[] { id, input, expected, actions })
        {
            Grid.SetColumn(cell, view.Children.Count);
            view.Children.Add(cell);
        }
        _rows.Insert(position, row);
        Rows.Children.Insert(position, view);
        Refresh();
        if (focus) Dispatcher.UIThread.Post(() => { input.Focus(); input.BringIntoView(); });
    }

    private void DisarmReset()
    {
        if (_confirmReset) Refresh();
    }

    private string NextId()
    {
        int n = 1;
        while (_rows.Any(row => row.Id.Text == $"T{n:00}")) n++;
        return $"T{n:00}";
    }

    private void AddRow(object? sender, RoutedEventArgs args) =>
        Insert(new Case(NextId(), "", ""), _rows.Count, true);

    private void StartOver(object? sender, RoutedEventArgs args)
    {
        if (!_confirmReset)
        {
            _confirmReset = true;
            Reset.Content = T("CaseResetConfirm");
            Problem.Text = T("CaseResetHint");
            return;
        }
        _rows.Clear();
        Rows.Children.Clear();
        AddRow(sender, args);
    }

    private void Validate(List<Case> cases)
    {
        if (cases.Count == 0) throw new FormatException(T("DevError.invalid_cases"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < cases.Count; i++)
        {
            var c = cases[i];
            string? key = !Regex.IsMatch(c.id, @"^[A-Za-z0-9_-]{1,64}\z") ? "CaseInvalidId" :
                !seen.Add(c.id) ? "CaseDuplicate" :
                string.IsNullOrWhiteSpace(c.text) || c.text.EnumerateRunes().Count() > 2048 ? "CaseInvalidText" :
                string.IsNullOrWhiteSpace(c.expected) || c.expected.EnumerateRunes().Count() > 128 ||
                !_choices.Contains(c.expected) ? "CaseInvalidChoice" : null;
            if (key == null) continue;
            if (Table.IsVisible) _rows[i].View.BringIntoView();
            throw new FormatException(string.Format(T(key), i + 1));
        }
    }

    private async void SaveCases(object? sender, RoutedEventArgs args)
    {
        if (_saving || _service is null) return;
        try
        {
            var cases = Table.IsVisible ? Values() : Parse(Source.Text ?? "");
            Validate(cases);
            var data = JsonSerializer.Serialize(new { revision = _revision, source = JsonSerializer.Serialize(cases, Json) });
            _saving = true;
            IsEnabled = false;
            await _service.InvokeAsync("save-cases", data);
            _saving = false;
            Close(true);
        }
        catch (Exception error)
        {
            var key = "Localization.Adeap.DevError." + error.Message;
            string localized = L10n.T(key);
            Problem.Text = error is FormatException ? error.Message :
                localized != key ? localized : T("DevError") + " " + error.Message;
        }
        finally
        {
            IsEnabled = true;
            _saving = false;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close(false);
}
