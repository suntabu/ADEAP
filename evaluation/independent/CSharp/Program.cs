using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adeap.Independent;

internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args is [var protocol, "--registration", var batch])
            return RegistrationReplay.Run(Path.GetFullPath(protocol), Path.GetFullPath(batch));
        if (args is ["--inference", var scenarios])
        {
            var samples = JsonNode.Parse(File.ReadAllText(scenarios))!.AsArray();
            var results = samples.Select(s => SystemReplay.Inference(s!.Required("policy"),
                s!.Array("pairs").Items().Select(r=>(r.Text("key"), r.Text("baseline"), r.Text("candidate")))));
            Console.WriteLine(JsonSerializer.Serialize(results));
            return 0;
        }
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Pass the ADEAP directory as the only argument.");
            return 2;
        }

        var root = Path.GetFullPath(args[0]);
        var revision = File.Exists(Path.Combine(root, "examples", "core", "spec-revision.2026-12-24.2.json"))
            ? SpecFiles.PortableRevision
            : SpecFiles.PreviousRevision;
        var schema = new AdeapSchema(root, revision);
        var rows = new List<ResultRow>();
        Replay(root, "system-pairing", "coordination/system-pairing", schema, rows);
        Replay(root, "operational-assurance", "operational-assurance", schema, rows);
        Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        }));
        return 0;
    }

    private static void Replay(string root, string suite, string directory, AdeapSchema schema, List<ResultRow> rows)
    {
        var examples = Path.Combine(root, "examples", "core");
        var basePath = Path.Combine(examples, directory, "offline-vectors.json");
        var definition = ArtifactSet.Parse(File.ReadAllBytes(basePath));
        foreach (var vector in definition.Array("vectors").Items())
        {
            var id = vector.Text("id");
            Verdict verdict;
            try
            {
                var artifacts = new ArtifactSet(root, examples, basePath, definition.Required("base"), vector.Array("changes"), schema);
                verdict = suite == "system-pairing"
                    ? SystemReplay.Compute(artifacts)
                    : OperationalReplay.Compute(artifacts, vector.Text("assertion"));
            }
            catch (EvidenceException e)
            {
                Console.Error.WriteLine($"{suite}/{id}: {e.Message}");
                verdict = new Verdict("insufficient_evidence", e.Reason);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{suite}/{id}: {e.GetType().Name}: {e.Message}");
                verdict = new Verdict("insufficient_evidence", "invalid_evidence");
            }

            rows.Add(new(suite, id, verdict.Outcome, verdict.Reason));
        }
    }
}

internal sealed record ResultRow(string Suite, string Id, string Outcome, string Reason);
internal sealed record Verdict(string Outcome, string Reason)
{
    public static Verdict Pass(string reason) => new("pass", reason);
    public static Verdict Fail(string reason) => new("fail", reason);
    public static Verdict Unknown(string reason = "required_evidence_missing") => new("insufficient_evidence", reason);
    public static Verdict Reject(string reason) => new("not_established", reason);
}
