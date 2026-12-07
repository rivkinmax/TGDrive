using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGDrive.Core;

/// <summary>
/// Итог обработки одной исходящей операции очереди.
/// Success - задача удаляется из очереди.
/// RetryAfter - FLOOD_WAIT: глобальная пауза и снижение темпа, обход запрещён.
/// Transient - временная ошибка: экспоненциальный повтор той же задачи.
/// PermanentFailure - терминальная ошибка: status=failed, требуется Review.
/// </summary>
public sealed class OutboxResult
{
    public enum Outcome { Success, RetryAfter, Transient, PermanentFailure }

    public static readonly OutboxResult Success = new(Outcome.Success, 0, null);

    public Outcome Result { get; }
    public int RetryAfterSeconds { get; }
    public string? ErrorMessage { get; }

    private OutboxResult(Outcome result, int retryAfterSeconds, string? errorMessage)
    {
        Result = result;
        RetryAfterSeconds = retryAfterSeconds;
        ErrorMessage = errorMessage;
    }

    /// <summary>FLOOD_WAIT: ждать ровно seconds плюс запас, темп снижается.</summary>
    public static OutboxResult RetryAfter(int seconds, string? errorMessage = null)
        => new(Outcome.RetryAfter, seconds < 0 ? 0 : seconds, errorMessage);

    /// <summary>Временная ошибка (сеть, блокировка файла): повтор с backoff.</summary>
    public static OutboxResult Transient(string errorMessage)
        => new(Outcome.Transient, 0, errorMessage);

    /// <summary>Терминальная ошибка или неизвестный тип операции.</summary>
    public static OutboxResult Failure(string errorMessage)
        => new(Outcome.PermanentFailure, 0, errorMessage);
}

/// <summary>
/// Абстракция обработчика исходящих операций. Реализация отвечает за идемпотентность
/// и маппинг ошибок транспорта (Telegram) в OutboxResult.
/// </summary>
public interface IOutboxHandler
{
    Task<OutboxResult> HandleAsync(QueueItem item, CancellationToken ct);
}

/// <summary>
/// Настройки темпа Outbox. Значения по умолчанию - осторожный профиль (REQUIREMENTS 16).
/// </summary>
public sealed record OutboxPacingSettings
{
    /// <summary>Пауза после успешной исходящей операции, мс.</summary>
    public int DelayAfterSuccessMs { get; init; } = 10_000;

    /// <summary>Интервал опроса пустой очереди, мс.</summary>
    public int IdlePollIntervalMs { get; init; } = 1_000;

    /// <summary>Запас поверх времени FLOOD_WAIT, мс.</summary>
    public int GlobalPauseAfterFloodWaitMs { get; init; } = 1_000;

    /// <summary>Глобальная пауза после серии временных ошибок, мс.</summary>
    public int GlobalPauseAfterConsecutiveErrorsMs { get; init; } = 10_000;

    /// <summary>Сколько временных ошибок подряд вызывают глобальную паузу.</summary>
    public int MaxConsecutiveErrors { get; init; } = 5;

    /// <summary>База экспоненциального повтора временной ошибки, мс.</summary>
    public int RetryBackoffBaseMs { get; init; } = 5_000;

    /// <summary>Потолок экспоненциального повтора временной ошибки, мс.</summary>
    public int RetryBackoffMaxMs { get; init; } = 300_000;

    /// <summary>Множитель снижения темпа после FLOOD_WAIT.</summary>
    public double SlowdownFactor { get; init; } = 2.0;

    /// <summary>Потолок паузы между операциями после снижения темпа, мс.</summary>
    public int MaxDelayAfterSuccessMs { get; init; } = 60_000;

    /// <summary>Случайная добавка к паузам, мс. 0 - детерминированный режим для тестов.</summary>
    public int JitterMs { get; init; } = 500;
}
