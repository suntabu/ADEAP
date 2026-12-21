using System.Text;
using System.Text.Json;

namespace Adeap.LiveWindow;

internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length is < 2 or > 3 || !IsSha256(args[1]))
        {
            Console.Error.WriteLine("Usage: Adeap.LiveWindow <window-directory> <locked-plan-raw-sha256> [evidence-filename]");
            return 2;
        }

        var verifier = new LiveVerifier(new EvidenceFolder(args[0]));
        var result = verifier.Verify(args[1], args.Length == 3 ? args[2] : "evidence.json");
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));
        return 0;
    }

    private static bool IsSha256(string value) => value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.Length == 71 && value[7..].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed record VerificationResult(string Outcome, string Reason, IReadOnlyList<CheckResult> Checks,
    WindowUsage? Usage = null, IReadOnlyDictionary<string, string>? UnityA = null,
    IReadOnlyDictionary<string, string>? UnityB = null);

internal sealed record CheckResult(string Check, string Outcome, string Reason, string? Detail = null);

internal sealed record WindowUsage(long ModelRequests, long ToolCalls, long InputTokens, long OutputTokens, long ElapsedMs);
