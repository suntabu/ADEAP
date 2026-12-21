using System.Text.Json;

namespace Adeap.TaskReplay;

internal static class ReplayCommand
{
    public static int Run(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("TaskReplay <run directory> <lock digest> <seal digest>");
            return 64;
        }
        try
        {
            var results = Replay.Verify(args[0], args[1], args[2]);
            Console.WriteLine(JsonSerializer.Serialize(new { @lock = args[1], seal = args[2], cases = results }));
            return results.All(r => r.verdict == "pass") ? 0 : 1;
        }
        catch (Exception error) when (Replay.Invalid(error))
        {
            Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}");
            Console.WriteLine("""{"verdict":"insufficient_evidence"}""");
            return 2;
        }
    }
}
