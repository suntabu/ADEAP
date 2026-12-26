using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Adeap.Independent;

internal sealed class EvidenceException(string message, string reason = "required_evidence_missing")
    : Exception(message)
{
    public string Reason { get; } = reason;
}

internal sealed record Artifact(string Path, JsonNode Data);
internal sealed record CachedArtifact(JsonNode Data, bool Changed);

internal sealed class ArtifactSet
{
    private readonly Dictionary<string, JsonNode> raw = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonNode> mutations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedArtifact> prepared = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> originalDigests = new(StringComparer.OrdinalIgnoreCase);
    private readonly string core;
    private readonly string vectorFile;
    private readonly JsonNode entries;

    public ArtifactSet(string root, string core, string vectorFile, JsonNode entries, JsonArray changes, AdeapSchema schema)
    {
        Root = root;
        this.core = Path.GetFullPath(core);
        this.vectorFile = vectorFile;
        this.entries = entries;
        Schema = schema;

        foreach (var change in changes.Items())
        {
            var path = ResolvePath(vectorFile, change.Text("file"));
            if (!mutations.TryGetValue(path, out var document))
            {
                document = Original(path).DeepClone();
                mutations.Add(path, document);
            }
            Patch(document, change);
        }
    }

    public string Root { get; }
    public AdeapSchema Schema { get; }
    public bool UsesPortableEvidence => Schema.Revision == SpecFiles.PortableRevision;

    public Artifact[] Entries(string? assertion = null)
    {
        var list = assertion is null ? entries as JsonArray : entries.Array(assertion);
        if (list is null)
            throw new EvidenceException("Invalid suite base.");
        return list.Select(item =>
        {
            var path = ResolvePath(vectorFile, item!.GetValue<string>());
            return new Artifact(path, Prepare(path).Data);
        }).ToArray();
    }

    public Artifact Read(Artifact from, JsonNode reference, string? type = null)
    {
        Schema.Require(reference, "Ref");
        var path = ResolvePath(from.Path, reference.Text("uri"));
        var target = Prepare(path).Data;
        if (Jcs.Digest(target) != reference.Text("digest"))
            throw new EvidenceException($"JCS digest mismatch for {path}");
        if (type is not null)
            Schema.Require(target, type);
        return new Artifact(path, target);
    }

    public Artifact Read(Artifact from, string property, string? type = null) =>
        Read(from, from.Data.Required(property), type);

    public JsonNode ReadSealedJson(Artifact from, JsonNode reference)
    {
        Schema.Require(reference, "Ref");
        var path = ResolvePath(from.Path, reference.Text("uri"));
        var bytes = ReadBytes(path);
        if (Jcs.Digest(bytes) != reference.Text("digest") || mutations.ContainsKey(path))
            throw new EvidenceException($"Sealed content mismatch for {path}");
        return Parse(bytes);
    }

    public void VerifySpec(Artifact spec)
    {
        if (spec.Data.Text("specId") != "urn:adeap:spec:0.7")
            throw new EvidenceException("Unrecognized specification identifier.");

        var revision = spec.Data.Text("revision");
        var (protocol, schema) = SpecFiles.ForRevision(Root, revision);

        if (spec.Data.Text("normativeDocumentDigest") != Jcs.Digest(ReadBytes(protocol)) ||
            spec.Data.Text("schemaDigest") != Jcs.Digest(Parse(ReadBytes(schema))))
            throw new EvidenceException($"Specification revision {revision} does not match its files.");
    }

    public Artifact FindByDigest(string relativeName, string digest, string kind)
    {
        // Some checkpoint fields carry a digest rather than a Ref. Search the
        // local corpus by digest and type, without assuming the fixture's filename.
        foreach (var file in Directory.EnumerateFiles(core, relativeName, SearchOption.AllDirectories))
        {
            var path = Path.GetFullPath(file);
            var data = Original(path);
            if (data is not JsonObject || data.OptionalText("kind") != kind || OriginalDigest(path) != digest)
                continue;
            Schema.Require(data, kind);
            return new Artifact(path, data);
        }
        throw new EvidenceException($"Missing {kind} {digest}.");
    }

    private string ResolvePath(string from, string uri)
    {
        if (uri.Contains('\\') || uri.Contains(':') || uri.Contains('?') || uri.Contains('#') ||
            uri.Contains('%') || Path.IsPathRooted(uri))
            throw new EvidenceException($"Unsupported local URI {uri}.");

        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(from)!, uri));
        var relative = Path.GetRelativePath(core, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new EvidenceException($"URI leaves the example corpus: {uri}.");
        return path;
    }

    private static byte[] ReadBytes(string path)
    {
        if (!File.Exists(path))
            throw new EvidenceException($"Missing artifact: {path}.");
        for (FileSystemInfo? entry = new FileInfo(path); entry is not null; entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            if (entry.LinkTarget is not null)
                throw new EvidenceException($"Linked paths are not supported: {path}.");
        return File.ReadAllBytes(path);
    }

    public static JsonNode Parse(byte[] bytes) =>
        JsonNode.Parse(bytes) ?? throw new EvidenceException("Expected JSON artifact.");

    private JsonNode Original(string path)
    {
        if (!raw.TryGetValue(path, out var node))
            raw.Add(path, node = Parse(ReadBytes(path)));
        return node;
    }

    private string OriginalDigest(string path)
    {
        if (!originalDigests.TryGetValue(path, out var result))
            originalDigests[path] = result = Jcs.Digest(Original(path));
        return result;
    }

    private CachedArtifact Prepare(string path)
    {
        if (prepared.TryGetValue(path, out var existing))
            return existing;
        if (!loading.Add(path))
            throw new EvidenceException($"Cyclic artifact reference: {path}.");
        try
        {
            var isMutated = mutations.TryGetValue(path, out var mutation);
            if (!isMutated && mutations.Count == 0)
                return prepared[path] = new CachedArtifact(Original(path), false);
            var candidate = (mutation ?? Original(path)).DeepClone();
            var descendantChanged = UpdateReferenceDigests(path, candidate);
            return prepared[path] = new CachedArtifact(candidate, isMutated || descendantChanged);
        }
        finally
        {
            loading.Remove(path);
        }
    }

    private bool UpdateReferenceDigests(string owner, JsonNode node)
    {
        bool changed = false;
        if (node is JsonObject obj)
        {
            if (obj.OptionalText("uri") is { } uri && obj.OptionalText("digest") is { } oldDigest)
            {
                var path = ResolvePath(owner, uri);
                // Apply the fixture transformation only to existing JCS references.
                // Intentional digest mistakes and byte-bound attachments remain unchanged.
                if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(path) && OriginalDigest(path) == oldDigest)
                {
                    var updated = Prepare(path);
                    if (updated.Changed)
                    {
                        obj["digest"] = Jcs.Digest(updated.Data);
                        changed = true;
                    }
                }
            }
            foreach (var child in obj.ToArray())
                if (child.Value is not null)
                    changed |= UpdateReferenceDigests(owner, child.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.Items())
                changed |= UpdateReferenceDigests(owner, child);
        }
        return changed;
    }

    private static void Patch(JsonNode document, JsonNode operation)
    {
        // The suites use JSON Pointer and the add, replace, remove subset of JSON Patch.
        var pointer = operation.Text("path");
        if (!pointer.StartsWith('/'))
            throw new EvidenceException("Unsupported fixture patch path.");
        string[] hops = pointer[1..].Split('/').Select(x => x.Replace("~1", "/").Replace("~0", "~")).ToArray();
        var parent = document;
        foreach (var hop in hops[..^1])
            parent = parent is JsonArray list ? list[int.Parse(hop, CultureInfo.InvariantCulture)]! : parent.Required(hop);

        var key = hops[^1];
        var value = operation["value"]?.DeepClone();
        string action = operation.Text("op");
        if (action is not ("add" or "replace" or "remove"))
            throw new EvidenceException($"Unsupported fixture patch operation {action}.");

        if (parent is JsonArray array)
        {
            int index = key == "-" ? array.Count : int.Parse(key, CultureInfo.InvariantCulture);
            if (action == "remove")
                array.RemoveAt(index);
            else if (action == "add")
                array.Insert(index, value);
            else
                array[index] = value;
        }
        else if (parent is JsonObject obj)
        {
            if (action == "remove")
            {
                if (!obj.Remove(key))
                    throw new EvidenceException($"Missing patch path {pointer}.");
            }
            else
            {
                if (action == "replace" && !obj.ContainsKey(key))
                    throw new EvidenceException($"Missing patch path {pointer}.");
                obj[key] = value;
            }
        }
        else
        {
            throw new EvidenceException($"Unsupported parent element at {pointer}.");
        }
    }
}

internal sealed class AdeapSchema
{
    private readonly JsonSchema schema;
    private readonly BuildOptions buildOptions = new();
    private readonly Dictionary<string, JsonSchema> types = new(StringComparer.Ordinal);
    private readonly EvaluationOptions options = new() { RequireFormatValidation = true };
    private readonly string id;

    public AdeapSchema(string root, string revision)
    {
        Revision = revision;
        var json = File.ReadAllText(SpecFiles.ForRevision(root, revision).Schema);
        id = JsonNode.Parse(json)!.Text("$id");
        schema = JsonSchema.FromText(json, buildOptions);
        buildOptions.SchemaRegistry.Register(schema);
    }

    public string Revision { get; }

    public bool Valid(JsonNode node, string? type = null)
    {
        if (type is null)
            return Validate(node, schema);
        if (!types.TryGetValue(type, out var typed))
        {
            typed = JsonSchema.FromText(JsonSerializer.Serialize(new Dictionary<string, string> { ["$ref"] = $"{id}#/$defs/{type}" }), buildOptions);
            types.Add(type, typed);
        }
        return Validate(node, typed);
    }

    public bool ValidAgainst(JsonNode node, JsonNode constraint) =>
        Validate(node, JsonSchema.FromText(constraint.ToJsonString(), buildOptions));

    public void Require(JsonNode node, string? type = null)
    {
        if (!Valid(node, type))
            throw new EvidenceException($"Invalid schema shape for {type ?? "ADEAP document"}.", "invalid_evidence");
    }

    private bool Validate(JsonNode node, JsonSchema definition)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return definition.Evaluate(doc.RootElement, options).IsValid;
    }
}

internal static class SpecFiles
{
    public const string PreviousRevision = "2026-11-27.2";
    public const string PortableRevision = "2026-12-24.3";

    public static (string Protocol, string Schema) ForRevision(string root, string revision)
    {
        if (revision is not ("2026-11-27.1" or PreviousRevision or PortableRevision))
            throw new EvidenceException($"Unrecognized specification revision {revision}.");
        var archived = Path.Combine(root, "archive", $"reference-artifacts-v0.7-{revision}");
        var archivedProtocol = Path.Combine(archived, "protocol.md");
        var archivedSchema = Path.Combine(archived, "schemas", "protocol.schema.json");
        if (!File.Exists(archivedSchema))
            archivedSchema = Path.Combine(archived, "protocol.schema.json");
        if (File.Exists(archivedProtocol) && File.Exists(archivedSchema))
            return (archivedProtocol, archivedSchema);
        return (Path.Combine(root, "protocol.md"), Path.Combine(root, "schemas", "protocol.schema.json"));
    }
}

internal static class JsonFields
{
    public static JsonNode Required(this JsonNode n, string key) =>
        n[key] ?? throw new EvidenceException($"Missing property {key}.");
    public static string Text(this JsonNode n, string key) => n.Required(key).GetValue<string>();
    public static string? OptionalText(this JsonNode n, string key) =>
        n[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public static long Integer(this JsonNode n, string key) => n.Required(key).GetValue<long>();
    public static long? OptionalInteger(this JsonNode n, string key) =>
        n[key] is JsonValue v && v.TryGetValue<long>(out var i) ? i : null;
    public static bool Flag(this JsonNode n, string key) =>
        n[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public static JsonArray Array(this JsonNode n, string key) =>
        n[key] as JsonArray ?? throw new EvidenceException($"Missing array {key}.");
    public static IEnumerable<JsonNode> Items(this JsonArray n) =>
        n.Select(x => x ?? throw new EvidenceException("Null evidence item."));
    public static DateTimeOffset Time(this JsonNode n, string key) =>
        DateTimeOffset.Parse(n.Text(key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    public static DateTimeOffset? OptionalTime(this JsonNode n, string key) =>
        n.OptionalText(key) is string value
            ? DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
    public static bool Same(this JsonNode a, JsonNode b, params string[] properties) =>
        properties.All(key => JsonNode.DeepEquals(a[key], b[key]));
}

internal static class Jcs
{
    public static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Digest(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        var canonical = new StringBuilder();
        Write(document.RootElement, canonical);
        return Digest(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    private static void Write(JsonElement element, StringBuilder output)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{');
                bool first = true;
                string? previous = null;
                foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    if (previous == property.Name)
                        throw new EvidenceException($"Duplicate JSON key: {property.Name}.");
                    if (!first)
                        output.Append(',');
                    WriteString(property.Name, output);
                    output.Append(':');
                    Write(property.Value, output);
                    previous = property.Name;
                    first = false;
                }
                output.Append('}');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                bool firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                        output.Append(',');
                    Write(item, output);
                    firstItem = false;
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(element.GetString()!, output);
                break;
            case JsonValueKind.Number:
                output.Append(Number(element.GetDouble()));
                break;
            default:
                output.Append(element.GetRawText());
                break;
        }
    }

    private static string Number(double value)
    {
        if (!double.IsFinite(value))
            throw new EvidenceException("Non-finite number in canonical JSON.");
        if (value == 0)
            return "0";

        var negative = value < 0 ? "-" : "";
        var source = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponentIndex = source.IndexOf('E');
        var mantissa = exponentIndex < 0 ? source : source[..exponentIndex];
        var exp = exponentIndex < 0 ? 0 : int.Parse(source[(exponentIndex + 1)..], CultureInfo.InvariantCulture);
        var dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "");
        var position = (dot < 0 ? mantissa.Length : dot) + exp;
        while (digits.Length > 1 && digits[0] == '0')
        {
            digits = digits[1..];
            position--;
        }
        digits = digits.TrimEnd('0');
        var baseTen = position - 1;
        if (baseTen is < -6 or >= 21)
        {
            var fraction = digits.Length == 1 ? digits : digits.Insert(1, ".");
            return $"{negative}{fraction}e{(baseTen >= 0 ? "+" : "")}{baseTen.ToString(CultureInfo.InvariantCulture)}";
        }
        if (position <= 0)
            return negative + "0." + new string('0', -position) + digits;
        if (position >= digits.Length)
            return negative + digits + new string('0', position - digits.Length);
        return negative + digits.Insert(position, ".");
    }

    private static void WriteString(string value, StringBuilder output)
    {
        output.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\t': output.Append("\\t"); break;
                case '\n': output.Append("\\n"); break;
                case '\f': output.Append("\\f"); break;
                case '\r': output.Append("\\r"); break;
                default:
                    if (c < 0x20)
                        output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        output.Append(c).Append(value[++i]);
                    else if (char.IsSurrogate(c))
                        throw new EvidenceException("Unpaired surrogate in canonical JSON.");
                    else
                        output.Append(c);
                    break;
            }
        }
        output.Append('"');
    }
}
