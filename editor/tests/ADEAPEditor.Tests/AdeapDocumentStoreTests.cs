using System.Text;
using System.Text.Json.Nodes;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapDocumentStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adeap-document-" + Guid.NewGuid().ToString("N"));
    private readonly AdeapDocumentStore _store = new();

    public AdeapDocumentStoreTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task Save_keeps_source_editable_even_if_json_is_unfinished_and_writes_utf8_lf()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.definition.json"));
        AdeapDocumentSnapshot original = await _store.OpenAsync(path);

        AdeapSaveResult result = await _store.SaveAsync(original, "{\r\n  \"unfinished\":\r\n");

        Assert.Equal(AdeapSaveStatus.Saved, result.Status);
        Assert.True(result.Snapshot.CanEdit);
        Assert.Equal("{\n  \"unfinished\":\n", result.Snapshot.Source);
        byte[] saved = await File.ReadAllBytesAsync(path);
        Assert.DoesNotContain((byte)'\r', saved);
        Assert.False(saved.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
        Assert.NotEqual(original.DiskDigest, result.Snapshot.DiskDigest);
    }

    [Fact]
    public async Task External_edit_causes_conflict_and_is_never_overwritten()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, "{}");
        AdeapDocumentSnapshot original = await _store.OpenAsync(path);
        await File.WriteAllTextAsync(path, "{\"external\":true}");

        AdeapSaveResult result = await _store.SaveAsync(original, "{\"myDraft\":true}");

        Assert.Equal(AdeapSaveStatus.Conflict, result.Status);
        Assert.Equal("{\"external\":true}", await File.ReadAllTextAsync(path));
        Assert.Equal("{\"external\":true}", result.Snapshot.Source);
    }

    [Fact]
    public async Task A_source_kind_typo_can_be_saved_and_corrected_in_the_same_edit_session()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.definition.json"));
        AdeapDocumentSnapshot original = await _store.OpenAsync(path);

        AdeapSaveResult typo = await _store.SaveAsync(original, "{\"kind\":\"AgentSnapshot\"}");
        AdeapDocumentSnapshot reopened = await _store.OpenAsync(path);
        AdeapSaveResult corrected = await _store.SaveAsync(reopened, original.Source);

        Assert.Equal(AdeapSaveStatus.Saved, typo.Status);
        Assert.True(typo.Snapshot.CanEdit);
        Assert.True(reopened.CanEdit);
        Assert.Equal("{\"kind\":\"AgentSnapshot\"}", reopened.Source);
        Assert.Equal(AdeapSaveStatus.Saved, corrected.Status);
        Assert.Equal(original.Source.Replace("\r\n", "\n", StringComparison.Ordinal), await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task An_unrecognized_source_kind_remains_editable_after_reopening()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, "{\"kind\":\"AgentDefiniton\"}");

        AdeapDocumentSnapshot original = await _store.OpenAsync(path);
        AdeapSaveResult result = await _store.SaveAsync(original, "{}");

        Assert.True(original.CanEdit);
        Assert.Equal(AdeapSaveStatus.Saved, result.Status);
    }

    [Theory]
    [InlineData("snapshot.v1.json", "agents/solo/snapshot.v1.json")]
    [InlineData("agent.definition.json", "agents/solo/snapshot.v1.json")]
    [InlineData("agent.manifest.json", "agents/solo/agent.manifest.json")]
    public async Task Frozen_or_discovery_documents_are_read_only_even_when_renamed(string fileName, string sample)
    {
        string path = Path.Combine(_directory, fileName);
        string source = AdeapDocumentValidatorTests.ReadExample(sample);
        await File.WriteAllTextAsync(path, source);

        AdeapDocumentSnapshot original = await _store.OpenAsync(path);
        AdeapSaveResult result = await _store.SaveAsync(original, "{}");

        Assert.False(original.CanEdit);
        Assert.Equal(AdeapSaveStatus.ReadOnly, result.Status);
        Assert.Equal(source, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("solo")]
    [InlineData("unity-team")]
    public async Task Manifest_discovery_opens_only_the_source_entry(string subdirectory)
    {
        string manifestPath = Path.Combine(_directory, "agent.manifest.json");
        string definitionPath = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(manifestPath, AdeapDocumentValidatorTests.ReadExample($"agents/{subdirectory}/agent.manifest.json"));
        var definition = JsonNode.Parse(AdeapDocumentValidatorTests.ReadExample($"agents/{subdirectory}/agent.definition.json"))!;
        definition["name"] = "Edited draft";
        await File.WriteAllTextAsync(definitionPath, definition.ToJsonString());

        AdeapDocumentSnapshot result = await _store.OpenDefinitionAsync(manifestPath);

        Assert.Equal(definitionPath, result.FilePath);
        Assert.True(result.CanEdit);
    }

    [Theory]
    [InlineData("../agent.definition.json", "document.definition_outside_directory")]
    [InlineData("%2e%2e/agent.definition.json", "document.definition_outside_directory")]
    [InlineData("snapshot.v1.json", "document.definition_outside_directory")]
    [InlineData("file:///C:/agent.definition.json", "document.nonlocal_definition_reference")]
    public async Task Manifest_discovery_rejects_external_or_frozen_targets(string uri, string code)
    {
        string manifestPath = Path.Combine(_directory, "agent.manifest.json");
        JsonObject manifest = JsonNode.Parse(AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.manifest.json"))!.AsObject();
        manifest["definition"]!["uri"] = uri;
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => _store.OpenDefinitionAsync(manifestPath));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(uri, error.Arguments["uri"]);
    }

    [Fact]
    public async Task Invalid_utf8_is_not_silently_replaced()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllBytesAsync(path, new byte[] { 0xc3, 0x28 });

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => _store.OpenAsync(path));
        Assert.Equal("document.invalid_utf8", error.ErrorCode);
        Assert.IsType<DecoderFallbackException>(error.InnerException);
    }

    [Fact]
    public async Task Cancellation_before_commit_leaves_original_bytes_untouched()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, "{}");
        AdeapDocumentSnapshot original = await _store.OpenAsync(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync(original, "{", cancellation.Token));
        Assert.Equal("{}", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Partial_write_failure_restores_original_and_the_same_snapshot_can_retry()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        byte[] previous = Encoding.UTF8.GetBytes("{\"name\":\"original source\"}\n");
        await File.WriteAllBytesAsync(path, previous);
        int writes = 0;
        var store = new AdeapDocumentStore(async (stream, replacement) =>
        {
            if (++writes == 1)
            {
                await stream.WriteAsync(replacement[..5]);
                await stream.FlushAsync();
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
                throw new IOException("injected_partial_write");
            }
            await stream.WriteAsync(replacement);
        });
        AdeapDocumentSnapshot original = await store.OpenAsync(path);

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => store.SaveAsync(original, "{\"name\":\"candidate\"}\n"));

        Assert.Equal("document.save_failed_restored", error.ErrorCode);
        Assert.Equal(previous, await File.ReadAllBytesAsync(path));
        Assert.Equal(previous, await File.ReadAllBytesAsync(error.Arguments["recoveryPath"]));
        Assert.Equal(path, error.Arguments["path"]);
        AdeapSaveResult retried = await store.SaveAsync(original, "{\"name\":\"candidate\"}\n");
        Assert.Equal(AdeapSaveStatus.Saved, retried.Status);
        Assert.Equal(2, writes);
        Assert.Equal("{\"name\":\"candidate\"}\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task A_failed_same_handle_restore_retains_a_complete_recovery_copy()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        byte[] previous = Encoding.UTF8.GetBytes("{\"name\":\"original source\"}\n");
        await File.WriteAllBytesAsync(path, previous);
        var store = new AdeapDocumentStore(async (stream, replacement) =>
        {
            await stream.WriteAsync(replacement[..5]);
            await stream.FlushAsync();
            await stream.DisposeAsync();
            throw new IOException("injected_broken_handle");
        });
        AdeapDocumentSnapshot original = await store.OpenAsync(path);

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => store.SaveAsync(original, "{\"name\":\"candidate\"}\n"));

        Assert.Equal("document.recovery_required", error.ErrorCode);
        Assert.Equal(previous, await File.ReadAllBytesAsync(error.Arguments["recoveryPath"]));
        Assert.IsType<AggregateException>(error.InnerException);
    }

    [Fact]
    public async Task Recovery_preparation_failure_does_not_touch_original_source()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        byte[] previous = Encoding.UTF8.GetBytes("{\"original\":true}\n");
        await File.WriteAllBytesAsync(path, previous);
        int writes = 0;
        var store = new AdeapDocumentStore((stream, replacement) =>
        {
            writes++;
            return stream.WriteAsync(replacement).AsTask();
        }, beforeRecoveryPreparation: () => throw new IOException("injected_backup_failure"));
        AdeapDocumentSnapshot original = await store.OpenAsync(path);

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => store.SaveAsync(original, "{}"));

        Assert.Equal("document.backup_failed", error.ErrorCode);
        Assert.Equal(0, writes);
        Assert.Equal(previous, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.EnumerateFiles(_directory));
    }

    [Theory]
    [InlineData("lead")]
    [InlineData("unity-team")]
    public async Task Manifest_rejects_a_different_definition_target(string subdirectory)
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        string manifestPath = Path.Combine(_directory, "agent.manifest.json");
        await File.WriteAllTextAsync(path, AdeapDocumentValidatorTests.ReadExample($"agents/{subdirectory}/agent.definition.json"));
        await File.WriteAllTextAsync(manifestPath, AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.manifest.json"));

        AdeapDocumentException error = await Assert.ThrowsAsync<AdeapDocumentException>(() => _store.OpenDefinitionAsync(manifestPath));
        Assert.Equal("document.definition_target_mismatch", error.ErrorCode);
    }

    [Fact]
    public async Task Manifest_does_not_bind_unknown_draft_identity_and_direct_open_can_repair_it()
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        string manifestPath = Path.Combine(_directory, "agent.manifest.json");
        await File.WriteAllTextAsync(path, "{\"kind\":\"AgentSnapshot\"}");
        await File.WriteAllTextAsync(manifestPath, AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.manifest.json"));

        var error = await Assert.ThrowsAsync<AdeapDocumentException>(() => _store.OpenDefinitionAsync(manifestPath));
        Assert.Equal("document.definition_target_mismatch", error.ErrorCode);
        AdeapDocumentSnapshot source = await _store.OpenAsync(path);

        Assert.True(source.CanEdit);
        Assert.Equal("{\"kind\":\"AgentSnapshot\"}", source.Source);
    }

    [Theory]
    [InlineData("""{"kind":"\uD800"}""")]
    [InlineData("""{"\uD800":1}""")]
    public async Task Bad_escaped_unicode_in_source_metadata_remains_editable_and_gets_a_token_diagnostic(string source)
    {
        string path = Path.Combine(_directory, "agent.definition.json");
        await File.WriteAllTextAsync(path, source);

        AdeapDocumentSnapshot opened = await _store.OpenAsync(path);

        Assert.True(opened.CanEdit);
        AdeapDiagnostic error = Assert.Single(new AdeapDocumentValidator().Validate(opened.Source).Diagnostics);
        Assert.Equal("syntax.invalid_unicode", error.Code);
        Assert.Contains("\\uD800", opened.Source.Substring(error.Offset, error.Length));
        Assert.Equal(AdeapSaveStatus.Saved, (await _store.SaveAsync(opened, "{}")).Status);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
