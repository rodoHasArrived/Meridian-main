using Meridian.Execution.Events;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

public sealed partial class PaperSessionPersistenceService
{
    /// <summary>
    /// Rebuilds a book from a session's fills, daily settlements and stock splits. Fills keep their recorded
    /// order; each settlement, in <see cref="PaperSessionSettlementRecord.SettledAt"/> order, is
    /// applied before the first fill stamped after it (fills first on a tie). Every path that
    /// builds a session book (live projection, restart, replay) goes through here, so they agree.
    /// </summary>
    private static void ReplayInto(
        PaperTradingPortfolio portfolio,
        IReadOnlyList<ExecutionReport> fills,
        IReadOnlyList<PaperSessionSettlementRecord> settlements,
        IReadOnlyDictionary<Guid, (int Version, string? FinancialAccountId)>? accountingProvenance = null,
        IReadOnlyList<PaperFinancingCharge>? financingCharges = null,
        PaperSessionJournalProjection? journal = null,
        IReadOnlyList<PaperSessionSplitRecord>? splits = null)
    {
        var ordered = settlements.Select(settlement => (Time: settlement.SettledAt,
                Apply: (Action)(() =>
                {
                    portfolio.ApplyVariationMarginSettlement(settlement.AccountId, settlement.Symbol,
                        settlement.SettlementPrice, settlement.SettledAt);
                    journal?.CaptureSettlement(settlement);
                })))
            .Concat((financingCharges ?? []).Select(charge => (Time: charge.OccurredAt,
                Apply: (Action)(() =>
                {
                    portfolio.ApplyFinancingCharge(charge);
                    journal?.CaptureFinancing(charge);
                }))))
            .Concat((splits ?? []).Select(split => (Time: split.EffectiveAt,
                Apply: (Action)(() => portfolio.ApplyStockSplit(split.AccountId, split.Symbol, split.Ratio)))))
            .OrderBy(static item => item.Time)
            .ToArray();
        var next = 0;
        foreach (var fill in fills)
        {
            while (next < ordered.Length && ordered[next].Time < fill.Timestamp)
                ordered[next++].Apply();
            var fillId = PaperSessionFillRecord.ComputeCanonicalFillId(fill);
            var provenance = accountingProvenance?.GetValueOrDefault(fillId)
                ?? (Version: 0, FinancialAccountId: (string?)null);
            portfolio.ApplyRecordedFill(fill, provenance.Version, provenance.FinancialAccountId);
            journal?.CaptureFill(fillId);
        }

        while (next < ordered.Length)
            ordered[next++].Apply();
    }

    /// <summary>The split keys a session has recorded, for callers deciding what is still to apply.</summary>
    public IReadOnlySet<string> GetRecordedSplitKeys(string sessionId)
    {
        ThrowIfDisposed();
        if (!CurrentSessions.TryGetValue(sessionId, out var session))
            return new HashSet<string>(StringComparer.Ordinal);
        lock (session.SyncRoot)
            return session.SplitHistory.Select(static split => split.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Durably records one stock split for an active session, then rebuilds its book by replay so
    /// the split lands at its ex-date among the fills. Persist-then-apply and the split key make
    /// the call idempotent: recording the same split again changes nothing and returns false; with
    /// a different ratio it fails closed. A split moves no cash and posts no journal effect; in a
    /// session that keeps a durable journal it is refused (<see cref="NotSupportedException"/>) once
    /// fills of the symbol on or after its ex-date are posted, since those cannot be rewritten. Any session
    /// refuses it when an older fill of the symbol was recorded behind fills the split comes before.
    /// </summary>
    /// <returns><see langword="true"/> when this call applied a new split.</returns>
    public async Task<bool> RecordSplitAsync(string sessionId, PaperSessionSplitRecord split, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(split);
        split.Validate();

        using var operation = EnterOperation(ct);
        ct = operation.Token;
        await InitialiseAsync(ct).ConfigureAwait(false);
        ThrowIfDisposed();
        var sessions = CurrentSessions;
        var gate = GetSessionGate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!sessions.TryGetValue(sessionId, out var session))
                throw new InvalidOperationException($"Cannot record split '{split.Key}' because session '{sessionId}' is not loaded.");

            lock (session.SyncRoot)
            {
                EnsureCurrentAccountingScope(session);
                EnsureFinancingRecovered(session);
                if (session.SplitHistory.Find(existing => string.Equals(existing.Key, split.Key, StringComparison.Ordinal)) is { } applied)
                {
                    return applied.Ratio == split.Ratio
                        ? false
                        : throw new InvalidDataException($"Split '{split.Key}' was already applied at ratio {applied.Ratio}, not {split.Ratio}.");
                }
                if (!session.IsActive)
                    throw new InvalidOperationException("A closed paper session cannot accept a new split.");
                EnsureSplitReachesEveryEarlierFill(session.FillHistory, split);
            }

            if (session.JournalCurrency is not null)
                return await RecordDurableSplitAsync(session, split, ct).ConfigureAwait(false);

            if (_store is not null)
            {
                // A failed attempt can leave a fill stored but not in the book; a restart would replay it.
                var stored = await _store.LoadFillRecordsAsync(sessionId, ct).ConfigureAwait(false);
                EnsureSplitReachesEveryEarlierFill(stored.Select(static item => item.Fill), split);
                var status = await _store.TryAppendSplitAsync(sessionId, split, ct).ConfigureAwait(false);
                if (status == PaperSessionSettlementAppendStatus.Conflict)
                    throw new InvalidDataException($"Split '{split.Key}' is already recorded with a different ratio.");
            }

            var replacementPortfolio = BuildPortfolioProjection(session, candidateSplit: split);
            ct.ThrowIfCancellationRequested();
            lock (session.SyncRoot)
            {
                session.Portfolio = replacementPortfolio;
                session.SplitHistory.Add(split);
            }

            if (_store is not null)
                await PersistSessionLedgerAsync(session, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<PaperSessionSplitRecord>> LoadValidatedSplitsAsync(string sessionId, CancellationToken ct)
    {
        var splits = await _store!.LoadSplitsAsync(sessionId, ct).ConfigureAwait(false);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var split in splits)
        {
            split.Validate();
            if (!keys.Add(split.Key))
                throw new InvalidDataException($"Paper session '{sessionId}' records split '{split.Key}' more than once.");
        }

        return splits;
    }
}
