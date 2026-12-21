using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Json.Schema;

namespace AdeapEditor.Core;

internal enum AdeapDiagnosticCategory { Syntax, Schema, Document }

internal sealed record AdeapDiagnostic(
    AdeapDiagnosticCategory Category, string Code, string Message, string JsonPointer,
    string SchemaPath, int Line, int Column, int Offset, int Length)
{
    // Message is unmodified library output. Application-owned text is rendered from Code and these values.
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public string? ExpectedJson { get; init; }
}

internal sealed record AdeapValidationResult(
    string? Kind, string SchemaDigest, IReadOnlyList<AdeapDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.Count == 0;
    public bool IsDefinition => Kind is "AgentDefinition" or "AgentGroupDefinition";
}

/// <summary>Validates source text without resolving resources, applying defaults, or running an Agent.</summary>
internal sealed class AdeapDocumentValidator
{
    private const string ResourceName = "ADEAPEditor.Core.protocol.schema.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lazy<SchemaSnapshot> CurrentSchema = new(LoadSchema);

    internal static bool IsReadOnlyDocumentKind(string? kind) =>
        kind is not null && kind is not ("AgentDefinition" or "AgentGroupDefinition") && CurrentSchema.Value.Kinds.Contains(kind);

    internal static (string? Kind, bool RawBytes) ReferenceTarget(string definition, string field)
    {
        JsonNode? schema = CurrentSchema.Value.Source["$defs"]?[definition];
        if (schema?["oneOf"] is JsonArray alternatives)
            schema = alternatives.FirstOrDefault(option => option?["properties"]?[field] is not null);
        JsonNode? rule = schema?["properties"]?[field];
        return (rule?["x-adeap-type"]?.GetValue<string>(), rule?["x-adeap-bytes"]?.GetValue<bool>() == true);
    }

    public AdeapValidationResult Validate(string source, CancellationToken cancellationToken = default) =>
        ValidateCore(source, null, cancellationToken);

    internal AdeapValidationResult ValidateArtifact(string source, string schemaKind, CancellationToken cancellationToken) =>
        ValidateCore(source, schemaKind, cancellationToken);

    private static AdeapValidationResult ValidateCore(string source, string? artifactKind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        SchemaSnapshot snapshot = CurrentSchema.Value;
        AdeapSourceMap map;
        try { map = new AdeapSourceMap(source, cancellationToken); }
        catch (EncoderFallbackException error)
        {
            int offset = Math.Clamp(error.Index, 0, source.Length);
            var location = AdeapSourceMap.Locate(source, offset, 1);
            return Result(null, snapshot.Digest, new(AdeapDiagnosticCategory.Syntax, "syntax.invalid_unicode",
                "", "", "", location.Line, location.Column, offset, 1));
        }

        try { map.Parse(); }
        catch (AdeapDuplicatePropertyException error)
        {
            var location = map.AtByte(error.ByteOffset, error.ByteLength);
            return Result(null, snapshot.Digest, new(AdeapDiagnosticCategory.Syntax, "syntax.duplicate_property",
                "", error.JsonPointer, "",
                location.Line, location.Column, location.Offset, location.Length) { Arguments = [error.PropertyName] });
        }
        catch (AdeapScalarException error)
        {
            var location = map.AtByte(error.ByteOffset, error.ByteLength);
            return Result(null, snapshot.Digest, new(AdeapDiagnosticCategory.Syntax, error.Code,
                "", error.JsonPointer, "", location.Line, location.Column, location.Offset, location.Length));
        }
        catch (JsonException error)
        {
            var location = map.AtJsonError(error);
            return Result(null, snapshot.Digest, new(AdeapDiagnosticCategory.Syntax, "syntax.invalid_json",
                error.Message, map.CurrentPointer, "", location.Line, location.Column, location.Offset, location.Length));
        }

        using JsonDocument instance = JsonDocument.Parse(map.Bytes);
        string? kind = artifactKind ?? (instance.RootElement.ValueKind == JsonValueKind.Object &&
                       instance.RootElement.TryGetProperty("kind", out JsonElement field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null);
        if (kind is null || (artifactKind is null ? !snapshot.Kinds.Contains(kind) : snapshot.Source["$defs"]?[kind] is null))
        {
            AdeapSourceLocation location = map.Find("/kind");
            return Result(kind, snapshot.Digest, new(AdeapDiagnosticCategory.Document, "document.unsupported_kind",
                "", "/kind", "#/oneOf",
                location.Line, location.Column, location.Offset, location.Length) { Arguments = [kind ?? ""] });
        }

        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<AdeapDiagnostic>();
        // JsonSchema.Net may update its evaluation graph. Never share an evaluation concurrently.
        lock (snapshot.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshot.Compiled.TryGetValue(kind, out JsonSchema? schema))
            {
                JsonObject selected = snapshot.Source.DeepClone().AsObject();
                selected.Remove("oneOf");
                selected["$ref"] = "#/$defs/" + kind;
                schema = JsonSchema.FromText(selected.ToJsonString(), AdeapExactJson.CreateBuildOptions());
                snapshot.Compiled.Add(kind, schema);
            }
            EvaluationResults evaluation = schema.Evaluate(instance.RootElement, new EvaluationOptions
            {
                OutputFormat = OutputFormat.Hierarchical,
                RequireFormatValidation = true,
                Culture = CultureInfo.InvariantCulture,
            });
            foreach (EvaluationResults failure in Failures(evaluation))
            {
                foreach ((string keyword, string message) in failure.Errors!)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string pointer = failure.InstanceLocation.ToString();
                    AdeapSourceLocation location = map.Find(pointer);
                    (string schemaPath, string? expectedJson) = DescribeRule(snapshot.Source, failure.SchemaLocation, keyword);
                    diagnostics.Add(new(AdeapDiagnosticCategory.Schema, "schema." + keyword,
                        keyword is "const" or "enum" ? "" : message, pointer,
                        schemaPath, location.Line, location.Column, location.Offset, location.Length) { ExpectedJson = expectedJson });
                }
            }
        }
        return new(kind, snapshot.Digest, diagnostics.AsReadOnly());
    }

    private static AdeapValidationResult Result(string? kind, string digest, AdeapDiagnostic diagnostic) =>
        new(kind, digest, Array.AsReadOnly(new[] { diagnostic }));

    private static IEnumerable<EvaluationResults> Failures(EvaluationResults results)
    {
        // Successful applicators may contain failed alternatives (oneOf) or a false condition (if).
        // Keep their parent context, so those discarded branches never become editor errors.
        if (results.IsValid) yield break;
        EvaluationResults[] descendants = results.Details?.SelectMany(Failures).ToArray() ?? Array.Empty<EvaluationResults>();
        // A structural error propagates a more precise child error. Keep it only when it has
        // independent information, such as oneOf matching multiple otherwise-valid alternatives.
        if (results.Errors?.Count > 0 &&
            (descendants.Length == 0 || !results.Errors.Keys.All(IsStructuralKeyword))) yield return results;
        foreach (EvaluationResults failure in descendants) yield return failure;
    }

    private static bool IsStructuralKeyword(string keyword) => keyword is "$ref" or "$dynamicRef" or
        "allOf" or "anyOf" or "oneOf" or "properties" or "patternProperties" or "items" or
        "prefixItems" or "if" or "then" or "else" or "dependentSchemas";

    private static (string Path, string? ExpectedJson) DescribeRule(JsonObject schema, Uri location, string keyword)
    {
        string fragment = location.IsAbsoluteUri ? location.Fragment : location.OriginalString;
        if (!fragment.StartsWith("#/", StringComparison.Ordinal)) return ("", null);
        JsonNode? node = schema;
        string[] parts = Uri.UnescapeDataString(fragment[2..]).Split('/');
        var resolved = new List<string>();
        foreach (string escaped in parts)
        {
            string part = escaped.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (node is JsonObject obj && obj.TryGetPropertyValue(part, out JsonNode? property)) node = property;
            else if (node is JsonArray array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                     && index >= 0 && index < array.Count) node = array[index];
            // JsonSchema.Net 9.4 adds its conditional scope index after if/then/else. That scope
            // is not a source-schema member. Remove it only where the original object has no
            // such member; all retained segments must resolve against the embedded source.
            else if (node is JsonObject && resolved.Count > 0 && (resolved[^1] is "if" or "then" or "else") &&
                     int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
            else return ("", null);
            resolved.Add(escaped);
        }
        if (node is JsonObject rule && rule.TryGetPropertyValue(keyword, out JsonNode? value))
        {
            resolved.Add(keyword.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
            node = value;
        }
        string path = schema["$id"]!.GetValue<string>() + "#/" + string.Join('/', resolved);
        return (path, resolved.Count > 0 && resolved[^1] == keyword ? node?.ToJsonString() ?? "null" : null);
    }

    internal static string SpecDigest => CurrentSchema.Value.SpecDigest;

    private static SchemaSnapshot LoadSchema()
    {
        using Stream stream = typeof(AdeapDocumentValidator).Assembly.GetManifestResourceStream(ResourceName) ??
                              throw new AdeapDocumentException("schema.resource_missing",
                                  new Dictionary<string, string> { ["resourceName"] = ResourceName });
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        byte[] bytes = memory.ToArray();
        JsonObject source = JsonNode.Parse(Utf8.GetString(bytes))!.AsObject();
        var kinds = source["oneOf"]!.AsArray().Select(value =>
            value!["$ref"]!.GetValue<string>().Split('/')[^1]).ToHashSet(StringComparer.Ordinal);
        const string specResource = "ADEAPEditor.Core.spec-revision.json";
        using Stream spec = typeof(AdeapDocumentValidator).Assembly.GetManifestResourceStream(specResource) ??
            throw new AdeapDocumentException("schema.resource_missing",
                new Dictionary<string, string> { ["resourceName"] = specResource });
        using JsonDocument metadata = JsonDocument.Parse(spec);
        string digest = AdeapJsonDigest.Compute(Utf8.GetString(bytes));
        if (metadata.RootElement.GetProperty("schemaDigest").GetString() != digest)
            throw new InvalidDataException("SpecRevision.schemaDigest != SHA-256(JCS(Schema))");
        return new(source, kinds, digest, AdeapJsonDigest.Compute(metadata.RootElement));
    }

    private sealed class SchemaSnapshot(JsonObject source, HashSet<string> kinds, string digest, string specDigest)
    {
        internal readonly string SpecDigest = specDigest;
        internal readonly object Gate = new();
        internal readonly JsonObject Source = source;
        internal readonly HashSet<string> Kinds = kinds;
        internal readonly string Digest = digest;
        internal readonly Dictionary<string, JsonSchema> Compiled = new(StringComparer.Ordinal);
    }
}
