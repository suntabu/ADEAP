using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AdeapEditor.Desktop;

// Table edits are materialized only when applying the module or switching to JSON.
public sealed partial class DecisionChoices : ObservableObject
{
    private const int TableLimit = 256;
    private readonly Action _changed;
    private readonly string _original;
    private readonly Func<string, string> _localize;
    private (string Id, string Criteria)[] _loaded = [];
    private bool _tableEdited;
    private string? _error;

    internal DecisionChoices(string source, Action changed, Func<string, string> localize)
    {
        _original = _raw = source;
        _changed = changed;
        _localize = localize;
        LoadTable();
    }

    public ObservableCollection<DecisionChoiceRow> Rows { get; } = [];
    [ObservableProperty] private bool _table;
    [ObservableProperty] private string _raw;
    public bool CanAdd => Rows.Count < TableLimit;
    public string Error => _error == null ? "" : _localize("Localization.Adeap." + _error);
    internal bool Dirty => _tableEdited || Raw != _original;

    private void ErrorKey(string? key)
    {
        if (_error == key) return;
        _error = key;
        OnPropertyChanged(nameof(Error));
    }

    private bool LoadTable()
    {
        try
        {
            using var doc = JsonDocument.Parse(Raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var array = doc.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > TableLimit)
                throw new FormatException();
            var items = new List<(string, string)>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2 ||
                    !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("criteria", out var criteria) || criteria.ValueKind != JsonValueKind.String)
                    throw new FormatException();
                items.Add((id.GetString()!, criteria.GetString()!));
            }
            _loaded = items.ToArray();
            Rows.Clear();
            foreach (var (id, criteria) in items) Rows.Add(new(this, id, criteria));
            _tableEdited = false;
            Table = true;
            OnPropertyChanged(nameof(CanAdd));
            ErrorKey(null);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            // Keep the original editable JSON intact if a two-column projection would lose information.
            ErrorKey("ChoicesShape");
            return false;
        }
    }

    [RelayCommand]
    private void ShowTable()
    {
        if (!Table) LoadTable();
    }

    [RelayCommand]
    private void ShowJson()
    {
        if (!Table) return;
        string json = Materialize();
        _tableEdited = false;
        Table = false;
        Raw = json;
        ErrorKey(null);
        _changed();
    }

    internal string Materialize() => !_tableEdited ? Raw :
        JsonSerializer.Serialize(Rows.Select(row => new { id = row.Id, criteria = row.Criteria }),
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    internal bool Validate()
    {
        if (!Table) return true; // Raw JSON follows the editor's normal draft validation path.
        string? key = Rows.Count < 2 ? "ChoicesMinimum" :
            Rows.Any(r => string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Criteria)) ? "ChoicesEmpty" :
            Rows.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != Rows.Count ? "DevError.duplicate_choice" : null;
        ErrorKey(key);
        return key == null;
    }

    partial void OnRawChanged(string value)
    {
        ErrorKey(null);
        _changed();
    }

    internal void Changed()
    {
        _tableEdited = !Rows.Select(r => (r.Id, r.Criteria)).SequenceEqual(_loaded);
        ErrorKey(null);
        _changed();
    }

    [RelayCommand]
    private void Add()
    {
        if (!CanAdd) return;
        Rows.Add(new(this, "", ""));
        Reordered();
    }

    internal void Move(DecisionChoiceRow row, int direction)
    {
        int from = Rows.IndexOf(row);
        if (from < 0) return;
        if (direction == 0) Rows.RemoveAt(from);
        else if (from + direction >= 0 && from + direction < Rows.Count) Rows.Move(from, from + direction);
        Reordered();
    }

    private void Reordered()
    {
        foreach (var row in Rows) row.RefreshPosition();
        OnPropertyChanged(nameof(CanAdd));
        Changed();
    }
}

public sealed partial class DecisionChoiceRow : ObservableObject
{
    private readonly DecisionChoices _editor;
    internal DecisionChoiceRow(DecisionChoices editor, string id, string criteria)
    {
        _editor = editor;
        _id = id;
        _criteria = criteria;
    }
    [ObservableProperty] private string _id;
    [ObservableProperty] private string _criteria;
    public bool CanMoveUp => _editor.Rows.IndexOf(this) > 0;
    public bool CanMoveDown => _editor.Rows.IndexOf(this) < _editor.Rows.Count - 1;
    partial void OnIdChanged(string value) => _editor.Changed();
    partial void OnCriteriaChanged(string value) => _editor.Changed();
    [RelayCommand] private void Up() => _editor.Move(this, -1);
    [RelayCommand] private void Down() => _editor.Move(this, 1);
    [RelayCommand] private void Delete() => _editor.Move(this, 0);
    internal void RefreshPosition()
    {
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
    }
}
