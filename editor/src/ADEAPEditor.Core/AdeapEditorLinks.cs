using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AdeapEditor.Core;

internal sealed record AdeapEditorLink(string Pointer, int Offset, int Length, string Uri,
    string? TargetPath, string? TargetPointer);

internal readonly record struct AdeapEditorLinkSpan(int Offset, int Length, int EndOffset);

/// <summary>Maps declared local references to editor spans without performing any file or network access.</summary>
internal static class AdeapEditorLinks
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly string[] SchemaMaps = ["$defs", "properties", "patternProperties", "dependentSchemas"];
    private static readonly string[] SchemaArrays = ["allOf", "anyOf", "oneOf", "prefixItems"];
    private static readonly string[] ChildSchemas =
        ["items", "contains", "additionalProperties", "propertyNames", "unevaluatedProperties", "unevaluatedItems",
            "not", "if", "then", "else", "contentSchema"];

    public static IReadOnlyList<AdeapEditorLink> Build(string source, string filePath,
        IReadOnlyList<AdeapPackageReference> references, CancellationToken cancellationToken = default, string sourcePointer = "")
    {
        if (!TryParse(source, cancellationToken, out var sourceMap, out var parsed)) return [];
        using var document = parsed!;
        var root = document.RootElement;
        var result = new List<AdeapEditorLink>();
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        var currentReferences = sourcePointer.Length == 0
            ? AdeapAgentPackageLoader.DeclaredReferences(Text(root, "kind") ?? "", root)
                .ToDictionary(candidate => candidate.Pointer, StringComparer.Ordinal)
            : null;

        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(reference.FromPath, filePath, PathComparison) || reference.Uri.Length == 0 ||
                string.IsNullOrEmpty(reference.ExpectedDigest) && string.IsNullOrEmpty(reference.ExpectedIdentity?.Id) ||
                sourcePointer.Length > 0 && !reference.JsonPointer.StartsWith(sourcePointer + "/", StringComparison.Ordinal)) continue;
            string localPointer = reference.JsonPointer[sourcePointer.Length..];
            if (currentReferences is not null)
            {
                if (!currentReferences.TryGetValue(localPointer, out var current) ||
                    current.Uri != reference.Uri || current.Digest != reference.ExpectedDigest ||
                    current.ExpectedIdentity != reference.ExpectedIdentity) continue;
            }
            else
            {
                if (!TryResolve(root, localPointer, out var current) || Text(current, "uri") != reference.Uri ||
                    Text(current, "digest") != reference.ExpectedDigest) continue;
                if (reference.ExpectedIdentity is { } expected &&
                    (!TryResolve(root, localPointer[..localPointer.LastIndexOf('/')], out var member) ||
                     !AgreesWithIdentity(member, expected))) continue;
            }

            string pointer = localPointer + "/uri";
            if (!pointers.Add(pointer)) continue;
            AdeapSourceLocation location = sourceMap!.Find(pointer);
            string? target = reference.Status is AdeapReferenceStatus.Verified or AdeapReferenceStatus.DigestMismatch
                or AdeapReferenceStatus.UnregisteredSnapshot ? reference.TargetPath : null;
            result.Add(new(pointer, location.Offset, location.Length, reference.Uri, target, null));
        }

        foreach (var (schema, schemaPointer) in EmbeddedSchemas(root, sourcePointer))
        {
            var resources = new Dictionary<string, string>(StringComparer.Ordinal);
            var candidates = new List<SchemaReference>();
            CollectSchema(schema, schemaPointer, schemaPointer, resources, candidates, cancellationToken);
            foreach (var candidate in candidates)
            {
                if (!TryReadFragment(candidate.Uri, out string fragment)) continue;
                string destination = candidate.ResourcePointer + fragment;
                if (!resources.TryGetValue(destination, out string? targetResource) ||
                    targetResource != candidate.ResourcePointer) continue;

                AdeapSourceLocation location = sourceMap!.Find(candidate.Pointer);
                result.Add(new(candidate.Pointer, location.Offset, location.Length, candidate.Uri, filePath, destination));
            }
        }

        result.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        return result.ToArray();
    }

    private static bool AgreesWithIdentity(JsonElement parent, (string Kind, string Id) expected)
    {
        JsonElement target = Property(parent, "target");
        return expected.Kind == "agent" && Text(parent, "agentId") == expected.Id ||
            Text(target, "kind") == expected.Kind && Text(target, "id") == expected.Id;
    }

    // Offset/Length are the property token, so the same span can identify a module for structured editing.
    // For a root or array entry there is no property token, so use the opening token of the value.
    public static AdeapEditorLinkSpan? FindTarget(string source, string pointer, CancellationToken cancellationToken = default)
    {
        if (!TryParse(source, cancellationToken, out var sourceMap, out var parsed)) return null;
        using var document = parsed!;
        if (!TryResolve(document.RootElement, pointer, out var value)) return null;
        AdeapSourceLocation location = sourceMap!.Find(pointer);
        int end = location.Offset + location.Length;
        if (pointer.Length > 0 && TryFindKey(source, location.Offset, out int keyStart, out int keyEnd))
            return new(keyStart, keyEnd - keyStart, end);
        return new(location.Offset, value.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? 1 : location.Length, end);
    }

    private static bool TryParse(string source, CancellationToken token, out AdeapSourceMap? map, out JsonDocument? document)
    {
        try
        {
            map = new AdeapSourceMap(source, token);
            map.Parse();
            document = JsonDocument.Parse(map.Bytes);
            return true;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException or AdeapScalarException
                                      or AdeapDuplicatePropertyException)
        {
            map = null;
            document = null;
            return false;
        }
    }

    private static bool TryResolve(JsonElement node, string pointer, out JsonElement value)
    {
        value = node;
        if (pointer.Length == 0) return true;
        if (!pointer.StartsWith('/')) return false;
        foreach (string segment in pointer[1..].Split('/'))
        {
            for (int i = segment.IndexOf('~'); i >= 0; i = segment.IndexOf('~', i + 2))
                if (i + 1 == segment.Length || segment[i + 1] is not ('0' or '1')) return false;
            string field = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out var child))
                value = child;
            else if (value.ValueKind == JsonValueKind.Array && field.Length > 0 &&
                     (field.Length == 1 || field[0] != '0') &&
                     int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                     index >= 0 && index < value.GetArrayLength())
                value = value[index];
            else return false;
        }
        return true;
    }

    private static bool TryFindKey(string source, int valueOffset, out int start, out int end)
    {
        int cursor = valueOffset - 1;
        while (cursor >= 0 && char.IsWhiteSpace(source[cursor])) cursor--;
        start = end = 0;
        if (cursor < 0 || source[cursor--] != ':') return false;
        while (cursor >= 0 && char.IsWhiteSpace(source[cursor])) cursor--;
        if (cursor < 0 || source[cursor] != '"') return false;
        end = cursor + 1;
        for (cursor--; cursor >= 0; cursor--)
        {
            if (source[cursor] != '"') continue;
            int backslashes = 0;
            while (cursor - backslashes > 0 && source[cursor - backslashes - 1] == '\\') backslashes++;
            if ((backslashes & 1) != 0) continue;
            start = cursor;
            return true;
        }
        return false;
    }

    private static IEnumerable<(JsonElement Schema, string Pointer)> EmbeddedSchemas(JsonElement root, string sourcePointer)
    {
        string? kind = Text(root, "kind");
        string configurationPointer = kind == "AgentSnapshot" ? "/effectiveConfiguration" : "";
        var configuration = kind == "AgentSnapshot" ? Property(root, "effectiveConfiguration") : root;
        if (kind is "AgentDefinition" or "AgentGroupDefinition" or "AgentSnapshot" || sourcePointer.Length > 0)
            foreach (var schema in NamedSchemas(Property(configuration, "capability"), configurationPointer + "/capability")) yield return schema;
        else if (Text(root, "$schema") == "https://json-schema.org/draft/2020-12/schema")
            yield return (root, "");

        string? settingsPointer = kind == "AgentDefinition" ? "" :
            kind == "AgentSnapshot" || sourcePointer.Length > 0 ? configurationPointer + "/settings" : null;
        if (settingsPointer is null || !TryResolve(root, settingsPointer + "/tools", out var tools) ||
            tools.ValueKind != JsonValueKind.Array) yield break;
        int index = 0;
        foreach (var tool in tools.EnumerateArray())
        {
            foreach (var schema in NamedSchemas(tool, settingsPointer + "/tools/" + index.ToString(CultureInfo.InvariantCulture)))
                yield return schema;
            index++;
        }
    }

    private static IEnumerable<(JsonElement Schema, string Pointer)> NamedSchemas(JsonElement parent, string path)
    {
        foreach (string name in new[] { "inputSchema", "outputSchema" })
            if (Property(parent, name) is { ValueKind: JsonValueKind.Object } schema)
                yield return (schema, path + "/" + name);
    }

    private sealed record SchemaReference(string Pointer, string Uri, string ResourcePointer);

    private static void CollectSchema(JsonElement schema, string pointer, string resourcePointer,
        Dictionary<string, string> resources, List<SchemaReference> references, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            resources.Add(pointer, resourcePointer);
            return;
        }
        if (schema.ValueKind != JsonValueKind.Object) return;
        if (schema.TryGetProperty("$id", out var id))
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 } identifier ||
                !Uri.IsWellFormedUriString(identifier, UriKind.RelativeOrAbsolute))
                return;
            int fragment = identifier.IndexOf('#');
            if (fragment >= 0 && fragment != identifier.Length - 1) return;
            resourcePointer = pointer;
        }
        resources.Add(pointer, resourcePointer);
        if (Text(schema, "$ref") is { } reference) references.Add(new(pointer + "/$ref", reference, resourcePointer));

        foreach (string name in SchemaMaps)
        {
            var map = Property(schema, name);
            if (map.ValueKind != JsonValueKind.Object) continue;
            foreach (var child in map.EnumerateObject())
                CollectSchema(child.Value, pointer + "/" + name + "/" + Escape(child.Name), resourcePointer, resources, references, token);
        }
        foreach (string name in SchemaArrays)
        {
            var array = Property(schema, name);
            if (array.ValueKind != JsonValueKind.Array) continue;
            int index = 0;
            foreach (var child in array.EnumerateArray())
                CollectSchema(child, pointer + "/" + name + "/" + (index++).ToString(CultureInfo.InvariantCulture),
                    resourcePointer, resources, references, token);
        }
        foreach (string name in ChildSchemas)
            CollectSchema(Property(schema, name), pointer + "/" + name, resourcePointer, resources, references, token);
    }

    private static bool TryReadFragment(string uri, out string fragment)
    {
        fragment = "";
        if (!uri.StartsWith('#')) return false;
        try
        {
            byte[] encoded = Utf8.GetBytes(uri[1..]);
            int length = 0;
            for (int i = 0; i < encoded.Length; i++)
            {
                byte current = encoded[i];
                if (current == '%')
                {
                    if (i + 2 >= encoded.Length) return false;
                    int high = Hex(encoded[i + 1]);
                    int low = Hex(encoded[i + 2]);
                    if (high < 0 || low < 0) return false;
                    current = (byte)((high << 4) | low);
                    i += 2;
                }
                else if (current <= ' ' || current is (byte)'#' or 0x7f) return false;
                encoded[length++] = current;
            }
            fragment = Utf8.GetString(encoded, 0, length);
            return fragment.Length == 0 || fragment.StartsWith('/');
        }
        catch (DecoderFallbackException) { return false; }
    }

    private static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        _ => -1,
    };

    private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal)
        .Replace("/", "~1", StringComparison.Ordinal);
    private static JsonElement Property(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) ? field : default;
    private static string? Text(JsonElement value, string property) =>
        Property(value, property) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
}
