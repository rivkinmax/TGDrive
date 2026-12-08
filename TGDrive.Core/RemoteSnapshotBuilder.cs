using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace TGDrive.Core;

/// <summary>
/// Pure remote-state folder. Folds the append-only channel journal
/// (a sequence of ChannelRecord) into the current remote snapshot
/// (a list of SyncEntry) consumed by SyncEngine's three-way comparison.
/// REQUIREMENTS #8, #10-#13, #18. No I/O, no IStore, no async; deterministic.
///
/// Conservative decisions (sections 1 / 28):
/// - Records are processed in ascending MessageId order; the latest record wins.
/// - File identity is FileId (survives renames); folder identity is its path.
/// - Tombstone (t=x) removes the folder at the path and the file by path and,
///   when present, by file_id ("f"). It does NOT cascade into folder children:
///   every deleted child carries its own tombstone, which avoids accidentally
///   over-deleting live objects in the remote snapshot.
/// - Rebind (t=r) moves a file by file_id ("f") to the new path "p"; it is skipped
///   when the file_id is absent or unknown (cannot rebind safely).
/// - Bind marker (t=s) and unknown record types are ignored.
/// - Service metadata is read from RawJson when present; missing metadata degrades
///   gracefully (path-only tombstone, rebind skipped).
/// </summary>
public static class RemoteSnapshotBuilder
{
    public static IReadOnlyList<SyncEntry> Build(IEnumerable<ChannelRecord> records)
    {
        if (records == null) throw new ArgumentNullException(nameof(records));

        var ordered = records.OrderBy(r => r.MessageId).ToList();

        var files = new Dictionary<string, FileState>(StringComparer.Ordinal);
        var folders = new Dictionary<string, FolderState>(StringComparer.Ordinal);

        foreach (var r in ordered)
        {
            switch (r.RecordType)
            {
                case "f":
                    if (r.FileMeta != null)
                    {
                        files[r.FileMeta.FileId] = new FileState
                        {
                            Path = r.Path,
                            VersionId = r.FileMeta.VersionId,
                            Sha256 = r.FileMeta.Sha256Hex,
                            Size = r.FileMeta.Size,
                            Mtime = r.FileMeta.MtimeUnix,
                            DeviceId = r.FileMeta.DeviceId,
                            TdFileId = r.TdFileId,
                            MessageId = r.MessageId
                        };
                    }
                    break;

                case "d":
                    folders[r.Path] = new FolderState
                    {
                        Path = r.Path,
                        DeviceId = TryGetString(r.RawJson, "d"),
                        MessageId = r.MessageId
                    };
                    break;

                case "x":
                    ApplyTombstone(r, files, folders);
                    break;

                case "r":
                    ApplyRebind(r, files);
                    break;
            }
        }

        var result = new List<SyncEntry>();

        foreach (var kv in files)
        {
            var f = kv.Value;
            result.Add(new SyncEntry(
                Path: f.Path,
                FileId: kv.Key,
                VersionId: f.VersionId,
                Sha256: f.Sha256,
                Size: f.Size,
                MtimeUnix: f.Mtime,
                IsFolder: false,
                DeviceId: f.DeviceId,
                TdFileId: f.TdFileId,
                MessageId: f.MessageId));
        }

        foreach (var fo in folders.Values)
        {
            result.Add(new SyncEntry(
                Path: fo.Path,
                FileId: null,
                VersionId: null,
                Sha256: null,
                Size: null,
                MtimeUnix: null,
                IsFolder: true,
                DeviceId: fo.DeviceId,
                TdFileId: null,
                MessageId: fo.MessageId));
        }

        return result.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
    }

    private static void ApplyTombstone(
        ChannelRecord r,
        Dictionary<string, FileState> files,
        Dictionary<string, FolderState> folders)
    {
        folders.Remove(r.Path);

        var fid = TryGetString(r.RawJson, "f");
        if (!string.IsNullOrEmpty(fid))
        {
            files.Remove(fid);
        }

        var atPath = files
            .Where(kv => string.Equals(kv.Value.Path, r.Path, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in atPath)
        {
            files.Remove(key);
        }
    }

    private static void ApplyRebind(ChannelRecord r, Dictionary<string, FileState> files)
    {
        var fid = TryGetString(r.RawJson, "f");
        if (string.IsNullOrEmpty(fid)) return;
        if (!files.TryGetValue(fid, out var f)) return;

        f.Path = r.Path;
        f.MessageId = r.MessageId;
    }

    private static string? TryGetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private sealed class FileState
    {
        public string Path { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public long Mtime { get; set; }
        public string? DeviceId { get; set; }
        public int? TdFileId { get; set; }
        public long MessageId { get; set; }
    }

    private sealed class FolderState
    {
        public string Path { get; set; } = "";
        public string? DeviceId { get; set; }
        public long MessageId { get; set; }
    }
}
