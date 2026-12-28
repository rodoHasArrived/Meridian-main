using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The closing-entry projector checks temporary accounts. A zero result there does not
/// prove that outstanding manual journals were posted or that the whole book balances.
/// </summary>
public sealed class LedgerPeriodCloseControl(
    ILedgerBookService? books = null, IManualJournalEntryDraftStore? drafts = null) : IFinancialCloseContributor
{
    public string ContributorId => "journal-population";
    public string Owner => "Fund accounting";
    public bool AppliesToWholeBook => true;

    public async Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (books is null || drafts is null || scope.LedgerBookId is not { } bookId
            || string.IsNullOrWhiteSpace(scope.FundProfileId) || string.IsNullOrWhiteSpace(scope.PeriodId)
            || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            return new("Unavailable", now, [], "Verify the ledger and journal stores for the selected company.");

        var periods = await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: bookId), ct).ConfigureAwait(false);
        var period = ResolvePeriod(periods, bookId, scope.PeriodId);
        if (period is null)
            return new("Incomplete", now, [], "Select one ledger period in the active book.");
        var population = await drafts.ListAsync(scope.FundProfileId, bookId, ct, tenantId, companyId).ConfigureAwait(false);
        var pending = population.Where(draft => IsPending(draft, period))
            .Select(draft => $"draft:{draft.JournalEntryId:D}").Distinct().Order(StringComparer.Ordinal).ToArray();
        if (pending.Length > 0)
            return new("Blocked", now, pending, $"Review {pending.Length} unposted journal(s) before locking this period.");

        var summary = await books.GetPeriodSummaryAsync(period.PeriodId, ct).ConfigureAwait(false);
        if (summary is null || period.Status == LedgerPeriodStatusDto.Open)
            return new("Incomplete", now, [], "Soft-close the period and refresh the trial balance.");
        if (summary.PeriodId != period.PeriodId || summary.LedgerBookId != bookId || summary.AccountingBasis != period.AccountingBasis)
            return new("Unavailable", now, [], "The ledger summary does not belong to this period and accounting basis.");
        if (!Balanced(summary))
            return new("Blocked", now, [period.PeriodId.ToString("D")],
                "The trial balance does not agree with gross period debits and credits. Reconcile the ledger.");
        // The lock itself changes status, version and completion time. Pin only financial facts.
        var revision = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            summary.LedgerBookId,
            summary.PeriodId,
            summary.AccountingBasis,
            summary.AccountingPolicyId,
            summary.AccountingPolicyVersion,
            summary.TotalDebits,
            summary.TotalCredits,
            summary.NetIncome,
            summary.TrialBalance
        }));
        return new("Ready", now, [$"trial-balance:{revision}"]);
    }

    internal static bool IsPending(ManualJournalEntryDraftDto draft, LedgerPeriodDto period)
        => BelongsToPeriod(draft, period)
            && draft.Status is not (ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked
                or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked or ManualJournalEntryStatusDto.Rejected);

    internal static bool BelongsToPeriod(ManualJournalEntryDraftDto draft, LedgerPeriodDto period)
        => draft.LedgerBookId == period.LedgerBookId
            && (MatchesPeriod(draft.PeriodId, period) || draft.AccountingDate >= period.StartDate && draft.AccountingDate <= period.EndDate);

    internal static bool Balanced(LedgerPeriodSummaryDto summary)
        => summary.TotalDebits == summary.TotalCredits
            && summary.TrialBalance.Sum(line => line.DebitTotal) == summary.TotalDebits
            && summary.TrialBalance.Sum(line => line.CreditTotal) == summary.TotalCredits;

    internal static LedgerPeriodDto? ResolvePeriod(IReadOnlyList<LedgerPeriodDto> periods, Guid bookId, string key)
    {
        var matches = periods.Where(p => p.LedgerBookId == bookId && MatchesPeriod(key, p)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool MatchesPeriod(string? key, LedgerPeriodDto period)
        => Guid.TryParse(key, out var id) ? id == period.PeriodId : string.Equals(period.Label, key, StringComparison.OrdinalIgnoreCase);
}
