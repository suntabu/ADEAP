using System.Globalization;
using System.Text;
using System.Text.Json;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapJsonDigestTests
{
    public static IEnumerable<object[]> SharedVectors()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "jcs-vectors.json")));
        foreach (JsonElement vector in document.RootElement.GetProperty("vectors").EnumerateArray())
            yield return new object[]
            {
                vector.GetProperty("id").GetString()!, vector.GetProperty("input").GetString()!,
                vector.TryGetProperty("canonical", out JsonElement canonical) ? canonical.GetString()! : "",
                vector.TryGetProperty("invalid", out JsonElement invalid) && invalid.GetBoolean(),
            };
    }

    [Theory]
    [MemberData(nameof(SharedVectors))]
    public void Shared_protocol_vectors_conform_for_source_and_parsed_values(string id, string input, string expected, bool invalid)
    {
        if (invalid)
        {
            Assert.ThrowsAny<JsonException>(() => AdeapJsonDigest.Canonicalize(input));
            return;
        }
        Assert.Equal(expected, Encoding.UTF8.GetString(AdeapJsonDigest.Canonicalize(input)));
        using JsonDocument document = JsonDocument.Parse(input);
        Assert.Equal(expected, Encoding.UTF8.GetString(AdeapJsonDigest.Canonicalize(document.RootElement)));
        Assert.Equal(AdeapJsonDigest.Compute(input), AdeapJsonDigest.Compute(document.RootElement));
        Assert.False(string.IsNullOrEmpty(id));
    }

    // Numeric compatibility samples from RFC 8785 Appendix B:
    // https://www.rfc-editor.org/rfc/rfc8785.html#appendix-B
    [Theory]
    [InlineData("0000000000000000", "0")]
    [InlineData("8000000000000000", "0")]
    [InlineData("0000000000000001", "5e-324")]
    [InlineData("8000000000000001", "-5e-324")]
    [InlineData("7fefffffffffffff", "1.7976931348623157e+308")]
    [InlineData("ffefffffffffffff", "-1.7976931348623157e+308")]
    [InlineData("4340000000000000", "9007199254740992")]
    [InlineData("c340000000000000", "-9007199254740992")]
    [InlineData("4430000000000000", "295147905179352830000")]
    [InlineData("44b52d02c7e14af5", "9.999999999999997e+22")]
    [InlineData("44b52d02c7e14af6", "1e+23")]
    [InlineData("44b52d02c7e14af7", "1.0000000000000001e+23")]
    [InlineData("444b1ae4d6e2ef4e", "999999999999999700000")]
    [InlineData("444b1ae4d6e2ef4f", "999999999999999900000")]
    [InlineData("444b1ae4d6e2ef50", "1e+21")]
    [InlineData("3eb0c6f7a0b5ed8c", "9.999999999999997e-7")]
    [InlineData("3eb0c6f7a0b5ed8d", "0.000001")]
    [InlineData("41b3de4355555553", "333333333.3333332")]
    [InlineData("41b3de4355555554", "333333333.33333325")]
    [InlineData("41b3de4355555555", "333333333.3333333")]
    [InlineData("41b3de4355555556", "333333333.3333334")]
    [InlineData("41b3de4355555557", "333333333.33333343")]
    [InlineData("becbf647612f3696", "-0.0000033333333333333333")]
    [InlineData("43143ff3c1cb0959", "1424953923781206.2")]
    public void Binary64_shortest_number_spelling_matches_ECMAScript(string bits, string expected)
    {
        double value = BitConverter.Int64BitsToDouble(unchecked((long)ulong.Parse(bits, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        string input = value.ToString("R", CultureInfo.InvariantCulture);

        Assert.Equal(expected, Encoding.UTF8.GetString(AdeapJsonDigest.Canonicalize(input)));
    }

    [Fact]
    public void String_escaping_is_minimal_lowercase_and_does_not_normalize_unicode()
    {
        const string input = """{"s":"\u0000\u0008\u0009\u000a\u000c\u000d\u001f\/\"\\\u2028\u2029","n":"e\u0301"}""";
        string expected = "{\"n\":\"e\u0301\",\"s\":\"\\u0000\\b\\t\\n\\f\\r\\u001f/\\\"\\\\\u2028\u2029\"}";

        Assert.Equal(expected, Encoding.UTF8.GetString(AdeapJsonDigest.Canonicalize(input)));
        Assert.NotEqual(AdeapJsonDigest.Compute("\"é\""), AdeapJsonDigest.Compute("\"e\u0301\""));
    }

    [Theory]
    [InlineData("{\"a\":1,\"\\u0061\":2}")]
    [InlineData("{\"outer\":{\"a\":1,\"a\":2}}")]
    [InlineData("{\"\\ud800\":0}")]
    [InlineData("\"\\udfff\"")]
    [InlineData("1e9999")]
    public void Parsed_values_cannot_bypass_duplicate_unicode_or_number_checks(string input)
    {
        using JsonDocument document = JsonDocument.Parse(input);
        Assert.Throws<JsonException>(() => AdeapJsonDigest.Compute(document.RootElement));
    }

    [Fact]
    public void Invalid_in_memory_unicode_and_undefined_values_are_rejected()
    {
        Assert.Throws<JsonException>(() => AdeapJsonDigest.Canonicalize("\"\ud800\""));
        Assert.Throws<JsonException>(() => AdeapJsonDigest.Canonicalize(default(JsonElement)));
    }

    [Fact]
    public void Json_hash_uses_canonical_bytes_and_raw_hash_preserves_all_original_bytes()
    {
        const string spaced = "{ \"b\" : 2,\r\n\"a\":1 }";
        const string canonical = "{\"a\":1,\"b\":2}";

        Assert.Equal(AdeapJsonDigest.Compute(canonical), AdeapJsonDigest.Compute(spaced));
        Assert.Equal(AdeapJsonDigest.ComputeBytes(Encoding.UTF8.GetBytes(canonical)), AdeapJsonDigest.Compute(spaced));
        Assert.NotEqual(AdeapJsonDigest.ComputeBytes(Encoding.UTF8.GetBytes(spaced)), AdeapJsonDigest.Compute(spaced));
        Assert.Equal("sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            AdeapJsonDigest.ComputeBytes(Encoding.ASCII.GetBytes("abc")));
    }
}
