using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace AdeapEditor.Desktop;

internal sealed partial class DevelopmentService
{
    // Pins are inside the editor, never in the user's editable project or a mutable sidecar.
    internal static void VerifyEngine(string root)
    {
        using var stream = typeof(DevelopmentService).Assembly.GetManifestResourceStream("ADEAP.EngineHashes")
            ?? throw new InvalidOperationException("engine_integrity");
        var pins = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        VerifyFiles(root, pins);
    }

    internal static void VerifyFiles(string root, Dictionary<string,string> pins)
    {
        const string code = "engine_integrity";
        var remaining = new HashSet<string>(pins.Keys, StringComparer.Ordinal);
        var dirs = new Stack<string>();
        dirs.Push(root);
        while (dirs.TryPop(out string? path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(code);
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException(code);
                if (entry is DirectoryInfo) { dirs.Push(entry.FullName); continue; }
                var key = Path.GetRelativePath(root, entry.FullName).Replace('\\','/');
                if (!remaining.Remove(key)) throw new InvalidOperationException(code);
                using var file = File.OpenRead(entry.FullName);
                if (Convert.ToHexStringLower(SHA256.HashData(file)) != pins[key]) throw new InvalidOperationException(code);
            }
        }
        if (remaining.Count > 0) throw new InvalidOperationException(code);
    }

    internal static async Task<bool> CompareDemoAsync(int index)
    {
        var item = OfflineDemo.Index.Value[index];
        var service = new DevelopmentService(Path.Combine(OfflineDemo.Root, item.id));
        var result = await service.InvokeAsync("compare-demo", JsonSerializer.Serialize(new { item.@lock, item.seal }));
        return result.GetProperty("verdict").GetString() == item.expected;
    }

    // Run only on explicit request. The packager supplies a temporary local profile.
    internal static async Task<int> CheckDistributionAsync()
    {
        try
        {
            for (int i = 0; i < OfflineDemo.Index.Value.Length; i++)
                if (!await CompareDemoAsync(i)) return 5;
            using var scratch = new OfflineDemo.DemoScratch();
            if (OfflineDemo.Portable)
                Environment.SetEnvironmentVariable("LOCALAPPDATA", scratch.Path);
            foreach (string example in OfflineDemo.LiveProjects)
            {
                string manifest = OfflineDemo.CreateWorkspace(example, scratch.Path);
                var service = new DevelopmentService(manifest);
                var index = await service.InvokeAsync("list");
                string current = index.GetProperty("current").GetString()!;
                var item = await service.InvokeAsync("prepare", current);
                string id = item.GetProperty("id").GetString()!;
                await service.InvokeAsync("inspect", id);
                async Task Change(string action, string target)
                {
                    string revision = index.GetProperty("revision").GetString()!;
                    await service.InvokeAsync(action, JsonSerializer.Serialize(new { revision, target }));
                    index = await service.InvokeAsync("list");
                }
                await Change("publish", id);
                string published = index.GetProperty("candidates")[0].GetProperty("candidate").GetString()!;
                await Change("switch", published);
                if (index.GetProperty("current").GetString() != published) return 6;
                await Change("rollback", current);
                if (index.GetProperty("current").GetString() != current) return 7;
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Engine self-test: {error.GetType().Name}: {error.Message}");
            return 8;
        }
    }
}
