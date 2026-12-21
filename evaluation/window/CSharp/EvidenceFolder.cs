using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Adeap.LiveWindow;

internal sealed class EvidenceException(string reason, string message, bool contradiction = false) : Exception(message)
{
    public string Reason { get; } = reason;
    public bool Contradiction { get; } = contradiction;

    public static EvidenceException Missing(string message) => new("required_evidence_missing", message);

    public static EvidenceException Invalid(string message) => new("schema_invalid", message);
}

internal sealed class EvidenceFolder(string directory)
{
    private readonly string root = Path.GetFullPath(directory);

    public static string Sha256(ReadOnlySpan<byte> bytes) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";

    public byte[] Bytes(string location)
    {
        var segments = location.Replace('\\', '/').Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Contains(':')))
        {
            throw EvidenceException.Invalid($"Unsafe evidence location {location}");
        }

        var current = root;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw EvidenceException.Invalid($"Linked evidence location {location}");
            }
        }

        try
        {
            return File.ReadAllBytes(current);
        }
        catch (IOException ex)
        {
            throw EvidenceException.Missing($"{location}: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw EvidenceException.Missing($"{location}: {ex.Message}");
        }
    }

    public byte[] VerifyBytes(JsonElement reference)
    {
        var location = reference.Text("uri");
        var digest = reference.Text("digest");
        var bytes = Bytes(location);
        if (!string.Equals(Sha256(bytes), digest, StringComparison.Ordinal))
        {
            throw new EvidenceException("evidence_digest_mismatch", $"SHA-256 mismatch for {location}", contradiction: true);
        }
        return bytes;
    }

    public JsonElement ReadJson(string location) => Parse(Bytes(location), location);

    public JsonElement VerifyJson(JsonElement reference) => Parse(VerifyBytes(reference), reference.Text("uri"));

    public static JsonElement Parse(ReadOnlyMemory<byte> bytes, string location)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            RejectDuplicateProperties(doc.RootElement, location);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw EvidenceException.Invalid($"{location}: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            throw EvidenceException.Invalid($"{location}: {ex.Message}");
        }
    }

    private static void RejectDuplicateProperties(JsonElement element, string location)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                {
                    throw EvidenceException.Invalid($"{location}: duplicate JSON property {property.Name}");
                }
                RejectDuplicateProperties(property.Value, location);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                RejectDuplicateProperties(item, location);
            }
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            _ = element.GetString();
        }
        else if (element.ValueKind == JsonValueKind.Number &&
                 (!element.TryGetDouble(out var value) || !double.IsFinite(value)))
        {
            throw EvidenceException.Invalid($"{location}: expected a finite JSON number");
        }
    }
}

internal static class JsonValues
{
    public static JsonElement Required(this JsonElement data, string key)
    {
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return value;
        }
        throw EvidenceException.Missing($"Missing {key}");
    }

    public static JsonElement? Optional(this JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
            ? value : null;

    public static string Text(this JsonElement data, string key) => data.Required(key).StringValue();

    public static string StringValue(this JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw EvidenceException.Invalid("Expected a JSON string");

    public static long Integer(this JsonElement data, string key)
    {
        var number = data.SignedInteger(key);
        if (number >= 0)
        {
            return number;
        }
        throw EvidenceException.Invalid($"Invalid nonnegative safe integer {key}");
    }

    public static long SignedInteger(this JsonElement data, string key)
    {
        var value = data.Required(key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) &&
            number is >= -9_007_199_254_740_991 and <= 9_007_199_254_740_991)
        {
            return number;
        }
        throw EvidenceException.Invalid($"Invalid safe integer {key}");
    }

    public static bool Boolean(this JsonElement data, string key)
    {
        var value = data.Required(key);
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw EvidenceException.Invalid($"Expected boolean {key}");
    }

    public static JsonElement[] Array(this JsonElement data, string key) => data.Required(key).Items();

    public static JsonElement[] Items(this JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().ToArray() : throw EvidenceException.Invalid("Expected a JSON array");

    public static DateTimeOffset Time(this JsonElement data, string key)
    {
        var value = data.Text(key);
        if (!(value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var instant) || instant.Offset != TimeSpan.Zero)
        {
            throw EvidenceException.Invalid($"Expected a UTC timestamp for {key}");
        }
        return instant;
    }
}
