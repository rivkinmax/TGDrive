using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGDrive.Core;

/// <summary>
/// Оркестратор исходящей очереди поверх IStore (REQUIREMENTS 16, 21).
/// R5: строго одна активная операция за раз, RunAsync не реентерабелен.
/// Все ожидания идут через TimeProvider, поэтому темп полностью тестируем.
/// </summary>
public sealed class OutboxWorker
{
    private readonly IStore _store;
    private readonly IOutboxHandler _handler;
    private readonly OutboxPacingSettings _settings;
    private readonly TimeProvider _timeProvider;

    private int _running;
    private int _consecutiveTransientErrors;
    private int _currentDelayAfterSuccessMs;
    private long _globalPauseUntilTicks;

    public OutboxWorker(IStore store, IOutboxHandler handler, OutboxPacingSettings settings, TimeProvider timeProvider)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        Validate(settings);
        _currentDelayAfterSuccessMs = settings.DelayAfterSuccessMs;
    }

    /// <summary>Временных ошибок подряд; сбрасывается только успешной операцией.</summary>
    public int ConsecutiveTransientErrors => Volatile.Read(ref _consecutiveTransientErrors);

    /// <summary>Текущая пауза темпа после успеха, мс; растёт после FLOOD_WAIT.</summary>
    public int CurrentDelayAfterSuccessMs => Volatile.Read(ref _currentDelayAfterSuccessMs);

    /// <summary>Момент, до которого очередь не выбирается вообще.</summary>
    public DateTimeOffset GlobalPauseUntil => new DateTimeOffset(Interlocked.Read(ref _globalPauseUntilTicks), TimeSpan.Zero);

    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("OutboxWorker.RunAsync is already running.");
        }

        try
        {
            await RunLoopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var now = _timeProvider.GetUtcNow();
            var pauseUntil = GlobalPauseUntil;
            if (now < pauseUntil)
            {
                await DelayAsync(pauseUntil - now, ct).ConfigureAwait(false);
                continue;
            }

            var item = await _store.GetNextPendingQueueItemAsync(ct).ConfigureAwait(false);
            if (item is null)
            {
                await DelayAsync(TimeSpan.FromMilliseconds(_settings.IdlePollIntervalMs), ct).ConfigureAwait(false);
                continue;
            }

            OutboxResult result;
            try
            {
                result = await _handler.HandleAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = OutboxResult.Transient(ex.GetType().Name + ": " + ex.Message);
            }

            if (result is null)
            {
                result = OutboxResult.Transient("Handler returned null result.");
            }

            await ApplyResultAsync(item, result, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyResultAsync(QueueItem item, OutboxResult result, CancellationToken ct)
    {
        switch (result.Result)
        {
            case OutboxResult.Outcome.Success:
                await _store.DeleteQueueItemAsync(item.Id, ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _consecutiveTransientErrors, 0);
                Interlocked.Exchange(ref _currentDelayAfterSuccessMs, _settings.DelayAfterSuccessMs);
                await DelayAsync(TimeSpan.FromMilliseconds(CurrentDelayAfterSuccessMs + Jitter()), ct).ConfigureAwait(false);
                break;

            case OutboxResult.Outcome.RetryAfter:
                await ApplyFloodWaitAsync(item, result, ct).ConfigureAwait(false);
                break;

            case OutboxResult.Outcome.Transient:
                await ApplyTransientAsync(item, result, ct).ConfigureAwait(false);
                break;

            case OutboxResult.Outcome.PermanentFailure:
                await _store.UpdateQueueItemAsync(item.Id, "failed", item.RetryCount, null, result.ErrorMessage ?? "Permanent failure.", ct).ConfigureAwait(false);
                break;

            default:
                await _store.UpdateQueueItemAsync(item.Id, "failed", item.RetryCount, null, "Unknown outbox outcome: " + result.Result, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>FLOOD_WAIT: глобальная пауза и снижение темпа, обход запрещён.</summary>
    private async Task ApplyFloodWaitAsync(QueueItem item, OutboxResult result, CancellationToken ct)
    {
        long waitMs = (long)Math.Max(0, result.RetryAfterSeconds) * 1000L + _settings.GlobalPauseAfterFloodWaitMs;
        var until = _timeProvider.GetUtcNow().AddMilliseconds(waitMs);
        Interlocked.Exchange(ref _globalPauseUntilTicks, until.UtcTicks);
        Interlocked.Exchange(ref _currentDelayAfterSuccessMs, SlowedDelay());
        Interlocked.Increment(ref _consecutiveTransientErrors);
        var message = result.ErrorMessage ?? ("FLOOD_WAIT " + result.RetryAfterSeconds + "s");
        await _store.UpdateQueueItemAsync(item.Id, "pending", item.RetryCount + 1, ToUnixCeiling(until), message, ct).ConfigureAwait(false);
    }

    /// <summary>Временная ошибка: экспоненциальный повтор, серия ошибок даёт глобальную паузу.</summary>
    private async Task ApplyTransientAsync(QueueItem item, OutboxResult result, CancellationToken ct)
    {
        var until = _timeProvider.GetUtcNow().AddMilliseconds(BackoffMs(item.RetryCount) + Jitter());
        var errors = Interlocked.Increment(ref _consecutiveTransientErrors);
        if (errors >= _settings.MaxConsecutiveErrors)
        {
            var pauseUntil = _timeProvider.GetUtcNow().AddMilliseconds(_settings.GlobalPauseAfterConsecutiveErrorsMs);
            Interlocked.Exchange(ref _globalPauseUntilTicks, pauseUntil.UtcTicks);
            if (pauseUntil > until)
            {
                until = pauseUntil;
            }
        }

        await _store.UpdateQueueItemAsync(item.Id, "pending", item.RetryCount + 1, ToUnixCeiling(until), result.ErrorMessage ?? "Transient error.", ct).ConfigureAwait(false);
        await DelayAsync(TimeSpan.FromMilliseconds(_settings.IdlePollIntervalMs), ct).ConfigureAwait(false);
    }

    private int SlowedDelay()
    {
        double factor = Math.Max(1.0, _settings.SlowdownFactor);
        double next = Math.Max(_settings.DelayAfterSuccessMs, CurrentDelayAfterSuccessMs * factor);
        return (int)Math.Min(next, _settings.MaxDelayAfterSuccessMs);
    }

    private long BackoffMs(int retryCount)
    {
        int exponent = Math.Clamp(retryCount, 0, 16);
        double ms = _settings.RetryBackoffBaseMs * Math.Pow(2.0, exponent);
        return (long)Math.Min(ms, _settings.RetryBackoffMaxMs);
    }

    private int Jitter()
    {
        return _settings.JitterMs <= 0 ? 0 : Random.Shared.Next(0, _settings.JitterMs + 1);
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        return Task.Delay(delay, _timeProvider, ct);
    }

    /// <summary>Округление вверх: повтор никогда не наступит раньше расчётной паузы.</summary>
    private static long ToUnixCeiling(DateTimeOffset value)
    {
        return (value.ToUnixTimeMilliseconds() + 999L) / 1000L;
    }

    private static void Validate(OutboxPacingSettings settings)
    {
        if (settings.DelayAfterSuccessMs < 0) throw new ArgumentOutOfRangeException(nameof(settings), "DelayAfterSuccessMs must be >= 0.");
        if (settings.IdlePollIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "IdlePollIntervalMs must be > 0.");
        if (settings.GlobalPauseAfterFloodWaitMs < 0) throw new ArgumentOutOfRangeException(nameof(settings), "GlobalPauseAfterFloodWaitMs must be >= 0.");
        if (settings.GlobalPauseAfterConsecutiveErrorsMs <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "GlobalPauseAfterConsecutiveErrorsMs must be > 0.");
        if (settings.MaxConsecutiveErrors <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "MaxConsecutiveErrors must be > 0.");
        if (settings.RetryBackoffBaseMs <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "RetryBackoffBaseMs must be > 0.");
        if (settings.RetryBackoffMaxMs < settings.RetryBackoffBaseMs) throw new ArgumentOutOfRangeException(nameof(settings), "RetryBackoffMaxMs must be >= RetryBackoffBaseMs.");
        if (settings.MaxDelayAfterSuccessMs < settings.DelayAfterSuccessMs) throw new ArgumentOutOfRangeException(nameof(settings), "MaxDelayAfterSuccessMs must be >= DelayAfterSuccessMs.");
        if (settings.SlowdownFactor < 1.0) throw new ArgumentOutOfRangeException(nameof(settings), "SlowdownFactor must be >= 1.");
        if (settings.JitterMs < 0) throw new ArgumentOutOfRangeException(nameof(settings), "JitterMs must be >= 0.");
    }
}
