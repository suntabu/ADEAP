using System.Text.Json;
using System.Text.Json.Nodes;
using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapAgentPackageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("adeap-package-").FullName;
    private readonly AdeapAgentPackageLoader _loader = new();

    [Fact]
    public async Task Group_links_source_and_frozen_members_without_reading_unreferenced_files()
    {
        CopyExamples();
        await File.WriteAllTextAsync(Path.Combine(_root, "agents", "unity-team", "unrelated.json"), "{}");

        AdeapAgentPackage package = await _loader.OpenAsync(Manifest("unity-team"));

        Assert.All(package.References, edge => Assert.Equal(AdeapReferenceStatus.Verified, edge.Status));
        Assert.Equal(new[] { "coordinator", "developer", "lead", "tester" }, package.References.Where(edge =>
            edge.FromPath == package.DefinitionPath && edge.JsonPointer.StartsWith("/members/", StringComparison.Ordinal))
            .Select(edge => edge.Label).OrderBy(label => label, StringComparer.Ordinal));
        Assert.Contains(package.Documents, file => file.RelativePath == "agents/developer/snapshot.v1.json" && !file.Snapshot.CanEdit);
        Assert.Contains(package.Documents, file => file.RelativePath == "evaluation/review.rule.json");
        Assert.Contains(package.Documents, file => file.Kind == "PromptTemplates" && file.Validation.IsValid);
        Assert.DoesNotContain(package.Documents, file => file.RelativePath.EndsWith("unrelated.json", StringComparison.Ordinal));
        Assert.Equal(new[] { "agents/developer/agent.definition.json", "agents/lead/agent.definition.json",
            "agents/tester/agent.definition.json", "agents/unity-coordinator/agent.definition.json", "agents/unity-team/agent.definition.json" },
            package.Documents.Where(file => file.Snapshot.CanEdit).Select(file => file.RelativePath).OrderBy(path => path, StringComparer.Ordinal));
        AdeapPackageSnapshot current = Assert.Single(package.Snapshots, snapshot => snapshot.IsCurrent);
        Assert.Equal("v3", current.SnapshotId);
        Assert.EndsWith("snapshot.v3.json", current.Path);
        Assert.True(current.IsEffectiveVerified);
        var pinnedCoordinator = Assert.Single(package.References, edge => edge.FromPath == current.Path && edge.IsCoordinatorMember);
        Assert.EndsWith("agents/unity-coordinator/snapshot.v2.json", pinnedCoordinator.TargetPath!.Replace('\\', '/'));
        Assert.DoesNotContain(package.References, edge => edge.FromPath == pinnedCoordinator.TargetPath && edge.TargetPath == current.Path);
    }

    [Fact]
    public async Task Direct_open_of_the_team_lead_keeps_the_file_tree_in_the_agent_context()
    {
        CopyExamples();
        using var model = CreateModel();
        string definition = Path.Combine(_root, "agents", "lead", "agent.definition.json");

        await model.OpenPathAsync(definition);
        await model.PreviewTask;

        Assert.Equal("开发组长", model.PackageContextTitle);
        Assert.Equal(definition, model.SelectedPackageTreeNode?.File?.Document.Snapshot.FilePath);
        Assert.Equal(new[]
        {
            "agents/lead/agent.definition.json", "agents/lead/agent.manifest.json", "agents/lead/snapshot.v1.json",
            "agents/shared/renderer.json", "agents/shared/templates.json", "spec-revision.2026-12-20.1.json"
        }, model.PackageTree.SelectMany(node => node.DescendantsAndSelf()).Where(node => node.IsFile)
            .Select(node => node.File!.RelativePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Missing_and_mismatched_references_leave_the_rest_of_the_agent_readable()
    {
        CopyExamples();
        File.Delete(Path.Combine(_root, "agents", "shared", "templates.json"));
        string snapshot = Path.Combine(_root, "agents", "solo", "snapshot.v2.json");
        JsonObject node = JsonNode.Parse(await File.ReadAllTextAsync(snapshot))!.AsObject();
        node["effectiveConfiguration"]!["settings"]!["maxModelRounds"] = 4;
        await File.WriteAllTextAsync(snapshot, node.ToJsonString());

        AdeapAgentPackage package = await _loader.OpenAsync(Manifest("solo"));

        Assert.Contains(package.References, edge => edge.Uri.EndsWith("templates.json", StringComparison.Ordinal)
            && edge.Status == AdeapReferenceStatus.Missing);
        Assert.Contains(package.References, edge => edge.Uri == "snapshot.v2.json"
            && edge.Status == AdeapReferenceStatus.DigestMismatch && edge.ActualDigest != edge.ExpectedDigest);
        Assert.Contains(package.Documents, file => file.Snapshot.CanEdit);
        Assert.Contains(package.Snapshots, snapshot => snapshot.IsCurrent && snapshot.SnapshotId == "v1");

        using var model = CreateModel();
        await model.OpenPackageAsync(Manifest("solo"));
        Assert.True(model.CanCompareSnapshots);
        var comparison = Assert.IsType<SnapshotComparison>(model.GetSnapshotComparison());
        Assert.All(comparison.Items, item => Assert.EndsWith("未核验", item.Label));
        var altered = Assert.Single(comparison.Items, item => item.RelativePath.EndsWith("snapshot.v2.json", StringComparison.Ordinal));
        Assert.Equal(4, JsonNode.Parse(altered.ReadText(fullJson: false))!["settings"]!["maxModelRounds"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Optional_source_archive_is_read_only_and_its_absence_keeps_the_snapshot_usable(bool hasArchive)
    {
        CopyExamples();
        string directory = Path.Combine(_root, "agents", "solo");
        const string archiveName = "source.archive.json";
        string archivedSource = await File.ReadAllTextAsync(Path.Combine(directory, "agent.definition.json"));
        if (hasArchive)
            await File.WriteAllTextAsync(Path.Combine(directory, archiveName), archivedSource);

        string path = Path.Combine(directory, "snapshot.v1.json");
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        snapshot["sourceArchive"] = new JsonObject
        {
            ["uri"] = archiveName,
            ["digest"] = AdeapJsonDigest.Compute(archivedSource),
        };
        string source = snapshot.ToJsonString();
        string digest = AdeapJsonDigest.Compute(source);
        await File.WriteAllTextAsync(path, source);
        string manifestPath = Manifest("solo");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        manifest["currentSnapshot"]!["digest"] = digest;
        foreach (var reference in manifest["snapshots"]!.AsArray())
        {
            if (reference!["uri"]!.GetValue<string>() == "snapshot.v1.json")
                reference["digest"] = digest;
        }
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());

        AdeapAgentPackage package = await _loader.OpenAsync(manifestPath);

        Assert.Contains(package.References, edge => edge.JsonPointer == "/sourceArchive" &&
            edge.Status == (hasArchive ? AdeapReferenceStatus.Verified : AdeapReferenceStatus.Missing));
        Assert.True(Assert.Single(package.Snapshots, item => item.IsCurrent).IsEffectiveVerified);

        if (hasArchive)
        {
            using var model = CreateModel();
            await model.OpenPackageAsync(manifestPath);
            var archive = Assert.Single(model.PackageFiles, file => file.FileName == archiveName);
            model.SelectedPackageFile = archive;
            Assert.True(model.IsReadOnly);
            Assert.Equal("源稿存档", model.FileOverviewTitle);
            Assert.EndsWith("源稿存档", model.FileOverviewHeading);
        }
    }

    [Fact]
    public async Task Manifest_cannot_follow_a_remote_or_outside_collection_snapshot()
    {
        CopyExamples();
        string path = Manifest("solo");
        JsonObject manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        manifest["currentSnapshot"]!["uri"] = "https://example.invalid/snapshot.json";
        manifest["snapshots"]![0]!["uri"] = "../../../outside.json";
        await File.WriteAllTextAsync(path, manifest.ToJsonString());

        AdeapAgentPackage package = await _loader.OpenAsync(path);

        Assert.Contains(package.References, edge => edge.Status == AdeapReferenceStatus.InvalidUri && edge.TargetPath is null);
        Assert.Contains(package.References, edge => edge.Status == AdeapReferenceStatus.OutsideRoot && edge.TargetPath is null);
        Assert.Contains(package.Snapshots, snapshot => snapshot.SnapshotId == "v2");
    }

    [Fact]
    public async Task Saving_source_refreshes_reference_status_and_preserves_frozen_configuration()
    {
        CopyExamples();
        using var model = CreateModel();
        string manifestPath = Manifest("solo");
        string originalManifest = await File.ReadAllTextAsync(manifestPath);
        await model.OpenPackageAsync(manifestPath);
        await model.PreviewTask;
        Assert.True(model.HasPackage);
        Assert.False(model.HasPackageIssues);
        string frozen = model.EffectiveConfigurationText;
        Assert.Contains("\"maxModelRounds\": 6", frozen);
        Assert.Contains("templates.json", model.PromptMaterialsText);

        JsonObject draft = JsonNode.Parse(model.Source)!.AsObject();
        draft["maxModelRounds"] = 3;
        model.Source = draft.ToJsonString();
        await model.SaveCommand.ExecuteAsync(null);
        await model.PreviewTask;

        Assert.False(model.HasPackageIssues);
        Assert.Equal(originalManifest, await File.ReadAllTextAsync(manifestPath));
        Assert.Equal(frozen, model.EffectiveConfigurationText);
        using JsonDocument saved = JsonDocument.Parse(model.Source);
        Assert.Equal(3, saved.RootElement.GetProperty("maxModelRounds").GetInt32());
    }

    [Fact]
    public async Task Invalid_same_identity_draft_stays_editable_after_save_reload_and_reopen()
    {
        CopyExamples();
        string manifestPath = Manifest("solo");
        using var model = CreateModel();
        await model.OpenPackageAsync(manifestPath);
        var draft = JsonNode.Parse(model.Source)!.AsObject();
        draft["name"] = "";
        model.Source = draft.ToJsonString();
        await model.SaveCommand.ExecuteAsync(null);
        await model.RefreshPackageCommand.ExecuteAsync(null);

        Assert.False(model.IsReadOnly);
        Assert.False(model.IsDirty);
        Assert.False(model.HasOperationError);
        Assert.True(model.HasPackageIssues);
        Assert.Equal(2, model.PackageSnapshots.Count);

        AdeapAgentPackage package = await _loader.OpenAsync(manifestPath);
        var definition = Assert.Single(package.Documents, document => document.Snapshot.FilePath == package.DefinitionPath);
        Assert.True(definition.Snapshot.CanEdit);
        Assert.False(definition.Validation.IsValid);
        Assert.Equal(AdeapReferenceStatus.InvalidDocument,
            Assert.Single(package.References, reference => reference.JsonPointer == "/definition").Status);
        Assert.True(Assert.Single(package.Snapshots, snapshot => snapshot.IsCurrent).IsEffectiveVerified);

        using var reopened = CreateModel();
        await reopened.OpenPackageAsync(manifestPath);
        Assert.False(reopened.IsReadOnly);
        draft["name"] = "Repaired draft";
        reopened.Source = draft.ToJsonString();
        await reopened.SaveCommand.ExecuteAsync(null);
        Assert.False(reopened.HasPackageIssues);
        Assert.False(reopened.IsDirty);
    }

    [Fact]
    public async Task Group_member_draft_can_be_edited_without_changing_the_selected_frozen_group()
    {
        CopyExamples();
        using var model = CreateModel();
        await model.OpenPackageAsync(Manifest("unity-team"));
        await model.PreviewTask;
        string frozen = model.EffectiveConfigurationText;
        Assert.Contains("\"memberId\": \"developer\"", frozen);
        var member = Assert.Single(model.PackageFiles, file => file.RelativePath == "agents/developer/agent.definition.json");

        model.SelectedPackageFile = member;
        Assert.False(model.IsReadOnly);
        var draft = JsonNode.Parse(model.Source)!.AsObject();
        draft["name"] = "我的开发者草稿";
        model.Source = draft.ToJsonString();
        await model.SaveCommand.ExecuteAsync(null);
        await model.PreviewTask;

        Assert.Equal(member.RelativePath, model.SelectedPackageFile!.RelativePath);
        Assert.False(model.HasPackageIssues);
        Assert.Equal(frozen, model.EffectiveConfigurationText);

        model.SetActiveTab(1);
        var memberLink = Assert.Single(model.EffectiveReferenceLinks,
            link => link.Title == "agents/developer/snapshot.v1.json");
        Assert.StartsWith("/settings/members/", memberLink.Pointer, StringComparison.Ordinal);
        Assert.True(memberLink.CanFollow);
        Assert.True(await model.FollowReferenceAsync(memberLink));
        Assert.Equal("agents/developer/snapshot.v1.json", model.SelectedPackageFile!.RelativePath);
        Assert.True(model.IsReadOnly);
    }

    [Fact]
    public async Task Authored_member_link_cannot_edit_an_agent_with_a_different_identity()
    {
        CopyExamples();
        string definitionPath = Path.Combine(_root, "agents", "unity-team", "agent.definition.json");
        var definition = JsonNode.Parse(await File.ReadAllTextAsync(definitionPath))!.AsObject();
        var developer = Assert.Single(definition["members"]!.AsArray(), member =>
            member!["memberId"]!.GetValue<string>() == "developer");
        developer!["agent"]!["agentId"] = "urn:example:agent:wrong-developer";
        await File.WriteAllTextAsync(definitionPath, definition.ToJsonString());
        string manifestPath = Manifest("unity-team");

        AdeapAgentPackage package = await _loader.OpenAsync(manifestPath);
        var link = Assert.Single(package.References, edge => edge.FromPath == definitionPath && edge.Label == "developer");
        Assert.Equal(AdeapReferenceStatus.TargetMismatch, link.Status);
        Assert.False(Assert.Single(package.Documents, document => document.RelativePath == "agents/developer/agent.definition.json")
            .Snapshot.CanEdit);
        Assert.True(Assert.Single(package.Snapshots, snapshot => snapshot.IsCurrent).IsEffectiveVerified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manifest_does_not_attach_another_agent_as_its_editable_draft(bool schemaValid)
    {
        CopyExamples();
        string path = Path.Combine(_root, "agents", "solo", "agent.definition.json");
        File.Copy(Path.Combine(_root, "agents", "lead", "agent.definition.json"), path, overwrite: true);
        if (!schemaValid)
        {
            var invalid = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            invalid["name"] = "";
            await File.WriteAllTextAsync(path, invalid.ToJsonString());
        }

        AdeapAgentPackage package = await _loader.OpenAsync(Manifest("solo"));

        var locator = Assert.Single(package.References, edge => edge.JsonPointer == "/definition");
        Assert.Equal(schemaValid ? AdeapReferenceStatus.TargetMismatch : AdeapReferenceStatus.InvalidDocument, locator.Status);
        Assert.Null(locator.ExpectedDigest);
        Assert.Null(package.DefinitionPath);
        Assert.False(Assert.Single(package.Documents, document => document.Snapshot.FilePath == path).Snapshot.CanEdit);
        Assert.True(Assert.Single(package.Snapshots, snapshot => snapshot.IsCurrent).IsEffectiveVerified);

        AdeapAgentPackage explicitlyOpened = await _loader.OpenAsync(path);
        Assert.Equal(path, explicitlyOpened.DefinitionPath);
        Assert.True(Assert.Single(explicitlyOpened.Documents, document => document.Snapshot.FilePath == path).Snapshot.CanEdit);
        Assert.Empty(explicitlyOpened.Snapshots);
        Assert.DoesNotContain(explicitlyOpened.Documents, document => document.Kind == "AgentSnapshot");

        using var model = CreateModel();
        await model.OpenPathAsync(path);
        var draft = JsonNode.Parse(model.Source)!.AsObject();
        draft["name"] = "Correctable draft";
        model.Source = draft.ToJsonString();
        await model.SaveCommand.ExecuteAsync(null);
        Assert.Equal(path, model.DocumentPath);
        Assert.False(model.IsReadOnly);
        Assert.False(model.IsDirty);
    }

    [Fact]
    public async Task Coordinator_manifest_distinguishes_the_owner_binding_and_the_historical_worker_reference()
    {
        CopyExamples();
        using var model = CreateModel();
        await model.OpenPackageAsync(Manifest("unity-coordinator"));
        await model.PreviewTask;
        await model.OutlineTask;

        Assert.False(model.HasOperationError);
        Assert.False(model.HasPackageIssues);
        Assert.Contains(model.SourceSections, section => section.Pointer == "/parameters/eventRules");
        Assert.Contains(model.EffectiveSections, section => section.Pointer == "/settings/parameters/workers");
        Assert.Contains("\"binding\": \"owner-group\"", model.EffectiveConfigurationText);
        Assert.DoesNotContain(model.EffectiveReferenceLinks, link => link.Pointer.StartsWith("/settings/parameters/workers/", StringComparison.Ordinal));

        model.SelectedPackageSnapshot = Assert.Single(model.PackageSnapshots, item => item.Snapshot.SnapshotId == "v1");
        await model.PreviewTask;
        Assert.Contains(model.EffectiveReferenceLinks, link => link.CanFollow &&
            link.Pointer == "/settings/parameters/workers/0/snapshot/uri");
    }

    [Fact]
    public async Task Personal_coordinator_exposes_host_access_in_source_and_snapshot()
    {
        CopyExamples();
        using var model = CreateModel();
        await model.OpenPackageAsync(Manifest("personal-coordinator"));
        await model.PreviewTask;
        await model.OutlineTask;

        Assert.False(model.HasOperationError);
        Assert.False(model.HasPackageIssues);
        Assert.Contains(model.SourceSections, section => section.Pointer == "/parameters/hostAccess");
        Assert.Contains(model.EffectiveSections, section => section.Pointer == "/settings/parameters/hostAccess");
        Assert.Contains("\"discoverAgents\"", model.EffectiveConfigurationText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Coordination_record_opens_observation_and_checks_raw_artifact_bytes(bool tamperArtifact)
    {
        CopyExamples();
        string record = Path.Combine(_root, "coordination", "records", "unity-team-v3-overlap.json");
        if (tamperArtifact)
            await File.AppendAllTextAsync(Path.Combine(_root, "tasks", "candidate-cooldown-feature", "Assets", "Cooldown.json"), "\n");

        using var model = CreateModel();
        await model.OpenPathAsync(record);
        await model.OutlineTask;

        Assert.False(model.HasOperationError);
        Assert.Equal(tamperArtifact, model.HasPackageIssues);
        Assert.True(model.IsReadOnly);
        Assert.Equal("协调记录", model.FileOverviewTitle);
        Assert.Contains(model.SourceSections, section => section.Pointer == "/ownerGroupSnapshot");
        var owner = Assert.Single(model.SourceReferenceLinks, link => link.Pointer == "/ownerGroupSnapshot/uri");
        Assert.True(owner.CanFollow);
        Assert.EndsWith("agents/unity-team/snapshot.v3.json", owner.Link.TargetPath!.Replace('\\', '/'));
        Assert.Contains(model.SourceSections, section => section.Pointer == "/trace");
        var link = Assert.Single(model.SourceReferenceLinks, link => link.Pointer.EndsWith("/observation/uri", StringComparison.Ordinal));
        Assert.True(link.CanFollow);
        Assert.True(await model.FollowReferenceAsync(link));
        await model.OutlineTask;
        Assert.True(model.IsReadOnly);
        Assert.Equal("执行方进展记录", model.FileOverviewTitle);
        Assert.Contains(model.SourceSections, section => section.Pointer == "/artifact");
        Assert.Equal(!tamperArtifact, Assert.Single(model.DependencyEdges, edge => edge.Label == "/artifact").IsVerified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Frozen_member_checks_both_identity_and_digest(bool useCorrectDigest)
    {
        CopyExamples();
        string group = Path.Combine(_root, "agents", "unity-team", "snapshot.v2.json");
        string solo = Path.Combine(_root, "agents", "solo", "snapshot.v1.json");
        var groupSnapshot = JsonNode.Parse(await File.ReadAllTextAsync(group))!.AsObject();
        var member = Assert.Single(groupSnapshot["effectiveConfiguration"]!["settings"]!["members"]!.AsArray(), item =>
            item!["memberId"]!.GetValue<string>() == "developer");
        string agentId = member!["agentId"]!.GetValue<string>();
        member["snapshot"]!["uri"] = "../solo/snapshot.v1.json";
        if (useCorrectDigest)
            member["snapshot"]!["digest"] = AdeapJsonDigest.Compute(await File.ReadAllTextAsync(solo));
        string altered = groupSnapshot.ToJsonString();
        await File.WriteAllTextAsync(group, altered);

        string manifestPath = Manifest("unity-team");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        string digest = AdeapJsonDigest.Compute(altered);
        manifest["currentSnapshot"]!["digest"] = digest;
        JsonNode pin = Assert.Single(manifest["snapshots"]!.AsArray(), snapshot =>
            snapshot!["uri"]!.GetValue<string>() == "snapshot.v2.json")!;
        pin["digest"] = digest;
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());

        AdeapAgentPackage package = await _loader.OpenAsync(manifestPath);

        var reference = Assert.Single(package.References, edge => edge.FromPath == group && edge.Label == "developer");
        Assert.Equal(useCorrectDigest ? AdeapReferenceStatus.TargetMismatch : AdeapReferenceStatus.DigestMismatch, reference.Status);
        Assert.Equal(("agent", agentId), reference.ExpectedIdentity.GetValueOrDefault());
        Assert.False(Assert.Single(package.Snapshots, snapshot => snapshot.IsCurrent).IsEffectiveVerified);

        using var model = CreateModel();
        await model.OpenPackageAsync(manifestPath);
        var node = Assert.Single(model.PackageTree.SelectMany(branch => branch.DescendantsAndSelf()), item =>
            item.File?.RelativePath == "agents/solo/snapshot.v1.json");
        Assert.Equal("other", node.Parent?.Key);
    }

    [Fact]
    public async Task Explicit_source_stays_editable_when_a_sibling_manifest_needs_repair()
    {
        CopyExamples();
        await File.WriteAllTextAsync(Manifest("solo"), "{");
        string definition = Path.Combine(_root, "agents", "solo", "agent.definition.json");
        using var model = CreateModel();
        await model.OpenPathAsync(definition);
        Assert.False(model.IsReadOnly);

        var draft = JsonNode.Parse(model.Source)!.AsObject();
        draft["name"] = "修改草稿";
        model.Source = draft.ToJsonString();
        await model.SaveCommand.ExecuteAsync(null);

        Assert.False(model.HasOperationError);
        Assert.Equal(definition, model.DocumentPath);
        Assert.True(model.HasPackage);
        Assert.False(model.IsDirty);
    }

    [Theory]
    [InlineData("agents/memory-organizer")]
    [InlineData("coordination/workflow/coordinator")]
    public async Task Spec_is_pinned_independently_of_the_package(string directory)
    {
        CopyExamples();
        string entry = Path.Combine(_root, directory, "agent.manifest.json");
        var package = await _loader.OpenAsync(entry);
        Assert.All(package.References, edge => Assert.Equal(AdeapReferenceStatus.Verified, edge.Status));
        Assert.True(Assert.Single(package.Snapshots).IsEffectiveVerified);

        var manifest = JsonNode.Parse(File.ReadAllText(entry))!;
        var spec = manifest["spec"]!;
        string file = Path.Combine(Path.GetDirectoryName(entry)!, spec["uri"]!.GetValue<string>());
        var changed = JsonNode.Parse(File.ReadAllText(file))!;
        changed["normativeDocumentDigest"] = "sha256:" + new string('0', 64);
        File.WriteAllText(file, changed.ToJsonString());
        spec["digest"] = AdeapJsonDigest.Compute(changed.ToJsonString());
        File.WriteAllText(entry, manifest.ToJsonString());
        package = await _loader.OpenAsync(entry);
        Assert.Contains(package.References, edge => edge.JsonPointer == "/spec" && edge.Status == AdeapReferenceStatus.DigestMismatch);
        Assert.False(Assert.Single(package.Snapshots).IsEffectiveVerified);
    }

    private static AdeapEditorViewModel CreateModel()
    {
        IReadOnlyDictionary<string, string> translations = L10n.Load("zh-CN");
        return new(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            action => { action(); return Task.CompletedTask; }, key => translations[key]);
    }

    private string Manifest(string directory) => Path.Combine(_root, "agents", directory, "agent.manifest.json");

    private void CopyExamples()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages");
        foreach (string file in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories))
        {
            string target = Path.Combine(_root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
