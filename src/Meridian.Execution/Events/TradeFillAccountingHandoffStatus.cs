namespace Meridian.Execution.Events;

/// <summary>Operating state of the fill-to-ledger handoff on this host.</summary>
public enum TradeFillAccountingHandoffState
{
    /// <summary>Fill posting is not enabled; fills on this host are not booked to a ledger.</summary>
    NotConnected,

    /// <summary>Posting is enabled and every accepted fill is booked or in flight.</summary>
    Healthy,

    /// <summary>At least one accepted fill failed to post or to reach the posting consumer.</summary>
    Degraded,

    /// <summary>The posting loop stopped; no further fills are accepted until the host restarts.</summary>
    Stopped,

    /// <summary>The durable handoff stores could not be read, so the backlog is unknown.</summary>
    Unavailable
}

/// <summary>Where an unbooked fill is held.</summary>
public enum TradeFillAccountingHandoffStage
{
    /// <summary>Accepted by the posting consumer; the ledger post failed and is retried in-process.</summary>
    LedgerPosting,

    /// <summary>The posting consumer did not accept the fill; the OMS retains it for replay at restart.</summary>
    PublisherAcceptance
}

/// <summary>One accepted fill that is not yet booked, with the evidence an operator needs to act.</summary>
public sealed record TradeFillAccountingHandoffIssue(
    Guid FillId,
    string OrderId,
    string Symbol,
    TradeFillAccountingHandoffStage Stage,
    DateTimeOffset RetainedAtUtc,
    int FailureCount,
    string LastFailure,
    DateTimeOffset? LastAttemptAtUtc);

/// <summary>One fill the handoff still holds, failed or not. Until it leaves, its booking is not finished.</summary>
/// <param name="Quantity">Filled quantity, always positive.</param>
/// <param name="Failure">The last failure; null when the fill is waiting and nothing has failed.</param>
public sealed record TradeFillAccountingHandoffFill(
    Guid FillId,
    string OrderId,
    string? FinancialAccountId,
    decimal Quantity,
    TradeFillAccountingHandoffStage Stage,
    DateTimeOffset RetainedAtUtc,
    string? Failure);

/// <summary>Point-in-time view of the fill-to-ledger handoff for operator surfaces.</summary>
public sealed record TradeFillAccountingHandoffStatus(
    TradeFillAccountingHandoffState State,
    string Detail,
    string? PostingScope,
    int PendingPostingCount,
    IReadOnlyList<TradeFillAccountingHandoffIssue> Issues)
{
    /// <summary>
    /// Every fill the handoff holds, including those with no failure. Null when this source does not
    /// report them or could not read them, which is not the same as holding none.
    /// </summary>
    public IReadOnlyList<TradeFillAccountingHandoffFill>? HeldFills { get; init; }

    public int FailedPostingCount
        => Issues.Count(static issue => issue.Stage == TradeFillAccountingHandoffStage.LedgerPosting);

    public int RetainedHandoffFailureCount
        => Issues.Count(static issue => issue.Stage == TradeFillAccountingHandoffStage.PublisherAcceptance);
}

/// <summary>
/// Read-only operator view of the fill-to-ledger handoff. Registered by the host in both the
/// enabled and the disabled posture so a surface can tell "nothing pending" from "not booked".
/// </summary>
public interface ITradeFillAccountingHandoffStatusSource
{
    Task<TradeFillAccountingHandoffStatus> GetStatusAsync(CancellationToken ct = default);
}

/// <summary>Status for a host whose fill posting is switched off.</summary>
public sealed class DisabledTradeFillAccountingHandoffStatusSource : ITradeFillAccountingHandoffStatusSource
{
    public const string DisabledDetail =
        "Fill-to-ledger posting is off (Execution:TradeFillLedgerPosting:Enabled is false). " +
        "Fills on this host update the trading book only and are not booked to a ledger.";

    public static DisabledTradeFillAccountingHandoffStatusSource Instance { get; } = new();

    private static readonly Task<TradeFillAccountingHandoffStatus> Status = Task.FromResult(
        new TradeFillAccountingHandoffStatus(
            TradeFillAccountingHandoffState.NotConnected,
            DisabledDetail,
            PostingScope: null,
            PendingPostingCount: 0,
            Issues: []));

    private DisabledTradeFillAccountingHandoffStatusSource()
    {
    }

    public Task<TradeFillAccountingHandoffStatus> GetStatusAsync(CancellationToken ct = default) => Status;
}

/// <summary>Reads the durable handoff stores of the enabled posting scope.</summary>
public sealed class TradeFillAccountingHandoffStatusSource : ITradeFillAccountingHandoffStatusSource
{
    private readonly LedgerPostingConsumer _consumer;
    private readonly ITradeFillPostingStore _postingStore;
    private readonly ITradeFillHandoffFailureStore _handoffFailureStore;

    public TradeFillAccountingHandoffStatusSource(
        LedgerPostingConsumer consumer,
        ITradeFillPostingStore postingStore,
        ITradeFillHandoffFailureStore handoffFailureStore)
    {
        _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        _postingStore = postingStore ?? throw new ArgumentNullException(nameof(postingStore));
        _handoffFailureStore = handoffFailureStore ?? throw new ArgumentNullException(nameof(handoffFailureStore));
    }

    public async Task<TradeFillAccountingHandoffStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var scope = _consumer.PostingScope;
        IReadOnlyList<PendingTradeFillPosting> pending;
        IReadOnlyList<RetainedTradeFillHandoffFailure> retained;
        try
        {
            pending = await _postingStore.LoadPendingAsync(ct).ConfigureAwait(false);
            retained = await _handoffFailureStore.LoadPendingAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail visible, not empty: an unreadable store must not read as a clear backlog.
            return new TradeFillAccountingHandoffStatus(
                TradeFillAccountingHandoffState.Unavailable,
                $"The fill-to-ledger handoff stores for scope '{scope}' could not be read: {ex.Message}",
                scope,
                PendingPostingCount: 0,
                Issues: []);
        }

        var issues = pending
            .Where(static posting => posting.FailureCount > 0)
            .OrderBy(static posting => posting.StoreSequence)
            .Select(static posting => new TradeFillAccountingHandoffIssue(
                posting.TradeEvent.FillId,
                posting.TradeEvent.OrderId,
                posting.TradeEvent.Symbol,
                TradeFillAccountingHandoffStage.LedgerPosting,
                posting.AcceptedAtUtc,
                posting.FailureCount,
                posting.LastFailure ?? "No failure reason was retained.",
                posting.LastAttemptAtUtc))
            .Concat(retained
                .OrderBy(static failure => failure.RetainedAtUtc)
                .Select(static failure => new TradeFillAccountingHandoffIssue(
                    failure.TradeEvent.FillId,
                    failure.TradeEvent.OrderId,
                    failure.TradeEvent.Symbol,
                    TradeFillAccountingHandoffStage.PublisherAcceptance,
                    failure.RetainedAtUtc,
                    failure.FailureCount,
                    failure.LastFailure,
                    failure.LastAttemptAtUtc)))
            .ToArray();

        var held = pending
            .Select(static posting => new TradeFillAccountingHandoffFill(
                posting.TradeEvent.FillId,
                posting.TradeEvent.OrderId,
                posting.TradeEvent.FinancialAccountId,
                posting.TradeEvent.FilledQuantity,
                TradeFillAccountingHandoffStage.LedgerPosting,
                posting.AcceptedAtUtc,
                posting.FailureCount > 0 ? posting.LastFailure ?? "No failure reason was retained." : null))
            .Concat(retained.Select(static failure => new TradeFillAccountingHandoffFill(
                failure.TradeEvent.FillId,
                failure.TradeEvent.OrderId,
                failure.TradeEvent.FinancialAccountId,
                failure.TradeEvent.FilledQuantity,
                TradeFillAccountingHandoffStage.PublisherAcceptance,
                failure.RetainedAtUtc,
                failure.LastFailure)))
            .ToArray();

        var failedPostings = issues.Count(static issue => issue.Stage == TradeFillAccountingHandoffStage.LedgerPosting);
        var retainedHandoffs = issues.Length - failedPostings;
        if (_consumer.ProcessingFailure is { } stopped)
        {
            return new TradeFillAccountingHandoffStatus(
                TradeFillAccountingHandoffState.Stopped,
                $"Fill posting for scope '{scope}' stopped and accepts no further fills until the host restarts: {stopped} " +
                $"{pending.Count} accepted fill(s) remain durable and replay on restart.",
                scope,
                pending.Count,
                issues)
            { HeldFills = held };
        }

        if (issues.Length == 0)
        {
            return new TradeFillAccountingHandoffStatus(
                TradeFillAccountingHandoffState.Healthy,
                pending.Count == 0
                    ? $"Every accepted fill for scope '{scope}' is booked."
                    : $"{pending.Count} accepted fill(s) for scope '{scope}' are being posted.",
                scope,
                pending.Count,
                issues)
            { HeldFills = held };
        }

        var parts = new List<string>(2);
        if (failedPostings > 0)
            parts.Add($"{failedPostings} accepted fill(s) failed to post and are retried automatically");
        if (retainedHandoffs > 0)
            parts.Add($"{retainedHandoffs} fill(s) were not accepted for posting and replay when the host restarts");
        var first = issues[0];
        return new TradeFillAccountingHandoffStatus(
            TradeFillAccountingHandoffState.Degraded,
            $"{string.Join("; ", parts)} (scope '{scope}'). First: fill {first.FillId:D} for {first.Symbol} — {first.LastFailure}",
            scope,
            pending.Count,
            issues)
        { HeldFills = held };
    }
}
