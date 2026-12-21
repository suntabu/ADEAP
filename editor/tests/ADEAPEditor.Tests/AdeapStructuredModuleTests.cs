using System.IO;
using System.Text.Json;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapStructuredModuleTests
{
    [Fact]
    public void Model_form_reads_types_and_applies_exact_value_changes_without_reformatting_other_fields()
    {
        const string source = """
            {
              "kind" : "AgentDefinition", "name": "团队😀",
              "model": { "modelId": "demo\u003aold", "temperature" : 0.10, "enabled": false, "parameters": {"a/b":1} },
              "tools": []
            }
            """;
        var section = Assert.Single(AdeapProtocolOutline.Build(source), item => item.Pointer == "/model");
        var fields = AdeapStructuredModule.Read(source, section);
        var name = Assert.Single(fields, field => field.Name == "modelId");
        var temperature = Assert.Single(fields, field => field.Name == "temperature");
        var enabled = Assert.Single(fields, field => field.Name == "enabled");
        var parameters = Assert.Single(fields, field => field.Name == "parameters");

        Assert.Equal("demo:old", name.ValueText);
        Assert.Equal("\"demo\\u003aold\"", source.Substring(name.ValueOffset, name.ValueLength));
        Assert.Equal(JsonValueKind.Number, temperature.Kind);
        Assert.False(enabled.BooleanValue);
        Assert.Equal("{\"a/b\":1}", source.Substring(parameters.ValueOffset, parameters.ValueLength));

        string revised = AdeapStructuredModule.Replace(source,
            [new(enabled, "false", true), new(temperature, "1.200", false), new(name, "demo:new", false)]);

        Assert.Equal(source.Replace("\"demo\\u003aold\"", "\"demo:new\"", StringComparison.Ordinal)
            .Replace("0.10", "1.200", StringComparison.Ordinal).Replace("false", "true", StringComparison.Ordinal), revised);
        Assert.Equal(source, AdeapStructuredModule.Replace(source, []));
    }

    [Fact]
    public void Array_form_supports_items_and_container_replacement_but_rejects_overlaps()
    {
        const string source = """{"kind":"AgentDefinition","tools":[{"name":"lookup"}, {"name":"edit"}]}""";
        var section = Assert.Single(AdeapProtocolOutline.Build(source), item => item.Pointer == "/tools");
        var fields = AdeapStructuredModule.Read(source, section);
        var first = Assert.Single(fields, field => field.Pointer == "/tools/0");
        var whole = Assert.Single(fields, field => field.Pointer == "/tools");

        Assert.Equal("[0]", first.Name);
        Assert.Equal("""{"kind":"AgentDefinition","tools":[]}""", AdeapStructuredModule.Replace(source, [new(whole, "[]", false)]));
        Assert.Equal("structured.overlap", Assert.Throws<InvalidDataException>(() =>
            AdeapStructuredModule.Replace(source, [new(first, "{}", false), new(whole, "[]", false)])).Message);
    }

    [Theory]
    [InlineData("[]", "structured.wrong_type")]
    [InlineData("1e399", "structured.invalid_value")]
    [InlineData("0,0", "structured.invalid_value")]
    public void Rejects_untyped_nonfinite_and_non_json_field_replacements(string input, string code)
    {
        const string source = """{"kind":"AgentDefinition","maxModelRounds":2}""";
        var section = Assert.Single(AdeapProtocolOutline.Build(source), item => item.Pointer == "/maxModelRounds");
        var field = Assert.Single(AdeapStructuredModule.Read(source, section));

        Assert.Equal(code, Assert.Throws<InvalidDataException>(() =>
            AdeapStructuredModule.Replace(source, [new(field, input, false)])).Message);
        Assert.Equal("structured.stale_field", Assert.Throws<InvalidDataException>(() =>
            AdeapStructuredModule.Replace(source.Replace(":2", ":9", StringComparison.Ordinal), [new(field, "3", false)])).Message);
    }
}
