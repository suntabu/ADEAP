using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace AdeapEditor.Core;

internal sealed record StructuredJsonField(string Name, string Pointer, JsonValueKind Kind, string ValueText,
    bool BooleanValue, int ValueOffset, int ValueLength);

internal sealed record StructuredJsonEdit(StructuredJsonField Field, string ValueText, bool BooleanValue);

/// <summary>Reads fields in one ADEAP section and applies typed edits without serializing the surrounding document.</summary>
internal static class AdeapStructuredModule
{
    private const int MaxRows = 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonFormatting = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IReadOnlyList<StructuredJsonField> Read(string source, ProtocolSection section, CancellationToken cancellationToken = default)
    {
        AdeapSourceMap sourceMap = Parse(source, "structured.invalid_source", cancellationToken);
        AdeapSourceLocation location = sourceMap.Find(section.Pointer);
        if (location.Offset < section.Offset + section.Length || location.Offset + location.Length != section.EndOffset)
            throw Error("structured.invalid_module");

        string value = source.Substring(location.Offset, location.Length);
        byte[] bytes = Utf8.GetBytes(value);
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read()) throw Error("structured.invalid_module");
        JsonValueKind kind = Kind(reader.TokenType);
        string name = section.Pointer[(section.Pointer.LastIndexOf('/') + 1)..];
        var whole = new StructuredJsonField(name, section.Pointer, kind, ValueText(kind, ref reader, value),
            kind == JsonValueKind.True, location.Offset, location.Length);
        bool isObject = kind == JsonValueKind.Object;
        if (!isObject && kind != JsonValueKind.Array) return [whole];

        var fields = new List<StructuredJsonField>();
        int index = 0, previousByte = 0, previousChar = location.Offset;
        while (reader.Read() && reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fields.Count >= MaxRows) return [whole];
            string fieldName = isObject ? reader.GetString()! : index.ToString(CultureInfo.InvariantCulture);
            string displayName = isObject ? fieldName : "[" + fieldName + "]";
            string pointer = section.Pointer + "/" + fieldName.Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal);
            if (isObject && !reader.Read()) throw Error("structured.invalid_module");

            int start = (int)reader.TokenStartIndex;
            JsonValueKind fieldKind = Kind(reader.TokenType);
            string? decoded = fieldKind == JsonValueKind.String ? reader.GetString() : null;
            reader.Skip();
            int end = (int)reader.BytesConsumed;
            int startChar = previousChar + Utf8.GetCharCount(bytes.AsSpan(previousByte, start - previousByte));
            int length = Utf8.GetCharCount(bytes.AsSpan(start, end - start));
            fields.Add(new(displayName, pointer, fieldKind, decoded ?? source.Substring(startChar, length),
                fieldKind == JsonValueKind.True, startChar, length));
            previousByte = end;
            previousChar = startChar + length;
            index++;
        }

        if (!isObject || fields.Count == 0) fields.Add(whole);
        return fields.ToArray();
    }

    public static string Replace(string source, IReadOnlyList<StructuredJsonEdit> edits, CancellationToken cancellationToken = default)
    {
        if (edits.Count == 0) return source;
        AdeapSourceMap map = Parse(source, "structured.invalid_source", cancellationToken);
        var result = new StringBuilder(source.Length);
        int previous = 0;
        foreach (StructuredJsonEdit edit in edits.OrderBy(change => change.Field.ValueOffset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            StructuredJsonField field = edit.Field;
            AdeapSourceLocation original = map.Find(field.Pointer);
            if (original.Offset != field.ValueOffset || original.Length != field.ValueLength)
                throw Error("structured.stale_field");
            if (original.Offset < previous) throw Error("structured.overlap");

            string raw = source.Substring(original.Offset, original.Length);
            var reader = new Utf8JsonReader(Utf8.GetBytes(raw));
            if (!reader.Read() || Kind(reader.TokenType) != field.Kind ||
                !string.Equals(ValueText(field.Kind, ref reader, raw), field.ValueText, StringComparison.Ordinal))
                throw Error("structured.stale_field");

            string replacement = Serialize(edit, cancellationToken);
            result.Append(source, previous, original.Offset - previous);
            result.Append(replacement);
            previous = original.Offset + original.Length;
        }
        result.Append(source, previous, source.Length - previous);
        return result.ToString();
    }

    private static string Serialize(StructuredJsonEdit edit, CancellationToken cancellationToken)
    {
        switch (edit.Field.Kind)
        {
            case JsonValueKind.String:
                try { _ = Utf8.GetByteCount(edit.ValueText); }
                catch (EncoderFallbackException error) { throw Error("structured.invalid_value", error); }
                return JsonSerializer.Serialize(edit.ValueText, JsonFormatting);
            case JsonValueKind.True:
            case JsonValueKind.False:
                return edit.BooleanValue ? "true" : "false";
            default:
                string text = edit.ValueText.Trim();
                AdeapSourceMap map = Parse(text, "structured.invalid_value", cancellationToken);
                var reader = new Utf8JsonReader(map.Bytes);
                if (!reader.Read() || Kind(reader.TokenType) != edit.Field.Kind)
                    throw Error("structured.wrong_type");
                return text;
        }
    }

    private static AdeapSourceMap Parse(string source, string code, CancellationToken cancellationToken)
    {
        try
        {
            var map = new AdeapSourceMap(source, cancellationToken);
            map.Parse();
            return map;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException or AdeapScalarException
                                      or AdeapDuplicatePropertyException)
        {
            throw Error(code, error);
        }
    }

    private static string ValueText(JsonValueKind kind, ref Utf8JsonReader reader, string raw) =>
        kind == JsonValueKind.String ? reader.GetString()! : raw;

    private static JsonValueKind Kind(JsonTokenType type) => type switch
    {
        JsonTokenType.StartObject => JsonValueKind.Object,
        JsonTokenType.StartArray => JsonValueKind.Array,
        JsonTokenType.String => JsonValueKind.String,
        JsonTokenType.Number => JsonValueKind.Number,
        JsonTokenType.True => JsonValueKind.True,
        JsonTokenType.False => JsonValueKind.False,
        JsonTokenType.Null => JsonValueKind.Null,
        _ => throw Error("structured.invalid_module"),
    };

    private static InvalidDataException Error(string code, Exception? innerException = null) => new(code, innerException);
}
