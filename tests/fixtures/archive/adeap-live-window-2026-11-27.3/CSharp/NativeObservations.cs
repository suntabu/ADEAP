using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Adeap.LiveWindow;

internal sealed record ModelUsage(long InputTokens, long OutputTokens);

internal static class NativeObservations
{
    public static ModelUsage ReadUsage(JsonElement response)
    {
        var usage = response.Required("usage");
        long OptionalCount(string name) => usage.Optional(name) is null ? 0 : usage.Integer(name);
        return new ModelUsage(checked(usage.Integer("input_tokens") + OptionalCount("cache_creation_input_tokens") +
            OptionalCount("cache_read_input_tokens")), usage.Integer("output_tokens"));
    }

    public static string ReadModelText(JsonElement response) => string.Concat(response.Array("content")
            .Where(block => block.Text("type") == "text")
            .Select(block => block.Text("text")));

    public static XDocument ReadNUnit(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 10_000_000
            });
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw EvidenceException.Invalid($"Invalid NUnit record: {ex.Message}");
        }
    }

    public static void RequireNUnitPass(XDocument results)
    {
        var root = NUnitRoot(results);
        if ((string?)root.Attribute("result") == "Failed" || root.Descendants("test-suite")
                .Any(suite => (string?)suite.Attribute("result") == "Failed") ||
            int.TryParse((string?)root.Attribute("failed"), NumberStyles.None, CultureInfo.InvariantCulture, out var failures)
            && failures > 0)
        {
            throw new EvidenceException("unity_tests_failed", "The independent Unity test run failed", contradiction: true);
        }
        if ((string?)root.Attribute("result") != "Passed")
        {
            throw EvidenceException.Missing("The Unity test run did not report completed success");
        }

        var actualCases = root.Descendants("test-case").ToArray();
        if (actualCases.Any(test => (string?)test.Attribute("result") == "Failed"))
        {
            throw new EvidenceException("unity_tests_failed", "An independent Unity test case failed", contradiction: true);
        }
    }

    public static IReadOnlyDictionary<string, string> NUnitStates(XDocument results, string[] expectedTests)
    {
        var root = NUnitRoot(results);
        if (expectedTests.Length == 0 || expectedTests.Distinct(StringComparer.Ordinal).Count() != expectedTests.Length)
        {
            throw EvidenceException.Invalid("The plan must pin distinct Unity test names");
        }

        var actualCases = root.Descendants("test-case").ToArray();
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in expectedTests)
        {
            var cases = actualCases
                .Where(row => string.Equals((string?)row.Attribute("fullname"), name, StringComparison.Ordinal)).ToArray();
            if (cases.Length != 1)
            {
                throw EvidenceException.Missing($"Missing unique Unity test result for {name}");
            }

            var result = (string?)cases[0].Attribute("result");
            if (result is not ("Passed" or "Failed"))
            {
                throw EvidenceException.Missing($"Unity test {name} did not produce a pass/fail result");
            }
            states.Add(name, result);
        }
        return states;
    }

    private static XElement NUnitRoot(XDocument results) => results.Root is { } root && root.Name == "test-run"
        ? root : throw EvidenceException.Invalid("Expected a native NUnit test-run");
}
