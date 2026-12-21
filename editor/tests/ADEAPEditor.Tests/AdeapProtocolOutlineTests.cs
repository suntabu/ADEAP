using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapProtocolOutlineTests
{
    [Fact]
    public void Groups_real_effective_configuration_by_nested_protocol_modules()
    {
        string source = AdeapDocumentValidatorTests.ReadExample("agents/solo/snapshot.v2.json");

        var sections = AdeapProtocolOutline.Build(source);

        var model = Assert.Single(sections, section => section.Pointer == "/effectiveConfiguration/settings/model");
        var parameters = Assert.Single(sections, section => section.Pointer == "/effectiveConfiguration/settings/model/parameters");
        var tools = Assert.Single(sections, section => section.Pointer == "/effectiveConfiguration/settings/tools");
        Assert.Equal(ProtocolSectionCategory.Model, model.Category);
        Assert.Equal(ProtocolSectionCategory.Tools, tools.Category);
        Assert.Equal(2, model.Level);
        Assert.Equal(3, parameters.Level);
        Assert.Equal("SectionModelParameters", parameters.Key);
        Assert.Equal("SectionParameters", Assert.Single(sections,
            section => section.Pointer == "/effectiveConfiguration/settings/parameters").Key);
        Assert.Equal("\"model\"", source.Substring(model.Offset, model.Length));
        Assert.InRange(parameters.EndOffset, model.Offset, model.EndOffset);
        Assert.DoesNotContain(sections, section => section.Pointer.StartsWith("/effectiveConfiguration/settings/tools/", StringComparison.Ordinal));
    }

    [Fact]
    public void Malformed_draft_retains_real_offsets_and_never_labels_lookalike_business_data()
    {
        const string source = """
            {"kind":"AgentGroupDefinition","name":"团队😀","capability":{"inputSchema":{"tools":[1]}},
            "members":[],"policy":{"execution":{"maxReworkRounds":
            """;

        var sections = AdeapProtocolOutline.Build(source);

        var members = Assert.Single(sections, section => section.Pointer == "/members");
        var execution = Assert.Single(sections, section => section.Pointer == "/policy/execution");
        Assert.Equal("\"members\":[]", source[members.Offset..members.EndOffset]);
        Assert.Equal(source.IndexOf("\"execution\"", StringComparison.Ordinal), execution.Offset);
        Assert.InRange(execution.EndOffset, execution.Offset + execution.Length, source.Length);
        Assert.DoesNotContain(sections, section => section.Pointer.Contains("tools", StringComparison.Ordinal));
    }

    [Fact]
    public void Typed_artifact_without_top_level_kind_uses_reference_shape()
    {
        const string source = """{"templates":[{"id":"a","text":"提示词"}]}""";

        Assert.Empty(AdeapProtocolOutline.Build(source));
        var templates = Assert.Single(AdeapProtocolOutline.Build(source, "PromptTemplates"));
        Assert.Equal("/templates", templates.Pointer);
        Assert.Equal(ProtocolSectionCategory.Prompt, templates.Category);
        Assert.Equal("\"templates\"", source.Substring(templates.Offset, templates.Length));
    }
}
