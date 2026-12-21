using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdeapEditor.Core;
using CommunityToolkit.Mvvm.Input;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private AdeapRecentStore? _recentStore;
    private Task? _recentLoad;
    private IReadOnlyList<EditorRecentEntry> _recentEntries = [];

    public IReadOnlyList<EditorRecentEntry> RecentEntries => _recentEntries;
    public bool HasRecentEntries => _recentEntries.Count > 0;

    internal Task LoadRecentEntriesAsync()
    {
        if (_disposed || _recentLoad is not null) return _recentLoad ?? Task.CompletedTask;
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(directory) ? Task.CompletedTask :
            LoadRecentEntriesAsync(new AdeapRecentStore(Path.Combine(directory, "ADEAPEditor", "recent.json")));
    }

    internal Task LoadRecentEntriesAsync(AdeapRecentStore store)
    {
        if (_disposed || _recentLoad is not null) return _recentLoad ?? Task.CompletedTask;
        _recentStore = store;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CanOpen)) OpenRecentCommand.NotifyCanExecuteChanged();
        };
        return _recentLoad = LoadRecentCoreAsync(store, _lifetime.Token);
    }

    private async Task LoadRecentCoreAsync(AdeapRecentStore store, CancellationToken token)
    {
        try
        {
            var paths = await store.LoadAsync(token).ConfigureAwait(false);
            await PublishRecentEntriesAsync(paths).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RecordSuccessfulOpenAsync(string entryPath)
    {
        if (_disposed || _recentStore is not { } store) return;
        CancellationToken token = _lifetime.Token;
        try
        {
            if (_recentLoad is not null) await _recentLoad;
            if (token.IsCancellationRequested) return;
            string[] previousPaths = RecentEntries.Select(entry => entry.Path).ToArray();
            var paths = await store.RecordAsync(entryPath, previousPaths, token).ConfigureAwait(false);
            await PublishRecentEntriesAsync(paths).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private Task PublishRecentEntriesAsync(IReadOnlyList<string> paths)
    {
        EditorRecentEntry[] entries = paths.Select(path => new EditorRecentEntry(path)).ToArray();
        return _dispatch(() =>
        {
            if (_disposed) return;
            _recentEntries = entries;
            OnPropertyChanged(nameof(RecentEntries));
            OnPropertyChanged(nameof(HasRecentEntries));
            OpenRecentCommand.NotifyCanExecuteChanged();
        });
    }

    private bool CanOpenRecent(EditorRecentEntry? entry) => CanOpen && entry is not null && RecentEntries.Contains(entry);

    [RelayCommand(CanExecute = nameof(CanOpenRecent))]
    private Task OpenRecentAsync(EditorRecentEntry? entry) =>
        entry is not null && CanOpenRecent(entry) ? OpenPathAsync(entry.Path) : Task.CompletedTask;
}

public sealed class EditorRecentEntry
{
    internal EditorRecentEntry(string path)
    {
        Path = path;
        string filename = System.IO.Path.GetFileName(path);
        if (string.Equals(filename, "agent.manifest.json", StringComparison.OrdinalIgnoreCase) &&
            System.IO.Path.GetDirectoryName(path) is { } directory)
        {
            string folder = System.IO.Path.GetFileName(directory);
            if (!string.IsNullOrEmpty(folder)) filename = folder;
        }
        Name = string.IsNullOrEmpty(filename) ? path : filename;
    }

    public string Name { get; }
    public string Path { get; }
}
