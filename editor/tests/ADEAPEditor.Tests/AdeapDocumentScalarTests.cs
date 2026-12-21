using System.Text.Json;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapDocumentScalarTests
{
    private readonly AdeapDocumentValidator _validator = new();

    [Theory]
    [InlineData("1e309")]
    [InlineData("-1e309")]
    public void Overflowing_number_in_open_model_parameters_is_rejected_at_its_token(string number)
    {
        string source = WithModelMember("\"badNumber\": " + number);

        AdeapValidationResult result = _validator.Validate(source);

        Assert.False(result.IsValid);
        AdeapDiagnostic issue = Assert.Single(result.Diagnostics);
        Assert.Equal(AdeapDiagnosticCategory.Syntax, issue.Category);
        Assert.Equal("syntax.nonfinite_number", issue.Code);
        Assert.Equal("/model/parameters/badNumber", issue.JsonPointer);
        AssertTokenLocation(source, number, issue);
    }

    [Theory]
    [InlineData("\"badText\": \"\\uD800\"", "\"\\uD800\"", "/model/parameters/badText")]
    [InlineData("\"badText\": \"\\uDC00\"", "\"\\uDC00\"", "/model/parameters/badText")]
    [InlineData("\"\\uD800\": 1", "\"\\uD800\"", "/model/parameters")]
    [InlineData("\"\\uDC00\": 1", "\"\\uDC00\"", "/model/parameters")]
    public void Unpaired_escaped_surrogate_has_a_stable_diagnostic_at_the_value_or_property_token(
        string member, string token, string pointer)
    {
        string source = WithModelMember(member);

        AdeapValidationResult result = _validator.Validate(source);

        Assert.False(result.IsValid);
        AdeapDiagnostic issue = Assert.Single(result.Diagnostics);
        Assert.Equal(AdeapDiagnosticCategory.Syntax, issue.Category);
        Assert.Equal("syntax.invalid_unicode", issue.Code);
        Assert.Equal(pointer, issue.JsonPointer);
        AssertTokenLocation(source, token, issue);
    }

    [Fact]
    public void Escaped_surrogate_pairs_remain_valid_in_values_and_property_names()
    {
        string source = WithModelMember("\"goodText\": \"\\uD83D\\uDE00\",\n      \"\\uD83D\\uDE00\": 1");

        AdeapValidationResult result = _validator.Validate(source);

        Assert.True(result.IsValid, string.Join("\n", result.Diagnostics));
        using JsonDocument document = JsonDocument.Parse(source);
        JsonElement parameters = document.RootElement.GetProperty("model").GetProperty("parameters");
        Assert.Equal("😀", parameters.GetProperty("goodText").GetString());
        Assert.Equal(1, parameters.GetProperty("😀").GetInt32());
    }

    [Fact]
    public void Paired_escaped_and_literal_property_names_still_identify_the_same_member()
    {
        string source = WithModelMember("\"\\uD83D\\uDE00\": 1,\n      \"😀\": 2");

        AdeapDiagnostic issue = Assert.Single(_validator.Validate(source).Diagnostics);

        Assert.Equal("syntax.duplicate_property", issue.Code);
        Assert.Equal("/model/parameters/😀", issue.JsonPointer);
        AssertTokenLocation(source, "\"😀\"", issue);
    }

    [Theory]
    [InlineData("1e308")]
    [InlineData("-1e308")]
    [InlineData("1.7976931348623157e308")]
    public void Finite_binary64_numbers_are_not_rejected_merely_for_large_magnitude(string number)
    {
        AdeapValidationResult result = _validator.Validate(WithModelMember("\"finiteNumber\": " + number));

        Assert.True(result.IsValid, string.Join("\n", result.Diagnostics));
    }

    private static string WithModelMember(string member)
    {
        string source = AdeapDocumentValidatorTests.ReadExample("agents/solo/agent.definition.json")
            .Replace("独立开发Agent", "独立🔥开发Agent", StringComparison.Ordinal);
        const string anchor = "\"temperature\": 0,";
        Assert.Contains(anchor, source, StringComparison.Ordinal);
        return source.Replace(anchor, anchor + "\n      " + member + ",", StringComparison.Ordinal);
    }

    private static void AssertTokenLocation(string source, string token, AdeapDiagnostic issue)
    {
        int offset = source.IndexOf(token, StringComparison.Ordinal);
        Assert.True(offset > 0);
        Assert.Equal(offset, issue.Offset);
        Assert.Equal(token, source.Substring(issue.Offset, issue.Length));
        Assert.Equal(source[..offset].Count(character => character == '\n') + 1, issue.Line);
        int lineStart = source.LastIndexOf('\n', offset - 1) + 1;
        Assert.Equal(offset - lineStart + 1, issue.Column);
        Assert.True(issue.Line > 1 && issue.Column > 1);
    }
}
