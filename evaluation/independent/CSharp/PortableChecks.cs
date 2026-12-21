using System.Globalization;
using System.Text.Json.Nodes;

namespace Adeap.Independent;

internal static class JsonPointer
{
    // A present JSON null, an absent member, and an invalid pointer have
    // different meanings when a checker compares a field to an expected value.
    public static bool TryResolve(JsonNode? document, string pointer, out JsonNode? value)
    {
        value = document;
        if (pointer.Length == 0)
            return true;
        if (!pointer.StartsWith('/'))
            return false;
        foreach (var encoded in pointer[1..].Split('/'))
        {
            for (int i = 0; i < encoded.Length; i++)
                if (encoded[i] == '~' && (++i == encoded.Length || encoded[i] is not ('0' or '1')))
                    return false;
            var key = encoded.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
            if (value is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(key, out value))
                    return false;
            }
            else if (value is JsonArray array)
            {
                if (key.Length == 0 || key.Length > 1 && key[0] == '0' ||
                    !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    index < 0 || index >= array.Count)
                    return false;
                value = array[index];
            }
            else
            {
                return false;
            }
        }
        return true;
    }
}

internal static class PortableProjection
{
    public static bool? Compare(JsonNode? actual, string operation, JsonNode? expected) =>
        operation switch
        {
            "equals" => Equivalent(actual, expected),
            "count_equals" when expected is JsonValue value && value.TryGetValue<long>(out long count)
                => actual is JsonArray array && array.Count == count,
            "set_equals" when expected is JsonArray desired
                => actual is JsonArray elements && Set(elements).SetEquals(Set(desired)),
            _ => null
        };

    public static bool Equivalent(JsonNode? actual, JsonNode? expected) =>
        actual is null || expected is null
            ? actual is null && expected is null
            : Jcs.Digest(actual) == Jcs.Digest(expected);

    private static HashSet<string> Set(JsonArray array) => array
        .Select(x => x is null ? "null" : Jcs.Digest(x))
        .ToHashSet(StringComparer.Ordinal);
}
