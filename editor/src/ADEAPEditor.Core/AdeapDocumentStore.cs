using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdeapEditor.Core;

internal sealed record AdeapDocumentSnapshot(string FilePath, string Source, string DiskDigest, bool CanEdit);
internal enum AdeapSaveStatus { Saved, Conflict, ReadOnly }
internal sealed record AdeapSaveResult(AdeapSaveStatus Status, AdeapDocumentSnapshot Snapshot);

/// <summary>Edits only the source entry and never follows manifest references outside its Agent directory.</summary>
internal sealed class AdeapDocumentStore
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<FileStream, ReadOnlyMemory<byte>, Task> _writeReplacement;
    private readonly Action? _beforeRecoveryPreparation;

    internal AdeapDocumentStore(Func<FileStream, ReadOnlyMemory<byte>, Task>? writeReplacement = null,
        Action? beforeRecoveryPreparation = null)
    {
        _writeReplacement = writeReplacement ?? ((stream, bytes) => stream.WriteAsync(bytes, CancellationToken.None).AsTask());
        _beforeRecoveryPreparation = beforeRecoveryPreparation;
    }

    // Path checks, schema compilation, source mapping and durable flushes all stay off the UI thread.
    public Task<AdeapDocumentSnapshot> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenCoreAsync(path, cancellationToken), cancellationToken);

    public Task<AdeapDocumentSnapshot> OpenDefinitionAsync(string manifestPath, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenDefinitionCoreAsync(manifestPath, cancellationToken), cancellationToken);

    public Task<AdeapSaveResult> SaveAsync(AdeapDocumentSnapshot original, string source,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SaveCoreAsync(original, source, cancellationToken), cancellationToken);

    private static async Task<AdeapDocumentSnapshot> OpenCoreAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            string fullPath = ValidatePath(path);
            byte[] bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            return Snapshot(fullPath, bytes, cancellationToken);
        }
        catch (AdeapDocumentException) { throw; }
        catch (DecoderFallbackException error) { throw Error("document.invalid_utf8", path, error); }
        catch (Exception error) when (IsFileError(error)) { throw Error("document.read_failed", path, error); }
    }

    private static async Task<AdeapDocumentSnapshot> OpenDefinitionCoreAsync(string manifestPath, CancellationToken cancellationToken)
    {
        AdeapDocumentSnapshot manifest = await OpenCoreAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Path.GetFileName(manifest.FilePath), "agent.manifest.json", StringComparison.OrdinalIgnoreCase))
            throw Error("document.invalid_manifest_name", manifest.FilePath);
        var validator = new AdeapDocumentValidator();
        AdeapValidationResult validation = validator.Validate(manifest.Source, cancellationToken);
        if (!validation.IsValid || validation.Kind != "AgentManifest") throw Error("document.invalid_manifest", manifest.FilePath);
        using JsonDocument document = JsonDocument.Parse(manifest.Source);
        string uri = document.RootElement.GetProperty("definition").GetProperty("uri").GetString()!;
        if (!IsLocalRelative(uri)) throw ReferenceError("document.nonlocal_definition_reference", manifest.FilePath, uri);
        string decoded = Uri.UnescapeDataString(uri);
        if (!IsLocalRelative(decoded)) throw ReferenceError("document.nonlocal_definition_reference", manifest.FilePath, uri);
        string directory = Path.GetDirectoryName(manifest.FilePath)!;
        string definition;
        try { definition = Path.GetFullPath(Path.Combine(directory, decoded)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        { throw ReferenceError("document.nonlocal_definition_reference", manifest.FilePath, uri, error); }
        if (!string.Equals(definition, Path.Combine(directory, "agent.definition.json"), StringComparison.OrdinalIgnoreCase))
            throw ReferenceError("document.definition_outside_directory", manifest.FilePath, uri);
        AdeapDocumentSnapshot result = await OpenCoreAsync(definition, cancellationToken).ConfigureAwait(false);
        if (!result.CanEdit) throw Error("document.definition_read_only", definition);
        string? definitionKind = validator.Validate(result.Source, cancellationToken).Kind;
        if (definitionKind is not ("AgentDefinition" or "AgentGroupDefinition"))
            throw ReferenceError("document.definition_target_mismatch", manifest.FilePath, uri);
        using JsonDocument draft = JsonDocument.Parse(result.Source);
        if (AdeapAgentPackageLoader.ReadIdentity(draft.RootElement, definitionKind) is not { } actual ||
            actual != AdeapAgentPackageLoader.ReadIdentity(document.RootElement, "AgentManifest"))
            throw ReferenceError("document.definition_target_mismatch", manifest.FilePath, uri);
        return result;
    }

    private async Task<AdeapSaveResult> SaveCoreAsync(AdeapDocumentSnapshot original, string source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(source);
        if (!original.CanEdit || !string.Equals(Path.GetFileName(original.FilePath), "agent.definition.json", StringComparison.OrdinalIgnoreCase))
            return new(AdeapSaveStatus.ReadOnly, original);
        string path = original.FilePath;
        try
        {
            path = ValidatePath(path);
            byte[] replacement = Utf8.GetBytes(source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
            // The original handle remains locked through hash comparison, commit and recovery.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
                4096, FileOptions.Asynchronous);
            byte[] previous = await ReadCurrentAsync(stream, cancellationToken).ConfigureAwait(false);
            if (Digest(previous) != original.DiskDigest)
                return new(AdeapSaveStatus.Conflict, Snapshot(path, previous, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            string recoveryPath = await PrepareRecoveryAsync(path, previous, cancellationToken).ConfigureAwait(false);
            try { cancellationToken.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) { TryDelete(recoveryPath); throw; }

            try
            {
                // Once commit starts, finish or recover it; a UI cancellation must not leave half a JSON file.
                stream.Position = 0;
                await _writeReplacement(stream, replacement).ConfigureAwait(false);
                stream.SetLength(replacement.Length);
                await FlushDurableAsync(stream).ConfigureAwait(false);
            }
            catch (Exception error) when (IsWriteError(error))
            {
                try
                {
                    stream.Position = 0;
                    await stream.WriteAsync(previous, CancellationToken.None).ConfigureAwait(false);
                    stream.SetLength(previous.Length);
                    await FlushDurableAsync(stream).ConfigureAwait(false);
                    byte[] restored = await ReadCurrentAsync(stream, CancellationToken.None).ConfigureAwait(false);
                    if (Digest(restored) != original.DiskDigest) throw new IOException("document.restore_digest_mismatch");
                }
                catch (Exception restoreError) when (IsWriteError(restoreError))
                {
                    throw RecoveryError("document.recovery_required", path, recoveryPath, new AggregateException(error, restoreError));
                }
                // Keep the complete backup on an unsuccessful save, even after verified restoration.
                throw RecoveryError("document.save_failed_restored", path, recoveryPath, error);
            }
            TryDelete(recoveryPath);
            return new(AdeapSaveStatus.Saved, new(path, Utf8.GetString(replacement), Digest(replacement), CanEdit: true));
        }
        catch (AdeapDocumentException) { throw; }
        catch (EncoderFallbackException error) { throw Error("document.invalid_unicode", path, error); }
        catch (DecoderFallbackException error) { throw Error("document.invalid_utf8", path, error); }
        catch (Exception error) when (IsFileError(error)) { throw Error("document.save_failed", path, error); }
    }

    private async Task<string> PrepareRecoveryAsync(string path, byte[] previous, CancellationToken cancellationToken)
    {
        string recovery = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".adeap-recovery");
        string pending = recovery + ".pending";
        try
        {
            _beforeRecoveryPreparation?.Invoke();
            await using (var backup = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                             4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await backup.WriteAsync(previous, cancellationToken).ConfigureAwait(false);
                await backup.FlushAsync(cancellationToken).ConfigureAwait(false);
                backup.Flush(flushToDisk: true);
            }
            File.Move(pending, recovery);
            return recovery;
        }
        catch (OperationCanceledException) { TryDelete(pending); throw; }
        catch (Exception error) when (IsFileError(error))
        {
            TryDelete(pending);
            throw Error("document.backup_failed", path, error);
        }
    }

    private static async Task<byte[]> ReadCurrentAsync(FileStream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task FlushDurableAsync(FileStream stream)
    {
        await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static AdeapDocumentSnapshot Snapshot(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> content = bytes;
        if (content.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) content = content[3..];
        string source = Utf8.GetString(content);
        return new(path, source, Digest(bytes), IsEditable(path, source, cancellationToken));
    }

    private static bool IsEditable(string path, string source, CancellationToken cancellationToken)
    {
        if (!string.Equals(Path.GetFileName(path), "agent.definition.json", StringComparison.OrdinalIgnoreCase)) return false;
        AdeapValidationResult validation = new AdeapDocumentValidator().Validate(source, cancellationToken);
        return !validation.IsValid || validation.IsDefinition;
    }

    private static string ValidatePath(string path)
    {
        string fullPath;
        try { ArgumentException.ThrowIfNullOrWhiteSpace(path); fullPath = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        { throw Error("document.invalid_path", path ?? "", error); }
        for (string? current = fullPath; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw Error("document.link_path", current);
        return fullPath;
    }

    private static bool IsLocalRelative(string uri) =>
        uri.Length > 0 && !uri.StartsWith("/", StringComparison.Ordinal) && uri.IndexOfAny(new[] { ':', '\\', '?', '#', '\0' }) < 0;

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
    private static bool IsWriteError(Exception error) => IsFileError(error) || error is ObjectDisposedException;

    private static AdeapDocumentException Error(string code, string path, Exception? inner = null) =>
        new(code, new Dictionary<string, string> { ["path"] = path }, inner);

    private static AdeapDocumentException ReferenceError(string code, string path, string uri, Exception? inner = null) =>
        new(code, new Dictionary<string, string> { ["path"] = path, ["uri"] = uri }, inner);

    private static AdeapDocumentException RecoveryError(string code, string path, string recoveryPath, Exception inner) =>
        new(code, new Dictionary<string, string> { ["path"] = path, ["recoveryPath"] = recoveryPath }, inner);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (IsFileError(error)) { /* Retain the user's recovery data when cleanup is unavailable. */ }
    }

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
}
