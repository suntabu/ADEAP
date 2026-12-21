using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapEditorLocalizationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AdeapLocaleTests", Guid.NewGuid().ToString("N"));

    public AdeapEditorLocalizationTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Duplicate_key_uses_localized_property_name_and_preserves_source_location(string language)
    {
        var result = new AdeapDocumentValidator().Validate("{\n\"name\":1,\n\"name\":2\n}");
        AdeapDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        var item = new AdeapDiagnosticViewModel(diagnostic, Resolver(language));

        Assert.Equal("syntax.duplicate_property", diagnostic.Code);
        Assert.Equal(3, diagnostic.Line);
        Assert.Contains("name", item.Summary);
        Assert.Contains(language == "zh-CN" ? "字段“name”重复" : "property “name” is duplicated", item.Summary);
        Assert.Contains("/name", item.Location);
        Assert.False(item.HasLibraryDiagnostic);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Wrong_const_and_enum_show_structured_expected_values_in_localized_summary(string language)
    {
        var result = new AdeapDocumentValidator().Validate("""
            {"protocolVersion":"0.4","kind":"AgentDefinition","agentType":"wrong-type"}
            """);
        AdeapDiagnostic constant = Assert.Single(result.Diagnostics, item => item.Code == "schema.const" && item.JsonPointer == "/protocolVersion");
        AdeapDiagnostic enumeration = Assert.Single(result.Diagnostics, item => item.Code == "schema.enum" && item.JsonPointer == "/agentType");
        var constItem = new AdeapDiagnosticViewModel(constant, Resolver(language));
        var enumItem = new AdeapDiagnosticViewModel(enumeration, Resolver(language));

        Assert.Equal("\"0.7\"", constant.ExpectedJson);
        Assert.Equal(language == "zh-CN" ? "必须等于 \"0.7\"。" : "Must equal \"0.7\".", constItem.Summary);
        Assert.Contains(language == "zh-CN" ? "必须从以下值中选择" : "Choose one of these values", enumItem.Summary);
        Assert.Contains("decision", enumItem.Summary);
        Assert.DoesNotContain("Expected:", constItem.Summary);
        Assert.DoesNotContain("Expected:", enumItem.Summary);
        Assert.False(constItem.HasLibraryDiagnostic);
        Assert.False(enumItem.HasLibraryDiagnostic);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task Invalid_manifest_reports_localized_operation_error_without_replacing_draft(string language)
    {
        string source = Path.Combine(_directory, "agent.definition.json");
        string manifest = Path.Combine(_directory, "agent.manifest.json");
        await File.WriteAllTextAsync(source, "{\"kind\":\"AgentDefinition\"}");
        await File.WriteAllTextAsync(manifest, "{\"kind\":\"AgentManifest\"}");
        using var model = new AdeapEditorViewModel(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            action => { action(); return Task.CompletedTask; }, Resolver(language));
        await model.OpenPathAsync(source);
        string original = model.Source;

        await model.OpenPathAsync(manifest);

        Assert.True(model.HasOperationError);
        Assert.Equal(original, model.Source);
        Assert.Contains(language == "zh-CN" ? "发现入口不是有效的" : "not a valid ADEAP 0.7 AgentManifest", model.OperationText);
        Assert.DoesNotContain("document.invalid_manifest", model.OperationText);
        Assert.Contains("document.invalid_manifest", model.OperationTechnicalDetails);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Raw_exception_text_is_available_only_in_separate_technical_details(string language)
    {
        using var model = new AdeapEditorViewModel(new AdeapDocumentStore(), new AdeapDocumentValidator().Validate,
            action => { action(); return Task.CompletedTask; }, Resolver(language));
        var error = new AdeapDocumentException("document.read_failed", new Dictionary<string, string> { ["path"] = "test.json" },
            new IOException("Raw filesystem diagnostic"));

        model.ReportOperationError(error);

        Assert.Contains("test.json", model.OperationText);
        Assert.DoesNotContain("Raw filesystem diagnostic", model.OperationText);
        Assert.Contains("Raw filesystem diagnostic", model.OperationTechnicalDetails);
        Assert.True(model.HasOperationTechnicalDetails);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void All_declared_diagnostic_and_operation_codes_have_present_translation_keys(string language)
    {
        Func<string, string> resolve = Resolver(language);
        foreach (string keyword in new[] { "const", "enum", "required", "type", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum",
                     "minLength", "maxLength", "minItems", "maxItems", "minProperties", "maxProperties", "pattern", "format", "multipleOf",
                     "uniqueItems", "additionalProperties", "futureKeyword" })
        {
            var diagnostic = new AdeapDiagnostic(AdeapDiagnosticCategory.Schema, "schema." + keyword, "", "/value", "", 1, 1, 0, 1)
            { ExpectedJson = "1" };
            Assert.NotEmpty(AdeapEditorMessages.Diagnostic(diagnostic, resolve));
        }
        foreach (string code in new[] { "syntax.invalid_unicode", "syntax.nonfinite_number", "syntax.duplicate_property", "syntax.invalid_json", "document.unsupported_kind" })
        {
            var diagnostic = new AdeapDiagnostic(AdeapDiagnosticCategory.Syntax, code, "", "/value", "", 1, 1, 0, 1)
            { Arguments = new[] { "value" } };
            Assert.NotEmpty(AdeapEditorMessages.Diagnostic(diagnostic, resolve));
        }
        foreach (string code in new[] { "document.invalid_manifest_name", "document.invalid_manifest", "document.nonlocal_definition_reference",
                     "document.definition_outside_directory", "document.definition_read_only", "document.link_path", "document.invalid_path",
                     "document.read_failed", "document.invalid_utf8", "document.invalid_unicode", "document.backup_failed", "document.save_failed",
                     "document.save_failed_restored", "document.recovery_required", "schema.resource_missing", "unknown-code" })
        {
            var error = new AdeapDocumentException(code, new Dictionary<string, string>
                { ["path"] = "file.json", ["uri"] = "../file.json", ["recoveryPath"] = "backup.json", ["resourceName"] = "schema.json" });
            Assert.NotEmpty(AdeapEditorMessages.Operation(error, resolve));
        }
    }

    private static Func<string, string> Resolver(string language)
    {
        IReadOnlyDictionary<string, string> values = L10n.Load(language);
        return key => values.TryGetValue(key, out string? value) ? value : throw new KeyNotFoundException($"{language}: {key}");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
