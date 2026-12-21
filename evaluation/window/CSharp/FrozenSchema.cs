using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Adeap.LiveWindow;

internal static class FrozenSchema
{
    // The bound .3 Schema uses only ASCII strings and safe integer numbers. Reject values
    // outside that domain because floating-point JCS is beyond this replay adapter's scope.
    public static string Digest(JsonElement schema)
    {
        var output = new StringBuilder();
        Append(schema, output);
        return EvidenceFolder.Sha256(Encoding.UTF8.GetBytes(output.ToString()));
    }

    private static void Append(JsonElement value, StringBuilder output)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{');
                var properties = value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
                for (var index = 0; index < properties.Length; index++)
                {
                    if (index != 0) output.Append(',');
                    AppendString(properties[index].Name, output);
                    output.Append(':');
                    Append(properties[index].Value, output);
                }
                output.Append('}');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                var items = value.Items();
                for (var index = 0; index < items.Length; index++)
                {
                    if (index != 0) output.Append(',');
                    Append(items[index], output);
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(value.StringValue(), output);
                break;
            case JsonValueKind.Number when value.TryGetInt64(out var integer) &&
                                           integer is >= -9_007_199_254_740_991 and <= 9_007_199_254_740_991:
                output.Append(integer.ToString(CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                output.Append(value.GetRawText());
                break;
            default:
                throw EvidenceException.Invalid("The bound Schema contains an unsupported canonical JSON value");
        }
    }

    private static void AppendString(string value, StringBuilder output)
    {
        output.Append('"');
        foreach (var character in value)
        {
            output.Append(character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\t' => "\\t",
                '\n' => "\\n",
                '\f' => "\\f",
                '\r' => "\\r",
                < ' ' => $"\\u{(int)character:x4}",
                <= '\u007f' => character.ToString(),
                _ => throw EvidenceException.Invalid("The bound Schema contains a non-ASCII canonical JSON string")
            });
        }
        output.Append('"');
    }
}
