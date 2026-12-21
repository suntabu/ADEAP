using System.Collections.Generic;
using System.Text.Json;

namespace AdeapEditor.Core;

internal enum AdeapReferenceStatus
{
    Verified,
    DigestMismatch,
    Missing,
    InvalidUri,
    OutsideRoot,
    Link,
    InvalidDocument,
    TypeMismatch,
    Cycle,
    Limit,
    ReadError,
    TargetMismatch,
    UnregisteredSnapshot,
    WrongDefinition,
}

internal sealed record AdeapPackageDocument(
    AdeapDocumentSnapshot Snapshot,
    string RelativePath,
    string Kind,
    AdeapValidationResult Validation,
    JsonElement? Value,
    string? Digest);

internal sealed record AdeapPackageReference(
    string FromPath,
    string JsonPointer,
    string Uri,
    string? ExpectedDigest,
    string? TargetPath,
    AdeapReferenceStatus Status,
    string? ActualDigest,
    string? Label)
{
    public (string Kind, string Id)? ExpectedIdentity { get; init; }
    public bool IsCoordinatorMember { get; init; }
}

internal sealed record AdeapPackageSnapshot(string Path, string SnapshotId, bool IsCurrent)
{
    public bool IsEffectiveVerified { get; init; }
}

internal sealed record AdeapAgentPackage(
    string RootPath,
    string? ManifestPath,
    string? DefinitionPath,
    IReadOnlyList<AdeapPackageDocument> Documents,
    IReadOnlyList<AdeapPackageReference> References,
    IReadOnlyList<AdeapPackageSnapshot> Snapshots);
