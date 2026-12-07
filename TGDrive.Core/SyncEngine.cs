using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TGDrive.Core;

/// <summary>
/// Pure three-way sync planner (REQUIREMENTS #8, #11, #13, #14, #28).
/// Compares local / base / remote snapshots keyed by lower-invariant path (R11)
/// and produces a deterministic SyncPlan. No I/O, no store access, no async.
/// The remote snapshot is supplied by the caller (journal fold is a separate layer).
/// Operation ORDER is deterministic; generated ids for new files/versions are not.
/// Conservative rules: never overwrite silently, ambiguous cases become Conflict/Review.
/// </summary>
public sealed class SyncEngine
{
    private readonly string _deviceId;

    public SyncEngine(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be null or whitespace.", nameof(deviceId));
        _deviceId = deviceId;
    }

    public SyncPlan BuildPlan(
        IReadOnlyList<SyncEntry> local,
        IReadOnlyList<SyncEntry> baseSnapshot,
        IReadOnlyList<SyncEntry> remote)
    {
        if (local == null) throw new ArgumentNullException(nameof(local));
        if (baseSnapshot == null) throw new ArgumentNullException(nameof(baseSnapshot));
        if (remote == null) throw new ArgumentNullException(nameof(remote));

        // Pass 0: index snapshots, detect lower-invariant collisions (R11).
        var collisions = new Dictionary<string, (string Path, List<string> Items)>(StringComparer.Ordinal);
        var localMap = BuildMap(local, "local", collisions);
        var baseMap = BuildMap(baseSnapshot, "base", collisions);
        var remoteMap = BuildMap(remote, "remote", collisions);

        var ops = new List<SyncOperation>();
        var opByKey = new Dictionary<string, SyncOperation>(StringComparer.Ordinal);

        foreach (var kv in collisions.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var op = new SyncOperation
            {
                Kind = SyncOpKind.Conflict,
                Path = kv.Value.Path,
                Reason = SyncConflictReason.PathCaseCollision,
                Details = "Path case collision: " + string.Join("; ", kv.Value.Items)
            };
            ops.Add(op);
            opByKey[kv.Key] = op;
        }

        var allKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in localMap.Keys) allKeys.Add(k);
        foreach (var k in baseMap.Keys) allKeys.Add(k);
        foreach (var k in remoteMap.Keys) allKeys.Add(k);
        foreach (var k in collisions.Keys) allKeys.Remove(k);

        // Split into files and folders; type mismatch is a conflict.
        var fileKeys = new List<string>();
        var folderKeys = new List<string>();
        foreach (var key in allKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            localMap.TryGetValue(key, out var l);
            baseMap.TryGetValue(key, out var b);
            remoteMap.TryGetValue(key, out var r);

            bool? isFolder = null;
            bool mismatch = false;
            foreach (var e in new[] { l, b, r })
            {
                if (e == null) continue;
                if (isFolder == null) isFolder = e.IsFolder;
                else if (isFolder.Value != e.IsFolder) mismatch = true;
            }

            if (mismatch)
            {
                var op = MakeConflict(SyncConflictReason.BothModified, l, b, r,
                    "Type mismatch: folder vs file at the same path.");
                ops.Add(op);
                opByKey[key] = op;
                continue;
            }

            if (isFolder == true) folderKeys.Add(key);
            else fileKeys.Add(key);
        }

        // Pass 1: file matrix.
        foreach (var key in fileKeys)
        {
            var l = localMap.GetValueOrDefault(key);
            var b = baseMap.GetValueOrDefault(key);
            var r = remoteMap.GetValueOrDefault(key);

            if (MissingFileData(l) || MissingFileData(b) || MissingFileData(r))
            {
                var review = new SyncOperation
                {
                    Kind = SyncOpKind.Review,
                    Path = PickPath(l, b, r),
                    Reason = SyncConflictReason.MissingHash,
                    Details = "File hash or size is missing; cannot compare safely.",
                    LocalState = l, BaseState = b, RemoteState = r
                };
                ops.Add(review);
                opByKey[key] = review;
                continue;
            }

            var op = PlanFile(l, b, r);
            if (op != null)
            {
                ops.Add(op);
                opByKey[key] = op;
            }
        }

        // Pass 2: strict one-to-one rename detection (files only).
        DetectLocalRenames(ops, opByKey);
        DetectRemoteRenames(ops, opByKey, localMap, baseMap);

        // Pass 3: folders, deepest first so children are decided before parents.
        foreach (var key in folderKeys.OrderByDescending(k => k, StringComparer.Ordinal))
        {
            var l = localMap.GetValueOrDefault(key);
            var b = baseMap.GetValueOrDefault(key);
            var r = remoteMap.GetValueOrDefault(key);
            var op = PlanFolder(key, l, b, r, localMap, remoteMap, opByKey);
            if (op != null)
            {
                ops.Add(op);
                opByKey[key] = op;
            }
        }

        // Pass 4: synthesize missing local parent folders for downloads / local moves.
        AddParentFolders(ops, localMap, baseMap, remoteMap, collisions);

        // Pass 5: deterministic ordering.
        var ordered = ops.Where(o => OpPhase(o.Kind) == 0).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal)
            .Concat(ops.Where(o => OpPhase(o.Kind) == 1).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 2).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 3).OrderByDescending(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 4).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .Concat(ops.Where(o => OpPhase(o.Kind) == 5).OrderBy(o => KeyOf(o.Path), StringComparer.Ordinal))
            .ToList();

        return new SyncPlan(ordered);
    }

    // ---- file matrix ----

    private SyncOperation? PlanFile(SyncEntry? l, SyncEntry? b, SyncEntry? r)
    {
        if (l == null && b == null && r != null)
            return MakeDownload(r);

        if (l != null && b == null && r == null)
            return MakeNewUpload(l);

        if (l != null && b != null && r == null)
            return SameContent(l, b)
                ? MakeDeleteLocal(l, b)
                : MakeConflict(SyncConflictReason.LocalEditRemoteDelete, l, b, null,
                    "Local file changed while remote was deleted.");

        if (l == null && b != null && r != null)
            return SameContent(r, b)
                ? MakeDeleteRemote(b, r)
                : MakeConflict(SyncConflictReason.LocalDeleteRemoteEdit, null, b, r,
                    "Local file deleted while remote was changed.");

        if (l != null && b == null && r != null)
            return SameContent(l, r)
                ? MakeAdopt(l, null, r)
                : MakeConflict(SyncConflictReason.BothAdded, l, null, r,
                    "Both sides added different content at the same path.");

        if (l != null && b != null && r != null)
        {
            bool lb = SameContent(l, b);
            bool br = SameContent(b, r);
            if (lb && br) return null; // Noop
            if (lb) return MakeDownload(r);
            if (br) return MakeUpdateUpload(l, b, r);
            if (SameContent(l, r)) return MakeAdopt(l, b, r);
            return MakeConflict(SyncConflictReason.BothModified, l, b, r,
                "Both sides changed the file differently.");
        }

        if (l == null && b != null && r == null)
            return MakeForgetBase(b);

        return null;
    }

    private SyncOperation MakeDownload(SyncEntry r) => new()
    {
        Kind = SyncOpKind.Download,
        Path = r.Path,
        FileId = r.FileId,
        VersionId = r.VersionId,
        Sha256 = r.Sha256,
        Size = r.Size,
        MtimeUnix = r.MtimeUnix,
        DeviceId = r.DeviceId,
        TdFileId = r.TdFileId,
        MessageId = r.MessageId,
        RemoteState = r
    };

    private SyncOperation MakeNewUpload(SyncEntry l) => new()
    {
        Kind = SyncOpKind.Upload,
        Path = l.Path,
        FileId = CaptionCodec.GenerateNewId(),
        VersionId = CaptionCodec.GenerateNewId(),
        ParentVersionId = "",
        Sha256 = l.Sha256,
        Size = l.Size,
        MtimeUnix = l.MtimeUnix,
        DeviceId = _deviceId,
        LocalState = l
    };

    private SyncOperation MakeUpdateUpload(SyncEntry l, SyncEntry b, SyncEntry r)
    {
        var fid = r.FileId ?? b.FileId;
        var pvid = r.VersionId;
        if (string.IsNullOrEmpty(fid) || string.IsNullOrEmpty(pvid))
            return MakeConflict(SyncConflictReason.BothModified, l, b, r,
                "Cannot chain upload: file id or remote head version id is missing.");

        return new SyncOperation
        {
            Kind = SyncOpKind.Upload,
            Path = l.Path,
            FileId = fid,
            VersionId = CaptionCodec.GenerateNewId(),
            ParentVersionId = pvid,
            Sha256 = l.Sha256,
            Size = l.Size,
            MtimeUnix = l.MtimeUnix,
            DeviceId = _deviceId,
            LocalState = l, BaseState = b, RemoteState = r
        };
    }

    private static SyncOperation MakeDeleteLocal(SyncEntry l, SyncEntry b) => new()
    {
        Kind = SyncOpKind.DeleteLocal,
        Path = l.Path,
        FileId = b.FileId ?? l.FileId,
        Sha256 = l.Sha256,
        Size = l.Size,
        MtimeUnix = l.MtimeUnix,
        LocalState = l, BaseState = b
    };

    private static SyncOperation MakeDeleteRemote(SyncEntry b, SyncEntry r) => new()
    {
        Kind = SyncOpKind.DeleteRemote,
        Path = r.Path,
        FileId = b.FileId ?? r.FileId,
        VersionId = r.VersionId,
        MessageId = r.MessageId,
        BaseState = b, RemoteState = r
    };

    private static SyncOperation MakeAdopt(SyncEntry l, SyncEntry? b, SyncEntry r) => new()
    {
        Kind = SyncOpKind.Adopt,
        Path = l.Path,
        FileId = r.FileId,
        VersionId = r.VersionId,
        Sha256 = l.Sha256,
        Size = l.Size,
        MtimeUnix = r.MtimeUnix,
        DeviceId = r.DeviceId,
        LocalState = l, BaseState = b, RemoteState = r
    };

    private static SyncOperation MakeForgetBase(SyncEntry b) => new()
    {
        Kind = SyncOpKind.ForgetBase,
        Path = b.Path,
        FileId = b.FileId,
        VersionId = b.VersionId,
        IsFolder = b.IsFolder,
        BaseState = b
    };

    private static SyncOperation MakeConflict(SyncConflictReason reason, SyncEntry? l, SyncEntry? b, SyncEntry? r, string details) => new()
    {
        Kind = SyncOpKind.Conflict,
        Path = PickPath(l, b, r),
        Reason = reason,
        Details = details,
        LocalState = l, BaseState = b, RemoteState = r
    };

    // ---- rename detection ----

    private void DetectLocalRenames(List<SyncOperation> ops, Dictionary<string, SyncOperation> opByKey)
    {
        // Source: remote path deleted locally, remote unchanged vs base (DeleteRemote).
        // Target: new local file, no base/remote (Upload with empty parent).
        var sources = ops.Where(o => o.Kind == SyncOpKind.DeleteRemote && o.FileId != null && o.RemoteState != null)
            .GroupBy(o => ContentKey(o.RemoteState!))
            .ToDictionary(g => g.Key, g => g.ToList());
        var targets = ops.Where(o => o.Kind == SyncOpKind.Upload && o.ParentVersionId == "" && o.LocalState != null)
            .GroupBy(o => ContentKey(o.LocalState!))
            .ToDictionary(g => g.Key, g => g.ToList());

        var pairs = new List<(SyncOperation Src, SyncOperation Dst)>();
        foreach (var kv in sources)
        {
            if (kv.Value.Count != 1) continue;
            if (!targets.TryGetValue(kv.Key, out var tg) || tg.Count != 1) continue;
            pairs.Add((kv.Value[0], tg[0]));
        }

        foreach (var (src, dst) in pairs)
        {
            var rename = new SyncOperation
            {
                Kind = SyncOpKind.RenameRemote,
                Path = src.Path,
                TargetPath = dst.Path,
                FileId = src.FileId,
                VersionId = src.VersionId,
                MessageId = src.MessageId,
                Sha256 = dst.Sha256,
                Size = dst.Size,
                MtimeUnix = dst.MtimeUnix,
                DeviceId = _deviceId,
                LocalState = dst.LocalState,
                BaseState = src.BaseState,
                RemoteState = src.RemoteState,
                Details = "Local move detected; update remote path (edit caption or t=r)."
            };
            ReplacePair(ops, opByKey, src, dst, rename);
        }
    }

    private static void DetectRemoteRenames(
        List<SyncOperation> ops,
        Dictionary<string, SyncOperation> opByKey,
        Dictionary<string, SyncEntry> localMap,
        Dictionary<string, SyncEntry> baseMap)
    {
        // Source: local file deleted remotely, local unchanged vs base (DeleteLocal).
        // Target: new remote file with no local/base entry (pure Download), same file id.
        var sources = ops.Where(o => o.Kind == SyncOpKind.DeleteLocal && o.FileId != null && o.LocalState != null)
            .GroupBy(o => o.FileId!)
            .ToDictionary(g => g.Key, g => g.ToList());
        var targets = ops.Where(o => o.Kind == SyncOpKind.Download && o.FileId != null && o.RemoteState != null
                && !localMap.ContainsKey(KeyOf(o.Path)) && !baseMap.ContainsKey(KeyOf(o.Path)))
            .GroupBy(o => o.FileId!)
            .ToDictionary(g => g.Key, g => g.ToList());

        var pairs = new List<(SyncOperation Src, SyncOperation Dst)>();
        foreach (var kv in sources)
        {
            if (kv.Value.Count != 1) continue;
            if (!targets.TryGetValue(kv.Key, out var tg) || tg.Count != 1) continue;
            var src = kv.Value[0];
            var dst = tg[0];
            if (src.LocalState == null || dst.RemoteState == null) continue;
            if (!SameContent(src.LocalState, dst.RemoteState)) continue;
            pairs.Add((src, dst));
        }

        foreach (var (src, dst) in pairs)
        {
            var rename = new SyncOperation
            {
                Kind = SyncOpKind.RenameLocal,
                Path = src.Path,
                TargetPath = dst.Path,
                FileId = src.FileId,
                VersionId = dst.VersionId,
                TdFileId = dst.TdFileId,
                MessageId = dst.MessageId,
                Sha256 = dst.Sha256,
                Size = dst.Size,
                MtimeUnix = dst.MtimeUnix,
                DeviceId = dst.DeviceId,
                LocalState = src.LocalState,
                BaseState = src.BaseState,
                RemoteState = dst.RemoteState,
                Details = "Remote move detected; move local file and rebind state."
            };
            ReplacePair(ops, opByKey, src, dst, rename);
        }
    }

    private static void ReplacePair(
        List<SyncOperation> ops,
        Dictionary<string, SyncOperation> opByKey,
        SyncOperation src,
        SyncOperation dst,
        SyncOperation rename)
    {
        ops.RemoveAll(o => ReferenceEquals(o, src) || ReferenceEquals(o, dst));
        ops.Add(rename);
        opByKey[KeyOf(src.Path)] = rename;
        opByKey.Remove(KeyOf(dst.Path));
    }

    // ---- folders ----

    private static SyncOperation? PlanFolder(
        string key,
        SyncEntry? l, SyncEntry? b, SyncEntry? r,
        Dictionary<string, SyncEntry> localMap,
        Dictionary<string, SyncEntry> remoteMap,
        Dictionary<string, SyncOperation> opByKey)
    {
        if (l == null && b == null && r != null)
            return new SyncOperation { Kind = SyncOpKind.CreateFolderLocal, Path = r.Path, IsFolder = true, RemoteState = r };

        if (l != null && b == null && r == null)
            return new SyncOperation { Kind = SyncOpKind.CreateFolderRemote, Path = l.Path, IsFolder = true, LocalState = l };

        if (l != null && b != null && r == null)
        {
            if (DescendantsVacated(key, localMap, opByKey, localSide: true))
                return new SyncOperation { Kind = SyncOpKind.DeleteFolderLocal, Path = l.Path, IsFolder = true, LocalState = l, BaseState = b };
            return new SyncOperation
            {
                Kind = SyncOpKind.Review, Path = l.Path, IsFolder = true,
                Reason = SyncConflictReason.FolderNotEmpty,
                Details = "Remote folder deleted but local folder still has surviving content.",
                LocalState = l, BaseState = b
            };
        }

        if (l == null && b != null && r != null)
        {
            if (DescendantsVacated(key, remoteMap, opByKey, localSide: false))
                return new SyncOperation { Kind = SyncOpKind.DeleteFolderRemote, Path = r.Path, IsFolder = true, BaseState = b, RemoteState = r };
            return new SyncOperation
            {
                Kind = SyncOpKind.Review, Path = r.Path, IsFolder = true,
                Reason = SyncConflictReason.FolderNotEmpty,
                Details = "Local folder deleted but remote folder still has surviving content.",
                BaseState = b, RemoteState = r
            };
        }

        if (l != null && b == null && r != null)
            return new SyncOperation { Kind = SyncOpKind.Adopt, Path = l.Path, IsFolder = true, LocalState = l, RemoteState = r };

        if (l == null && b != null && r == null)
            return new SyncOperation { Kind = SyncOpKind.ForgetBase, Path = b.Path, IsFolder = true, BaseState = b };

        return null; // all present or all absent: Noop
    }

    private static bool DescendantsVacated(
        string folderKey,
        Dictionary<string, SyncEntry> snapshot,
        Dictionary<string, SyncOperation> opByKey,
        bool localSide)
    {
        var prefix = folderKey + "/";
        foreach (var kv in snapshot)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!opByKey.TryGetValue(kv.Key, out var op)) return false;
            bool vacated = localSide
                ? op.Kind is SyncOpKind.DeleteLocal or SyncOpKind.DeleteFolderLocal or SyncOpKind.RenameLocal
                : op.Kind is SyncOpKind.DeleteRemote or SyncOpKind.DeleteFolderRemote or SyncOpKind.RenameRemote;
            if (!vacated) return false;
        }
        return true;
    }

    // ---- parent folders ----

    private static void AddParentFolders(
        List<SyncOperation> ops,
        Dictionary<string, SyncEntry> localMap,
        Dictionary<string, SyncEntry> baseMap,
        Dictionary<string, SyncEntry> remoteMap,
        Dictionary<string, (string Path, List<string> Items)> collisions)
    {
        var created = new HashSet<string>(
            ops.Where(o => o.Kind == SyncOpKind.CreateFolderLocal).Select(o => KeyOf(o.Path)),
            StringComparer.Ordinal);

        foreach (var op in ops.Where(o => o.Kind == SyncOpKind.Download || o.Kind == SyncOpKind.RenameLocal).ToList())
        {
            var target = op.Kind == SyncOpKind.RenameLocal ? op.TargetPath! : op.Path;
            var parts = target.Split('/');
            for (int i = 1; i < parts.Length; i++)
            {
                var ancestorPath = string.Join("/", parts.Take(i));
                var akey = KeyOf(ancestorPath);
                if (localMap.ContainsKey(akey)) continue;
                if (collisions.ContainsKey(akey)) continue;
                if (baseMap.TryGetValue(akey, out var be) && !be.IsFolder) continue;
                if (remoteMap.TryGetValue(akey, out var re) && !re.IsFolder) continue;
                if (!created.Add(akey)) continue;
                ops.Add(new SyncOperation
                {
                    Kind = SyncOpKind.CreateFolderLocal,
                    Path = ancestorPath,
                    IsFolder = true,
                    Details = "Parent folder for a downloaded or moved file."
                });
            }
        }
    }

    // ---- helpers ----

    private static Dictionary<string, SyncEntry> BuildMap(
        IReadOnlyList<SyncEntry> entries,
        string side,
        Dictionary<string, (string Path, List<string> Items)> collisions)
    {
        var map = new Dictionary<string, SyncEntry>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e == null) throw new ArgumentException("Snapshot contains a null entry: " + side);
            ValidatePath(e.Path);
            var key = KeyOf(e.Path);
            if (map.TryGetValue(key, out var existing))
            {
                if (!collisions.TryGetValue(key, out var info))
                {
                    info = (existing.Path, new List<string> { side + ": " + existing.Path });
                    collisions[key] = info;
                }
                info.Items.Add(side + ": " + e.Path);
                continue; // key is blocked; first entry kept only for reporting
            }
            map[key] = e;
        }
        return map;
    }

    private static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("Snapshot entry path cannot be null or empty.");
        if (path.StartsWith('/') || path.StartsWith('\\'))
            throw new ArgumentException("Path must be relative: " + path);
        foreach (var seg in path.Split('/'))
            if (seg == "..")
                throw new ArgumentException("Path must not contain '..': " + path);
    }

    private static bool MissingFileData(SyncEntry? e)
        => e != null && !e.IsFolder && (string.IsNullOrEmpty(e.Sha256) || e.Size == null);

    private static bool SameContent(SyncEntry a, SyncEntry b)
        => string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase) && a.Size == b.Size;

    private static string ContentKey(SyncEntry e)
        => (e.Sha256 ?? "").ToLowerInvariant() + "|" + (e.Size ?? 0).ToString(CultureInfo.InvariantCulture);

    private static string KeyOf(string path) => path.ToLowerInvariant();

    private static string PickPath(SyncEntry? l, SyncEntry? b, SyncEntry? r)
        => l?.Path ?? r?.Path ?? b?.Path
           ?? throw new InvalidOperationException("Conflict requires at least one snapshot entry.");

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
