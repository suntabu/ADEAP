using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AdeapEditor.Desktop;

// The executable and profile come from the trusted checkout, never the selected package.
internal interface IDevelopmentService
{
    Task<JsonElement> InvokeAsync(string action, string? value = null,
        IReadOnlyDictionary<string, string>? resources = null);
}

internal sealed partial class DevelopmentService(string manifest) : IDevelopmentService
{
    private static readonly HashSet<string> RegisteredGroups = ReadGroups();

    private static HashSet<string> ReadGroups()
    {
        using var stream = typeof(DevelopmentService).Assembly.GetManifestResourceStream("AdeapEditor.DevelopmentProfiles")!;
        using var profiles = JsonDocument.Parse(stream);
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles.RootElement.EnumerateObject()) groups.Add(profile.Name);
        return groups;
    }

    internal static bool Supports(JsonElement manifest) =>
        manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty("target", out var target) &&
        target.ValueKind == JsonValueKind.Object && target.TryGetProperty("kind", out var kind) &&
        kind.ValueKind == JsonValueKind.String && kind.GetString() is "group" or "agent" &&
        target.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
        (kind.GetString() == "group"
            ? RegisteredGroups.Contains(id.GetString()!) || IsProject(id.GetString()!, "group")
            : IsProject(id.GetString()!, "decision"));

    private static bool IsProject(string id, string type) =>
        System.Text.RegularExpressions.Regex.IsMatch(id, "^urn:adeap:local:" + type + ":[0-9a-f]{32}$");

    internal static string Checkout()
    {
        if (OfflineDemo.Portable) return Path.Combine(AppContext.BaseDirectory, "Engine");
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "ADEAP.slnx")) &&
                File.Exists(Path.Combine(folder.FullName, "runtime", "python", "development.py")))
                return folder.FullName;
        throw new FileNotFoundException("ADEAP.slnx");
    }

    public Task<JsonElement> InvokeAsync(string action, string? value = null,
        IReadOnlyDictionary<string, string>? resources = null) => Task.Run(async () =>
    {
        string checkout = Checkout();
        var runtime = Path.Combine(checkout, "runtime", "python");
        var python = Path.Combine(checkout, ".venv", OperatingSystem.IsWindows() ? "Scripts" : "bin",
            OperatingSystem.IsWindows() ? "python.exe" : "python");
        if (OfflineDemo.Portable)
        {
            try { VerifyEngine(checkout); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("engine_integrity", error);
            }
            python = Path.Combine(checkout, "python", "python.exe");
        }
        else if (!File.Exists(python)) python = "python";
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = runtime,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = action == "save-cases",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
#if !DEBUG
        start.Environment["ADEAP_BUILD_CONFIGURATION"] = "Release";
#endif
        foreach (string key in new[] { "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "HOME",
                     "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "USERNAME", "LOCALAPPDATA", "APPDATA", "PROGRAMDATA",
                     "SYSTEMDRIVE", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "PUBLIC", "ALLUSERSPROFILE",
                     "PSMODULEPATH", "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
                     "ADEAP_UNITY_EDITOR" })
            if (Environment.GetEnvironmentVariable(key) is { } env) start.Environment[key] = env;
        if (OfflineDemo.Portable) start.Environment["ADEAP_PORTABLE"] = "1";
        if ((action is "run" or "run-snapshot") && resources != null)
            foreach (var name in new[] { "ADEAP_DECISION_MODE", "ADEAP_UNITY_EDITOR", "ADEAP_MODEL_ENDPOINT", "ADEAP_MODEL_ALIAS", "ADEAP_MODEL_VERSION", "ADEAP_TASK_BRIEF" })
                if (resources.TryGetValue(name, out string? path) && !string.IsNullOrWhiteSpace(path))
                    start.Environment[name] = path;
        // Isolated Python omits the caller's directory and PYTHONPATH. Add only our own modules.
        foreach (var part in new[] { "-I", "-B", "-X", "utf8", "-c",
                     "import sys,runpy;sys.path.insert(0,sys.argv.pop(1));runpy.run_module('development',run_name='__main__')",
                     runtime, action, manifest })
            start.ArgumentList.Add(part);
        if (!start.RedirectStandardInput && !string.IsNullOrEmpty(value)) start.ArgumentList.Add(value);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("python");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        if (start.RedirectStandardInput)
        {
            await child.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(value!)).ConfigureAwait(false);
            child.StandardInput.Close();
        }
        await child.WaitForExitAsync().ConfigureAwait(false);
        string details = await errors;
        if (child.ExitCode != 0 && string.IsNullOrWhiteSpace(await output))
            throw new InvalidOperationException(details.Length > 500 ? details[^500..] : details);
        using var document = JsonDocument.Parse(await output);
        var result = document.RootElement;
        if (child.ExitCode != 0)
            throw new InvalidOperationException(result.GetProperty("detail").GetString());
        return result.Clone();
    });
}
