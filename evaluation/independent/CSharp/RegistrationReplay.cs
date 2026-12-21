using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adeap.Independent;

// Only the formal registration gate. No production trust store or business score is implied.
internal static class RegistrationReplay
{
    public static int Run(string root, string directory)
    {
        var schema = new AdeapSchema(root, SpecFiles.PortableRevision);
        var results = new List<string>();
        foreach (var item in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            var input = Path.Combine(item, "input.json");
            var entry = ArtifactSet.Parse(File.ReadAllBytes(input));
            var set = new ArtifactSet(root, item, input, new JsonArray(entry.Text("source")), [], schema);
            bool single = entry.Text("check") == "acceptance";
            string invalid = single ? "report_ineligible" : "plan_ineligible";
            try
            {
                var source = set.Entries().Single();
                var eligible = single ? Single(set, source, entry.Array("trusted")) : PairedSpec(set, source);
                results.Add(eligible ? "eligible" : invalid);
            }
            catch (EvidenceException error)
            {
                Console.Error.WriteLine($"{Path.GetFileName(item)}: {error.Message}");
                results.Add(error.Reason == "invalid_evidence" || !single ? invalid : error.Reason);
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(results));
        return 0;
    }

    private static bool Bound(ArtifactSet set, Artifact owner)
    {
        if (owner.Data["spec"] is null) return false;
        var spec = set.Read(owner, "spec", "SpecRevision");
        if (spec.Data.Text("revision") != SpecFiles.PortableRevision) return false;
        var files = SpecFiles.ForRevision(set.Root, SpecFiles.PortableRevision);
        return spec.Data.Text("specId") == "urn:adeap:spec:0.7" &&
               spec.Data.Text("schemaDigest") == Jcs.Digest(ArtifactSet.Parse(File.ReadAllBytes(files.Schema))) &&
               spec.Data.Text("normativeDocumentDigest") == Jcs.Digest(File.ReadAllBytes(files.Protocol));
    }

    private static bool PairedSpec(ArtifactSet set, Artifact report)
    {
        var plan = set.Read(report, "plan", "PairedPlan");
        return plan.Data.Text("mode") == "formal" && Bound(set, plan);
    }

    private static bool Single(ArtifactSet set, Artifact decision, JsonArray trusted)
    {
        if (!set.Schema.Valid(decision.Data, "EvalDecision") ||
            decision.Data.OptionalText("purpose") != "registered_acceptance") return false;
        var report = set.Read(decision, "report", "EvalReport");
        if (report.Data.Text("mode") != "formal" || report.Data["registration"] is null) return false;
        var registration = set.Read(report, "registration", "EvaluationRegistration");
        var reg = registration.Data;
        if (!Bound(set, registration)) return false;
        var receipt = set.Read(registration, "observation");
        if (!trusted.Items().Any(node => node.GetValue<string>() == Jcs.Digest(receipt.Data)))
            throw new EvidenceException("Untrusted registration witness.");
        var body = reg.DeepClone().AsObject();
        body.Remove("observation");
        var locked = reg.Time("lockedAt");
        if (receipt.Data.Text("registrationDigest") != Jcs.Digest(body) ||
            receipt.Data.Time("lockedAt") != locked || reg.Text("mode") != "formal" ||
            reg.Text("evaluatorId") != report.Data.Text("evaluatorId")) return false;
        foreach (var (key, kind) in new[] { ("suite", "EvalSuite"), ("policy", "AcceptancePolicy"), ("snapshot", "AgentSnapshot") })
        {
            var actual = set.Read(key == "policy" ? decision : report, key, kind);
            if (!JsonNode.DeepEquals(actual.Data, set.Read(registration, key, kind).Data)) return false;
        }
        foreach (var row in report.Data.Array("trials").Items())
        {
            var result = set.Read(report, row.Required("result"), "TaskResult");
            var run = set.Read(result, "run", "RunRecord");
            if (run.Data.Text("mode") != "formal" || run.Data.Time("acceptedAt") <= locked) return false;
            if (reg["budget"] is { } limit &&
                (!JsonNode.DeepEquals(limit, run.Data["budget"]) ||
                 !JsonNode.DeepEquals(limit, set.Read(result, "plan", "TaskPlan").Data["budget"]))) return false;
        }
        return true;
    }
}
