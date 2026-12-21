using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adeap.Independent;

namespace Adeap.TaskReplay;

// All reads are constrained to a locally inventoried tree. A URI is a key, never an executable or URL.
internal sealed class MissingEvidenceException(string message) : IOException(message);
internal sealed class AlteredEvidenceException(string message) : IOException(message);
internal sealed class ObservationConflictException(string message) : IOException(message);

internal sealed class Evidence
{
    private readonly string root;
    private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 128 };
    public JsonNode Lock { get; }
    public int Count => files.Count;
    public IEnumerable<string> Keys => files.Keys;

    public Evidence(string directory, string registration, string seal)
    {
        root = Path.GetFullPath(directory);
        CheckPath(root);
        Lock = Anchored("lock.json", registration);
        var record = Anchored("seal.json", seal);
        Require(record.Text("lock") == registration, "different registration");
        Inventory("frozen", Lock.Required("files").AsObject());
        Inventory("work", record.Required("files").AsObject());
    }

    public static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    public static string Digest(JsonNode? value) =>
        value == null ? Jcs.Digest("null"u8.ToArray()) : Jcs.Digest(value);

    public static bool Same(JsonNode? a, JsonNode? b) => Digest(a) == Digest(b);

    private static void CheckPath(string path) =>
        Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "linked evidence");

    private JsonNode Anchored(string name, string hash) =>
        JsonNode.Parse(VerifiedBytes(name, hash), documentOptions: Options) ?? throw new InvalidDataException(name);

    public byte[] Raw(string key) => VerifiedBytes(key, files[key]);

    private byte[] VerifiedBytes(string name, string hash)
    {
        string path = Path.Combine(root, name);
        CheckPath(path);
        byte[] data = File.ReadAllBytes(path);
        Require(Jcs.Digest(data) == hash, $"invalid digest: {name}");
        return data;
    }

    private void Inventory(string section, JsonObject expected)
    {
        int count = 0;
        string folder = Path.Combine(root, section);
        CheckPath(folder);
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out var current))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(current))
            {
                CheckPath(path);
                if (Directory.Exists(path))
                {
                    pending.Push(path);
                    continue;
                }
                string key = Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/');
                using var stream = File.OpenRead(path);
                string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
                if (expected.Text(key) != digest) throw new AlteredEvidenceException($"altered file: {key}");
                files.Add(section + "/" + key, digest);
                count++;
            }
        }
        if (count != expected.Count) throw new MissingEvidenceException($"missing {section} file");
    }

    public string Hash(string key) => files[key];

    // Count only the runner's own call directories. Plugin evidence lives below them.
    public int CallCount(string prefix, long lastStep)
    {
        var calls = new HashSet<(string Step, string Call)>();
        foreach (var key in files.Keys.Where(k => k.StartsWith(prefix + "step-", StringComparison.Ordinal)))
        {
            var parts = key[prefix.Length..].Split('/');
            Require(int.TryParse(parts[0][5..], NumberStyles.None, CultureInfo.InvariantCulture, out int i)
                    && i <= lastStep && parts[0] == $"step-{i}", "invalid step");
            if (parts.Length >= 3 && parts[1].Length > 1 && parts[1][0] == 'm' && char.IsAsciiDigit(parts[1][1]))
                calls.Add((parts[0], parts[1]));
        }
        return calls.Count;
    }

    public bool Has(string key) => files.ContainsKey(key);
    public JsonNode Read(string key) => Anchored(key, files[key]);

    public JsonNode Follow(JsonNode link)
    {
        string uri = link.Text("uri");
        Require(!uri.Contains('/') && !uri.Contains('\\'), "nonlocal frozen link");
        var value = Read("frozen/" + uri);
        Require(link.Text("digest") == Digest(value), "wrong reference");
        return value;
    }

    public static bool Matches(JsonNode root, JsonNode rule)
    {
        Require(rule.Text("op") == "equals" && rule.AsObject().ContainsKey("expected"), "unsupported rule");
        JsonNode? current = root;
        string pointer = rule.Text("pointer");
        Require(pointer == "" || pointer.StartsWith('/'), "invalid pointer");
        foreach (string token in pointer.Split('/').Skip(1))
        {
            string key = token.Replace("~1", "/").Replace("~0", "~");
            if (current is JsonObject obj && obj.TryGetPropertyValue(key, out var next)) current = next;
            else if (current is JsonArray list && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture,
                         out int index) && index.ToString(CultureInfo.InvariantCulture) == key && index < list.Count)
                current = list[index];
            else return false;
        }
        return Same(current, rule["expected"]);
    }

    // Python orders logical paths by Unicode scalar value, independently of filesystem collation.
    public static JsonArray Artifacts(JsonObject values) => new(values
        .OrderBy(pair => Convert.ToHexString(Encoding.UTF8.GetBytes(pair.Key)), StringComparer.Ordinal)
        .Select(pair => (JsonNode)new JsonObject { ["path"] = pair.Key, ["digest"] = Digest(pair.Value) })
        .ToArray());
}

internal static class Replay
{
    public static Result[] Verify(string folder, string registration, string seal)
    {
        return Verify(new Evidence(folder, registration, seal));
    }

    public static Result[] Verify(Evidence evidence)
    {
        var suite = evidence.Read("frozen/suite.json");
        var cases = suite.Array("cases").Items().ToArray();
        var plans = evidence.Lock.Array("plans");
        Evidence.Require(cases.Length > 0 && cases.Length == plans.Count &&
                         cases.Select(c => c.Text("id")).Distinct().Count() == cases.Length, "case inventory");
        var observers = new Observers(evidence);
        var results = cases.Select((item, i) => new Trial(evidence, observers, suite, item, i).Verify()).ToArray();
        return results;
    }

    internal static bool Invalid(Exception error) => error is IOException or UnauthorizedAccessException
        or JsonException or EvidenceException or ArgumentException or InvalidOperationException
        or KeyNotFoundException or FormatException or OverflowException or IndexOutOfRangeException
        or InvalidDataException or System.Xml.XmlException;
}
