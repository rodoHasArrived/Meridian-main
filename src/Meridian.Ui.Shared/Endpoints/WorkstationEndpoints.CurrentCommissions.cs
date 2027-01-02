using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static async Task<IReadOnlyList<StrategyCommissionEvidence>?> CurrentCommissionsAsync(
        PostgresLedgerJournalStore ledger, StrategyRunReadScope scope, StrategyRunEntry run, LedgerBookRecord book,
        TradeFillInvestigation passive, TradeFillSnapshot before, ExecutionAttemptSnapshot snapshot,
        List<StrategyAttemptEvidence> page, HashSet<Guid> ids, IReadOnlyList<LedgerExecutionPosting> postings,
        CancellationToken ct)
    {
        if (scope.TenantId is null || scope.CompanyId is null || before.Scope.PeriodId is not { } periodId)
            return [];
        try
        {
            var period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
            if (period?.LedgerBookId != book.LedgerBookId)
                return [];
            var batches = ids.Select(id => TradeFillCommissionEvidence.BatchId(before, id)).ToArray();
            var receipts = (await ledger.ReadUncorrectedFillReceiptsAsync(scope.TenantId, book.LedgerBookId,
                periodId, batches, ct).ConfigureAwait(false)).ToDictionary(r => r.BatchId);
            if (receipts.Count == 0)
                return [];

            // A handoff retains the client order key but no attempt. Never choose between reused
            // keys, even when the other attempt falls outside this page or admitted run.
            var keys = page.Select(o => o.OrderId).ToHashSet(StringComparer.Ordinal);
            var unique = snapshot.Attempts.Where(o => keys.Contains(o.OrderId))
                .GroupBy(o => o.OrderId).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            HashSet<Guid> seen = [];
            HashSet<Guid> ambiguous = [];
            foreach (var candidate in snapshot.Attempts)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var retained in OrderBookingProjection.RetainedFills(candidate))
                    if (retained.FillId is { } key && ids.Contains(key) && !seen.Add(key))
                        ambiguous.Add(key);
            }
            List<StrategyCommissionEvidence> results = [];
            foreach (var row in page)
            {
                if (!unique.TryGetValue(row.OrderId, out var order) || order.AttemptId != row.AttemptId)
                    continue;
                foreach (var fill in row.Fills)
                {
                    ct.ThrowIfCancellationRequested();
                    if (fill.FillId is not { } id || ambiguous.Contains(id)
                        || !receipts.TryGetValue(TradeFillCommissionEvidence.BatchId(before, id), out var receipt))
                        continue;
                    try
                    {
                        var evidence = await TradeFillCommissionEvidence.ReadAsync(before, scope.TenantId, scope.CompanyId,
                            book, period, run.StrategyId, run.RunId, order, fill, receipt, postings, ct).ConfigureAwait(false);
                        if (evidence != null)
                            results.Add(evidence);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // An unreadable or contradictory intent cannot clear this or any other obligation.
                    }
                }
            }
            var after = await passive.CaptureAsync(book.LedgerBookId, book.FundStructureNodeId,
                run.StrategyId, run.RunId, ids, ct).ConfigureAwait(false);
            if (!before.SameEvidence(after))
                return null;
            if (results.Count > 0)
            {
                // A fee commit or correction can change the effective components without changing
                // the handoff WAL or period. Never return a mixed observation in that interval.
                var current = await ledger.ReadUncorrectedFillReceiptsAsync(scope.TenantId, book.LedgerBookId,
                    periodId, batches, ct).ConfigureAwait(false);
                if (!FillJournalReceipt.SameEvidence(receipts.Values, current)
                    || await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false) != period)
                    return null;
            }
            return results;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    private static void ApplyCommissionEvidence(List<StrategyAttemptEvidence> page,
        IReadOnlyList<StrategyCommissionEvidence> commissions)
    {
        for (var index = 0; index < page.Count; index++)
        {
            var order = page[index];
            var confirmed = commissions.Where(c => c.AttemptId == order.AttemptId && c.OrderId == order.OrderId)
                .ToDictionary(c => c.FillId);
            if (confirmed.Count == 0)
                continue;
            var flags = order.Obligations.ToList();
            if (order.Fills.All(f => f.FillId.HasValue && confirmed.ContainsKey(f.FillId.Value)))
            {
                flags.Remove("Posting, acknowledgement and statement allocation unverified");
                flags.Add("Statement allocation unverified");
            }
            if (confirmed.Values.Any(c => c.OutstandingCommission != "0"))
                flags.Add("Commission posting incomplete");
            if (confirmed.Values.Any(c => c.Handoff != "Acknowledged"))
                flags.Add("Handoff confirmation outstanding");
            if (confirmed.Values.Any(c => c.FullyBookedShares is null))
                flags.Add("Full booking unverified");
            page[index] = order with
            {
                Obligations = flags,
                Fills = order.Fills.Select(f => f.FillId is { } id && confirmed.TryGetValue(id, out var c)
                    ? f with
                    {
                        BookingStatus = c.Handoff switch
                        {
                            "Failed" => "Failed",
                            "Pending" => "HandedOff",
                            "Acknowledged" when c.FullyBookedShares != null => "Booked",
                            _ => "NotChecked"
                        }
                    }
                    : f).ToArray()
            };
        }
    }
}
