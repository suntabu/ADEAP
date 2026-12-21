using System.Collections.Concurrent;
using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapEditorViewModelTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AdeapVmTests", Guid.NewGuid().ToString("N"));
    private const string Definition = "{\"protocolVersion\":\"0.7\",\"kind\":\"AgentDefinition\"}";

    public AdeapEditorViewModelTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task External_change_does_not_overwrite_either_disk_or_unsaved_draft()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, Definition);
        using var model = Create();
        await model.OpenPathAsync(path);
        model.Source = Definition + "\n";
        string draft = model.Source;
        Assert.True(model.IsDirty);
        Assert.False(model.CanOpen);
        await File.WriteAllTextAsync(path, Definition + "  ");

        await model.SaveCommand.ExecuteAsync(null);

        Assert.True(model.HasConflict);
        Assert.Equal(draft, model.Source);
        Assert.Equal(Definition + "  ", model.ConflictSource);
        Assert.Equal(Definition + "  ", await File.ReadAllTextAsync(path));
        Assert.False(model.CanSave);
        await model.DiscardReloadCommand.ExecuteAsync(null);
        Assert.False(model.HasConflict);
        Assert.Equal("", model.ConflictSource);
        Assert.False(model.IsDirty);
        Assert.Equal(Definition + "  ", model.Source);
    }

    [Fact]
    public async Task Invalid_manifest_reports_operation_error_and_preserves_open_document()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        string manifest = Path.Combine(_directory, "agent.manifest.json");
        await File.WriteAllTextAsync(path, Definition);
        await File.WriteAllTextAsync(manifest, "{\"kind\":\"AgentManifest\"}");
        using var model = Create();
        await model.OpenPathAsync(path);
        string originalPath = model.DocumentPath;
        string originalSource = model.Source;

        await model.OpenPathAsync(manifest);

        Assert.True(model.HasOperationError);
        Assert.Equal(originalPath, model.DocumentPath);
        Assert.Equal(originalSource, model.Source);
        Assert.False(model.IsBusy);
        Assert.True(model.CanOpen);
    }

    [Fact]
    public async Task Invalid_draft_can_be_saved_without_claiming_schema_validity()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, Definition);
        using var model = Create();
        await model.OpenPathAsync(path);
        model.Source = "{";
        await model.SaveCommand.ExecuteAsync(null);
        await model.ValidateCommand.ExecuteAsync(null);

        Assert.Equal("{", await File.ReadAllTextAsync(path));
        Assert.False(model.IsDirty);
        Assert.NotEmpty(model.Diagnostics);
        Assert.True(model.IsValidationCurrent);
    }

    [Fact]
    public async Task Old_background_validation_cannot_replace_latest_result_or_publish_extra_refresh()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, Definition);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        AdeapValidationResult Validate(string source, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
                return new("AgentDefinition", "old", [new(AdeapDiagnosticCategory.Schema, "schema.const", "old", "/maxModelRounds", "", 1, 1, 0, 1)]);
            }
            return new("AgentDefinition", "latest", [new(AdeapDiagnosticCategory.Schema, "schema.required", "latest", "/name", "", 1, 1, 0, 1)]);
        }
        using var model = Create(Validate);
        try
        {
            await model.OpenPathAsync(path);
            Task old = model.ValidationTask;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int published = 0;
            model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.Diagnostics)) published++; };
            model.Source = Definition + "\n";
            await model.ValidateCommand.ExecuteAsync(null);
            Assert.Equal("latest", model.SchemaDigest);
            Assert.Equal("latest", Assert.Single(model.Diagnostics).Detail);
            Assert.Equal(1, published);

            release.Set();
            await old;
            Assert.Equal("latest", model.SchemaDigest);
            Assert.Equal("latest", Assert.Single(model.Diagnostics).Detail);
            Assert.Equal(1, published);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Disposed_editor_ignores_queued_validation_results()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, Definition);
        var queued = new ConcurrentQueue<Action>();
        using var model = new AdeapEditorViewModel(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            action => { queued.Enqueue(action); return Task.CompletedTask; });
        await model.OpenPathAsync(path);
        await model.ValidationTask;
        Assert.NotEmpty(queued);
        model.Dispose();
        while (queued.TryDequeue(out Action? apply)) apply();
        Assert.False(model.IsValidationCurrent);
        Assert.Empty(model.Diagnostics);
        Assert.False(model.CanOpen);
        Assert.False(model.CanSave);
    }

    private static AdeapEditorViewModel Create(Func<string, CancellationToken, AdeapValidationResult>? validate = null) =>
        new(new AdeapDocumentStore(), validate ?? new AdeapDocumentValidator().Validate,
            action => { action(); return Task.CompletedTask; });

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
