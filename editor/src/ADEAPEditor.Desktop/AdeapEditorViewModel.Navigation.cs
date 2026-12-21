using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private const string MessagePrefix = "Localization.Adeap.";
    private const int SearchLimit = 200;
    private long _outlineVersion;
    private long _searchVersion;
    private int _activeTab;
    private int _searchIndex = -1;
    private bool _searchPending;
    private bool _searchTruncated;
    private bool _searchBlocked;
    private EditorOutlineItem? _selectedEffectiveModule;
    private string? _effectiveModulePointer;

    [ObservableProperty] private IReadOnlyList<EditorOutlineItem> _sourceSections = [];
    [ObservableProperty] private IReadOnlyList<EditorSearchHitViewModel> _searchHits = [];
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _searchEntirePackage;

    public IReadOnlyList<EditorOutlineItem> EffectiveSections => _preview?.Sections ?? [];
    public IReadOnlyList<EditorOutlineItem> ModuleSections => _activeTab switch
    {
        0 or 3 => SourceSections,
        1 => EffectiveSections,
        _ => [],
    };
    public bool HasModuleNavigation => _activeTab switch
    {
        0 or 3 => HasDocument,
        1 => EffectiveConfigurationText.Length != 0,
        _ => false,
    };
    public bool CanSelectModule => !_disposed && !IsBusy && CanSelectStructuredSection;
    public EditorOutlineItem? SelectedModule
    {
        get => _activeTab switch
        {
            0 or 3 when SourceSections.Count > 0 => SelectedStructuredSection,
            1 => _selectedEffectiveModule,
            _ => null,
        };
        set
        {
            if (value is null || !CanSelectModule || !ModuleSections.Contains(value) || ReferenceEquals(value, SelectedModule))
                return;
            EditorVisit? previous = CurrentVisit();
            _activeAnchor = null;
            if (_activeTab == 1)
            {
                _selectedEffectiveModule = value;
                _effectiveModulePointer = value.Pointer;
                OnPropertyChanged();
            }
            else SelectedStructuredSection = value;
            if (_activeTab is 0 or 1) ModuleJumpRequested?.Invoke(value);
            StoreVisit(previous);
        }
    }
    public bool HasSearchHits => SearchHits.Count > 0;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool CanStepSearch => HasSearchHits && !_searchPending && !IsBusy;
    public string SearchStatus => _searchBlocked ? _localize(MessagePrefix + "SearchBlocked") :
        string.IsNullOrWhiteSpace(SearchQuery) ? "" :
        _searchPending ? _localize(MessagePrefix + "SearchPending") :
        SearchHits.Count == 0 ? _localize(MessagePrefix + "SearchNoMatches") :
        _searchIndex >= 0 ? Format(MessagePrefix + (_searchTruncated ? "SearchPositionLimited" : "SearchPosition"),
            _searchIndex + 1, SearchHits.Count) :
        Format(MessagePrefix + (_searchTruncated ? "SearchLimited" : "SearchCount"), SearchHits.Count);

    internal Task SearchTask { get; private set; } = Task.CompletedTask;
    internal Task OutlineTask { get; private set; } = Task.CompletedTask;
    internal event Action<EditorOutlineItem>? ModuleJumpRequested;

    private void NotifyModuleNavigation()
    {
        OnPropertyChanged(nameof(ModuleSections));
        OnPropertyChanged(nameof(SelectedModule));
        OnPropertyChanged(nameof(HasModuleNavigation));
        OnPropertyChanged(nameof(CanSelectModule));
    }

    private void SynchronizeEffectiveModules()
    {
        var modules = EffectiveSections;
        _selectedEffectiveModule = modules.FirstOrDefault(module => module.Pointer == _effectiveModulePointer) ??
                                   modules.FirstOrDefault();
        if (_activeTab == 1) NotifyModuleNavigation();
    }

    internal void SetActiveTab(int tab)
    {
        if (_activeTab == tab || tab < 0) return;
        bool changedSearchDocument = SearchTab(_activeTab) != SearchTab(tab);
        _activeTab = tab;
        _activeAnchor = null;
        if (tab == 3 && !HasStructuredChanges) RefreshStructuredFields();
        NotifyModuleNavigation();
        NotifyFileOverview();
        NotifyReferenceLinks();
        if (!UsePackageSearch && changedSearchDocument) RefreshSearch();
    }

    internal EditorSearchHitViewModel? StepSearch(bool previous)
    {
        if (!CanStepSearch) return null;
        int next = _searchIndex < 0 ? (previous ? SearchHits.Count - 1 : 0) :
            (_searchIndex + (previous ? -1 : 1) + SearchHits.Count) % SearchHits.Count;
        for (int count = 0; count < SearchHits.Count; count++)
        {
            var hit = SearchHits[next];
            if (hit.Target != EditorSearchTarget.Source || hit.FilePath == DocumentPath || CanOpen) return hit;
            next = (next + (previous ? -1 : 1) + SearchHits.Count) % SearchHits.Count;
        }
        _searchBlocked = true;
        OnPropertyChanged(nameof(SearchStatus));
        return null;
    }

    internal bool ActivateSearchHit(EditorSearchHitViewModel hit)
    {
        int index = SearchHits.ToList().IndexOf(hit);
        if (index < 0 || IsBusy || _searchPending) return false;
        if (hit.Target == EditorSearchTarget.Source && hit.FilePath != DocumentPath)
        {
            if (!CanOpen)
            {
                _searchBlocked = true;
                OnPropertyChanged(nameof(SearchStatus));
                return false;
            }
            var destination = PackageFiles.FirstOrDefault(file => file.Document.Snapshot.FilePath == hit.FilePath);
            if (destination is null) return false;
            EditorVisit? previous = CurrentVisit();
            _activeAnchor = null;
            SelectPackageFile(destination);
            RequestTab(0);
            StoreVisit(previous);
        }
        _searchIndex = index;
        _searchBlocked = false;
        OnPropertyChanged(nameof(SearchStatus));
        return true;
    }

    partial void OnSearchQueryChanged(string value) => RefreshSearch();
    partial void OnSearchEntirePackageChanged(bool value) => RefreshSearch();
    partial void OnSourceSectionsChanged(IReadOnlyList<EditorOutlineItem> value)
    {
        SetStructuredSections(value);
        if (_activeTab is 0 or 3) NotifyModuleNavigation();
    }

    private bool UsePackageSearch => SearchEntirePackage && HasPackage;
    private static int SearchTab(int tab) => tab is 1 or 2 ? tab : 0;

    private void RefreshSourceNavigation()
    {
        long version = ++_outlineVersion;
        _sourceReferenceLinks = [];
        if (_activeTab is 0 or 3) NotifyReferenceLinks();
        if (SourceSections.Count != 0) SourceSections = [];
        string text = Source;
        string? kind = _selectedPackageFile is { } current && current.Document.Snapshot.FilePath == DocumentPath
            ? current.Document.Kind : null;
        OutlineTask = HasDocument ? UpdateOutlineAsync(text, kind, DocumentPath, _package?.Data, version, _lifetime.Token) : Task.CompletedTask;
    }

    private void RefreshNavigationForSourceChange()
    {
        RefreshSourceNavigation();
        RefreshSearch();
    }

    private async Task UpdateOutlineAsync(string source, string? kind, string path, AdeapAgentPackage? package,
        long version, CancellationToken token)
    {
        try
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            if (version != Volatile.Read(ref _outlineVersion)) return;
            var navigation = await Task.Run(() => (Sections: BuildOutline(source, kind, token),
                Links: BuildLinks(source, path, package, token)), token).ConfigureAwait(false);
            await _dispatch(() =>
            {
                if (_disposed || version != _outlineVersion) return;
                _sourceReferenceLinks = navigation.Links;
                SourceSections = navigation.Sections;
                if (_activeTab is 0 or 3) NotifyReferenceLinks();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private IReadOnlyList<EditorOutlineItem> BuildOutline(string source, string? kind, CancellationToken token) =>
        AdeapProtocolOutline.Build(source, kind, token).Select(section => new EditorOutlineItem(section, _localize)).ToArray();

    private void RefreshSearch()
    {
        if (_disposed) return;
        long version = ++_searchVersion;
        _searchIndex = -1;
        _searchTruncated = false;
        _searchBlocked = false;
        _searchPending = !string.IsNullOrWhiteSpace(SearchQuery);
        SearchHits = [];
        NotifySearch();
        if (!_searchPending)
        {
            SearchTask = Task.CompletedTask;
            return;
        }

        SearchDocument[] documents;
        if (UsePackageSearch)
        {
            documents = PackageFiles.Select(file => new SearchDocument(file.Document.Snapshot.FilePath, file.RelativePath,
                file.Document.Snapshot.FilePath == DocumentPath ? Source : file.Document.Snapshot.Source, EditorSearchTarget.Source)).ToArray();
        }
        else
        {
            string path = DocumentPath;
            documents = _activeTab switch
            {
                1 => [new(path, _preview?.ConfigurationPath ?? "", EffectiveConfigurationText, EditorSearchTarget.Effective)],
                2 => [new(path, "", PromptMaterialsText, EditorSearchTarget.Prompt)],
                _ => [new(path, _selectedPackageFile?.RelativePath ?? Path.GetFileName(path), Source, EditorSearchTarget.Source)],
            };
        }
        SearchTask = FinishSearchAsync(documents, SearchQuery, version, _lifetime.Token);
    }

    private async Task FinishSearchAsync(SearchDocument[] documents, string query, long version, CancellationToken token)
    {
        try
        {
            await Task.Delay(130, token).ConfigureAwait(false);
            if (version != Volatile.Read(ref _searchVersion)) return;
            var hits = await Task.Run(() => FindHits(documents, query, version, token), token).ConfigureAwait(false);
            await _dispatch(() =>
            {
                if (_disposed || version != _searchVersion) return;
                _searchPending = false;
                _searchTruncated = hits.Count > SearchLimit;
                SearchHits = _searchTruncated ? hits.Take(SearchLimit).ToArray() : hits;
                NotifySearch();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private IReadOnlyList<EditorSearchHitViewModel> FindHits(SearchDocument[] documents, string query, long version, CancellationToken token)
    {
        var hits = new List<EditorSearchHitViewModel>();
        foreach (SearchDocument document in documents)
        {
            string source = document.Text;
            int line = 1;
            int lineStart = 0;
            for (int start = 0; start <= source.Length - query.Length;)
            {
                if (version != Volatile.Read(ref _searchVersion)) return hits;
                token.ThrowIfCancellationRequested();
                int offset = source.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                if (offset < 0) break;
                for (int i = start; i < offset; i++)
                {
                    if (source[i] == '\n')
                    {
                        line++;
                        lineStart = i + 1;
                    }
                }
                int clipStart = Math.Max(lineStart, offset - 45);
                int clipLength = Math.Min(source.Length - clipStart, 120);
                int newline = source.IndexOf('\n', clipStart, clipLength);
                if (newline >= 0) clipLength = newline - clipStart;
                string snippet = source.Substring(clipStart, clipLength).Trim();
                hits.Add(new(document.Path, document.RelativePath, document.Target, line, offset - lineStart + 1,
                    offset, query.Length, snippet));
                if (hits.Count > SearchLimit) return hits;
                // Count the match itself before starting the next scan, including a pasted multiline query.
                start = offset + query.Length;
                for (int i = offset; i < start; i++)
                    if (source[i] == '\n') { line++; lineStart = i + 1; }
            }
        }
        return hits;
    }

    private void NotifySearch()
    {
        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(HasSearchHits));
        OnPropertyChanged(nameof(CanStepSearch));
    }

    private sealed record SearchDocument(string Path, string RelativePath, string Text, EditorSearchTarget Target);
}

internal enum EditorSearchTarget
{
    Source,
    Effective,
    Prompt
}

public sealed class EditorSearchHitViewModel
{
    internal EditorSearchHitViewModel(string filePath, string relativePath, EditorSearchTarget target, int line, int column,
        int offset, int length, string preview)
    {
        FilePath = filePath;
        Target = target;
        Offset = offset;
        Length = length;
        Preview = preview;
        Location = relativePath.Length > 0 ? $"{relativePath}:{line}:{column}" : $"{line}:{column}";
    }

    internal string FilePath { get; }
    internal EditorSearchTarget Target { get; }
    public int Offset { get; }
    public int Length { get; }
    public string Preview { get; }
    public string Location { get; }
}

public sealed class EditorOutlineItem : ObservableObject
{
    private readonly Func<string, string> _localize;

    internal EditorOutlineItem(ProtocolSection section, Func<string, string> localize)
    {
        Section = section;
        _localize = localize;
    }

    internal ProtocolSection Section { get; }
    public string Pointer => Section.Pointer;
    public string Title => _localize("Localization.Adeap." + Section.Key);
    public string CategoryKey => Section.Category.ToString();
    public IBrush Brush => ProtocolJsonEditor.GetSectionBrush(CategoryKey);
    public int Offset => Section.Offset;
    public int Length => Section.Length;
    public int EndOffset => Section.EndOffset;
    public int Level => Section.Level;
    internal void RefreshLocalization() => OnPropertyChanged(nameof(Title));
}
