using Meridian.Execution.OrderManagement;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;

namespace Meridian.Execution.Events;

/// <summary>
/// Reads one order's booking evidence from the ledger book this host posts fills to and from the
/// posting handoff. The caller authorizes <paramref name="ledgerBookId"/> first. A read; it posts and
/// retries nothing. A source that cannot be read is reported as such, never as "not booked".
/// </summary>
public sealed class OrderBookingReader(
    Guid ledgerBookId,
    ILedgerJournalStore ledger,
    ITradeFillAccountingHandoffStatusSource? handoff,
    ILogger logger)
{
    public async Task<OrderBookingEvidence> ReadAsync(JournalOrder order, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        var fillIds = OrderBookingProjection.RetainedFills(order)
            .Where(static fill => fill.FillId.HasValue).Select(static fill => fill.FillId!.Value).Distinct().ToArray();
        if (fillIds.Length > OrderBookingProjection.MaxFills)
        {
            return OrderBookingEvidence.NotChecked(
                $"This order has more than {OrderBookingProjection.MaxFills} fills. Look them up in Accounting instead.");
        }

        try
        {
            // The handoff is read first. A fill posted between the two reads then shows as waiting, not as missing.
            var held = handoff is null ? null : (await handoff.GetStatusAsync(ct).ConfigureAwait(false)).HeldFills;
            var postings = await LedgerExecutionPostings.ReadAsync(ledger, ledgerBookId, order.OrderId, fillIds, ct).ConfigureAwait(false);
            return new OrderBookingEvidence(ledgerBookId, postings, held);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The posted entries for an order could not be read from ledger book {LedgerBookId}", ledgerBookId);
            return OrderBookingEvidence.NotChecked("The ledger could not be read. Try again, or look the order up in Accounting.");
        }
    }
}
