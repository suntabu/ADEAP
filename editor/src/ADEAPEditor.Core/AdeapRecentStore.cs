using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdeapEditor.Core;

internal sealed class AdeapRecentStore(string filePath)
{
    internal const int Limit = 20;
    private const int MaxPathLength = 4096;
    private const int MaxHistoryBytes = 512 * 1024;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal Task<IReadOnlyList<string>> LoadAsync(CancellationToken token) =>
        Task.Run(() => ReadAsync(token), token);

    internal Task<IReadOnlyList<string>> RecordAsync(string entryPath, IReadOnlyList<string> sessionEntries,
        CancellationToken token) => Task.Run(() => RecordCoreAsync(entryPath, sessionEntries, token), token);

    private async Task<IReadOnlyList<string>> RecordCoreAsync(string entryPath, IReadOnlyList<string> sessionEntries,
        CancellationToken token)
    {
        string? normalized = Normalize(entryPath, requireAbsolute: false);
        if (normalized is null) return sessionEntries;

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = await ReadAsync(token).ConfigureAwait(false);
            string[] items = new[] { normalized }.Concat(sessionEntries).Concat(previous)
                .Distinct(PathComparer).Take(Limit).ToArray();
            await TryWriteAsync(items, token).ConfigureAwait(false);
            return items;
        }
        finally { _gate.Release(); }
    }

    private async Task<IReadOnlyList<string>> ReadAsync(CancellationToken token)
    {
        try
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous);
            long length = file.Length;
            if (length > MaxHistoryBytes) return [];

            byte[] bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes.AsMemory(), token).ConfigureAwait(false);
            using JsonDocument data = JsonDocument.Parse(bytes);
            if (data.RootElement.ValueKind != JsonValueKind.Array) return [];
            return data.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => ReadStoredPath(item))
                .OfType<string>()
                .Distinct(PathComparer)
                .Take(Limit)
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private async Task TryWriteAsync(string[] entries, CancellationToken token)
    {
        string? pending = null;
        try
        {
            string fullPath = Path.GetFullPath(filePath);
            string directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            pending = Path.Combine(directory, $".recent-{Guid.NewGuid():N}.tmp");
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 4096, FileOptions.Asynchronous))
            {
                using var writer = new Utf8JsonWriter(file);
                writer.WriteStartArray();
                foreach (string entry in entries) writer.WriteStringValue(entry);
                writer.WriteEndArray();
                await writer.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, fullPath, overwrite: true);
            pending = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unavailable history file does not interrupt a successful document open.
        }
        finally
        {
            if (pending is not null)
            {
                try { File.Delete(pending); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string? ReadStoredPath(JsonElement value)
    {
        try { return Normalize(value.GetString(), requireAbsolute: true); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? Normalize(string? path, bool requireAbsolute)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathLength || path.Any(char.IsControl)) return null;
        try
        {
            if (requireAbsolute && !Path.IsPathFullyQualified(path)) return null;
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (fullPath.Length > MaxPathLength || fullPath.StartsWith("\\\\", StringComparison.Ordinal) ||
                fullPath.StartsWith("//", StringComparison.Ordinal)) return null;
            return fullPath;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
