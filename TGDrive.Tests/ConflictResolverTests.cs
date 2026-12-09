using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TGDrive.Core;
using Xunit;

namespace TGDrive.Tests;

public sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _now;
    public FixedTimeProvider(DateTimeOffset now) => _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
}

public sealed class ScriptedConflictResolver : IConflictResolver
{
    private readonly Queue<ConflictResolution> _responses = new();
    public List<ConflictContext> ReceivedContexts { get; } = new();

    public void Enqueue(ConflictResolution? r) => _responses.Enqueue(r!);

    public Task<ConflictResolution> ResolveAsync(ConflictContext context, CancellationToken ct)
    {
        ReceivedContexts.Add(context);
        if (_responses.Count == 0)
            return Task.FromResult(new ConflictResolution(ConflictChoice.Defer));
        return Task.FromResult(_responses.Dequeue());
    }
}

public class ConflictResolverTests
{
    private const string DeviceId = "devA";
    private const string ExpectedConflictPath = "a_конфликт_20260213_120000_devA.txt";
    private static readonly DateTimeOffset FixedNow = new(2026, 2, 13, 12, 0, 0, TimeSpan.Zero);

    private static (ConflictResolver resolver, ScriptedConflictResolver ui) Make()
    {
        var ui = new ScriptedConflictResolver();
        return (new ConflictResolver(ui, DeviceId, new FixedTimeProvider(FixedNow)), ui);
    }

    private static SyncEntry F(string path, string? fid, string? vid, string hash, long size, long mtime = 1000L)
        => new(path, fid, vid, hash, size, mtime, false);

    private static SyncEntry Remote(string path, string fid, string vid, string hash, long size,
        string dev = "devB", int tdFileId = 42, long msgId = 100L)
        => new(path, fid, vid, hash, size, 2000L, false, dev, tdFileId, msgId);

    private static SyncOperation ConflictOp(SyncConflictReason reason, SyncEntry? l, SyncEntry? b, SyncEntry? r)
        => new()
        {
            Kind = SyncOpKind.Conflict,
            Path = l?.Path ?? r?.Path ?? b?.Path ?? "x",
            Reason = reason,
            LocalState = l,
            BaseState = b,
            RemoteState = r
        };

    [Fact]
    public async Task NoConflicts_ReturnsSamePlan()
    {
        var (resolver, ui) = Make();
        var upload = new SyncOperation { Kind = SyncOpKind.Upload, Path = "a.txt" };
        var plan = new SyncPlan(new[] { upload });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        Assert.Same(plan, result);
        Assert.Empty(ui.ReceivedContexts);
    }

    [Fact]
    public async Task BothModified_KeepLocal_ProducesUpload_ChainsToRemoteHead()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothModified,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Upload, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("F", op.FileId);
        Assert.Equal("V1", op.ParentVersionId);
        Assert.False(string.IsNullOrEmpty(op.VersionId));
        Assert.NotEqual("V1", op.VersionId);
        Assert.Equal("hashL", op.Sha256);
        Assert.Equal(DeviceId, op.DeviceId);
        Assert.False(result.HasBlockingIssues);
    }

    [Fact]
    public async Task BothModified_KeepRemote_ProducesDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepRemote));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothModified,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("F", op.FileId);
        Assert.Equal("V1", op.VersionId);
        Assert.Equal("hashR", op.Sha256);
        Assert.Equal(42, op.TdFileId);
        Assert.Equal(100L, op.MessageId);
        Assert.False(result.HasBlockingIssues);
    }

    [Fact]
    public async Task BothModified_KeepBoth_ProducesUploadAndConflictDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepBoth));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothModified,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        Assert.Equal(2, result.Operations.Count);
        var upload = result.Operations.First(o => o.Kind == SyncOpKind.Upload);
        var download = result.Operations.First(o => o.Kind == SyncOpKind.Download);
        Assert.Equal("a.txt", upload.Path);
        Assert.Equal(ExpectedConflictPath, download.Path);
        Assert.Equal("F", download.FileId);
        Assert.False(result.HasBlockingIssues);
    }

    [Fact]
    public async Task BothAdded_KeepLocal_ProducesUpload_WithNewFileId()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothAdded,
            F("a.txt", null, null, "hashL", 10), null, Remote("a.txt", "G", "W1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Upload, op.Kind);
        Assert.False(string.IsNullOrEmpty(op.FileId));
        Assert.Equal("", op.ParentVersionId);
        Assert.Equal("hashL", op.Sha256);
    }

    [Fact]
    public async Task BothAdded_KeepRemote_ProducesDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepRemote));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothAdded,
            F("a.txt", null, null, "hashL", 10), null, Remote("a.txt", "G", "W1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal("G", op.FileId);
        Assert.Equal("W1", op.VersionId);
    }

    [Fact]
    public async Task BothAdded_KeepBoth_ProducesUploadAndConflictDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepBoth));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothAdded,
            F("a.txt", null, null, "hashL", 10), null, Remote("a.txt", "G", "W1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        Assert.Equal(2, result.Operations.Count);
        var upload = result.Operations.First(o => o.Kind == SyncOpKind.Upload);
        var download = result.Operations.First(o => o.Kind == SyncOpKind.Download);
        Assert.Equal("a.txt", upload.Path);
        Assert.Equal(ExpectedConflictPath, download.Path);
    }

    [Fact]
    public async Task LocalEditRemoteDelete_KeepLocal_ProducesUpload_EmptyParent()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.LocalEditRemoteDelete,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), null) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Upload, op.Kind);
        Assert.Equal("F", op.FileId);
        Assert.Equal("", op.ParentVersionId);
    }

    [Fact]
    public async Task LocalEditRemoteDelete_KeepRemote_ProducesDeleteLocal()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepRemote));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.LocalEditRemoteDelete,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), null) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.DeleteLocal, op.Kind);
        Assert.Equal("a.txt", op.Path);
    }

    [Fact]
    public async Task LocalDeleteRemoteEdit_KeepLocal_ProducesDeleteRemote()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.LocalDeleteRemoteEdit,
            null, F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.DeleteRemote, op.Kind);
        Assert.Equal("V1", op.VersionId);
        Assert.Equal(100L, op.MessageId);
    }

    [Fact]
    public async Task LocalDeleteRemoteEdit_KeepRemote_ProducesDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepRemote));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.LocalDeleteRemoteEdit,
            null, F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal("V1", op.VersionId);
    }

    [Fact]
    public async Task LocalDeleteRemoteEdit_KeepBoth_ProducesConflictDownload()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepBoth));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.LocalDeleteRemoteEdit,
            null, F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Download, op.Kind);
        Assert.Equal(ExpectedConflictPath, op.Path);
    }

    [Fact]
    public async Task Defer_ConvertsConflictToReview_AndKeepsBlocking()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.Defer));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothModified,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.True(result.HasBlockingIssues);
    }

    [Fact]
    public async Task NullResolution_ConvertsToReview()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(null);
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.BothModified,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.True(result.HasBlockingIssues);
    }

    [Fact]
    public async Task PathCaseCollision_KeepBoth_ProducesRenameLocal()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepBoth));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.PathCaseCollision,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.RenameLocal, op.Kind);
        Assert.Equal("a.txt", op.Path);
        Assert.Equal(ExpectedConflictPath, op.TargetPath);
    }

    [Fact]
    public async Task PathCaseCollision_KeepLocal_FallsBackToReview()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.PathCaseCollision,
            F("a.txt", null, null, "hashL", 10), F("a.txt", "F", "V0", "hashB", 5), Remote("a.txt", "F", "V1", "hashR", 7)) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.True(result.HasBlockingIssues);
    }

    [Fact]
    public async Task MissingHash_AnyChoice_ProducesReview()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.MissingHash,
            F("a.txt", null, null, "hashL", 10), null, null) });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.True(result.HasBlockingIssues);
    }

    [Fact]
    public async Task FolderNotEmpty_AnyChoice_ProducesReview()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepRemote));
        var plan = new SyncPlan(new[] { ConflictOp(SyncConflictReason.FolderNotEmpty,
            null, null, null) with { IsFolder = true } });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var op = Assert.Single(result.Operations);
        Assert.Equal(SyncOpKind.Review, op.Kind);
        Assert.True(result.HasBlockingIssues);
    }

    [Fact]
    public async Task Operations_AreOrderedByPhase()
    {
        var (resolver, ui) = Make();
        ui.Enqueue(new ConflictResolution(ConflictChoice.KeepLocal));
        var conflict = ConflictOp(SyncConflictReason.BothModified,
            F("b.txt", null, null, "hashL", 10), F("b.txt", "F", "V0", "hashB", 5), Remote("b.txt", "F", "V1", "hashR", 7));
        var deleteLocal = new SyncOperation { Kind = SyncOpKind.DeleteLocal, Path = "a.txt" };
        var createFolder = new SyncOperation { Kind = SyncOpKind.CreateFolderLocal, Path = "folder", IsFolder = true };
        var plan = new SyncPlan(new[] { conflict, deleteLocal, createFolder });
        var result = await resolver.ResolveAsync(plan, CancellationToken.None);
        var kinds = result.Operations.Select(o => o.Kind).ToArray();
        Assert.Equal(
            new[] { SyncOpKind.CreateFolderLocal, SyncOpKind.Upload, SyncOpKind.DeleteLocal },
            kinds);
    }
}
