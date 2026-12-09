using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TGDrive.Core;

/// <summary>
/// Orchestrates conflict resolution by interacting with IConflictResolver (UI layer)
/// and synthesizing a new SyncPlan with concrete operations based on user choices.
/// Pure logic, no I/O. REQUIREMENTS #14.
/// </summary>
public sealed class ConflictResolver
{
    private readonly IConflictResolver _uiResolver;
    private readonly TimeProvider _timeProvider;
    private readonly string _deviceId;

    public ConflictResolver(IConflictResolver uiResolver, string deviceId, TimeProvider? timeProvider = null)
    {
        _uiResolver = uiResolver ?? throw new ArgumentNullException(nameof(uiResolver));
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be null or whitespace.", nameof(deviceId));
        _deviceId = deviceId;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<SyncPlan> ResolveAsync(SyncPlan plan, CancellationToken ct)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (!plan.HasBlockingIssues) return plan;

        var newOps = new List<SyncOperation>();

        foreach (var op in plan.Operations)
        {
            ct.ThrowIfCancellationRequested();

            if (op.Kind != SyncOpKind.Conflict && op.Kind != SyncOpKind.Review)
            {
                newOps.Add(op);
                continue;
            }

            var resolution = await _uiResolver.ResolveAsync(new ConflictContext(op), ct).ConfigureAwait(false);
            if (resolution == null || resolution.Choice == ConflictChoice.Defer)
            {
                newOps.Add(op with { Kind = SyncOpKind.Review, Details = $"Deferred by user. {op.Details}" });
                continue;
            }

            var synthesized = Synthesize(op, resolution);
            newOps.AddRange(synthesized);
        }

        return new SyncPlan(OrderOperations(newOps));
    }

    private List<SyncOperation> Synthesize(SyncOperation conflict, ConflictResolution resolution)
    {
        if (conflict.Reason == SyncConflictReason.MissingHash || conflict.Reason == SyncConflictReason.FolderNotEmpty)
        {
            return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review, Details = "Unresolvable automatically. " + conflict.Details } };
        }

        if (conflict.Reason == SyncConflictReason.PathCaseCollision)
        {
            if (resolution.Choice == ConflictChoice.KeepBoth)
            {
                var targetPath = GetConflictPath(conflict);
                var rename = new SyncOperation
                {
                    Kind = SyncOpKind.RenameLocal,
                    Path = conflict.Path,
                    TargetPath = targetPath,
                    FileId = conflict.LocalState?.FileId,
                    Sha256 = conflict.LocalState?.Sha256,
                    Size = conflict.LocalState?.Size,
                    MtimeUnix = conflict.LocalState?.MtimeUnix,
                    LocalState = conflict.LocalState,
                    BaseState = conflict.BaseState,
                    RemoteState = conflict.RemoteState,
                    Details = "KeepBoth: local file renamed to resolve case collision."
                };
                return new List<SyncOperation> { rename };
            }
            return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review, Details = "Invalid choice for PathCaseCollision. " + conflict.Details } };
        }

        return conflict.Reason switch
        {
            SyncConflictReason.BothModified => ResolveBothModified(conflict, resolution),
            SyncConflictReason.BothAdded => ResolveBothAdded(conflict, resolution),
            SyncConflictReason.LocalEditRemoteDelete => ResolveLocalEditRemoteDelete(conflict, resolution),
            SyncConflictReason.LocalDeleteRemoteEdit => ResolveLocalDeleteRemoteEdit(conflict, resolution),
            _ => new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review } }
        };
    }

    private List<SyncOperation> ResolveBothModified(SyncOperation conflict, ConflictResolution resolution)
    {
        switch (resolution.Choice)
        {
            case ConflictChoice.KeepLocal:
                return new List<SyncOperation> { MakeUpload(conflict, conflict.Path, conflict.RemoteState?.FileId ?? conflict.BaseState?.FileId, conflict.RemoteState?.VersionId) };
            case ConflictChoice.KeepRemote:
                return new List<SyncOperation> { MakeDownload(conflict, conflict.Path) };
            case ConflictChoice.KeepBoth:
                var conflictPath = GetConflictPath(conflict);
                return new List<SyncOperation>
                {
                    MakeUpload(conflict, conflict.Path, conflict.RemoteState?.FileId ?? conflict.BaseState?.FileId, conflict.RemoteState?.VersionId),
                    MakeDownload(conflict, conflictPath)
                };
            default:
                return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review } };
        }
    }

    private List<SyncOperation> ResolveBothAdded(SyncOperation conflict, ConflictResolution resolution)
    {
        switch (resolution.Choice)
        {
            case ConflictChoice.KeepLocal:
                return new List<SyncOperation> { MakeUpload(conflict, conflict.Path, null, "") };
            case ConflictChoice.KeepRemote:
                return new List<SyncOperation> { MakeDownload(conflict, conflict.Path) };
            case ConflictChoice.KeepBoth:
                var conflictPath = GetConflictPath(conflict);
                return new List<SyncOperation>
                {
                    MakeUpload(conflict, conflict.Path, null, ""),
                    MakeDownload(conflict, conflictPath)
                };
            default:
                return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review } };
        }
    }

    private List<SyncOperation> ResolveLocalEditRemoteDelete(SyncOperation conflict, ConflictResolution resolution)
    {
        switch (resolution.Choice)
        {
            case ConflictChoice.KeepLocal:
                return new List<SyncOperation> { MakeUpload(conflict, conflict.Path, conflict.BaseState?.FileId, "") };
            case ConflictChoice.KeepRemote:
                return new List<SyncOperation> { MakeDeleteLocal(conflict) };
            case ConflictChoice.KeepBoth:
                return new List<SyncOperation> { MakeUpload(conflict, conflict.Path, conflict.BaseState?.FileId, "") };
            default:
                return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review } };
        }
    }

    private List<SyncOperation> ResolveLocalDeleteRemoteEdit(SyncOperation conflict, ConflictResolution resolution)
    {
        switch (resolution.Choice)
        {
            case ConflictChoice.KeepLocal:
                return new List<SyncOperation> { MakeDeleteRemote(conflict) };
            case ConflictChoice.KeepRemote:
                return new List<SyncOperation> { MakeDownload(conflict, conflict.Path) };
            case ConflictChoice.KeepBoth:
                var conflictPath = GetConflictPath(conflict);
                return new List<SyncOperation> { MakeDownload(conflict, conflictPath) };
            default:
                return new List<SyncOperation> { conflict with { Kind = SyncOpKind.Review } };
        }
    }

    private SyncOperation MakeUpload(SyncOperation conflict, string path, string? fileId, string? parentVersionId)
    {
        return new SyncOperation
        {
            Kind = SyncOpKind.Upload,
            Path = path,
            FileId = fileId ?? CaptionCodec.GenerateNewId(),
            VersionId = CaptionCodec.GenerateNewId(),
            ParentVersionId = parentVersionId ?? "",
            Sha256 = conflict.LocalState?.Sha256,
            Size = conflict.LocalState?.Size,
            MtimeUnix = conflict.LocalState?.MtimeUnix,
            DeviceId = _deviceId,
            LocalState = conflict.LocalState,
            BaseState = conflict.BaseState,
            RemoteState = conflict.RemoteState
        };
    }

    private static SyncOperation MakeDownload(SyncOperation conflict, string path)
    {
        return new SyncOperation
        {
            Kind = SyncOpKind.Download,
            Path = path,
            FileId = conflict.RemoteState?.FileId,
            VersionId = conflict.RemoteState?.VersionId,
            Sha256 = conflict.RemoteState?.Sha256,
            Size = conflict.RemoteState?.Size,
            MtimeUnix = conflict.RemoteState?.MtimeUnix,
            DeviceId = conflict.RemoteState?.DeviceId,
            TdFileId = conflict.RemoteState?.TdFileId,
            MessageId = conflict.RemoteState?.MessageId,
            RemoteState = conflict.RemoteState,
            BaseState = conflict.BaseState,
            Details = "KeepRemote or KeepBoth: remote version applied."
        };
    }

    private static SyncOperation MakeDeleteLocal(SyncOperation conflict)
    {
        return new SyncOperation
        {
            Kind = SyncOpKind.DeleteLocal,
            Path = conflict.Path,
            FileId = conflict.BaseState?.FileId ?? conflict.LocalState?.FileId,
            Sha256 = conflict.LocalState?.Sha256,
            Size = conflict.LocalState?.Size,
            MtimeUnix = conflict.LocalState?.MtimeUnix,
            LocalState = conflict.LocalState,
            BaseState = conflict.BaseState,
            RemoteState = conflict.RemoteState,
            Details = "KeepRemote: local deletion confirmed."
        };
    }

    private static SyncOperation MakeDeleteRemote(SyncOperation conflict)
    {
        return new SyncOperation
        {
            Kind = SyncOpKind.DeleteRemote,
            Path = conflict.Path,
            FileId = conflict.BaseState?.FileId ?? conflict.RemoteState?.FileId,
            VersionId = conflict.RemoteState?.VersionId,
            MessageId = conflict.RemoteState?.MessageId,
            BaseState = conflict.BaseState,
            RemoteState = conflict.RemoteState,
            Details = "KeepLocal: remote deletion confirmed."
        };
    }

    private string GetConflictPath(SyncOperation conflict)
    {
        return ConflictPathHelper.GenerateConflictCopyPath(conflict.Path, _deviceId, _timeProvider.GetUtcNow());
    }

    private static List<SyncOperation> OrderOperations(List<SyncOperation> ops)
    {
        return ops.Where(o => OpPhase(o.Kind) == 0).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal)
            .Concat(ops.Where(o => OpPhase(o.Kind) == 1).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 2).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 3).OrderByDescending(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 4).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 5).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .ToList();
    }

    private static string KeyOf(string path) => path.ToLowerInvariant();

    private static int OpPhase(SyncOpKind kind) => kind switch
    {
        SyncOpKind.CreateFolderLocal or SyncOpKind.CreateFolderRemote => 0,
        SyncOpKind.Upload or SyncOpKind.Download or SyncOpKind.Adopt or SyncOpKind.RenameLocal or SyncOpKind.RenameRemote => 1,
        SyncOpKind.DeleteLocal or SyncOpKind.DeleteRemote => 2,
        SyncOpKind.DeleteFolderLocal or SyncOpKind.DeleteFolderRemote => 3,
        SyncOpKind.ForgetBase => 4,
        _ => 5
    };
}
