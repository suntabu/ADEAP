using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private EditorOutlineItem? _selectedStructuredSection;
    private string? _structuredBase;
    private long _structuredVersion;
    private bool _structuredBusy;
    private bool _structuredLoading;
    private bool _structuredDirty;
    private string? _structuredError;

    [ObservableProperty] private IReadOnlyList<EditorStructuredField> _structuredFields = [];
    public IReadOnlyList<EditorOutlineItem> StructuredSections => SourceSections;
    public bool HasStructuredChanges => _structuredDirty;
    public bool IsSourceReadOnly => IsReadOnly || HasStructuredChanges;
    public bool IsStructuredReadOnly => IsReadOnly || _structuredBusy;
    public bool CanSelectStructuredSection => !_structuredBusy && !HasStructuredChanges;
    public bool CanApplyStructured => HasStructuredChanges && !IsStructuredReadOnly;
    public bool CanRevertStructured => HasStructuredChanges && !_structuredBusy;
    public string StructuredStatus => _structuredError is { } error ? _localize(MessagePrefix + error) :
        _structuredLoading || _structuredBusy ? _localize(MessagePrefix + "Busy") :
        SelectedStructuredSection is null ? _localize(MessagePrefix + "StructuredSelect") :
        HasStructuredChanges ? _localize(MessagePrefix + "StructuredPending") :
        IsStructuredReadOnly ? _localize(MessagePrefix + "ReadOnly") : _localize(MessagePrefix + "StructuredHint");

    public EditorOutlineItem? SelectedStructuredSection
    {
        get => _selectedStructuredSection;
        set
        {
            if (!CanSelectStructuredSection || value is null || !StructuredSections.Contains(value) ||
                ReferenceEquals(_selectedStructuredSection, value)) return;
            _selectedStructuredSection = value;
            OnPropertyChanged();
            if (_activeTab is 0 or 3) OnPropertyChanged(nameof(SelectedModule));
            if (_activeTab == 3) RefreshStructuredFields();
        }
    }

    internal Task StructuredTask { get; private set; } = Task.CompletedTask;

    private void SetStructuredSections(IReadOnlyList<EditorOutlineItem> sections)
    {
        OnPropertyChanged(nameof(StructuredSections));
        if (sections.Count == 0)
        {
            ++_structuredVersion;
            if (!HasStructuredChanges)
            {
                _structuredLoading = false;
                _structuredError = null;
                ReplaceStructuredFields([], null);
            }
            return;
        }
        var match = sections.FirstOrDefault(item => item.Pointer == _selectedStructuredSection?.Pointer) ?? sections[0];
        if (!HasStructuredChanges)
        {
            _selectedStructuredSection = match;
            OnPropertyChanged(nameof(SelectedStructuredSection));
            if (_activeTab == 3) RefreshStructuredFields();
        }
    }

    private void RefreshStructuredFields()
    {
        long version = ++_structuredVersion;
        _structuredLoading = false;
        _structuredError = null;
        ReplaceStructuredFields([], null);
        if (_selectedStructuredSection is not { } selected || !StructuredSections.Contains(selected))
        {
            StructuredTask = Task.CompletedTask;
            OnPropertyChanged(nameof(StructuredStatus));
            return;
        }
        _structuredLoading = true;
        OnPropertyChanged(nameof(StructuredStatus));
        StructuredTask = LoadFieldsAsync(Source, selected.Section, _sourceReferenceLinks, version, _lifetime.Token);
    }

    private async Task LoadFieldsAsync(string source, ProtocolSection section, IReadOnlyList<EditorReferenceLink> links,
        long version, CancellationToken token)
    {
        try
        {
            var fields = await Task.Run(() => AdeapStructuredModule.Read(source, section, token)
                .Select(field => new EditorStructuredField(field, this, _localize, links.Where(link =>
                    link.Pointer == field.Pointer || link.Pointer.StartsWith(field.Pointer + "/", StringComparison.Ordinal)).ToArray()))
                .ToArray(), token).ConfigureAwait(false);
            await _dispatch(() =>
            {
                if (_disposed || version != _structuredVersion) return;
                _structuredLoading = false;
                ReplaceStructuredFields(fields, source);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException error)
        {
            await _dispatch(() =>
            {
                if (_disposed || version != _structuredVersion) return;
                _structuredLoading = false;
                _structuredError = StructuredErrorKey(error.Message);
                NotifyStructured();
            }).ConfigureAwait(false);
        }
    }

    private void ReplaceStructuredFields(IReadOnlyList<EditorStructuredField> fields, string? original)
    {
        _structuredBase = original;
        _structuredDirty = false;
        StructuredFields = fields;
        NotifyStructured();
    }

    internal void OnStructuredFieldEdited()
    {
        bool dirty = StructuredFields.Any(field => field.HasChanges);
        if (dirty == _structuredDirty && _structuredError == null) return;
        _structuredDirty = dirty;
        _structuredError = null;
        NotifyStructured();
    }

    [RelayCommand(CanExecute = nameof(CanApplyStructured))]
    private Task ApplyStructuredAsync() => ApplyStructuredDraftAsync();

    private async Task<bool> ApplyStructuredDraftAsync()
    {
        if (!HasStructuredChanges) return true;
        if (!CanApplyStructured || _structuredBase != Source)
        {
            _structuredError = "StructuredStale";
            NotifyStructured();
            return false;
        }
        if (StructuredFields.Any(field => field.Choices?.Validate() == false)) return false;
        string source = Source;
        long version = _structuredVersion;
        var edits = StructuredFields.Where(field => field.HasChanges).Select(field => field.Edit).ToArray();
        _structuredBusy = true;
        NotifyStructured();
        try
        {
            CancellationToken token = _lifetime.Token;
            string replacement = await Task.Run(() => AdeapStructuredModule.Replace(source, edits, token), token);
            if (_disposed || version != _structuredVersion || Source != source) return false;
            ReplaceStructuredFields([], null);
            Source = replacement;
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (InvalidDataException error)
        {
            _structuredError = StructuredErrorKey(error.Message);
            return false;
        }
        finally
        {
            _structuredBusy = false;
            if (!_disposed) NotifyStructured();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRevertStructured))]
    private void RevertStructured() => RefreshStructuredFields();

    private void NotifyStructured()
    {
        OnPropertyChanged(nameof(HasStructuredChanges));
        OnPropertyChanged(nameof(CanSelectStructuredSection));
        OnPropertyChanged(nameof(StructuredStatus));
        OnPropertyChanged(nameof(IsStructuredReadOnly));
        foreach (var field in StructuredFields) field.RefreshReadOnly();
        ApplyStructuredCommand.NotifyCanExecuteChanged();
        RevertStructuredCommand.NotifyCanExecuteChanged();
        NotifyDocumentState();
    }

    private static string StructuredErrorKey(string key) => key switch
    {
        "structured.invalid_source" => "StructuredInvalidSource",
        "structured.stale_field" => "StructuredStale",
        "structured.wrong_type" => "StructuredWrongType",
        "structured.overlap" => "StructuredOverlap",
        "structured.invalid_value" => "StructuredInvalidValue",
        _ => "StructuredInvalidModule",
    };
}

public sealed partial class EditorStructuredField : ObservableObject
{
    private readonly StructuredJsonField _field;
    private readonly AdeapEditorViewModel _owner;
    private readonly Func<string, string> _localize;

    internal EditorStructuredField(StructuredJsonField field, AdeapEditorViewModel owner, Func<string, string> localize,
        IReadOnlyList<EditorReferenceLink> links)
    {
        _field = field;
        _owner = owner;
        _localize = localize;
        _valueText = field.ValueText;
        _booleanValue = field.BooleanValue;
        Links = links;
        if (field.Pointer == "/parameters/choices" && field.Kind == JsonValueKind.Array)
            Choices = new(field.ValueText, _owner.OnStructuredFieldEdited, localize);
    }

    [ObservableProperty] private string _valueText;
    [ObservableProperty] private bool _booleanValue;
    public string Name => _field.Name;
    public string Pointer => _field.Pointer;
    public bool IsBoolean => _field.Kind is JsonValueKind.True or JsonValueKind.False;
    public DecisionChoices? Choices { get; }
    public bool HasChoices => Choices != null;
    public bool IsText => !IsBoolean && !HasChoices;
    public bool IsMultiline => _field.Kind is JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.String;
    public bool IsReadOnly => _owner.IsStructuredReadOnly;
    public bool CanEdit => !IsReadOnly;
    public IReadOnlyList<EditorReferenceLink> Links { get; }
    public bool HasLinks => Links.Count > 0;
    public string KindLabel => _localize("Localization.Adeap.StructuredKind" + (IsBoolean ? "Boolean" : _field.Kind.ToString()));

    internal bool HasChanges => Choices?.Dirty ?? (IsBoolean ? BooleanValue != _field.BooleanValue : ValueText != _field.ValueText);
    internal StructuredJsonEdit Edit => new(_field, Choices?.Materialize() ?? ValueText, BooleanValue);
    partial void OnValueTextChanged(string value) => _owner.OnStructuredFieldEdited();
    partial void OnBooleanValueChanged(bool value) => _owner.OnStructuredFieldEdited();
    internal void RefreshReadOnly()
    {
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanEdit));
    }
    internal void RefreshLabel() => OnPropertyChanged(nameof(KindLabel));
}
