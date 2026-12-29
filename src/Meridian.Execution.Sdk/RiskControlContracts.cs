namespace Meridian.Execution.Sdk;

/// <summary>Durable circuit-breaker authority used by pre-trade validation.</summary>
public interface IRiskCircuitBreakerControl
{
    bool IsCircuitBreakerOpen { get; }
    Task SetCircuitBreakerAsync(bool isOpen, string? reason, string? changedBy,
        string? correlationId = null, CancellationToken ct = default);
    /// <summary>Returns the opening instant captured under the mutation lock, when available.</summary>
    async Task<DateTimeOffset?> TripWithReceiptAsync(string reason, string changedBy, CancellationToken ct)
    {
        await SetCircuitBreakerAsync(true, reason, changedBy, ct: ct).ConfigureAwait(false);
        return null;
    }

    Task<bool> TryRecordPendingCircuitBreakerTripAsync(string? reason, CancellationToken ct = default);
}

/// <summary>Retains the actual outcome of an automated circuit-breaker cancellation sweep.</summary>
public interface IRiskControlAuditWriter
{
    Task RecordCircuitBreakerSweepAsync(string outcome, string? actor, string? message,
        string? reason, CancellationToken ct = default);

    /// <summary>
    /// Records the sweep outcome together with whether an operator still has to act on it. A
    /// Completed outcome over an uncertified or unavailable broker listing still needs the broker
    /// book verified by hand, and a breaker reset reads this flag rather than the outcome alone.
    /// </summary>
    Task RecordCircuitBreakerSweepAsync(string outcome, string? actor, string? message,
        string? reason, bool requiresOperatorAction, CancellationToken ct = default) =>
        RecordCircuitBreakerSweepAsync(outcome, actor, message, reason, ct);

    Task RecordCircuitBreakerSweepAsync(string outcome, string? actor, string? message,
        string? reason, bool requiresOperatorAction, DateTimeOffset? openedAt, CancellationToken ct = default) =>
        RecordCircuitBreakerSweepAsync(outcome, actor, message, reason, requiresOperatorAction, ct);
}
