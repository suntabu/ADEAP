using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AdeapEditor.Core;

/// <summary>RFC 8785 JCS for JSON references, and raw-byte SHA-256 for non-JSON artifacts.</summary>
internal static class AdeapJsonDigest
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Compute(string json) => ComputeBytes(Canonicalize(json));
    internal static string Compute(JsonElement value) => ComputeBytes(Canonicalize(value));
    internal static string ComputeBytes(ReadOnlySpan<byte> bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static byte[] Canonicalize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(Utf8.GetBytes(json));
            return Canonicalize(document.RootElement);
        }
        catch (EncoderFallbackException error) { throw new JsonException("jcs.invalid_unicode", error); }
    }

    internal static byte[] Canonicalize(JsonElement value)
    {
        try
        {
            var builder = new StringBuilder();
            WriteValue(builder, value);
            return Utf8.GetBytes(builder.ToString());
        }
        catch (InvalidOperationException error) { throw new JsonException("jcs.invalid_unicode_or_value", error); }
        catch (EncoderFallbackException error) { throw new JsonException("jcs.invalid_unicode", error); }
    }

    private static void WriteValue(StringBuilder builder, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = new List<(string Name, JsonElement Value)>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    string name = property.Name;
                    EnsureUnicode(name);
                    if (!names.Add(name)) throw new JsonException("jcs.duplicate_member");
                    properties.Add((name, property.Value));
                }
                // Ordinal is unsigned UTF-16 code-unit order, including surrogate pairs.
                properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
                builder.Append('{');
                for (int index = 0; index < properties.Count; index++)
                {
                    if (index != 0) builder.Append(',');
                    WriteString(builder, properties[index].Name);
                    builder.Append(':');
                    WriteValue(builder, properties[index].Value);
                }
                builder.Append('}');
                return;
            case JsonValueKind.Array:
                builder.Append('[');
                int position = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (position++ != 0) builder.Append(',');
                    WriteValue(builder, item);
                }
                builder.Append(']');
                return;
            case JsonValueKind.String:
                WriteString(builder, value.GetString()!);
                return;
            case JsonValueKind.Number:
                if (!value.TryGetDouble(out double number) || !double.IsFinite(number)) throw new JsonException("jcs.nonfinite_number");
                builder.Append(FormatNumber(number));
                return;
            case JsonValueKind.True: builder.Append("true"); return;
            case JsonValueKind.False: builder.Append("false"); return;
            case JsonValueKind.Null: builder.Append("null"); return;
            default: throw new JsonException("jcs.undefined_value");
        }
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        EnsureUnicode(value);
        builder.Append('"');
        foreach (char character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < 0x20) builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else builder.Append(character);
                    break;
            }
        }
        builder.Append('"');
    }

    private static void EnsureUnicode(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                throw new JsonException("jcs.invalid_unicode");
            index++;
        }
    }

    private static string FormatNumber(double number)
    {
        if (number == 0) return "0";
        // .NET's round-trip format supplies the shortest binary64 coefficient. Apply ECMAScript's
        // decimal/scientific thresholds and exponent spelling (RFC 8785 section 3.2.2.3).
        string representation = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
        int powerStart = representation.IndexOfAny(new[] { 'e', 'E' });
        string mantissa = powerStart < 0 ? representation : representation[..powerStart];
        int exponent = powerStart < 0 ? 0 : int.Parse(representation[(powerStart + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int decimalPoint = mantissa.IndexOf('.');
        int wholeLength = decimalPoint < 0 ? mantissa.Length : decimalPoint;
        string digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        string significant = digits.TrimStart('0');
        int point = wholeLength + exponent - (digits.Length - significant.Length);
        significant = significant.TrimEnd('0');
        string serialized;
        if (point > 0 && point <= 21)
        {
            string padded = significant.PadRight(point, '0');
            serialized = padded.Length > point ? padded.Insert(point, ".") : padded;
        }
        else if (point > -6 && point <= 0) serialized = "0." + new string('0', -point) + significant;
        else
        {
            int power = point - 1;
            serialized = significant[..1] + (significant.Length > 1 ? "." + significant[1..] : "") +
                         "e" + (power >= 0 ? "+" : "") + power.ToString(CultureInfo.InvariantCulture);
        }
        return number < 0 ? "-" + serialized : serialized;
    }
}
