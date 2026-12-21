using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Json.Schema;
using Json.Schema.Keywords;

namespace AdeapEditor.Core;

/// <summary>Preserves mathematical JSON number equality without rounding through Decimal or Double.</summary>
internal static class AdeapExactJson
{
    internal static BuildOptions CreateBuildOptions()
    {
        // The editor validates only its embedded draft-2020-12 Schema. No external or historical dialect adapter.
        Dialect dialect = Dialect.Draft202012
            .Without(new IKeywordHandler[] { ConstKeyword.Instance, EnumKeyword.Instance }, id: Dialect.Draft202012.Id)
            .With(new IKeywordHandler[] { new ExactConstKeyword(), new ExactEnumKeyword() }, id: Dialect.Draft202012.Id);
        var registry = new DialectRegistry();
        registry.Register(dialect);
        return new BuildOptions { Dialect = dialect, DialectRegistry = registry, SchemaRegistry = new SchemaRegistry() };
    }

    internal static bool AreEquivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                JsonProperty[] leftProperties = left.EnumerateObject().ToArray();
                JsonProperty[] rightProperties = right.EnumerateObject().ToArray();
                return leftProperties.Length == rightProperties.Length && leftProperties.All(property =>
                    right.TryGetProperty(property.Name, out JsonElement value) && AreEquivalent(property.Value, value));
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength()) return false;
                for (int index = 0; index < left.GetArrayLength(); index++)
                    if (!AreEquivalent(left[index], right[index])) return false;
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return NormalizeNumber(left.GetRawText()) == NormalizeNumber(right.GetRawText());
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            default:
                return false;
        }
    }

    private static (bool Negative, string Coefficient, BigInteger Exponent) NormalizeNumber(string source)
    {
        bool negative = source[0] == '-';
        if (negative) source = source[1..];
        int powerStart = source.IndexOfAny(new[] { 'e', 'E' });
        string mantissa = powerStart < 0 ? source : source[..powerStart];
        BigInteger exponent = powerStart < 0 ? BigInteger.Zero :
            BigInteger.Parse(source[(powerStart + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int point = mantissa.IndexOf('.');
        if (point >= 0) exponent -= mantissa.Length - point - 1;
        string coefficient = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (coefficient.Length == 0) return (false, "0", BigInteger.Zero);
        int end = coefficient.Length;
        while (coefficient[end - 1] == '0') end--;
        exponent += coefficient.Length - end;
        return (negative, coefficient[..end], exponent);
    }

    private sealed class ExactConstKeyword : IKeywordHandler
    {
        public string Name => "const";
        public object? ValidateKeywordValue(JsonElement value) => ConstKeyword.Instance.ValidateKeywordValue(value);
        public void BuildSubschemas(KeywordData keyword, BuildContext context) => ConstKeyword.Instance.BuildSubschemas(keyword, context);
        public KeywordEvaluation Evaluate(KeywordData keyword, EvaluationContext context)
        {
            bool valid = AreEquivalent(keyword.RawValue, context.Instance);
            return new KeywordEvaluation { Keyword = Name, IsValid = valid, Error = valid ? null : "Value does not match the schema const." };
        }
    }

    private sealed class ExactEnumKeyword : IKeywordHandler
    {
        public string Name => "enum";
        public object? ValidateKeywordValue(JsonElement value) => EnumKeyword.Instance.ValidateKeywordValue(value);
        public void BuildSubschemas(KeywordData keyword, BuildContext context) => EnumKeyword.Instance.BuildSubschemas(keyword, context);
        public KeywordEvaluation Evaluate(KeywordData keyword, EvaluationContext context)
        {
            bool valid = keyword.RawValue.EnumerateArray().Any(value => AreEquivalent(value, context.Instance));
            return new KeywordEvaluation { Keyword = Name, IsValid = valid, Error = valid ? null : "Value is not one of the schema enum values." };
        }
    }
}
