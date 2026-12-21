using System.Text.Json;
using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class EditorNavigationWorkflowTests
{
    [Fact]
    public async Task Structured_edit_and_raw_editor_share_the_same_draft_and_disk_save()
    {
        string directory = Directory.CreateTempSubdirectory("adeap-form-").FullName;
        string sourcePath = Path.Combine(directory, "agent.definition.json");
        try
        {
            string original = await File.ReadAllTextAsync(Fixture("agents", "solo", "agent.definition.json"));
            await File.WriteAllTextAsync(sourcePath, original);
            using var model = CreateModel();
            await model.OpenPathAsync(sourcePath);
            await model.OutlineTask;
            model.SetActiveTab(3);
            model.SelectedStructuredSection = Assert.Single(model.StructuredSections, section => section.Pointer == "/maxModelRounds");
            await model.StructuredTask;

            var field = Assert.Single(model.StructuredFields);
            field.ValueText = "4";
            Assert.True(model.IsDirty);
            Assert.True(model.IsSourceReadOnly);
            Assert.Equal(original, model.Source);
            await model.ApplyStructuredCommand.ExecuteAsync(null);
            Assert.False(model.HasStructuredChanges);
            Assert.False(model.IsSourceReadOnly);
            using JsonDocument current = JsonDocument.Parse(model.Source);
            Assert.Equal(4, current.RootElement.GetProperty("maxModelRounds").GetInt32());
            Assert.Equal(original, model.GetDraftDiff()!.Value.LeftText);
            Assert.Equal(model.Source, model.GetDraftDiff()!.Value.RightText);
            Assert.Equal(original, await File.ReadAllTextAsync(sourcePath));
            await model.SaveCommand.ExecuteAsync(null);
            Assert.Equal(model.Source, await File.ReadAllTextAsync(sourcePath));
            Assert.False(model.IsDirty);
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Package_and_current_view_search_find_matches_and_protect_the_draft()
    {
        using var model = CreateModel();
        await model.OpenPackageAsync(Fixture("agents", "solo", "agent.manifest.json"));
        await model.PreviewTask;
        model.SearchEntirePackage = true;
        model.SearchQuery = "effectiveConfiguration";
        await model.SearchTask;
        var frozenMatch = Assert.Single(model.SearchHits, hit => hit.Location.StartsWith("agents/solo/snapshot.v2.json:", StringComparison.Ordinal));

        model.Source += "\n";
        await model.SearchTask;
        frozenMatch = Assert.Single(model.SearchHits, hit => hit.Location.StartsWith("agents/solo/snapshot.v2.json:", StringComparison.Ordinal));
        Assert.False(model.ActivateSearchHit(frozenMatch));
        Assert.EndsWith("agent.definition.json", model.DocumentPath);
        await model.DiscardReloadCommand.ExecuteAsync(null);
        await model.SearchTask;
        frozenMatch = Assert.Single(model.SearchHits, hit => hit.Location.StartsWith("agents/solo/snapshot.v2.json:", StringComparison.Ordinal));
        Assert.True(model.ActivateSearchHit(frozenMatch));
        Assert.EndsWith("snapshot.v2.json", model.DocumentPath);
        Assert.Equal("effectiveConfiguration", model.Source.Substring(frozenMatch.Offset, frozenMatch.Length));

        model.SearchEntirePackage = false;
        model.SetActiveTab(1);
        model.SearchQuery = "maxModelRounds";
        await model.SearchTask;
        var match = Assert.Single(model.SearchHits);
        Assert.Equal(EditorSearchTarget.Effective, match.Target);
        Assert.Equal("maxModelRounds", model.EffectiveConfigurationText.Substring(match.Offset, match.Length));
    }

    [Fact]
    public async Task Saving_a_member_draft_preserves_the_group_and_enables_evaluation()
    {
        using var model = CreateModel();
        string root = Directory.CreateTempSubdirectory("adeap-development-").FullName;
        string copy = Path.Combine(root, "core");
        Assert.False(Directory.Exists(copy));
        string originals = Path.Combine(DevelopmentService.Checkout(), "docs", "spec", "examples", "core");
        foreach (string file in Directory.EnumerateFiles(originals, "*.json", SearchOption.AllDirectories))
        {
            string dest = Path.Combine(copy, Path.GetRelativePath(originals, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        string team = Path.Combine(copy, "agents", "unity-team");
        string manifest = Path.Combine(team, "agent.manifest.json");
        string original = await File.ReadAllTextAsync(manifest);
        await model.OpenPackageAsync(manifest);
        await Task.WhenAll(model.PreviewTask, model.WorkflowLoadTask);
        model.SelectedPackageFile = Assert.Single(model.PackageFiles, item =>
            item.Document.Snapshot.FilePath == Path.Combine(copy, "agents", "lead", "agent.definition.json"));
        const string revision = "依据最新测试回执分配工作并审核交付。失败时向负责成员转达实际诊断，复核时只接受当前产物的独立检查结果。";
        model.Source = model.Source.Replace("分配工作并审核提交", revision);
        Assert.True(model.IsDirty);
        Assert.False(model.CanEvaluate);
        // Saving queues a second preview and workflow scan. Wait for both generations
        // to release their input files before deleting the temporary Windows workspace.
        var previous = Task.WhenAll(model.PreviewTask, model.WorkflowLoadTask);
        await model.SaveCommand.ExecuteAsync(null);
        await Task.WhenAll(previous, model.PreviewTask, model.WorkflowLoadTask);
        Assert.True(model.CanEvaluate);
        Assert.Equal(manifest, model.DevelopmentManifest);
        Assert.Contains(revision, await File.ReadAllTextAsync(model.DocumentPath));
        Assert.Equal(original, await File.ReadAllTextAsync(manifest));
        Directory.Delete(root, recursive: true);
    }

    private static AdeapEditorViewModel CreateModel()
    {
        IReadOnlyDictionary<string, string> language = L10n.Load("zh-CN");
        return new(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            action => { action(); return Task.CompletedTask; }, key => language[key]);
    }

    private static string Fixture(params string[] path) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "Packages", ..path]);
}
