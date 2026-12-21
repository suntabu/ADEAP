using System;
using System.Globalization;
using System.IO;
using System.Text;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

internal static class AdeapEditorMessages
{
    private const string Prefix = "Localization.Adeap.";

    internal static string Diagnostic(AdeapDiagnostic diagnostic, Func<string, string> localize)
    {
        string Argument(int index) => diagnostic.Arguments.Count > index ? diagnostic.Arguments[index] : "";
        string Format(string key, params object?[] arguments) => string.Format(CultureInfo.CurrentCulture, localize(Prefix + key), arguments);
        switch (diagnostic.Code)
        {
            case "syntax.invalid_unicode": return localize(Prefix + "InvalidUnicode");
            case "syntax.nonfinite_number": return localize(Prefix + "NonFiniteNumber");
            case "syntax.duplicate_property": return Format("DuplicateField", Argument(0));
            case "syntax.invalid_json": return localize(Prefix + "SyntaxIssue");
            case "document.unsupported_kind": return Argument(0).Length == 0
                ? localize(Prefix + "MissingKind") : Format("UnsupportedKind", Argument(0));
        }

        if (diagnostic.Category == AdeapDiagnosticCategory.Syntax) return localize(Prefix + "SyntaxIssue");
        if (diagnostic.Category != AdeapDiagnosticCategory.Schema) return localize(Prefix + "DocumentIssue");
        string keyword = diagnostic.Code.StartsWith("schema.", StringComparison.Ordinal)
            ? diagnostic.Code["schema.".Length..] : diagnostic.Code;
        if (diagnostic.ExpectedJson is not { } expected) return Format("SchemaIssue", keyword);
        if (keyword == "const" && diagnostic.JsonPointer == "/maxModelRounds" && expected == "1")
            return localize(Prefix + "DecisionRoundConstraint");
        string? key = keyword switch
        {
            "const" => "ConstraintConst",
            "enum" => "ConstraintEnum",
            "required" => "ConstraintRequired",
            "type" => "ConstraintType",
            "minimum" => "ConstraintMinimum",
            "maximum" => "ConstraintMaximum",
            "exclusiveMinimum" => "ConstraintExclusiveMinimum",
            "exclusiveMaximum" => "ConstraintExclusiveMaximum",
            "minLength" => "ConstraintMinLength",
            "maxLength" => "ConstraintMaxLength",
            "minItems" => "ConstraintMinItems",
            "maxItems" => "ConstraintMaxItems",
            "minProperties" => "ConstraintMinProperties",
            "maxProperties" => "ConstraintMaxProperties",
            "pattern" => "ConstraintPattern",
            "format" => "ConstraintFormat",
            "multipleOf" => "ConstraintMultipleOf",
            "uniqueItems" => "ConstraintUniqueItems",
            "additionalProperties" => "ConstraintAdditionalProperties",
            _ => null,
        };
        return key is null ? Format("ConstraintExpected", keyword, expected) : Format(key, expected);
    }

    internal static string Operation(Exception error, Func<string, string> localize)
    {
        string Format(string key, params object?[] arguments) => string.Format(CultureInfo.CurrentCulture, localize(Prefix + key), arguments);
        if (error is AdeapDocumentException document)
        {
            string Argument(string name) => document.Arguments.TryGetValue(name, out string? value) ? value : "";
            return document.ErrorCode switch
            {
                "document.invalid_manifest_name" => localize(Prefix + "ErrorManifestName"),
                "document.invalid_manifest" => localize(Prefix + "ErrorManifest"),
                "document.nonlocal_definition_reference" => Format("ErrorNonlocalReference", Argument("uri")),
                "document.definition_outside_directory" => Format("ErrorDefinitionLocation", Argument("uri")),
                "document.definition_read_only" => localize(Prefix + "ErrorDefinitionReadOnly"),
                "document.definition_target_mismatch" => localize(Prefix + "ReferenceTargetMismatch"),
                "document.package_outside_root" => Format("ErrorPackageOutsideRoot", Argument("path")),
                "document.package_limit" => Format("ErrorPackageLimit", Argument("path")),
                "document.history_file_missing" => localize(Prefix + "NavigationUnavailable"),
                "document.workflow_plan_changed" => localize(Prefix + "WorkflowPlanChanged"),
                "document.link_path" => Format("ErrorLinkPath", Argument("path")),
                "document.invalid_path" => Format("ErrorInvalidPath", Argument("path")),
                "document.read_failed" => Format("ErrorRead", Argument("path")),
                "document.invalid_utf8" => localize(Prefix + "ErrorUtf8"),
                "document.invalid_unicode" => localize(Prefix + "InvalidUnicode"),
                "document.backup_failed" => Format("ErrorBackup", Argument("path")),
                "document.save_failed" => Format("ErrorSave", Argument("path")),
                "document.save_failed_restored" => localize(Prefix + "ErrorSaveRestored"),
                "document.recovery_required" => Format("ErrorRecovery", Argument("recoveryPath")),
                "schema.resource_missing" => Format("ErrorSchemaResource", Argument("resourceName")),
                _ => localize(Prefix + "ErrorUnknown"),
            };
        }
        return localize(Prefix + (error switch
        {
            UnauthorizedAccessException => "ErrorAccess",
            DecoderFallbackException => "ErrorUtf8",
            EncoderFallbackException => "InvalidUnicode",
            FileNotFoundException or DirectoryNotFoundException => "ErrorFileMissing",
            InvalidDataException or System.Text.Json.JsonException => "ErrorInvalidContent",
            NotSupportedException or ArgumentException => "ErrorUnsupportedOperation",
            IOException => "ErrorIo",
            _ => "ErrorUnknown",
        }));
    }
}
