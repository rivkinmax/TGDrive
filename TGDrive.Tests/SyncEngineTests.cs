using System;
using System.Collections.Generic;
using System.Linq;
using TGDrive.Core;
using Xunit;

namespace TGDrive.Tests;

public class SyncEngineTests
{
    private static readonly string H1 = new string('a', 64);
    private static readonly string H2 = new string('b', 64);
    private static readonly string H3 = new string('c', 64);

    private static SyncPlan Plan(
        IReadOnlyList<SyncEntry>? local = null,
        IReadOnlyList<SyncEntry>? baseSnapshot = null,
        IReadOnlyList<SyncEntry>? remote = null)
    {
        var engine = new SyncEngine("dev-test");
        return engine.BuildPlan(
            local ?? Array.Empty<SyncEntry>(),
            baseSnapshot ?? Array.Empty<SyncEntry>(),
            remote ?? Array.Empty<SyncEntry>());
    }

    private static SyncEntry FileEntry(
        string path,
        string? sha,
        long? size = 1,
        string? fileId = null,
        string? versionId = null,
        long? mtime = 100,
        string? device = null,
        int? tdFileId = null,
        long? messageId = null)
        => new SyncEntry(path, fileId, versionId, sha, size, mtime, false, device, tdFileId, messageId);

    private static SyncEntry FolderEntry(string path, string? fileId = null, string? versionId = null)
        => new SyncEntry(path, fileId, versionId, null, null, null, true);

    // ---- three-way matrix: files ----

    [Fact]
    public void RemoteOnly_File_ProducesDownload()
    {
        var r = FileEntry("a.txt", H1, 10, "fid", "vid", 5, "remote-dev", 123, 42);
        var plan = Plan(remote: new[] { r });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("vid", op.VersionId);
        Assert.Equal(H1, op.Sha256);
        Assert.Equal(10, op.Size);
        Assert.Equal(5, op.MtimeUnix);
        Assert.Equal("remote-dev", op.DeviceId);
        Assert.Equal(123, op.TdFileId);
        Assert.Equal(42, op.MessageId);
        Assert.Same(r, op.RemoteState);
    }

    [Fact]
    public void LocalOnly_File_ProducesUpload_WithNewIds()
    {
        var l = FileEntry("a.txt", H1, 10, mtime: 7);
        var plan = Plan(local: new[] { l });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Upload, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("", op.ParentVersionId);
        Assert.Equal("dev-test", op.DeviceId);
        Assert.Equal(H1, op.Sha256);
        Assert.Equal(10, op.Size);
        Assert.Equal(7, op.MtimeUnix);
        Assert.NotNull(op.FileId);
        Assert.NotNull(op.VersionId);
        Assert.Equal(22, op.FileId!.Length);
        Assert.Equal(22, op.VersionId!.Length);
        Assert.NotEqual(op.FileId, op.VersionId);
        Assert.Same(l, op.LocalState);
    }

    [Fact]
    public void LocalAndBase_RemoteAbsent_Unchanged_ProducesDeleteLocal()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.DeleteLocal, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("fid", op.FileId);
        Assert.Equal(H1, op.Sha256);
    }

    [Fact]
    public void LocalAndBase_RemoteAbsent_LocalChanged_ProducesConflict()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H2, 10, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.LocalEditRemoteDelete, op.Reason);
        Assert.NotNull(op.LocalState);
        Assert.NotNull(op.BaseState);
        Assert.Null(op.RemoteState);
    }

    [Fact]
    public void BaseAndRemote_LocalAbsent_Unchanged_ProducesDeleteRemote()
    {
        var plan = Plan(
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H1, 10, "fid", "v1", messageId: 9) });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.DeleteRemote, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("v1", op.VersionId);
        Assert.Equal(9, op.MessageId);
    }

    [Fact]
    public void BaseAndRemote_LocalAbsent_RemoteChanged_ProducesConflict()
    {
        var plan = Plan(
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H2, 10, "fid", "v2") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.LocalDeleteRemoteEdit, op.Reason);
        Assert.Null(op.LocalState);
        Assert.NotNull(op.BaseState);
        Assert.NotNull(op.RemoteState);
    }

    [Fact]
    public void LocalAndRemote_NoBase_Equal_ProducesAdopt()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H1, 10) },
            remote: new[] { FileEntry("a.txt", H1, 10, "fid", "vid") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Adopt, op.Kind);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("vid", op.VersionId);
        Assert.Equal(H1, op.Sha256);
        Assert.Equal(10, op.Size);
    }

    [Fact]
    public void LocalAndRemote_NoBase_Different_ProducesConflict()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H1, 10) },
            remote: new[] { FileEntry("a.txt", H2, 10, "fid", "vid") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.BothAdded, op.Reason);
    }

    [Fact]
    public void AllThreeEqual_ProducesNoop()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });

        Assert.Empty(plan.Operations);
        Assert.False(plan.HasBlockingIssues);
    }

    [Fact]
    public void LocalEqualsBase_RemoteChanged_ProducesDownload()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H2, 11, "fid", "v2") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal("v2", op.VersionId);
        Assert.Equal(H2, op.Sha256);
        Assert.Equal(11, op.Size);
    }

    [Fact]
    public void LocalChanged_BaseEqualsRemote_ProducesUpload_WithRemoteHeadParent()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H2, 11, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Upload, op.Kind);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("v1", op.ParentVersionId);
        Assert.Equal("dev-test", op.DeviceId);
        Assert.NotNull(op.VersionId);
        Assert.NotEqual("v1", op.VersionId);
        Assert.Equal(H2, op.Sha256);
    }

    [Fact]
    public void BothChanged_Converged_ProducesAdopt()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H2, 11, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H2, 11, "fid", "v2") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Adopt, op.Kind);
        Assert.Equal("v2", op.VersionId);
        Assert.Equal(H2, op.Sha256);
    }

    [Fact]
    public void BothChanged_Different_ProducesConflict()
    {
        var plan = Plan(
            local: new[] { FileEntry("a.txt", H2, 11, "fid") },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H3, 12, "fid", "v3") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.BothModified, op.Reason);
        Assert.True(plan.HasBlockingIssues);
    }

    [Fact]
    public void BaseOnly_ProducesForgetBase()
    {
        var plan = Plan(baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.ForgetBase, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("v1", op.VersionId);
    }

    // ---- folders ----

    [Fact]
    public void RemoteFolderOnly_ProducesCreateFolderLocal()
    {
        var plan = Plan(remote: new[] { FolderEntry("docs") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.CreateFolderLocal, op.Kind);
        Assert.Equal("docs", op.Path);
        Assert.True(op.IsFolder);
    }

    [Fact]
    public void LocalFolderOnly_ProducesCreateFolderRemote()
    {
        var plan = Plan(local: new[] { FolderEntry("docs") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.CreateFolderRemote, op.Kind);
        Assert.Equal("docs", op.Path);
        Assert.True(op.IsFolder);
    }

    [Fact]
    public void AllFoldersPresent_ProducesNoop()
    {
        var plan = Plan(
            local: new[] { FolderEntry("docs") },
            baseSnapshot: new[] { FolderEntry("docs") },
            remote: new[] { FolderEntry("docs") });

        Assert.Empty(plan.Operations);
    }

    [Fact]
    public void RemoteFolderDeleted_EmptyLocalFolder_ProducesDeleteFolderLocal()
    {
        var plan = Plan(
            local: new[] { FolderEntry("docs") },
            baseSnapshot: new[] { FolderEntry("docs") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.DeleteFolderLocal, op.Kind);
        Assert.True(op.IsFolder);
    }

    [Fact]
    public void LocalFolderDeleted_EmptyRemoteFolder_ProducesDeleteFolderRemote()
    {
        var plan = Plan(
            baseSnapshot: new[] { FolderEntry("docs") },
            remote: new[] { FolderEntry("docs") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.DeleteFolderRemote, op.Kind);
        Assert.True(op.IsFolder);
    }

    [Fact]
    public void RemoteFolderDeleted_SurvivingLocalFile_ProducesReview()
    {
        var plan = Plan(
            local: new[] { FolderEntry("docs"), FileEntry("docs/a.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FolderEntry("docs"), FileEntry("docs/a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("docs/a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.Equal(SyncConflictReason.FolderNotEmpty, op.Reason);
        Assert.Equal("docs", op.Path);
    }

    [Fact]
    public void LocalFolderDeleted_SurvivingRemoteFile_ProducesReview()
    {
        var plan = Plan(
            local: new[] { FileEntry("docs/a.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FolderEntry("docs"), FileEntry("docs/a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FolderEntry("docs"), FileEntry("docs/a.txt", H1, 10, "fid", "v1") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.Equal(SyncConflictReason.FolderNotEmpty, op.Reason);
        Assert.Equal("docs", op.Path);
    }

    [Fact]
    public void NestedFolderDeletes_ChildrenBeforeParents()
    {
        var plan = Plan(
            baseSnapshot: new[] { FolderEntry("a"), FolderEntry("a/b") },
            remote: new[] { FolderEntry("a"), FolderEntry("a/b") });

        Assert.True(plan.Operations.Count == 2, "Expected two folder deletes.");
        Assert.Equal(SyncOpKind.DeleteFolderRemote, plan.Operations[0].Kind);
        Assert.Equal("a/b", plan.Operations[0].Path);
        Assert.Equal(SyncOpKind.DeleteFolderRemote, plan.Operations[1].Kind);
        Assert.Equal("a", plan.Operations[1].Path);
    }

    [Fact]
    public void NestedFolderCreates_ParentsBeforeChildren()
    {
        var plan = Plan(remote: new[] { FolderEntry("a"), FolderEntry("a/b") });

        Assert.True(plan.Operations.Count == 2, "Expected two folder creates.");
        Assert.Equal(SyncOpKind.CreateFolderLocal, plan.Operations[0].Kind);
        Assert.Equal("a", plan.Operations[0].Path);
        Assert.Equal(SyncOpKind.CreateFolderLocal, plan.Operations[1].Kind);
        Assert.Equal("a/b", plan.Operations[1].Path);
    }

    // ---- conservative guards ----

    [Fact]
    public void PathCaseCollision_WithinSnapshot_ProducesConflict()
    {
        var plan = Plan(local: new[]
        {
            FileEntry("A.txt", H1, 10),
            FileEntry("a.txt", H2, 10)
        });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.PathCaseCollision, op.Reason);
        Assert.NotNull(op.Details);
        Assert.Contains("A.txt", op.Details);
        Assert.Contains("a.txt", op.Details);
    }

    [Fact]
    public void PathCasingDifference_AcrossSides_IsNotCollision()
    {
        var plan = Plan(
            local: new[] { FileEntry("A.txt", H1, 10) },
            baseSnapshot: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("a.txt", H1, 10, "fid", "v1") });

        Assert.Empty(plan.Operations);
    }

    [Fact]
    public void MissingHash_ProducesReview()
    {
        var plan = Plan(local: new[] { FileEntry("a.txt", null, 10) });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.Equal(SyncConflictReason.MissingHash, op.Reason);
    }

    [Fact]
    public void MissingSize_ProducesReview()
    {
        var plan = Plan(local: new[] { FileEntry("a.txt", H1, null) });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.Equal(SyncConflictReason.MissingHash, op.Reason);
    }

    [Fact]
    public void TypeMismatch_FolderVsFile_ProducesConflict()
    {
        var plan = Plan(
            local: new[] { FolderEntry("a") },
            remote: new[] { FileEntry("a", H1, 10, "fid", "vid") });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.Conflict, op.Kind);
        Assert.Equal(SyncConflictReason.BothModified, op.Reason);
        Assert.NotNull(op.Details);
        Assert.Contains("Type mismatch", op.Details);
    }

    // ---- rename detection ----

    [Fact]
    public void LocalRename_OneToOne_ProducesRenameRemote()
    {
        var plan = Plan(
            local: new[] { FileEntry("new.txt", H1, 10) },
            baseSnapshot: new[] { FileEntry("old.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("old.txt", H1, 10, "fid", "v1", messageId: 10) });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.RenameRemote, op.Kind);
        Assert.Equal("old.txt", op.Path);
        Assert.Equal("new.txt", op.TargetPath);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("v1", op.VersionId);
        Assert.Equal(10, op.MessageId);
        Assert.Equal("dev-test", op.DeviceId);
    }

    [Fact]
    public void LocalRename_Ambiguous_FallsBackToDeleteAndUpload()
    {
        var plan = Plan(
            local: new[] { FileEntry("new1.txt", H1, 10), FileEntry("new2.txt", H1, 10) },
            baseSnapshot: new[]
            {
                FileEntry("old1.txt", H1, 10, "fid1", "v1"),
                FileEntry("old2.txt", H1, 10, "fid2", "v2")
            },
            remote: new[]
            {
                FileEntry("old1.txt", H1, 10, "fid1", "v1"),
                FileEntry("old2.txt", H1, 10, "fid2", "v2")
            });

        Assert.True(plan.Operations.Count == 4, "Expected fallback delete+upload pairs.");
        Assert.True(plan.Operations.Count(o => o.Kind == SyncOpKind.DeleteRemote) == 2);
        Assert.True(plan.Operations.Count(o => o.Kind == SyncOpKind.Upload) == 2);
        Assert.DoesNotContain(plan.Operations, o => o.Kind == SyncOpKind.RenameRemote);
    }

    [Fact]
    public void RemoteRename_OneToOne_ProducesRenameLocal()
    {
        var plan = Plan(
            local: new[] { FileEntry("old.txt", H1, 10, "fid") },
            baseSnapshot: new[] { FileEntry("old.txt", H1, 10, "fid", "v1") },
            remote: new[] { FileEntry("new.txt", H1, 10, "fid", "v2", tdFileId: 5, messageId: 20) });
        var op = plan.Operations.Single();

        Assert.Equal(SyncOpKind.RenameLocal, op.Kind);
        Assert.Equal("old.txt", op.Path);
        Assert.Equal("new.txt", op.TargetPath);
        Assert.Equal("fid", op.FileId);
        Assert.Equal("v2", op.VersionId);
        Assert.Equal(5, op.TdFileId);
        Assert.Equal(20, op.MessageId);
    }

    // ---- parent folders and ordering ----

    [Fact]
    public void RemoteOnly_NestedFile_CreatesParentFolders()
    {
        var plan = Plan(remote: new[] { FileEntry("a/b/c.txt", H1, 10, "fid", "v1") });

        Assert.True(plan.Operations.Count == 3, "Expected two folder creates and one download.");
        Assert.Equal(new[] { "a", "a/b", "a/b/c.txt" }, plan.Operations.Select(o => o.Path).ToArray());
        Assert.Equal(SyncOpKind.CreateFolderLocal, plan.Operations[0].Kind);
        Assert.Equal(SyncOpKind.CreateFolderLocal, plan.Operations[1].Kind);
        Assert.Equal(SyncOpKind.Download, plan.Operations[2].Kind);
    }

    [Fact]
    public void BuildPlan_IsDeterministic_InOperationShape()
    {
        var local = new[] { FileEntry("b.txt", H1, 10), FileEntry("a.txt", H1, 10) };
        var plan1 = Plan(local: local);
        var plan2 = Plan(local: local);

        var shape1 = plan1.Operations.Select(o => (o.Kind, o.Path, o.TargetPath, o.Reason)).ToArray();
        var shape2 = plan2.Operations.Select(o => (o.Kind, o.Path, o.TargetPath, o.Reason)).ToArray();

        Assert.Equal(shape1, shape2);
        Assert.Equal(new[] { "a.txt", "b.txt" }, plan1.Operations.Select(o => o.Path).ToArray());
    }

    // ---- validation ----

    [Fact]
    public void Constructor_RejectsInvalidDeviceId()
    {
        Assert.Throws<ArgumentException>(() => new SyncEngine(null!));
        Assert.Throws<ArgumentException>(() => new SyncEngine(""));
        Assert.Throws<ArgumentException>(() => new SyncEngine(" "));
    }

    [Fact]
    public void BuildPlan_RejectsNullSnapshots()
    {
        var engine = new SyncEngine("dev-test");
        var empty = Array.Empty<SyncEntry>();

        Assert.Throws<ArgumentNullException>(() => engine.BuildPlan(null!, empty, empty));
        Assert.Throws<ArgumentNullException>(() => engine.BuildPlan(empty, null!, empty));
        Assert.Throws<ArgumentNullException>(() => engine.BuildPlan(empty, empty, null!));
    }

    [Fact]
    public void BuildPlan_RejectsInvalidPaths()
    {
        var engine = new SyncEngine("dev-test");
        var empty = Array.Empty<SyncEntry>();

        Assert.Throws<ArgumentException>(() => engine.BuildPlan(new[] { FileEntry("/a.txt", H1) }, empty, empty));
        Assert.Throws<ArgumentException>(() => engine.BuildPlan(new[] { FileEntry("a/../b.txt", H1) }, empty, empty));
    }
}

