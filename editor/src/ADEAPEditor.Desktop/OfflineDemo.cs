using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adeap.TaskReplay;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

internal sealed record DemoRecord(string id, string version, string @lock, string seal, string expected);
internal sealed record DemoOutcome(string Verdict, string Detail, string Json, bool Matches);
internal sealed record DemoEnvironment(bool Portable, bool Evidence, bool Writable, bool Source, bool Python,
    bool Packages, bool Sdk, bool Unity, bool PowerShell);

internal static class OfflineDemo
{
#if ADEAP_PORTABLE
    internal static bool Portable => true;
#else
    internal static bool Portable => false;
#endif
    internal static readonly Lazy<DemoRecord[]> Index = new(() =>
    {
        using var input = typeof(OfflineDemo).Assembly.GetManifestResourceStream("ADEAP.DemoCatalog")!;
        using var json = JsonDocument.Parse(input);
        return json.RootElement.GetProperty("records").Deserialize<DemoRecord[]>()!;
    });

    internal static string Root => Path.Combine(AppContext.BaseDirectory, "Examples", "evidence");
    private static string Workspace => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ADEAPEditor", "Examples");

    // Only unpack embedded JSON into a new workspace. Never replace a user's edited drafts.
    internal static string CreateProject(bool unity, string? workspace = null)
    {
        return CreateWorkspace(unity ? "Unity" : "Orders", workspace);
    }

    internal static readonly string[] LiveProjects = ["Fulfillment", "Unity", "FullStack", "GameStudio"];

    internal static string CreateWorkspace(string example, string? workspace = null)
    {
        if (example != "Orders" && !LiveProjects.Contains(example)) throw new ArgumentException(nameof(example));
        string prefix = example + "/";
        string root = Path.Combine(workspace ?? Workspace, prefix.TrimEnd('/') + "-" + Guid.NewGuid().ToString("N")[..12]);
        var assembly = typeof(OfflineDemo).Assembly;
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            string file = Path.GetFullPath(Path.Combine(root, name[prefix.Length..].Replace('\\','/')));
            if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid example path.");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var input = assembly.GetManifestResourceStream(name)!;
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
        }
        string path = Path.Combine(example == "Unity" ? Path.Combine(root, "agents", "unity-team") : root, "agent.manifest.json");
        if (!File.Exists(path)) throw new FileNotFoundException("Missing example manifest.");
        return path;
    }

    internal static DemoOutcome Run(int index, bool tamper = false, string? root = null)
    {
        var record = Index.Value[index];
        string folder = Path.Combine(root ?? Root, record.id);
        const string delivery = "work/case-0/step-1/delivery.json";
        var preview = "";
        try
        {
            var evidence = new Evidence(folder, record.@lock, record.seal);
            var artifacts = evidence.Read(delivery)["artifacts"]!;
            if (tamper)
            {
                artifacts["notice.json"]!["orderId"] = "R999";
                preview = artifacts.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                using var scratch = new DemoScratch();
                // Verified inventory keys refer to regular files under this sample, never user-supplied paths.
                foreach (string key in evidence.Keys)
                {
                    string path = Path.Combine(scratch.Path, key);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, evidence.Raw(key));
                }
                foreach (string file in new[] { "lock.json", "seal.json" })
                    File.Copy(Path.Combine(folder, file), Path.Combine(scratch.Path, file));
                var changed = evidence.Read(delivery);
                changed["artifacts"] = artifacts.DeepClone();
                File.WriteAllText(Path.Combine(scratch.Path, delivery), changed.ToJsonString());
                Replay.Verify(scratch.Path, record.@lock, record.seal);
                return new("unexpected", "Unexpected", preview, false);
            }
            preview = artifacts.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var result = Replay.Verify(evidence).Single();
            bool matches = result.verdict == record.expected && result.id == "R102";
            return new(result.verdict, matches ? (result.verdict == "pass" ? "Correct" : "Wrong") : "Unexpected",
                preview, matches);
        }
        catch (Exception error) when (Replay.Invalid(error))
        {
            Trace.TraceInformation($"Offline check {record.id}: {error.GetType().Name}: {error.Message}");
            string detail = error switch
            {
                ObservationConflictException => "Conflict",
                MissingEvidenceException => "Missing",
                AlteredEvidenceException => "Changed",
                _ => "Invalid"
            };
            bool expected = tamper ? detail == "Changed" : (record.id, detail) is ("missing", "Missing") or ("conflict", "Conflict");
            return new("insufficient_evidence", expected ? detail : "Invalid", preview, expected);
        }
    }

    internal sealed class DemoScratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("adeap-demo-").FullName;
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Demo scratch cleanup: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    // Startup-only diagnostic for distribution tests. This path does not start Avalonia or a provider.
    internal static int CheckDistribution()
    {
        try
        {
            using var scratch = new DemoScratch();
            var loader = new AdeapAgentPackageLoader();
            foreach (bool unity in new[] { false, true })
            {
                string path = CreateProject(unity, scratch.Path);
                var package = loader.OpenAsync(path).GetAwaiter().GetResult();
                if (package.Snapshots.Count < 2 || package.Snapshots.Any(s => !s.IsEffectiveVerified)) return 2;
            }
            return Inspect().Evidence && Run(0, true).Matches ? 0 : 3;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Distribution check: {error.GetType().Name}: {error.Message}");
            return 4;
        }
    }

    internal static DemoEnvironment Inspect()
    {
        // Detection never launches executables or contacts the provider.
        bool writable = false;
        try
        {
            Directory.CreateDirectory(Workspace);
            using var probe = new FileStream(Path.Combine(Workspace, Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            writable = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Example workspace: {error.GetType().Name}: {error.Message}");
        }
        string? checkout = null;
        if (Portable) checkout = DevelopmentService.Checkout();
        else
        {
            try { checkout = DevelopmentService.Checkout(); }
            catch (FileNotFoundException error) { Trace.TraceInformation($"No source checkout: {error.Message}"); }
        }
        string? venv = checkout == null ? null : Path.Combine(checkout, ".venv");
        bool python = venv != null && File.Exists(Path.Combine(venv, "Scripts", "python.exe"));
        string sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "sdk");
        bool sdkInstalled = false;
        try { sdkInstalled = Directory.Exists(sdk) && Directory.EnumerateDirectories(sdk, "10.*").Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"SDK detection: {error.Message}");
        }
        bool packages = python && new[] { "jsonschema", "rfc8785" }.All(name =>
            File.Exists(Path.Combine(venv!, "Lib", "site-packages", name, "__init__.py")));
        if (Portable)
        {
            python = File.Exists(Path.Combine(checkout!, "python", "python.exe"));
            try { DevelopmentService.VerifyEngine(checkout!); packages = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Trace.TraceWarning($"Engine integrity: {error.Message}");
                packages = false;
            }
        }
        bool evidence = Enumerable.Range(0, Index.Value.Length).All(index => Run(index).Matches);
        return new(Portable, evidence, writable, checkout != null, python, packages, sdkInstalled,
            File.Exists(Environment.GetEnvironmentVariable("ADEAP_UNITY_EDITOR")),
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(dir => Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, "pwsh.exe"))));
    }
}
