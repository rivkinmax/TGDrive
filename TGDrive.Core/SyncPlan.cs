using System;
using System.Collections.Generic;
using System.Linq;

namespace TGDrive.Core;

/// <summary>
/// Kind of a planned synchronization operation.
/// The planner is pure: it only describes what should happen.
/// Execution (queue, rate limits, quarantine) is a separate layer.
/// </summary>
public enum SyncOpKind
{
    Upload,
    Download,
    DeleteLocal,
    DeleteRemote,
    CreateFolderLocal,
    CreateFolderRemote,
    DeleteFolderLocal,
    DeleteFolderRemote,
    RenameLocal,
    RenameRemote,
    Adopt,
    ForgetBase,
    Conflict,
    Review
}

/// <summary>
/// Why an operation is a Conflict (ask the user, REQUIREMENTS #14)
/// or a Review (unsafe to decide automatically, conservative fallback).
/// </summary>
public enum SyncConflictReason
{
    BothAdded,
    BothModified,
    LocalEditRemoteDelete,
    LocalDeleteRemoteEdit,
    PathCaseCollision,
    MissingHash,
    FolderNotEmpty
}

/// <summary>
/// One side of the three-way comparison (local / base / remote),
/// keyed by normalized relative path. VersionId is null for local entries.
/// TdFileId and MessageId are only meaningful for remote entries.
/// </summary>
public sealed record SyncEntry(
    string Path,
    string? FileId,
    string? VersionId,
    string? Sha256,
    long? Size,
    long? MtimeUnix,
    bool IsFolder,
    string? DeviceId = null,
    int? TdFileId = null,
    long? MessageId = null);

/// <summary>
/// A single planned operation. Pure data, no side effects.
/// Path is normalized (forward slashes, no leading slash, NFC).
/// For rename ops: Path = source path, TargetPath = destination path.
/// For Conflict/Review: LocalState/BaseState/RemoteState carry full context.
/// </summary>
public sealed record SyncOperation
{
    public required SyncOpKind Kind { get; init; }
    public required string Path { get; init; }
    public bool IsFolder { get; init; }
    public string? FileId { get; init; }
    public string? VersionId { get; init; }
    public string? ParentVersionId { get; init; }
    public string? Sha256 { get; init; }
    public long? Size { get; init; }
    public long? MtimeUnix { get; init; }
    public string? DeviceId { get; init; }
    public int? TdFileId { get; init; }
    public long? MessageId { get; init; }
    public string? TargetPath { get; init; }
    public SyncConflictReason? Reason { get; init; }
    public string? Details { get; init; }
    public SyncEntry? LocalState { get; init; }
    public SyncEntry? BaseState { get; init; }
    public SyncEntry? RemoteState { get; init; }
}

/// <summary>
/// Deterministic, ordered list of planned operations.
/// Ordering is decided by SyncEngine; the plan itself is immutable.
/// </summary>
public sealed class SyncPlan
{
    public IReadOnlyList<SyncOperation> Operations { get; }

    public SyncPlan(IReadOnlyList<SyncOperation> operations)
    {
        Operations = operations ?? throw new ArgumentNullException(nameof(operations));
    }

    public int UploadCount => Operations.Count(o => o.Kind == SyncOpKind.Upload);
    public int DownloadCount => Operations.Count(o => o.Kind == SyncOpKind.Download);
    public int ConflictCount => Operations.Count(o => o.Kind == SyncOpKind.Conflict);
    public int ReviewCount => Operations.Count(o => o.Kind == SyncOpKind.Review);
    public bool HasBlockingIssues => ConflictCount > 0 || ReviewCount > 0;

    public static SyncPlan Empty { get; } = new SyncPlan(Array.Empty<SyncOperation>());
}
