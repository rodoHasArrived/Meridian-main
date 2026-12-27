using Meridian.Contracts.AccountingSystem;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class AccountingSystemIntegrationService
{
    // Take the same period gate as publication after the network read, only for the local commit.
    // A prior-period balance is also an input to the next day's opening.
    internal async Task<IAsyncDisposable?> EnterReviewMutationAsync(ExternalGlReviewScope scope,
        DateOnly start, DateOnly through, bool includeOpening, CancellationToken ct)
    {
        if (_releaseGate is null || _ledgerJournalStore is null)
            return null;
        var all = await _ledgerJournalStore.ListPeriodsAsync(ledgerBookId: scope.LedgerBookId,
            fundProfileId: scope.FundProfileId, ct: ct).ConfigureAwait(false);
        var periods = all.Where(p => p.LedgerBookId == scope.LedgerBookId && p.EndDate >= start
            && (p.StartDate <= through || includeOpening && through < DateOnly.MaxValue && p.StartDate == through.AddDays(1)))
            .Select(p => p.PeriodId).Distinct().Order().ToArray();
        if (periods.Length == 0)
            return null;
        var acquired = new ReviewPeriodLeases();
        try
        {
            foreach (var id in periods)
                acquired.Items.Push(await _releaseGate.AcquireAsync(id.ToString("D"), ct).ConfigureAwait(false));
            return acquired;
        }
        catch
        {
            await acquired.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ReviewPeriodLeases : IAsyncDisposable
    {
        public Stack<IAsyncDisposable> Items { get; } = new();
        public async ValueTask DisposeAsync()
        {
            while (Items.TryPop(out var item))
                await item.DisposeAsync().ConfigureAwait(false);
        }
    }
}
