using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Adeap.Independent;
using static Adeap.TaskReplay.Evidence;

namespace Adeap.TaskReplay;

// Only installed, data-only profiles are selectable. Nothing in a run is loaded as code.
internal sealed class Observers(Evidence evidence)
{
    private readonly HashSet<(long Pid, string Started)> invocations = [];
    private static readonly JsonNode Profiles = LoadProfiles();

    private static JsonNode LoadProfiles()
    {
        using var input = typeof(Observers).Assembly.GetManifestResourceStream("observers.json")!;
        return JsonNode.Parse(input, documentOptions: new() { AllowDuplicateProperties = false })!;
    }

    public (JsonObject Observation, JsonObject Facts) Derive(JsonNode spec, string path, JsonObject artifacts)
    {
        string id = spec.Text("observer");
        var profile = Profiles.Required(id);
        var facts = new JsonObject { ["observer"] = id, ["profileDigest"] = Digest(profile) };
        var observation = profile.Text("type") switch
        {
            "nunit-editmode" => EditMode(profile, path, artifacts, facts),
            "linked-strings" => Linked(profile, artifacts, facts),
            "all-equal" => new JsonObject { ["ok"] = artifacts.All(kv => Same(kv.Value, spec.Required("value"))) },
            _ => throw new InvalidDataException("unsupported observer")
        };
        return (observation, facts);
    }

    private static JsonObject Linked(JsonNode profile, JsonObject artifacts, JsonObject facts)
    {
        var ids = new JsonArray();
        foreach (var doc in profile.Array("documents").Items())
        {
            string name = doc.GetValue<string>();
            var item = artifacts[name];
            Require(!artifacts.ContainsKey(name) || item is JsonObject, "invalid document");
            ids.Add(item?[profile.Text("key")]?.GetValue<string>());
        }
        facts["keys"] = ids;
        var first = ids[0]?.GetValue<string>();
        return new() { ["linked"] = !string.IsNullOrEmpty(first) && ids.All(k => k?.GetValue<string>() == first) };
    }

    private static DateTimeOffset Time(string text)
    {
        Require(text.EndsWith('Z'), "expected UTC");
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    private JsonNode Process(string path)
    {
        using var lines = new StringReader(new UTF8Encoding(false, true).GetString(evidence.Raw(path + "process.jsonl")));
        JsonNode Read() => JsonNode.Parse(lines.ReadLine() ?? "", documentOptions: new() { AllowDuplicateProperties = false })
                           ?? throw new InvalidDataException("missing process record");
        var begin = Read();
        var end = Read();
        long pid = begin.Integer("pid");
        string started = begin.Text("startedAt");
        Require(lines.ReadLine() == null && begin.Text("phase") == "started" && end.Text("phase") == "completed" &&
                !end.Required("timedOut").GetValue<bool>() && pid > 0 && end.Integer("pid") == pid &&
                end.Text("startedAt") == started && Time(started) <= Time(end.Text("completedAt")) &&
                end.Integer("exitCode") is 0 or 2 && invocations.Add((pid, started)), "invalid or repeated process");
        return end;
    }

    private JsonObject EditMode(JsonNode profile, string path, JsonObject artifacts, JsonObject facts)
    {
        Require(evidence.Lock.Required("plugins").Text(profile.Text("fixture")) == profile.Text("fixtureDigest"),
                "unrecognized fixture");
        var results = new JsonObject();
        facts["tests"] = results;
        var source = profile.Text("source");
        if (!artifacts.ContainsKey(source))
        {
            Require(!new[] { "process.jsonl", "input.cs", "results.xml" }.Any(k => evidence.Has(path + k)),
                    "unexpected test");
            return new() { ["passed"] = false, ["diagnostic"] = "No candidate" };
        }
        Require(evidence.Raw(path + "input.cs").SequenceEqual(Encoding.UTF8.GetBytes(artifacts.Text(source))),
                "wrong tested source");
        var end = Process(path);
        long pid = end.Integer("pid");
        var xml = evidence.Raw(path + "results.xml");
        Require(xml.Length <= 8 * 1024 * 1024, "oversized test report");
        var text = new UTF8Encoding(false, true).GetString(xml).TrimStart('\uFEFF');
        using var reader = XmlReader.Create(new StringReader(text),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var run = XElement.Load(reader);
        Require(run.Name == "test-run" && !run.Descendants("test-run").Any(), "wrong NUnit root");
        var suites = run.Descendants("test-suite").ToList();
        var assembly = suites.Single(x => (string?)x.Attribute("type") == "Assembly");
        var process = assembly.Elements("properties").Elements("property").Single(p => (string?)p.Attribute("name") == "_PID");
        Require(Attr(process, "value") == pid.ToString(CultureInfo.InvariantCulture) &&
                run.Descendants("properties").Elements("property").Any(p => (string?)p.Attribute("name") == "platform"
                    && (string?)p.Attribute("value") == "EditMode"), "unrelated NUnit process");
        long Stamp(string key) => DateTimeOffset.ParseExact(Attr(run, key), "yyyy-MM-dd HH:mm:ss'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds();
        long first = Stamp("start-time"), last = Stamp("end-time");
        Require(Time(end.Text("startedAt")).ToUnixTimeSeconds() <= first && first <= last &&
                last <= Time(end.Text("completedAt")).ToUnixTimeSeconds(), "test outside process");

        var expected = profile.Array("tests").Items().Select(n => n.GetValue<string>()).ToHashSet();
        var errors = new List<string>();
        foreach (var test in run.Descendants("test-case"))
        {
            string name = Attr(test, "name"), full = Attr(test, "fullname"), status = Attr(test, "result");
            Require(test.Ancestors().Contains(assembly) && expected.Remove(full) && full.Split('.').Last() == name &&
                    status is "Passed" or "Failed", "wrong test set or result");
            results[full] = status;
            if (status == "Failed")
                errors.Add(name + ": " + (test.Element("failure")?.Element("message")?.Value ?? "unknown").Trim());
            else CheckPassed(test);
        }
        Require(expected.Count == 0, "missing test");
        bool passed = errors.Count == 0;
        foreach (var node in suites.Prepend(run))
        {
            var leaves = node.Descendants("test-case").ToList();
            int failed = leaves.Count(t => Attr(t, "result") == "Failed");
            bool Count(string field, int count) => Attr(node, field) == count.ToString(CultureInfo.InvariantCulture);
            Require(leaves.Count > 0 && Count("testcasecount", leaves.Count) && Count("total", leaves.Count) &&
                    Count("passed", leaves.Count - failed) && Count("failed", failed) && Count("skipped", 0)
                    && Count("inconclusive", 0), "invalid NUnit counters");
            switch (Attr(node, "result"))
            {
                case "Passed":
                    Require(failed == 0, "failed leaf in passing suite");
                    CheckPassed(node);
                    break;
                case "Failed":
                case "Failed(Child)":
                    passed = false;
                    break;
                default: throw new InvalidDataException("incomplete test run");
            }
        }
        Require(passed == (end.Integer("exitCode") == 0), "contradictory process and tests");
        facts["pid"] = pid;
        facts["exitCode"] = end.Integer("exitCode");
        facts["sourceDigest"] = evidence.Hash(path + "input.cs");
        facts["xmlDigest"] = evidence.Hash(path + "results.xml");
        var diagnostic = errors.Count == 0 ? Attr(run, "result") :
            string.Concat(string.Join("; ", errors).EnumerateRunes().Take(1200));
        return new() { ["passed"] = passed, ["diagnostic"] = diagnostic };
    }

    private static void CheckPassed(XElement node) =>
        Require(node.Element("failure") == null && string.IsNullOrEmpty((string?)node.Attribute("label")), "conflicting status");

    private static string Attr(XElement node, string name) =>
        (string?)node.Attribute(name) ?? throw new InvalidDataException("missing NUnit attribute " + name);
}
