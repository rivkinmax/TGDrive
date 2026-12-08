using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TGDrive.Core;
using Xunit;

namespace TGDrive.Tests;

public class OutboxWorkerTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static long NowSec => Now.ToUnixTimeSeconds();

    private static OutboxPacingSettings Settings(int successDelayMs = 1, int errorPauseMs = 50) => new OutboxPacingSettings
    {
        DelayAfterSuccessMs = successDelayMs,
        IdlePollIntervalMs = 1,
        GlobalPauseAfterFloodWaitMs = 1000,
        GlobalPauseAfterConsecutiveErrorsMs = errorPauseMs,
        MaxConsecutiveErrors = 5,
        RetryBackoffBaseMs = 5000,
        RetryBackoffMaxMs = 300000,
        SlowdownFactor = 2.0,
        MaxDelayAfterSuccessMs = 60000,
        JitterMs = 0
    };

    private static (OutboxWorker Worker, OutboxFakeStore Store, ScriptedHandler Handler) Create(
        Func<QueueItem, OutboxResult> script, OutboxPacingSettings? settings = null)
    {
        var time = new FrozenTimeProvider(Now);
        var store = new OutboxFakeStore(time);
        var handler = new ScriptedHandler(script);
        var worker = new OutboxWorker(store, handler, settings ?? Settings(), time);
        return (worker, store, handler);
    }

    private static async Task RunUntilAsync(OutboxWorker worker, Func<bool> condition, int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource();
        var run = worker.RunAsync(cts.Token);
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(5);
        }
        cts.Cancel();
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
        }
        Assert.True(condition(), "Expected condition was not reached before timeout.");
    }

    [Fact]
    public async Task Success_DeletesQueueItem()
    {
        var (worker, store, handler) = Create(_ => OutboxResult.Success);
        var item = store.Add("a.txt");
        await RunUntilAsync(worker, () => store.Deletes.Count >= 1);
        Assert.Equal(new[] { item.Id }, store.Deletes.ToArray());
        Assert.Empty(store.Updates);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Success_ResetsErrorCounterAndPacing()
    {
        var (worker, store, _) = Create(i => i.Path == "a.txt" ? OutboxResult.Transient("net down") : OutboxResult.Success);
        store.Add("a.txt");
        store.Add("b.txt");
        await RunUntilAsync(worker, () => store.Deletes.Count >= 1);
        Assert.Equal(0, worker.ConsecutiveTransientErrors);
        Assert.Equal(1, worker.CurrentDelayAfterSuccessMs);
    }

    [Fact]
    public async Task PermanentFailure_MarksFailedAndStopsRetrying()
    {
        var (worker, store, handler) = Create(_ => OutboxResult.Failure("bad type"));
        var item = store.Add("a.txt", "unknown-type");
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal(item.Id, u.Id);
        Assert.Equal("failed", u.Status);
        Assert.Equal(0, u.RetryCount);
        Assert.Null(u.NextRetryAt);
        Assert.Equal("bad type", u.ErrorMessage);
        Assert.Empty(store.Deletes);
        Assert.Equal(0, store.PendingCount);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Transient_KeepsPendingWithBackoffAndErrorMessage()
    {
        var (worker, store, _) = Create(_ => OutboxResult.Transient("network unreachable"));
        store.Add("a.txt");
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal("pending", u.Status);
        Assert.Equal(1, u.RetryCount);
        Assert.Equal(NowSec + 5, u.NextRetryAt);
        Assert.Equal("network unreachable", u.ErrorMessage);
        Assert.Equal(1, worker.ConsecutiveTransientErrors);
    }

    [Fact]
    public async Task Transient_BackoffGrowsExponentially()
    {
        var (worker, store, _) = Create(_ => OutboxResult.Transient("busy"));
        store.Add("a.txt", "upload", 2);
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal(3, u.RetryCount);
        Assert.Equal(NowSec + 20, u.NextRetryAt);
    }

    [Fact]
    public async Task Transient_BackoffIsCapped()
    {
        var (worker, store, _) = Create(_ => OutboxResult.Transient("busy"));
        store.Add("a.txt", "upload", 10);
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal(11, u.RetryCount);
        Assert.Equal(NowSec + 300, u.NextRetryAt);
    }

    [Fact]
    public async Task FloodWait_SetsGlobalPauseExactRetryAndSlowsPacing()
    {
        var (worker, store, _) = Create(_ => OutboxResult.RetryAfter(30, "FLOOD_WAIT_30"), Settings(1000));
        store.Add("a.txt");
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal("pending", u.Status);
        Assert.Equal(1, u.RetryCount);
        Assert.Equal(NowSec + 31, u.NextRetryAt);
        Assert.Equal("FLOOD_WAIT_30", u.ErrorMessage);
        Assert.Equal(Now.AddSeconds(31), worker.GlobalPauseUntil);
        Assert.Equal(2000, worker.CurrentDelayAfterSuccessMs);
    }

    [Fact]
    public async Task FloodWait_BlocksWholeQueueDuringPause()
    {
        var (worker, store, handler) = Create(i => i.Path == "a.txt" ? OutboxResult.RetryAfter(30) : OutboxResult.Success);
        store.Add("a.txt");
        store.Add("b.txt");
        await RunUntilAsync(worker, () => store.Updates.Count >= 1);
        Assert.Equal(1, handler.CallCount);
        Assert.Empty(store.Deletes);
    }

    [Fact]
    public async Task FiveTransientErrors_SetGlobalPauseAndKeepCounter()
    {
        var (worker, store, _) = Create(_ => OutboxResult.Transient("offline"));
        for (int i = 0; i < 5; i++)
        {
            store.Add("f" + i + ".txt");
        }
        await RunUntilAsync(worker, () => store.Updates.Count >= 5);
        Assert.Equal(5, worker.ConsecutiveTransientErrors);
        Assert.Equal(Now.AddMilliseconds(50), worker.GlobalPauseUntil);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, store.Updates.Select(u => u.Id).ToArray());
    }

    [Fact]
    public async Task HandlerException_IsTreatedAsTransientAndLoopSurvives()
    {
        var (worker, store, _) = Create(i => i.Path == "a.txt" ? throw new InvalidOperationException("boom") : OutboxResult.Success);
        store.Add("a.txt");
        store.Add("b.txt");
        await RunUntilAsync(worker, () => store.Deletes.Count >= 1);
        var u = Assert.Single(store.Updates);
        Assert.Equal("pending", u.Status);
        Assert.Equal(1, u.RetryCount);
        Assert.Contains("boom", u.ErrorMessage ?? string.Empty);
        Assert.Equal(0, worker.ConsecutiveTransientErrors);
    }

    [Fact]
    public async Task EmptyQueue_IdlesWithoutCallingHandler()
    {
        var (worker, store, handler) = Create(_ => OutboxResult.Success);
        using var cts = new CancellationTokenSource();
        var run = worker.RunAsync(cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, handler.CallCount);
        Assert.Empty(store.Updates);
    }

    [Fact]
    public async Task RunAsync_IsNotReentrant()
    {
        var (worker, _, _) = Create(_ => OutboxResult.Success);
        using var cts = new CancellationTokenSource();
        var run = worker.RunAsync(cts.Token);
        await Task.Delay(20);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync(cts.Token));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Cancellation_AllowsRestart()
    {
        var (worker, store, handler) = Create(_ => OutboxResult.Success);
        using (var cts = new CancellationTokenSource())
        {
            var run = worker.RunAsync(cts.Token);
            await Task.Delay(20);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        store.Add("a.txt");
        await RunUntilAsync(worker, () => store.Deletes.Count >= 1);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task OperationsRunSequentially()
    {
        var (worker, store, handler) = Create(_ => OutboxResult.Success);
        for (int i = 0; i < 5; i++)
        {
            store.Add("s" + i + ".txt");
        }
        await RunUntilAsync(worker, () => store.Deletes.Count >= 5);
        Assert.Equal(1, handler.MaxInFlight);
        Assert.Equal(new[] { "s0.txt", "s1.txt", "s2.txt", "s3.txt", "s4.txt" }, handler.Calls.ToArray());
    }

    [Fact]
    public void Constructor_RejectsInvalidSettings()
    {
        var time = new FrozenTimeProvider(Now);
        var store = new OutboxFakeStore(time);
        var handler = new ScriptedHandler(_ => OutboxResult.Success);
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { IdlePollIntervalMs = 0 }, time));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { MaxConsecutiveErrors = 0 }, time));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { RetryBackoffMaxMs = 1 }, time));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { SlowdownFactor = 0.5 }, time));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { JitterMs = -1 }, time));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWorker(store, handler, Settings() with { MaxDelayAfterSuccessMs = 0 }, time));
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        var time = new FrozenTimeProvider(Now);
        var store = new OutboxFakeStore(time);
        var handler = new ScriptedHandler(_ => OutboxResult.Success);
        Assert.Throws<ArgumentNullException>(() => new OutboxWorker(null!, handler, Settings(), time));
        Assert.Throws<ArgumentNullException>(() => new OutboxWorker(store, null!, Settings(), time));
        Assert.Throws<ArgumentNullException>(() => new OutboxWorker(store, handler, null!, time));
        Assert.Throws<ArgumentNullException>(() => new OutboxWorker(store, handler, Settings(), null!));
    }

    private sealed class FrozenTimeProvider : TimeProvider
    {
        private long _ticks;

        public FrozenTimeProvider(DateTimeOffset start)
        {
            _ticks = start.UtcTicks;
        }

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new SystemTimerAdapter(callback, state, dueTime, period);
    }

    private sealed class SystemTimerAdapter : ITimer
    {
        private readonly Timer _timer;

        public SystemTimerAdapter(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new Timer(callback, state, dueTime, period);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _timer.Change(dueTime, period);

        public void Dispose() => _timer.Dispose();

        public ValueTask DisposeAsync()
        {
            _timer.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedHandler : IOutboxHandler
    {
        private readonly object _gate = new object();
        private readonly Func<QueueItem, OutboxResult> _script;
        private readonly List<string> _calls = new List<string>();
        private int _inFlight;
        private int _maxInFlight;

        public ScriptedHandler(Func<QueueItem, OutboxResult> script)
        {
            _script = script;
        }

        public int CallCount
        {
            get { lock (_gate) { return _calls.Count; } }
        }

        public int MaxInFlight
        {
            get { lock (_gate) { return _maxInFlight; } }
        }

        public IReadOnlyList<string> Calls
        {
            get { lock (_gate) { return _calls.ToArray(); } }
        }

        public async Task<OutboxResult> HandleAsync(QueueItem item, CancellationToken ct)
        {
            lock (_gate)
            {
                _calls.Add(item.Path);
                _inFlight++;
                if (_inFlight > _maxInFlight)
                {
                    _maxInFlight = _inFlight;
                }
            }
            try
            {
                await Task.Delay(5, ct);
                return _script(item);
            }
            finally
            {
                lock (_gate) { _inFlight--; }
            }
        }
    }

    private sealed class OutboxFakeStore : IStore
    {
        private readonly object _gate = new object();
        private readonly List<QueueItem> _items = new List<QueueItem>();
        private readonly List<QueueUpdate> _updates = new List<QueueUpdate>();
        private readonly List<int> _deletes = new List<int>();
        private readonly TimeProvider _time;
        private int _nextId;

        public OutboxFakeStore(TimeProvider time)
        {
            _time = time;
        }

        public sealed record QueueUpdate(int Id, string Status, int RetryCount, long? NextRetryAt, string? ErrorMessage);

        public IReadOnlyList<QueueUpdate> Updates
        {
            get { lock (_gate) { return _updates.ToArray(); } }
        }

        public IReadOnlyList<int> Deletes
        {
            get { lock (_gate) { return _deletes.ToArray(); } }
        }

        public int PendingCount
        {
            get { lock (_gate) { return _items.Count(i => i.Status == "pending"); } }
        }

        public QueueItem Add(string path, string type = "upload", int retryCount = 0)
        {
            lock (_gate)
            {
                _nextId++;
                var item = new QueueItem
                {
                    Id = _nextId,
                    VersionId = "vid" + _nextId,
                    Path = path,
                    Type = type,
                    Status = "pending",
                    CreatedAt = _nextId,
                    Payload = null,
                    RetryCount = retryCount,
                    NextRetryAt = null,
                    ErrorMessage = null
                };
                _items.Add(item);
                return item;
            }
        }

        public Task<QueueItem?> GetNextPendingQueueItemAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                long now = _time.GetUtcNow().ToUnixTimeSeconds();
                QueueItem? found = _items.FirstOrDefault(i => i.Status == "pending" && (i.NextRetryAt == null || i.NextRetryAt <= now));
                return Task.FromResult(found);
            }
        }

        public Task UpdateQueueItemAsync(int id, string status, int retryCount, long? nextRetryAt, string? errorMessage, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _updates.Add(new QueueUpdate(id, status, retryCount, nextRetryAt, errorMessage));
                int index = _items.FindIndex(i => i.Id == id);
                if (index >= 0)
                {
                    var old = _items[index];
                    _items[index] = new QueueItem
                    {
                        Id = old.Id,
                        VersionId = old.VersionId,
                        Path = old.Path,
                        Type = old.Type,
                        Status = status,
                        CreatedAt = old.CreatedAt,
                        Payload = old.Payload,
                        RetryCount = retryCount,
                        NextRetryAt = nextRetryAt,
                        ErrorMessage = errorMessage
                    };
                }
            }
            return Task.CompletedTask;
        }

        public Task DeleteQueueItemAsync(int id, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _deletes.Add(id);
                _items.RemoveAll(i => i.Id == id);
            }
            return Task.CompletedTask;
        }

        public Task EnqueueAsync(string versionId, string path, string type, string? payload = null, CancellationToken ct = default)
        {
            Add(path, type);
            return Task.CompletedTask;
        }

        public Task<bool> SaveRemoteMessageAsync(ChannelRecord record, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string?> GetCurrentVersionIdAsync(string fileId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpsertLocalAsync(string path, string? fileId, string? sha256, long? size, long? mtime, bool isFolder, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<(string? FileId, string? Sha256, long? Size, long? Mtime, bool IsFolder)?> GetLocalAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteLocalAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<List<(string Path, string? FileId, string? Sha256, long? Size, long? Mtime, bool IsFolder)>> GetAllLocalAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpsertBaseAsync(string path, string? fileId, string? versionId, string? sha256, long? size, long? mtime, bool isFolder, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<(string? FileId, string? VersionId, string? Sha256, long? Size, long? Mtime, bool IsFolder)?> GetBaseAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteBaseAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<List<(string Path, string? FileId, string? VersionId, string? Sha256, long? Size, long? Mtime, bool IsFolder)>> GetAllBaseAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<List<ChannelRecord>> GetAllRemoteMessagesAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
