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

    private static bool CheckTriage(JsonElement report)
    {
        bool Verify(string arm, int expected)
        {
            var result = report.GetProperty("results").GetProperty(arm);
            return result.GetProperty("agreed").GetBoolean() &&
                result.GetProperty("cases").EnumerateObject().Count(c => c.Value.GetString() == "pass") == expected;
        }
        return Verify("baseline", 8) && Verify("candidate", 10);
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
            var serviceRoot = new DevelopmentService(scratch.Path);
            var project = await serviceRoot.InvokeAsync("create", JsonSerializer.Serialize(new { kind = "decision", name = "Triage" }));
            string entry = project.GetProperty("entry").GetString()!;
            string draft = Path.Combine(Path.GetDirectoryName(entry)!, "agent.definition.json");
            string source = await File.ReadAllTextAsync(draft);
            await File.WriteAllTextAsync(draft, source.Replace("按钮,页面,表单", "按钮,页面,表单,布局")
                .Replace("接口,数据库,缓存", "接口,数据库,缓存,鉴权"));
            foreach (string example in OfflineDemo.LiveProjects.Append("Decision"))
            {
                string manifest = example == "Decision" ? entry : OfflineDemo.CreateWorkspace(example, scratch.Path);
                var service = new DevelopmentService(manifest);
                var index = await service.InvokeAsync("list");
                string current = index.GetProperty("current").GetString()!;
                var item = example == "Decision"
                    ? await service.InvokeAsync("prepare-named", JsonSerializer.Serialize(new { baseline = current, name = "First", note = "Two keywords" }))
                    : await service.InvokeAsync("prepare", current);
                string id = item.GetProperty("id").GetString()!;
                await service.InvokeAsync("inspect", id);
                async Task Change(string action, string target)
                {
                    string revision = index.GetProperty("revision").GetString()!;
                    await service.InvokeAsync(action, JsonSerializer.Serialize(new { revision, target }));
                    index = await service.InvokeAsync("list");
                }
                string? batch = null;
                if (example == "Decision")
                {
                    var cases = await service.InvokeAsync("cases");
                    if (cases.GetProperty("choiceIds").GetArrayLength() != 3) return 11;
                    await service.InvokeAsync("save-cases", cases.GetRawText());
                    var report = await service.InvokeAsync("run", id);
                    batch = report.GetProperty("id").GetString();
                    if (!CheckTriage(report) || report.GetProperty("presentation").GetProperty("snapshotName").GetString() != "First") return 9;
                }
                await Change("publish", id);
                string published = index.GetProperty("candidates")[0].GetProperty("candidate").GetString()!;
                await Change("switch", published);
                if (index.GetProperty("current").GetString() != published) return 6;
                await Change("rollback", current);
                if (index.GetProperty("current").GetString() != current) return 7;
                if (batch != null && !CheckTriage(await service.InvokeAsync("rescore", batch))) return 10;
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
