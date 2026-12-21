using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdeapEditor.Core;

/// <summary>Reads only files named by the manifest and the ADEAP configuration references it declares.</summary>
internal sealed class AdeapAgentPackageLoader
{
    internal const string CoordinatorRole = "coordinator";
    private const string OwnerGroupBinding = "owner-group";
    private const string ManifestName = "agent.manifest.json";
    private const string DefinitionName = "agent.definition.json";
    private const int MaxDocumentBytes = 2 * 1024 * 1024;
    private const int MaxPackageBytes = 16 * 1024 * 1024;
    private const int MaxDocuments = 256;
    private const int MaxReferences = 1024;
    private const int MaxDepth = 32;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public Task<AdeapAgentPackage> OpenAsync(string entryPath, string? packageRoot = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenCoreAsync(entryPath, packageRoot, cancellationToken), cancellationToken);

    public Task<AdeapAgentPackage> OpenCoordinationAsync(string entryPath, string? packageRoot, CancellationToken cancellationToken) =>
        Task.Run(() => OpenCoordinationCoreAsync(entryPath, packageRoot, cancellationToken), cancellationToken);

    internal static (string? Path, AdeapReferenceStatus Status) ResolveLocalReference(string root, string containing, string uri) =>
        Reader.ResolveLocalReference(root, containing, uri);

    internal static bool HasReparsePoint(string path) =>
        PathSegments(path).Any(part => (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0);

    private static async Task<AdeapAgentPackage> OpenCoordinationCoreAsync(string entryPath, string? packageRoot, CancellationToken token)
    {
        string entry = LocalPath(entryPath);
        string directory = Path.GetDirectoryName(entry) ?? throw Error("document.invalid_path", entryPath);
        string? parent = Path.GetDirectoryName(directory);
        string? coordination = PathComparer.Equals(Path.GetFileName(directory), "coordination") ? directory :
            PathComparer.Equals(Path.GetFileName(parent), "coordination") ? parent : null;
        string root = packageRoot is null ? (coordination is null ? directory : FindRoot(coordination)) : LocalPath(packageRoot);
        if (!UnderRoot(root, entry)) throw Error("document.package_outside_root", entry);

        var reader = new Reader(root, editPath: null, token);
        var loaded = await reader.ReadAsync(entry, null).ConfigureAwait(false);
        var document = loaded.Document ?? throw Error(StatusError(loaded.Status), entry);
        if (document.Kind == "CoordinationRecord" && document.Validation.IsValid)
            await reader.VisitAsync(document, 0).ConfigureAwait(false);
        return new(root, null, null, reader.Documents.Values.ToArray(), reader.References.ToArray(), []);
    }

    private static async Task<AdeapAgentPackage> OpenCoreAsync(string entryPath, string? packageRoot, CancellationToken token)
    {
        string entry = LocalPath(entryPath);
        string name = Path.GetFileName(entry);
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) entry = Path.Combine(entry, ManifestName);
        string directory = Path.GetDirectoryName(entry) ?? throw Error("document.invalid_path", entryPath);
        bool openedManifest = string.Equals(Path.GetFileName(entry), ManifestName, StringComparison.OrdinalIgnoreCase);
        if (!openedManifest && !string.Equals(Path.GetFileName(entry), DefinitionName, StringComparison.OrdinalIgnoreCase))
            throw Error("document.invalid_manifest_name", entryPath);

        string root = packageRoot is null ? FindRoot(directory) : LocalPath(packageRoot);
        if (!UnderRoot(root, entry)) throw Error("document.package_outside_root", entry);
        string editPath = openedManifest ? Path.Combine(directory, DefinitionName) : entry;
        var reader = new Reader(root, editPath, token);
        string candidateManifest = openedManifest ? entry : Path.Combine(directory, ManifestName);
        var manifest = await reader.ReadAsync(candidateManifest, null).ConfigureAwait(false);
        string? manifestPath = manifest.Document is not null ? candidateManifest : null;
        if (openedManifest)
        {
            if (manifest.Document is null) throw Error(StatusError(manifest.Status), entry);
            if (manifest.Document.Kind != "AgentManifest" || !manifest.Document.Validation.IsValid)
                throw Error("document.invalid_manifest", entry);
        }
        else
        {
            var source = await reader.ReadAsync(entry, null).ConfigureAwait(false);
            if (source.Document is null) throw Error(StatusError(source.Status), entry);
        }

        if (manifest.Document is { Kind: "AgentManifest" } validManifest && validManifest.Validation.IsValid)
            await reader.VisitAsync(validManifest, 0, requireMatchingDraft: !openedManifest).ConfigureAwait(false);

        // An independently selected source remains editable even when its optional discovery entry is unavailable.
        if (!openedManifest && reader.Documents.TryGetValue(entry, out AdeapPackageDocument? definition))
            await reader.VisitAsync(definition, 0).ConfigureAwait(false);

        string? definitionPath = reader.Documents.GetValueOrDefault(editPath)?.Snapshot.FilePath;
        if (openedManifest && definitionPath is not null && !reader.IsManifestDraftEditable(entry, definitionPath))
        {
            AdeapPackageDocument unmatched = reader.Documents[editPath];
            reader.Documents[editPath] = unmatched with { Snapshot = unmatched.Snapshot with { CanEdit = false } };
            definitionPath = null;
        }
        if (definitionPath is not null) reader.EnableMemberSourceEditing(definitionPath);
        return new(root, manifestPath, definitionPath, reader.Documents.Values.ToArray(), reader.References.ToArray(), reader.Snapshots(manifestPath));
    }

    private static string FindRoot(string directory)
    {
        string? parent = Path.GetDirectoryName(directory);
        if (parent is null || PathComparer.Equals(parent, Path.GetPathRoot(parent))) return directory;
        if (PathComparer.Equals(Path.GetFileName(parent), "workflow") &&
            Path.GetDirectoryName(parent) is { } scope && PathComparer.Equals(Path.GetFileName(scope), "coordination") &&
            Path.GetDirectoryName(scope) is { } root && !PathComparer.Equals(root, Path.GetPathRoot(root)))
            return root;
        // The usual ADEAP tree has agents/ and evaluation/ alongside one another.
        if (string.Equals(Path.GetFileName(parent), "agents", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(parent) is { } collection && !PathComparer.Equals(collection, Path.GetPathRoot(collection)))
            return collection;
        return parent;
    }

    private static string LocalPath(string path)
    {
        try
        {
            string resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (resolved.StartsWith("\\\\", StringComparison.Ordinal) || resolved.StartsWith("//", StringComparison.Ordinal))
                throw Error("document.invalid_path", path);
            return resolved;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw Error("document.invalid_path", path, error);
        }
    }

    private static bool UnderRoot(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string StatusError(AdeapReferenceStatus status) => status switch
    {
        AdeapReferenceStatus.Link => "document.link_path",
        AdeapReferenceStatus.Limit => "document.package_limit",
        AdeapReferenceStatus.InvalidDocument => "document.invalid_utf8",
        _ => "document.read_failed",
    };

    private static AdeapDocumentException Error(string code, string path, Exception? inner = null) =>
        new(code, new Dictionary<string, string> { ["path"] = path }, inner);

    private sealed class Reader(string root, string? editPath, CancellationToken token)
    {
        private readonly AdeapDocumentValidator _validator = new();
        private readonly HashSet<string> _active = new(PathComparer);
        private readonly HashSet<string> _visited = new(PathComparer);
        private readonly Dictionary<string, AdeapReferenceStatus> _unreadable = new(PathComparer);
        private int _bytesRead;

        internal Dictionary<string, AdeapPackageDocument> Documents { get; } = new(PathComparer);
        internal List<AdeapPackageReference> References { get; } = [];

        internal bool IsManifestDraftEditable(string manifestPath, string definitionPath)
        {
            AdeapPackageDocument draft = Documents[definitionPath];
            // An invalid draft can be repaired once its identity is known. Its reference stays invalid.
            return draft.Snapshot.CanEdit && draft.Digest is not null && draft.Value is { } value &&
                draft.Kind is "AgentDefinition" or "AgentGroupDefinition" &&
                ReadIdentity(value, draft.Kind) is { } actual && References.Any(reference =>
                    reference.JsonPointer == "/definition" && PathComparer.Equals(reference.FromPath, manifestPath) &&
                    PathComparer.Equals(reference.TargetPath, definitionPath) &&
                    reference.Status is AdeapReferenceStatus.Verified or AdeapReferenceStatus.InvalidDocument &&
                    reference.ExpectedIdentity == actual);
        }

        internal void EnableMemberSourceEditing(string definitionPath)
        {
            if (Documents[definitionPath].Kind != "AgentGroupDefinition") return;
            foreach (var reference in References)
            {
                if (!PathComparer.Equals(reference.FromPath, definitionPath) ||
                    !reference.JsonPointer.StartsWith("/members/", StringComparison.Ordinal) ||
                    reference.TargetPath is not { } path ||
                    !PathComparer.Equals(Path.GetFileName(path), DefinitionName) ||
                    !Documents.TryGetValue(path, out var member) ||
                    member.Kind != "AgentDefinition" ||
                    member.Value is not { } value ||
                    reference.ExpectedIdentity is not { } expected ||
                    ReadIdentity(value, member.Kind) != expected) continue;

                Documents[path] = member with { Snapshot = member.Snapshot with { CanEdit = true } };
            }
        }

        internal async Task<(AdeapPackageDocument? Document, AdeapReferenceStatus Status)> ReadAsync(string path, string? artifactKind)
        {
            token.ThrowIfCancellationRequested();
            if (Documents.TryGetValue(path, out AdeapPackageDocument? cached)) return (cached, AdeapReferenceStatus.Verified);
            if (_unreadable.TryGetValue(path, out var failed)) return (null, failed);
            if (Documents.Count >= MaxDocuments) return (null, AdeapReferenceStatus.Limit);
            var (bytes, status) = await ReadLocalBytesAsync(path).ConfigureAwait(false);
            if (bytes is null) return (null, _unreadable[path] = status);
            try
            {
                int start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
                string source = Utf8.GetString(bytes, start, bytes.Length - start);
                var validation = artifactKind is null ? _validator.Validate(source, token) : _validator.ValidateArtifact(source, artifactKind, token);
                JsonElement? value = null;
                string? digest = null;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(source);
                    digest = AdeapJsonDigest.Compute(document.RootElement);
                    value = document.RootElement.Clone();
                }
                catch (JsonException) { /* Keep invalid draft text and its diagnostics available. */ }

                bool editable = PathComparer.Equals(path, editPath) && (!validation.IsValid || validation.IsDefinition);
                var snapshot = new AdeapDocumentSnapshot(path, source, AdeapJsonDigest.ComputeBytes(bytes), editable);
                var loaded = new AdeapPackageDocument(snapshot, Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'),
                    validation.Kind ?? artifactKind ?? "", validation, value, digest);
                Documents.Add(path, loaded);
                return (loaded, AdeapReferenceStatus.Verified);
            }
            catch (DecoderFallbackException) { return (null, _unreadable[path] = AdeapReferenceStatus.InvalidDocument); }
        }

        internal async Task VisitAsync(AdeapPackageDocument source, int depth, bool requireMatchingDraft = false)
        {
            if (!_visited.Add(source.Snapshot.FilePath) || source.Value is not { } value) return;
            _active.Add(source.Snapshot.FilePath);
            bool canFollowSnapshots = !requireMatchingDraft;
            foreach (DeclaredReference reference in DeclaredReferences(source.Kind, value))
            {
                token.ThrowIfCancellationRequested();
                if (!canFollowSnapshots && reference.Pointer != "/definition") break;
                var (target, status) = Resolve(source, reference);
                if (References.Count >= MaxReferences - 1)
                {
                    if (References.Count < MaxReferences) Record(source, reference, target, AdeapReferenceStatus.Limit, null);
                    break;
                }
                if (status == AdeapReferenceStatus.Verified && target is not null)
                {
                    if (_active.Contains(target)) status = AdeapReferenceStatus.Cycle;
                    else if (depth >= MaxDepth) status = AdeapReferenceStatus.Limit;
                    if (status == AdeapReferenceStatus.Verified)
                    {
                        if (reference.RawBytes)
                        {
                            var evidence = await ReadLocalBytesAsync(target).ConfigureAwait(false);
                            string? digest = evidence.Bytes is { } bytes ? AdeapJsonDigest.ComputeBytes(bytes) : null;
                            status = evidence.Status == AdeapReferenceStatus.Verified && reference.Digest != digest
                                ? AdeapReferenceStatus.DigestMismatch : evidence.Status;
                            Record(source, reference, target, status, digest);
                            continue;
                        }
                        var loaded = await ReadAsync(target, reference.ArtifactKind).ConfigureAwait(false);
                        AdeapPackageDocument? document = loaded.Document;
                        status = document is not null ? Check(source, value, reference, document) : loaded.Status;
                        Record(source, reference, document?.Snapshot.FilePath ?? target, status, document?.Digest);
                        if (reference.Pointer == "/definition" && status == AdeapReferenceStatus.Verified)
                            canFollowSnapshots = true;
                        // Never follow unverified descendants in frozen files.
                        if (document is not null && !IsSourceArchive(source.Kind, reference.Pointer) &&
                            status is AdeapReferenceStatus.Verified or AdeapReferenceStatus.UnregisteredSnapshot)
                            await VisitAsync(document, depth + 1).ConfigureAwait(false);
                        continue;
                    }
                }
                Record(source, reference, target, status, null);
            }
            _active.Remove(source.Snapshot.FilePath);
        }

        private async Task<(byte[]? Bytes, AdeapReferenceStatus Status)> ReadLocalBytesAsync(string path)
        {
            try
            {
                // Disallow aliases anywhere in the path before opening the file.
                if (HasReparsePoint(path)) return (null, AdeapReferenceStatus.Link);
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                long length = stream.Length;
                if (length > MaxDocumentBytes || _bytesRead + length > MaxPackageBytes) return (null, AdeapReferenceStatus.Limit);
                byte[] bytes = new byte[(int)length];
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                _bytesRead += bytes.Length;
                return (bytes, AdeapReferenceStatus.Verified);
            }
            catch (FileNotFoundException) { return (null, AdeapReferenceStatus.Missing); }
            catch (DirectoryNotFoundException) { return (null, AdeapReferenceStatus.Missing); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (null, AdeapReferenceStatus.ReadError); }
        }

        private static AdeapReferenceStatus Check(AdeapPackageDocument source, JsonElement parent, DeclaredReference reference, AdeapPackageDocument target)
        {
            if (target.Digest is null) return AdeapReferenceStatus.InvalidDocument;
            if (reference.Kind is not null && !string.Equals(target.Kind, reference.Kind, StringComparison.Ordinal))
                return AdeapReferenceStatus.TypeMismatch;
            if (reference.Pointer == "/spec" && target.Digest != AdeapDocumentValidator.SpecDigest)
                return AdeapReferenceStatus.DigestMismatch;
            if (reference.Digest is { } digest && !string.Equals(digest, target.Digest, StringComparison.Ordinal))
                return AdeapReferenceStatus.DigestMismatch;
            if (!target.Validation.IsValid || target.Value is not { } targetValue) return AdeapReferenceStatus.InvalidDocument;
            if (reference.ExpectedIdentity is { } expected && ReadIdentity(targetValue, target.Kind) != expected)
                return AdeapReferenceStatus.TargetMismatch;

            if (reference.IsCoordinatorMember is { } isCoordinator)
            {
                JsonElement config = target.Kind == "AgentSnapshot" ? Property(targetValue, "effectiveConfiguration") : targetValue;
                if ((String(Property(config, "agentType")) == "super-agent") != isCoordinator)
                    return AdeapReferenceStatus.TypeMismatch;
                if (isCoordinator)
                {
                    JsonElement settings = target.Kind == "AgentSnapshot" ? Property(config, "settings") : config;
                    var owner = ReadIdentity(parent, source.Kind);
                    if (Items(Property(Property(settings, "parameters"), "workers")).Any(worker =>
                        String(Property(worker, "binding")) == OwnerGroupBinding && ReadTarget(Property(worker, "target")) != owner))
                        return AdeapReferenceStatus.TargetMismatch;
                }
            }

            if (source.Kind == "CoordinationRecord" && reference.Pointer == "/ownerGroupSnapshot" &&
                !MatchesOwnerCoordinator(parent, targetValue)) return AdeapReferenceStatus.TargetMismatch;

            if (source.Kind == "AgentManifest" && reference.Pointer == "/currentSnapshot" &&
                !Items(Property(parent, "snapshots")).Any(item => String(Property(item, "digest")) == reference.Digest))
                return AdeapReferenceStatus.UnregisteredSnapshot;
            return AdeapReferenceStatus.Verified;
        }

        private (string? Path, AdeapReferenceStatus Status) Resolve(AdeapPackageDocument source, DeclaredReference reference)
        {
            var result = ResolveLocalReference(root, source.Snapshot.FilePath, reference.Uri);
            if (result.Status == AdeapReferenceStatus.Verified && source.Kind == "AgentManifest" &&
                reference.Pointer == "/definition" && !PathComparer.Equals(result.Path, editPath))
                return (null, AdeapReferenceStatus.WrongDefinition);
            return result;
        }

        internal static (string? Path, AdeapReferenceStatus Status) ResolveLocalReference(string root, string containing, string uri)
        {
            if (!IsRelative(uri)) return (null, AdeapReferenceStatus.InvalidUri);
            string? decoded = DecodeRelativeUri(uri);
            if (decoded is null || !IsRelative(decoded) || !HasOrdinarySegments(decoded))
                return (null, AdeapReferenceStatus.InvalidUri);
            try
            {
                string directory = Path.GetDirectoryName(containing)!;
                string target = Path.GetFullPath(Path.Combine(directory, decoded));
                if (!UnderRoot(root, target)) return (null, AdeapReferenceStatus.OutsideRoot);
                return (target, AdeapReferenceStatus.Verified);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                return (null, AdeapReferenceStatus.InvalidUri);
            }
        }

        private static bool IsRelative(string path) => path.Length > 0 && path[0] != '/' &&
            !path.Any(c => char.IsControl(c) || c is ':' or '\\' or '?' or '#');

        private static string? DecodeRelativeUri(string uri)
        {
            if (!uri.Contains('%')) return uri;
            var decoded = new StringBuilder(uri.Length);
            var bytes = new List<byte>();
            for (int index = 0; index < uri.Length;)
            {
                if (uri[index] != '%') { decoded.Append(uri[index++]); continue; }
                bytes.Clear();
                while (index < uri.Length && uri[index] == '%')
                {
                    if (index + 2 >= uri.Length || !byte.TryParse(uri.AsSpan(index + 1, 2),
                        System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out byte octet)) return null;
                    bytes.Add(octet);
                    index += 3;
                }
                try { decoded.Append(Utf8.GetString(bytes.ToArray())); }
                catch (DecoderFallbackException) { return null; }
            }
            return decoded.ToString();
        }

        private static bool HasOrdinarySegments(string path)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (string segment in path.Split('/'))
            {
                if (segment is "." or "..") continue;
                if (segment.Length == 0 || segment.IndexOfAny(invalid) >= 0) return false;
                if (!OperatingSystem.IsWindows()) continue;
                // Windows normalizes trailing dots/spaces and reserves DOS device names even with extensions.
                if (segment[^1] is '.' or ' ') return false;
                string basename = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
                if (basename is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                    basename.Length == 4 && (basename.StartsWith("COM", StringComparison.Ordinal) || basename.StartsWith("LPT", StringComparison.Ordinal)) &&
                    (basename[3] is >= '0' and <= '9' or '¹' or '²' or '³')) return false;
            }
            return true;
        }

        private void Record(AdeapPackageDocument source, DeclaredReference reference, string? target, AdeapReferenceStatus status, string? digest) =>
            References.Add(new(source.Snapshot.FilePath, reference.Pointer, reference.Uri, reference.Digest, target, status, digest, reference.Label)
                { ExpectedIdentity = reference.ExpectedIdentity, IsCoordinatorMember = reference.IsCoordinatorMember == true });

        internal IReadOnlyList<AdeapPackageSnapshot> Snapshots(string? manifestPath)
        {
            if (manifestPath is null) return [];
            ILookup<string, AdeapPackageReference> bySource = References.ToLookup(edge => edge.FromPath, PathComparer);
            IEnumerable<AdeapPackageReference> manifestEdges = bySource[manifestPath];
            string? current = manifestEdges.FirstOrDefault(edge => edge.JsonPointer == "/currentSnapshot")?.TargetPath;
            var snapshots = new List<AdeapPackageSnapshot>();
            var listed = new HashSet<string>(PathComparer);
            foreach (var edge in manifestEdges.Where(edge => edge.JsonPointer == "/currentSnapshot" || edge.JsonPointer.StartsWith("/snapshots/", StringComparison.Ordinal)))
            {
                if (edge.TargetPath is not { } path || !listed.Add(path) || !Documents.TryGetValue(path, out var snapshot) ||
                    snapshot.Kind != "AgentSnapshot" || snapshot.Value is not { } value) continue;
                bool verified = manifestEdges.Any(item => item.JsonPointer == "/spec" && item.Status == AdeapReferenceStatus.Verified) &&
                    edge.Status == AdeapReferenceStatus.Verified &&
                    IsVerifiedClosure(path, bySource, new HashSet<string>(PathComparer));
                snapshots.Add(new(path, String(Property(value, "snapshotId")) ?? Path.GetFileName(path), PathComparer.Equals(path, current))
                { IsEffectiveVerified = verified });
            }
            return snapshots.ToArray();
        }

        private bool IsVerifiedClosure(string path, ILookup<string, AdeapPackageReference> bySource, HashSet<string> visited)
        {
            if (!visited.Add(path)) return true;
            if (!Documents.TryGetValue(path, out var document) || !document.Validation.IsValid || document.Value is not { } value)
                return false;
            var edges = bySource[path].Where(edge => !IsSourceArchive(document.Kind, edge.JsonPointer));
            return edges.Count() == DeclaredReferences(document.Kind, value).Count(edge => !IsSourceArchive(document.Kind, edge.Pointer)) &&
                edges.All(edge => edge.Status == AdeapReferenceStatus.Verified && edge.TargetPath is not null &&
                    IsVerifiedClosure(edge.TargetPath, bySource, visited));
        }
    }

    private static IEnumerable<string> PathSegments(string path)
    {
        var segments = new Stack<string>();
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part)) segments.Push(part);
        return segments;
    }

    private static bool IsSourceArchive(string kind, string pointer) => kind == "AgentSnapshot" && pointer == "/sourceArchive";

    private static bool MatchesOwnerCoordinator(JsonElement record, JsonElement owner)
    {
        var settings = Property(Property(owner, "effectiveConfiguration"), "settings");
        string? coordinator = String(Property(Property(record, "snapshot"), "digest"));
        return ReadIdentity(owner, "AgentSnapshot")?.Kind == "group" && coordinator is not null &&
            Items(Property(settings, "members")).Any(member => String(Property(member, "role")) == CoordinatorRole &&
                String(Property(Property(member, "snapshot"), "digest")) == coordinator);
    }

    internal sealed record DeclaredReference(string Pointer, string Uri, string? Digest, string? Kind, string? ArtifactKind,
        string? Label = null, (string Kind, string Id)? ExpectedIdentity = null, bool RawBytes = false, bool? IsCoordinatorMember = null);

    internal static IEnumerable<DeclaredReference> DeclaredReferences(string kind, JsonElement value)
    {
        var identity = ReadIdentity(value, kind);
        string? targetKind = identity?.Kind;
        string? definitionKind = targetKind switch { "agent" => "AgentDefinition", "group" => "AgentGroupDefinition", _ => null };
        switch (kind)
        {
            case "AgentManifest":
                yield return Locator(Property(value, "definition"), "/definition", definitionKind, identity);
                yield return Ref(Property(value, "currentSnapshot"), "/currentSnapshot", "AgentSnapshot", identity: identity);
                int index = 0;
                foreach (JsonElement snapshot in Items(Property(value, "snapshots")))
                    yield return Ref(snapshot, $"/snapshots/{index++}", "AgentSnapshot", identity: identity);
                yield return Ref(Property(value, "spec"), "/spec", "SpecRevision");
                break;
            case "AgentSnapshot":
                if (Property(value, "sourceArchive") is { ValueKind: not JsonValueKind.Undefined } archived)
                    yield return Ref(archived, "/sourceArchive", definitionKind, identity: identity);
                const string settingsPath = "/effectiveConfiguration/settings";
                JsonElement settings = Property(Property(value, "effectiveConfiguration"), "settings");
                if (targetKind == "group")
                {
                    foreach (var member in MemberReferences(settings, "snapshot", settingsPath + "/members")) yield return member;
                    if (ReviewRule(settings, settingsPath) is { } effectiveRule) yield return effectiveRule;
                }
                else if (targetKind == "agent")
                {
                    var prompt = Property(settings, "prompt");
                    yield return Ref(Property(prompt, "renderer"), settingsPath + "/prompt/renderer", "PromptRenderer", "PromptRenderer");
                    yield return Ref(Property(prompt, "templates"), settingsPath + "/prompt/templates", "PromptTemplates", "PromptTemplates");
                    if (String(Property(Property(value, "effectiveConfiguration"), "agentType")) == "super-agent")
                    {
                        int workerIndex = 0;
                        foreach (var worker in Items(Property(Property(settings, "parameters"), "workers")))
                        {
                            string pointer = settingsPath + $"/parameters/workers/{workerIndex++}/snapshot";
                            if (String(Property(worker, "binding")) == OwnerGroupBinding) continue;
                            var workerTarget = Property(worker, "target");
                            yield return Ref(Property(worker, "snapshot"), pointer,
                                "AgentSnapshot", label: String(Property(worker, "workerId")),
                                identity: (String(Property(workerTarget, "kind")) ?? "", String(Property(workerTarget, "id")) ?? ""));
                        }
                    }
                }
                break;
            case "AgentGroupDefinition":
                foreach (var member in MemberReferences(value, "agent", "/members")) yield return member;
                if (ReviewRule(value, "") is { } sourceRule) yield return sourceRule;
                break;
            case "CoordinationRecord":
                yield return SchemaRef(value, kind, "snapshot", "/snapshot");
                if (Property(value, "ownerGroupSnapshot").ValueKind == JsonValueKind.Object)
                    yield return SchemaRef(value, kind, "ownerGroupSnapshot", "/ownerGroupSnapshot");
                int taskIndex = 0;
                foreach (var task in Items(Property(value, "tasks")))
                    yield return SchemaRef(task, "CoordinationTaskBinding", "plan", $"/tasks/{taskIndex++}/plan");
                int traceIndex = 0;
                foreach (var trace in Items(Property(value, "trace")))
                {
                    string prefix = $"/trace/{traceIndex++}/";
                    if (Property(trace, "observation").ValueKind == JsonValueKind.Object)
                        yield return SchemaRef(trace, "CoordinationTraceEntry", "observation", prefix + "observation");
                    if (Property(trace, "result").ValueKind == JsonValueKind.Object)
                        yield return SchemaRef(trace, "CoordinationTraceEntry", "result", prefix + "result");
                }
                break;
            case "CoordinationWorkerObservation":
                yield return SchemaRef(value, kind, "artifact", "/artifact");
                break;
        }
    }

    private static DeclaredReference SchemaRef(JsonElement parent, string schemaKind, string field, string pointer)
    {
        var target = AdeapDocumentValidator.ReferenceTarget(schemaKind, field);
        string? artifact = AdeapDocumentValidator.IsReadOnlyDocumentKind(target.Kind) ? null : target.Kind;
        return Ref(Property(parent, field), pointer, target.Kind, artifact) with { RawBytes = target.RawBytes };
    }

    private static IEnumerable<DeclaredReference> MemberReferences(JsonElement value, string field, string prefix)
    {
        int index = 0;
        foreach (var member in Items(Property(value, "members")))
        {
            var target = Property(member, field);
            string pointer = $"{prefix}/{index++}/{field}";
            string? label = String(Property(member, "memberId"));
            var reference = field == "agent"
                ? Locator(target, pointer, "AgentDefinition", ("agent", String(Property(target, "agentId")) ?? ""), label)
                : Ref(target, pointer, "AgentSnapshot", label: label,
                    identity: ("agent", String(Property(member, "agentId")) ?? ""));
            yield return reference with { IsCoordinatorMember = String(Property(member, "role")) == CoordinatorRole };
        }
    }

    private static DeclaredReference? ReviewRule(JsonElement value, string prefix)
    {
        JsonElement execution = Property(Property(value, "policy"), "execution");
        if (execution.ValueKind == JsonValueKind.Undefined) return null;
        JsonElement configuration = Property(Property(execution, "reviewRule"), "configuration");
        return Ref(configuration, prefix + "/policy/execution/reviewRule/configuration", "CheckerConfiguration", "CheckerConfiguration");
    }

    private static DeclaredReference Locator(JsonElement value, string pointer, string? kind,
        (string Kind, string Id)? identity, string? label = null) =>
        new(pointer, String(Property(value, "uri")) ?? "", null, kind, null, label, identity);

    private static DeclaredReference Ref(JsonElement value, string pointer, string? kind, string? artifactKind = null,
        string? label = null, (string Kind, string Id)? identity = null) =>
        new(pointer, String(Property(value, "uri")) ?? "", String(Property(value, "digest")) ?? "", kind, artifactKind, label, identity);

    internal static (string Kind, string Id)? ReadIdentity(JsonElement value, string documentKind)
    {
        if (documentKind == "AgentDefinition")
            return String(Property(value, "agentId")) is { Length: > 0 } agentId ? ("agent", agentId) : null;
        if (documentKind == "AgentGroupDefinition")
            return String(Property(value, "groupId")) is { Length: > 0 } groupId ? ("group", groupId) : null;
        if (documentKind is not ("AgentManifest" or "AgentSnapshot")) return null;
        return ReadTarget(Property(value, "target"));
    }

    private static (string Kind, string Id)? ReadTarget(JsonElement target)
    {
        string? kind = String(Property(target, "kind"));
        return kind is "agent" or "group" && String(Property(target, "id")) is { Length: > 0 } id ? (kind, id) : null;
    }

    private static JsonElement Property(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out JsonElement field) ? field : default;

    private static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
}
