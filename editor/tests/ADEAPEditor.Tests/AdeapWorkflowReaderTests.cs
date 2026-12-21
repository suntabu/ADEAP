using System.Text.Json.Nodes;
using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapWorkflowReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("adeap-workflow-").FullName;

    [Fact]
    public async Task Recorded_review_is_linked_only_to_the_exact_plan_and_artifacts()
    {
        string task = CopyExamples();
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(task, "plan.v2.json")))!;
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "agents", "unity-team", "snapshot.v2.json")))!;
        var agent = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "agents", "lead", "snapshot.v1.json")))!;
        var member = plan["members"]![0]!;
        var output = JsonNode.Parse("""{"summary":"A recorded submission."}""")!;
        var artifacts = new JsonArray(new JsonObject { ["path"] = "Assets/Cooldown.json", ["digest"] = Digest(output) });
        string artifactDigest = Digest(artifacts);
        var submission = new JsonObject { ["status"] = "committed", ["by"] = "lead", ["artifactSetDigest"] = artifactDigest };
        var usage = JsonNode.Parse("""{"modelRequests":1,"toolCalls":1,"inputTokens":100,"outputTokens":10,"elapsedMs":1000}""")!;
        var receipt = new JsonObject
        {
            ["protocolVersion"] = "0.7", ["kind"] = "CheckReceipt", ["checkId"] = "workflow-review",
            ["taskId"] = plan["taskId"]!.DeepClone(), ["artifactSetDigest"] = artifactDigest, ["status"] = "pass",
            ["checkerId"] = "urn:adeap:checker:json-equals", ["checkerVersion"] = "1", ["independent"] = false, ["evidence"] = new JsonArray(),
        };
        await WriteAsync(task, "review.json", receipt);
        var run = JsonNode.Parse("""
            {
              "protocolVersion":"0.7", "kind":"RunRecord", "producerId":"urn:example:test:host", "recordVersion":"1",
              "mode":"demonstration", "usageComplete":true, "admitted":true, "terminalObserved":true, "notStarted":false,
              "noDelivery":false, "effectsSettled":true, "noHoldoutAccess":true,
              "acceptedAt":"2026-11-23T00:00:10Z", "startedAt":"2026-11-23T00:00:10Z", "deadlineAt":"2026-11-23T00:00:15Z",
              "completedAt":"2026-11-23T00:00:11Z", "isolation":{"workspaceId":"test","scoreInputsHidden":true},
              "workflowReview":{"reworkRounds":0,"events":[]}
            }
            """)!;
        run["taskId"] = plan["taskId"]!.DeepClone();
        run["planDigest"] = Digest(plan);
        run["snapshotDigest"] = Digest(snapshot);
        run["actualConfigurationDigest"] = Digest(snapshot["effectiveConfiguration"]!);
        run["inputDigest"] = Digest(plan["input"]!);
        run["initialStateDigest"] = plan["initialState"]!["digest"]!.DeepClone();
        run["isolation"]!["initialStateDigest"] = run["initialStateDigest"]!.DeepClone();
        run["outputDigest"] = Digest(output);
        run["artifactSetDigest"] = artifactDigest;
        run["budget"] = plan["budget"]!.DeepClone();
        run["model"] = agent["effectiveConfiguration"]!["settings"]!["model"]!.DeepClone();
        run["usage"] = usage.DeepClone();
        run["submission"] = submission.DeepClone();
        run["participants"] = new JsonArray(new JsonObject
        {
            ["memberId"] = member["memberId"]!.DeepClone(), ["instanceId"] = member["instanceId"]!.DeepClone(),
            ["snapshotDigest"] = Digest(agent), ["configurationDigest"] = Digest(agent["effectiveConfiguration"]!),
            ["model"] = run["model"]!.DeepClone(),
        });
        var reviewer = new JsonObject { ["memberId"] = member["memberId"]!.DeepClone(), ["instanceId"] = member["instanceId"]!.DeepClone() };
        var workflowEvent = new JsonObject { ["kind"] = "review", ["artifacts"] = artifacts.DeepClone(), ["receipt"] = Ref("review.json", receipt), ["reviewer"] = reviewer };
        run["workflowReview"]!["events"]!.AsArray().Add(workflowEvent);
        await WriteAsync(task, "run.json", run);
        var result = new JsonObject
        {
            ["protocolVersion"] = "0.7", ["kind"] = "TaskResult", ["taskId"] = plan["taskId"]!.DeepClone(),
            ["plan"] = Ref("plan.v2.json", plan), ["snapshot"] = plan["targetSnapshot"]!.DeepClone(),
            ["actualConfigurationDigest"] = run["actualConfigurationDigest"]!.DeepClone(), ["status"] = "completed", ["output"] = output,
            ["artifacts"] = artifacts, ["checks"] = new JsonArray(), ["submission"] = submission, ["usage"] = usage,
            ["usageComplete"] = true, ["evidence"] = new JsonArray(), ["run"] = Ref("run.json", run),
        };
        await WriteAsync(task, "result.json", result);

        AdeapWorkflowPlanData loaded = await ReadBugAsync();
        Assert.NotNull(loaded.Run);
        Assert.Equal("pass", Assert.Single(loaded.Run.Events).Receipt.GetValueOrDefault().GetProperty("status").GetString());

        // A rehashed receipt for a different artifact set still cannot describe the observed work.
        receipt["artifactSetDigest"] = Digest(new JsonArray());
        await WriteAsync(task, "review.json", receipt);
        workflowEvent["receipt"] = Ref("review.json", receipt);
        await WriteAsync(task, "run.json", run);
        result["run"] = Ref("run.json", run);
        await WriteAsync(task, "result.json", result);
        loaded = await ReadBugAsync();
        Assert.NotNull(loaded.Run);
        Assert.Null(Assert.Single(loaded.Run.Events).Receipt);

        // A reference to the same task id and plan filename cannot survive edited plan content.
        plan["input"]!["requirement"] = "Changed requirement";
        await WriteAsync(task, "plan.v2.json", plan);
        loaded = await ReadBugAsync();
        Assert.Null(loaded.Run);
        Assert.True(loaded.RunUnavailable);

        // An adjacent result for a different version is not evidence of a bad current run.
        result["taskId"] = "candidate-v1-cooldown-bug";
        result["plan"]!["uri"] = "plan.v1.json";
        await WriteAsync(task, "result.json", result);
        loaded = await ReadBugAsync();
        Assert.Null(loaded.Run);
        Assert.False(loaded.RunUnavailable);
    }

    private async Task<AdeapWorkflowPlanData> ReadBugAsync()
    {
        string manifest = Path.Combine(_root, "agents", "unity-team", "agent.manifest.json");
        AdeapAgentPackage package = await new AdeapAgentPackageLoader().OpenAsync(manifest);
        AdeapPackageSnapshot snapshot = Assert.Single(package.Snapshots, item => item.SnapshotId == "v2");
        var plans = await new AdeapWorkflowReader(_root, default).ReadAsync(package, snapshot);
        return Assert.Single(plans, item => item.Path.EndsWith("candidate-cooldown-bug/plan.v2.json".Replace('/', Path.DirectorySeparatorChar), StringComparison.Ordinal));
    }

    private string CopyExamples()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages");
        foreach (string file in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories))
        {
            string target = Path.Combine(_root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return Path.Combine(_root, "tasks", "candidate-cooldown-bug");
    }

    private static string Digest(JsonNode node) => AdeapJsonDigest.Compute(node.ToJsonString());
    private static JsonObject Ref(string path, JsonNode node) => new() { ["uri"] = path, ["digest"] = Digest(node) };
    private static Task WriteAsync(string folder, string name, JsonNode node) => File.WriteAllTextAsync(Path.Combine(folder, name), node.ToJsonString());
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
