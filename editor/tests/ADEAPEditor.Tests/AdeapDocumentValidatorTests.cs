using System.Text.Json.Nodes;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapDocumentValidatorTests
{
    private readonly AdeapDocumentValidator _validator = new();

    [Theory]
    [InlineData("agents/memory-organizer/agent.definition.json", "AgentDefinition")]
    [InlineData("agents/memory-organizer/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("coordination/workflow/coordinator/agent.definition.json", "AgentDefinition")]
    [InlineData("coordination/workflow/coordinator/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("spec-revision.2026-12-24.2.json", "SpecRevision")]
    [InlineData("agents/solo/agent.definition.json", "AgentDefinition")]
    [InlineData("agents/unity-team/agent.definition.json", "AgentGroupDefinition")]
    [InlineData("agents/solo/agent.manifest.json", "AgentManifest")]
    [InlineData("agents/solo/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("agents/lead/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("agents/unity-team/snapshot.v2.json", "AgentSnapshot")]
    [InlineData("agents/unity-team/snapshot.v3.json", "AgentSnapshot")]
    [InlineData("agents/unity-coordinator/agent.definition.json", "AgentDefinition")]
    [InlineData("agents/unity-coordinator/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("agents/unity-coordinator/snapshot.v2.json", "AgentSnapshot")]
    [InlineData("agents/personal-coordinator/agent.definition.json", "AgentDefinition")]
    [InlineData("agents/personal-coordinator/snapshot.v1.json", "AgentSnapshot")]
    [InlineData("coordination/records/unity-overlap-restart-and-cancel.json", "CoordinationRecord")]
    [InlineData("coordination/records/unity-team-v3-overlap.json", "CoordinationRecord")]
    public void Current_examples_validate_without_bindings(string file, string kind)
    {
        AdeapValidationResult result = _validator.Validate(ReadExample(file));

        Assert.True(result.IsValid, string.Join("\n", result.Diagnostics));
        Assert.Equal(kind, result.Kind);
        Assert.Equal(kind is "AgentDefinition" or "AgentGroupDefinition", result.IsDefinition);
        Assert.StartsWith("sha256:", result.SchemaDigest);
    }

    [Theory]
    [InlineData("agents/memory-organizer/agent.definition.json", "/parameters/purposes")]
    [InlineData("agents/memory-organizer/snapshot.v1.json", "/effectiveConfiguration/settings/parameters/purposes")]
    [InlineData("coordination/workflow/coordinator/agent.definition.json", "/parameters/workflow")]
    [InlineData("coordination/workflow/coordinator/snapshot.v1.json", "/effectiveConfiguration/settings/parameters/workflow")]
    [InlineData("agents/lead/agent.manifest.json", "/spec")]
    [InlineData("spec-revision.2026-12-24.2.json", "/schemaDigest")]
    public void Current_sections_are_navigable(string file, string pointer)
    {
        Assert.Contains(AdeapProtocolOutline.Build(ReadExample(file)), section => section.Pointer == pointer);
    }

    [Fact]
    public void Embedded_schema_has_the_synced_protocol_digest()
    {
        string spec = ReadExample("spec-revision.2026-12-24.2.json");
        Assert.Equal(AdeapJsonDigest.Compute(spec), AdeapDocumentValidator.SpecDigest);
        string protocolDigest = JsonNode.Parse(spec)!["schemaDigest"]!.GetValue<string>();

        Assert.Equal(protocolDigest, _validator.Validate("{}").SchemaDigest);
    }

    [Fact]
    public void Decision_round_constraint_maps_to_exact_source_value_and_schema()
    {
        JsonObject definition = JsonNode.Parse(ReadExample("agents/solo/agent.definition.json"))!.AsObject();
        definition["agentType"] = "decision";
        definition["parameters"] = JsonNode.Parse("""
            {"question":"需要审核吗？","choices":[{"id":"yes","criteria":"代码"},{"id":"no","criteria":"文档"}],"onInsufficientInput":"ask"}
            """);
        definition["maxModelRounds"] = 2;
        string source = definition.ToJsonString(new() { WriteIndented = true });

        AdeapValidationResult result = _validator.Validate(source);

        Assert.Single(result.Diagnostics);
        AdeapDiagnostic diagnostic = Assert.Single(result.Diagnostics, d => d.JsonPointer == "/maxModelRounds" && d.Code == "schema.const");
        Assert.Equal(AdeapDiagnosticCategory.Schema, diagnostic.Category);
        Assert.Contains("/$defs/AgentDefinition/", diagnostic.SchemaPath);
        Assert.EndsWith("/const", diagnostic.SchemaPath);
        Assert.Equal("1", diagnostic.ExpectedJson);
        Assert.DoesNotContain("Expected:", diagnostic.Message, StringComparison.Ordinal);
        JsonNode? rule = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "protocol.schema.json")));
        foreach (string part in Uri.UnescapeDataString(new Uri(diagnostic.SchemaPath).Fragment[2..]).Split('/'))
            rule = rule is JsonArray array ? array[int.Parse(part)] : rule![part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
        Assert.Equal(1, rule!.GetValue<int>());
        Assert.Equal("2", source.Substring(diagnostic.Offset, diagnostic.Length));
        Assert.Equal(source[..diagnostic.Offset].Count(c => c == '\n') + 1, diagnostic.Line);

        definition["maxModelRounds"] = 1;
        Assert.True(_validator.Validate(definition.ToJsonString()).IsValid);
    }

    [Fact]
    public void An_invalid_general_field_does_not_report_unused_type_conditions()
    {
        JsonObject definition = JsonNode.Parse(ReadExample("agents/solo/agent.definition.json"))!.AsObject();
        definition["maxModelRounds"] = 0;

        AdeapValidationResult result = _validator.Validate(definition.ToJsonString());

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.JsonPointer == "/maxModelRounds");
        Assert.DoesNotContain(result.Diagnostics, d => d.JsonPointer == "/agentType");
    }

    [Fact]
    public void Structural_diagnostic_deduplication_keeps_independent_required_and_value_errors()
    {
        JsonObject definition = JsonNode.Parse(ReadExample("agents/solo/agent.definition.json"))!.AsObject();
        definition.Remove("name");
        definition["maxModelRounds"] = 0;

        AdeapValidationResult result = _validator.Validate(definition.ToJsonString());

        Assert.Contains(result.Diagnostics, d => d.Code == "schema.required");
        Assert.Contains(result.Diagnostics, d => d.JsonPointer == "/maxModelRounds" && d.Code == "schema.minimum");
    }

    [Fact]
    public void Duplicate_member_is_rejected_at_second_key_with_escaped_pointer()
    {
        const string source = "{\n  \"中文\": {\"a/b~c\": 1, \"a/b~c\": 2}\n}";

        AdeapDiagnostic diagnostic = Assert.Single(_validator.Validate(source).Diagnostics);

        Assert.Equal("syntax.duplicate_property", diagnostic.Code);
        Assert.Equal("/中文/a~1b~0c", diagnostic.JsonPointer);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(source.LastIndexOf("\"a/b~c\"", StringComparison.Ordinal), diagnostic.Offset);
        Assert.Equal("\"a/b~c\"", source.Substring(diagnostic.Offset, diagnostic.Length));
    }

    [Fact]
    public void Syntax_error_after_multibyte_text_uses_editor_character_position()
    {
        const string source = "{\"名称\":\"🔥\",\n \"kind\": !}";

        AdeapDiagnostic diagnostic = Assert.Single(_validator.Validate(source).Diagnostics);

        Assert.Equal("syntax.invalid_json", diagnostic.Code);
        Assert.Equal(source.IndexOf('!'), diagnostic.Offset);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(10, diagnostic.Column);
    }

    [Fact]
    public void Date_time_format_and_document_version_are_enforced()
    {
        JsonObject snapshot = JsonNode.Parse(ReadExample("agents/solo/snapshot.v1.json"))!.AsObject();
        snapshot["createdAt"] = "2026-02-30T00:00:00Z";
        Assert.Contains(_validator.Validate(snapshot.ToJsonString()).Diagnostics,
            d => d.JsonPointer == "/createdAt" && d.Code == "schema.format");

        snapshot["createdAt"] = "2026-11-23T00:00:00Z";
        snapshot["protocolVersion"] = "0.6";
        Assert.Contains(_validator.Validate(snapshot.ToJsonString()).Diagnostics,
            d => d.JsonPointer == "/protocolVersion" && d.Code == "schema.const");
    }

    [Fact]
    public void Decision_rounds_do_not_accept_a_nearby_number_rounded_by_decimal()
    {
        JsonObject definition = JsonNode.Parse(ReadExample("agents/solo/agent.definition.json"))!.AsObject();
        definition["agentType"] = "decision";
        definition["parameters"] = JsonNode.Parse("""
            {"question":"Review?","choices":[{"id":"yes","criteria":"code"},{"id":"no","criteria":"docs"}],"onInsufficientInput":"ask"}
            """);
        definition["maxModelRounds"] = 1;
        string source = definition.ToJsonString().Replace("\"maxModelRounds\":1", "\"maxModelRounds\":1.00000000000000000000000001", StringComparison.Ordinal);

        AdeapValidationResult result = _validator.Validate(source);

        Assert.Contains(result.Diagnostics, d => d.JsonPointer == "/maxModelRounds" && d.Code == "schema.const");
    }

    [Fact]
    public void Missing_or_unknown_kind_is_a_document_error()
    {
        AdeapDiagnostic diagnostic = Assert.Single(_validator.Validate("{\"kind\":\"NotAnAgent\"}").Diagnostics);
        Assert.Equal(AdeapDiagnosticCategory.Document, diagnostic.Category);
        Assert.Equal("document.unsupported_kind", diagnostic.Code);
        Assert.Equal("/kind", diagnostic.JsonPointer);
    }

    [Fact]
    public void Cancellation_does_not_return_a_successful_validation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => _validator.Validate("{}", cancellation.Token));
    }

    internal static string ReadExample(string relativePath) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", relativePath));
}
