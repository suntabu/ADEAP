using System.Text.Json;
using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapRecentStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("adeap-recent-").FullName;
    private string HistoryPath => Path.Combine(_directory, "recent.json");

    [Fact]
    public async Task Recent_entries_are_bounded_newest_first_and_deduplicated_after_restart()
    {
        string[] oldEntries = Enumerable.Range(0, AdeapRecentStore.Limit + 4)
            .Select(index => Path.Combine(_directory, $"file-{index}.json")).ToArray();
        await File.WriteAllTextAsync(HistoryPath, JsonSerializer.Serialize(oldEntries));
        var store = new AdeapRecentStore(HistoryPath);
        var initial = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(AdeapRecentStore.Limit, initial.Count);

        string alias = Path.Combine(_directory, "nested", "..", "file-2.json");
        await store.RecordAsync(alias, initial, CancellationToken.None);
        var reloaded = await new AdeapRecentStore(HistoryPath).LoadAsync(CancellationToken.None);

        Assert.Equal(oldEntries[2], reloaded[0]);
        Assert.Equal(oldEntries[0], reloaded[1]);
        Assert.Single(reloaded, path => path == oldEntries[2]);
        Assert.Equal(AdeapRecentStore.Limit, reloaded.Count);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"history\": []}")]
    [InlineData("[null, 2, \"relative.json\", \"\\ud800\"]")]
    public async Task Unusable_history_is_recoverable_on_the_next_record(string existing)
    {
        await File.WriteAllTextAsync(HistoryPath, existing);
        var store = new AdeapRecentStore(HistoryPath);
        Assert.Empty(await store.LoadAsync(CancellationToken.None));

        string current = Path.Combine(_directory, "today", "agent.manifest.json");
        await store.RecordAsync(current, [], CancellationToken.None);
        Assert.Equal(current, Assert.Single(await store.LoadAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task Successful_manifest_open_records_the_entry_and_recent_command_preserves_a_dirty_draft()
    {
        string manifest = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "solo", "agent.manifest.json");
        string separateFile = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(separateFile, "{\"protocolVersion\":\"0.7\",\"kind\":\"AgentDefinition\"}");
        using (var previousWindow = CreateModel())
        {
            await previousWindow.LoadRecentEntriesAsync(new AdeapRecentStore(HistoryPath));
            await previousWindow.OpenPathAsync(manifest);
            Assert.Equal(manifest, Assert.Single(previousWindow.RecentEntries).Path);
            Assert.EndsWith("agent.definition.json", previousWindow.DocumentPath);
            await previousWindow.OpenPathAsync(separateFile);
            await previousWindow.OpenPathAsync(Path.Combine(_directory, "missing.json"));
            Assert.Equal(new[] { separateFile, manifest }, previousWindow.RecentEntries.Select(entry => entry.Path));
        }

        using var model = CreateModel();
        await model.LoadRecentEntriesAsync(new AdeapRecentStore(HistoryPath));
        EditorRecentEntry agentEntry = Assert.Single(model.RecentEntries, entry => entry.Path == manifest);
        EditorRecentEntry fileEntry = Assert.Single(model.RecentEntries, entry => entry.Path == separateFile);
        Assert.Equal("solo", agentEntry.Name);
        await model.OpenRecentCommand.ExecuteAsync(fileEntry);
        Assert.Equal(separateFile, model.DocumentPath);
        agentEntry = Assert.Single(model.RecentEntries, entry => entry.Path == manifest);
        Assert.True(model.OpenRecentCommand.CanExecute(agentEntry));
        model.Source += "\n";
        Assert.False(model.OpenRecentCommand.CanExecute(agentEntry));
        await model.OpenRecentCommand.ExecuteAsync(agentEntry);
        Assert.Equal(separateFile, model.DocumentPath);
        Assert.True(model.IsDirty);
    }

    private static AdeapEditorViewModel CreateModel() => new(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
        action => { action(); return Task.CompletedTask; });

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }
}
