using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AdeapEditor.Core;

internal readonly record struct AdeapSourceLocation(int Line, int Column, int Offset, int Length);

internal sealed class AdeapDuplicatePropertyException(string name, string pointer, int offset, int length) : Exception
{
    internal string PropertyName { get; } = name;
    internal string JsonPointer { get; } = pointer;
    internal int ByteOffset { get; } = offset;
    internal int ByteLength { get; } = length;
}

internal sealed class AdeapScalarException(string code, string pointer, int offset, int length) : Exception
{
    internal string Code { get; } = code;
    internal string JsonPointer { get; } = pointer;
    internal int ByteOffset { get; } = offset;
    internal int ByteLength { get; } = length;
}

/// <summary>Maps JSON values to UTF-16 editor positions, including keys escaped as JSON Pointers.</summary>
internal sealed class AdeapSourceMap(string source, CancellationToken cancellationToken)
{
    private readonly string _source = source;
    private readonly CancellationToken _cancellationToken = cancellationToken;
    private readonly Dictionary<string, (int Start, int End)> _locations = new(StringComparer.Ordinal);
    internal byte[] Bytes { get; } = new UTF8Encoding(false, true).GetBytes(source);
    internal string CurrentPointer { get; private set; } = "";

    internal void Parse()
    {
        var reader = new Utf8JsonReader(Bytes);
        if (!reader.Read()) throw new AdeapScalarException("syntax.invalid_json", "", 0, 1);
        ReadValue(ref reader, "");
        if (reader.Read()) throw ScalarError(ref reader, "syntax.invalid_json", "");
    }

    private void ReadValue(ref Utf8JsonReader reader, string pointer)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        CurrentPointer = pointer;
        int start = checked((int)reader.TokenStartIndex);
        _locations[pointer] = (start, checked((int)reader.BytesConsumed));
        if (reader.TokenType == JsonTokenType.String) ReadString(ref reader, pointer);
        else if (reader.TokenType == JsonTokenType.Number &&
                 (!reader.TryGetDouble(out double number) || !double.IsFinite(number)))
            throw ScalarError(ref reader, "syntax.nonfinite_number", pointer);
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var members = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string name = ReadString(ref reader, pointer);
                string child = pointer + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                CurrentPointer = child;
                if (!members.Add(name))
                    throw new AdeapDuplicatePropertyException(name, child, checked((int)reader.TokenStartIndex),
                        checked(reader.ValueSpan.Length + 2));
                if (!reader.Read()) throw ScalarError(ref reader, "syntax.invalid_json", child);
                ReadValue(ref reader, child);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            int index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                ReadValue(ref reader, pointer + "/" + index++);
        }
        _locations[pointer] = (start, checked((int)reader.BytesConsumed));
    }

    private static string ReadString(ref Utf8JsonReader reader, string pointer)
    {
        string value;
        try { value = reader.GetString()!; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException)
        { throw ScalarError(ref reader, "syntax.invalid_unicode", pointer); }
        for (int index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                throw ScalarError(ref reader, "syntax.invalid_unicode", pointer);
            index++;
        }
        return value;
    }

    private static AdeapScalarException ScalarError(ref Utf8JsonReader reader, string code, string pointer) =>
        new(code, pointer, checked((int)reader.TokenStartIndex),
            reader.TokenType == JsonTokenType.PropertyName ? reader.ValueSpan.Length + 2 :
                Math.Max(1, checked((int)(reader.BytesConsumed - reader.TokenStartIndex))));

    internal AdeapSourceLocation Find(string pointer)
    {
        while (!_locations.ContainsKey(pointer) && pointer.Length > 0)
            pointer = pointer[..pointer.LastIndexOf('/')];
        return _locations.TryGetValue(pointer, out var range)
            ? AtByte(range.Start, range.End - range.Start) : Locate(_source, 0, 1);
    }

    internal AdeapSourceLocation AtByte(int offset, int length)
    {
        offset = Math.Clamp(offset, 0, Bytes.Length);
        int end = Math.Clamp(offset + length, offset, Bytes.Length);
        int characterOffset = Encoding.UTF8.GetCharCount(Bytes.AsSpan(0, offset));
        int characterLength = Encoding.UTF8.GetCharCount(Bytes.AsSpan(offset, end - offset));
        return Locate(_source, characterOffset, Math.Max(1, characterLength));
    }

    internal AdeapSourceLocation AtJsonError(JsonException error)
    {
        int line = checked((int)(error.LineNumber ?? 0));
        int start = 0;
        for (int seen = 0; seen < line && start < Bytes.Length;)
            if (Bytes[start++] == (byte)'\n') seen++;
        return AtByte(Math.Min(Bytes.Length, start + checked((int)(error.BytePositionInLine ?? 0))), 1);
    }

    internal static AdeapSourceLocation Locate(string source, int offset, int length)
    {
        offset = Math.Clamp(offset, 0, source.Length);
        int line = 1, lineStart = 0;
        for (int index = 0; index < offset; index++)
            if (source[index] == '\n') { line++; lineStart = index + 1; }
        return new(line, offset - lineStart + 1, offset, Math.Min(length, source.Length - offset));
    }
}
