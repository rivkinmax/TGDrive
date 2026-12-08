using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using TGDrive.Core;
using Xunit;

namespace TGDrive.Tests;

public class RemoteSnapshotBuilderTests
{
    private static ChannelRecord File(
        long messageId, string path, string fileId, string versionId,
        string parentVersionId = "", string sha = "abc", long size = 1,
        long mtime = 100, string device = "dev1", int? tdFileId = 1)
    {
        return new ChannelRecord
        {
            MessageId = messageId,
            RecordType = "f",
            Path = path,
            FileMeta = new FileMetadata(fileId, versionId, parentVersionId, sha, size, mtime, device),
            TdFileId = tdFileId,
            RawJson = default
        };
    }

    private static ChannelRecord Service(long messageId, string type, string path, string? fileId = null, string? device = null)
    {
        var obj = new Dictionary<string, object?> { ["v"] = 1, ["t"] = type, ["p"] = path };
        if (fileId != null) obj["f"] = fileId;
        if (device != null) obj["d"] = device;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(obj));
        return new ChannelRecord
        {
            MessageId = messageId,
            RecordType = type,
            Path = path,
            FileMeta = null,
            TdFileId = null,
            RawJson = doc.RootElement.Clone()
        };
    }

    private static ChannelRecord ServiceNoJson(long messageId, string type, string path)
    {
        return new ChannelRecord
        {
            MessageId = messageId,
            RecordType = type,
            Path = path,
            FileMeta = null,
            TdFileId = null,
            RawJson = default
        };
    }

    [Fact]
    public void Build_NullInput_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => RemoteSnapshotBuilder.Build(null!));
    }

    [Fact]
    public void Build_EmptyJournal_ReturnsEmpty()
    {
        var result = RemoteSnapshotBuilder.Build(Array.Empty<ChannelRecord>());
        Assert.Empty(result);
    }

    [Fact]
    public void Build_SingleFile_MapsAllFields()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(10, "dir/a.txt", "F1", "V1", sha: "deadbeef", size: 42, mtime: 1700000000, device: "devA", tdFileId: 7)
        });
        var e = Assert.Single(result);
        Assert.Equal("dir/a.txt", e.Path);
        Assert.Equal("F1", e.FileId);
        Assert.Equal("V1", e.VersionId);
        Assert.Equal("deadbeef", e.Sha256);
        Assert.Equal(42L, e.Size);
        Assert.Equal(1700000000L, e.MtimeUnix);
        Assert.False(e.IsFolder);
        Assert.Equal("devA", e.DeviceId);
        Assert.Equal(7, e.TdFileId);
        Assert.Equal(10L, e.MessageId);
    }

    [Fact]
    public void Build_SingleFolder_MapsFolderFields()
    {
        var result = RemoteSnapshotBuilder.Build(new[] { Service(5, "d", "dir", device: "devB") });
        var e = Assert.Single(result);
        Assert.Equal("dir", e.Path);
        Assert.True(e.IsFolder);
        Assert.Null(e.FileId);
        Assert.Null(e.VersionId);
        Assert.Null(e.Sha256);
        Assert.Null(e.Size);
        Assert.Null(e.MtimeUnix);
        Assert.Equal("devB", e.DeviceId);
        Assert.Null(e.TdFileId);
        Assert.Equal(5L, e.MessageId);
    }

    [Fact]
    public void Build_FileVersionChain_HeadWins()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V1", sha: "h1", size: 1),
            File(2, "a.txt", "F", "V2", parentVersionId: "V1", sha: "h2", size: 2)
        });
        var e = Assert.Single(result);
        Assert.Equal("V2", e.VersionId);
        Assert.Equal("h2", e.Sha256);
        Assert.Equal(2L, e.Size);
        Assert.Equal(2L, e.MessageId);
    }

    [Fact]
    public void Build_UnsortedInput_HeadWinsByMessageId()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(2, "a.txt", "F", "V2", parentVersionId: "V1", sha: "h2"),
            File(1, "a.txt", "F", "V1", sha: "h1")
        });
        var e = Assert.Single(result);
        Assert.Equal("V2", e.VersionId);
        Assert.Equal("h2", e.Sha256);
    }

    [Fact]
    public void Build_MultipleObjects_SortedByPathOrdinal()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "b.txt", "FB", "VB"),
            File(2, "a.txt", "FA", "VA"),
            Service(3, "d", "z")
        });
        Assert.Equal(new[] { "a.txt", "b.txt", "z" }, result.Select(e => e.Path).ToArray());
    }

    [Fact]
    public void Build_TombstoneByPath_RemovesFile()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V"),
            Service(2, "x", "a.txt", fileId: "F")
        });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_TombstoneByFileId_RemovesFileEvenIfPathDiffers()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V"),
            Service(2, "x", "other.txt", fileId: "F")
        });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_Tombstone_RemovesFolder()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            Service(1, "d", "dir"),
            Service(2, "x", "dir")
        });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_Tombstone_DoesNotCascadeToChildren()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            Service(1, "d", "docs"),
            File(2, "docs/a.txt", "F", "V"),
            Service(3, "x", "docs")
        });
        var e = Assert.Single(result);
        Assert.Equal("docs/a.txt", e.Path);
        Assert.False(e.IsFolder);
        Assert.DoesNotContain(result, x => x.Path == "docs");
    }

    [Fact]
    public void Build_TombstoneWithoutRawJson_RemovesByPathFallback()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V"),
            ServiceNoJson(2, "x", "a.txt")
        });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_Rebind_MovesFile_KeepsIdentity()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "old.txt", "F", "V"),
            Service(2, "r", "new.txt", fileId: "F")
        });
        var e = Assert.Single(result);
        Assert.Equal("new.txt", e.Path);
        Assert.Equal("F", e.FileId);
        Assert.Equal("V", e.VersionId);
        Assert.Equal(2L, e.MessageId);
    }

    [Fact]
    public void Build_RebindWithoutFileId_Skipped()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "old.txt", "F", "V"),
            Service(2, "r", "new.txt")
        });
        var e = Assert.Single(result);
        Assert.Equal("old.txt", e.Path);
    }

    [Fact]
    public void Build_RebindUnknownFileId_Skipped()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "old.txt", "F", "V"),
            Service(2, "r", "new.txt", fileId: "UNKNOWN")
        });
        var e = Assert.Single(result);
        Assert.Equal("old.txt", e.Path);
    }

    [Fact]
    public void Build_RebindWithoutRawJson_Skipped()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "old.txt", "F", "V"),
            ServiceNoJson(2, "r", "new.txt")
        });
        var e = Assert.Single(result);
        Assert.Equal("old.txt", e.Path);
    }

    [Fact]
    public void Build_FileRecreatedAfterTombstone_Resurrected()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V1"),
            Service(2, "x", "a.txt", fileId: "F"),
            File(3, "a.txt", "F", "V2")
        });
        var e = Assert.Single(result);
        Assert.Equal("V2", e.VersionId);
    }

    [Fact]
    public void Build_BindMarker_Ignored()
    {
        var result = RemoteSnapshotBuilder.Build(new[] { Service(1, "s", "") });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_UnknownRecordType_Ignored()
    {
        var result = RemoteSnapshotBuilder.Build(new[] { Service(1, "z", "x") });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_FileWithNullMeta_Ignored()
    {
        var rec = new ChannelRecord { MessageId = 1, RecordType = "f", Path = "a.txt", FileMeta = null, RawJson = default };
        var result = RemoteSnapshotBuilder.Build(new[] { rec });
        Assert.Empty(result);
    }

    [Fact]
    public void Build_DeterministicOutputOrder()
    {
        var input = new[]
        {
            File(1, "b.txt", "FB", "VB"),
            File(2, "a.txt", "FA", "VA"),
            Service(3, "d", "c")
        };
        var first = RemoteSnapshotBuilder.Build(input).Select(e => e.Path).ToArray();
        var second = RemoteSnapshotBuilder.Build(input).Select(e => e.Path).ToArray();
        Assert.Equal(first, second);
        Assert.Equal(new[] { "a.txt", "b.txt", "c" }, first);
    }

    [Fact]
    public void Build_CaseSensitivePaths_BothKept()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            Service(1, "d", "Doc"),
            Service(2, "d", "doc")
        });
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Build_NestedFolderAndFile_BothPresent()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            Service(1, "d", "sub"),
            File(2, "sub/c.txt", "F", "V")
        });
        Assert.Equal(2, result.Count);
        Assert.Contains(result, e => e.Path == "sub" && e.IsFolder);
        Assert.Contains(result, e => e.Path == "sub/c.txt" && !e.IsFolder);
    }

    [Fact]
    public void Build_TombstoneAfterVersionChain_RemovesHead()
    {
        var result = RemoteSnapshotBuilder.Build(new[]
        {
            File(1, "a.txt", "F", "V1"),
            File(2, "a.txt", "F", "V2", parentVersionId: "V1"),
            Service(3, "x", "a.txt", fileId: "F")
        });
        Assert.Empty(result);
    }
}
