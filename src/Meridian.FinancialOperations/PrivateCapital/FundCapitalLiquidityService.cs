using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <param name="SettledCash">Bank-confirmed cash at the close of <paramref name="AsOf"/>. Left empty, balances stay unstated; book cash never stands in for it.</param>
/// <param name="RedemptionPaymentDays">
/// Calendar days from dealing to payment. The register holds no payment terms, so this is the
/// operator's assumption, and it is required while a redemption is unpaid.
/// </param>
/// <param name="OtherCashflows">Dated flows the capital records do not hold, such as fees and investment settlements.</param>
public sealed record FundCapitalLiquidityFromRecordsRequest(
    DateOnly AsOf, DateOnly HorizonEnd, decimal? SettledCash = null, string? SettledCashSource = null, int? RedemptionPaymentDays = null,
    IReadOnlyList<FundScheduledCashflow>? OtherCashflows = null);

/// <param name="PostedLedgerCash">Cash posted in this book by the as-of date, to set beside the bank figure. Null when no cash line is posted.</param>
/// <param name="CommitmentsIncluded">False when no commitment authority is configured, so calls and commitments are missing rather than nil.</param>
/// <param name="Notes">Assumptions and gaps a reader needs before relying on the ladder.</param>
public sealed record FundCapitalLiquidityFromRecords(
    FundCapitalLiquidityLadder Ladder, decimal? PostedLedgerCash, bool CommitmentsIncluded, IReadOnlyList<string> Notes);

/// <summary>
/// Builds the capital liquidity ladder from retained records instead of typed activity: unpaid
/// redemptions and distributions and waiting subscriptions from every class register in the book, and
/// posted capital calls and receipts from the commitment register. It reads only.
/// </summary>
public sealed class FundCapitalLiquidityService(FundUnitRegisterService registers, IPrivateCapitalStore? commitments = null)
{
    public async Task<FundCapitalLiquidityFromRecords> BuildAsync(PrivateCapitalScopeDto scope, FundCapitalLiquidityFromRecordsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        if (request.AsOf == default || request.RedemptionPaymentDays is < 0 or > 3660)
            throw new ArgumentException("A ladder needs an as-of date, and payment days between 0 and 3660.", nameof(request));
        if (request.SettledCash is not null && string.IsNullOrWhiteSpace(request.SettledCashSource))
            throw new ArgumentException("Name the bank source of the settled cash.", nameof(request));

        var notes = new List<string>();
        var (classes, views, postedCash) = await registers.ReadBookAsync(scope, request.AsOf, ct).ConfigureAwait(false);
        var redemptions = new List<FundRedemptionObligation>();
        var distributions = new List<FundDistributionPayable>();
        foreach (var tie in classes)
        {
            var owed = tie.Rows.Where(static row => row.RegisterAmount < 0m).ToArray();
            if (owed.Any(static row => row.Outstanding is null))
                throw new InvalidOperationException($"A payment in class '{tie.ShareClassId}' is not evidenced in {scope.Currency}, so what is owed cannot be stated.");
            foreach (var row in owed.Where(static row => row.Outstanding < 0m))
                notes.Add($"{row.FundEventId} for {row.InvestorId} is overpaid by {-row.Outstanding} {scope.Currency}; the excess is not counted as cash to recover.");
            foreach (var row in owed.Where(static row => row.Kind == ManualJournalEntryTypeDto.Redemption && row.Outstanding > 0m))
            {
                var days = request.RedemptionPaymentDays
                    ?? throw new ArgumentException($"Redemption {row.FundEventId} is unpaid. State the days from dealing to payment; the register holds no payment terms.", nameof(request));
                redemptions.Add(new(row.FundEventId, row.InvestorId!, scope.Currency, FundRedemptionObligationStatus.Dealt, row.DealingDate!.Value.AddDays(days), row.Outstanding));
            }
            distributions.AddRange(owed.Where(static row => row.Kind == ManualJournalEntryTypeDto.Distribution && row.Outstanding > 0m)
                .GroupBy(static row => (row.FundEventId, row.PaymentDate))
                .Select(group => new FundDistributionPayable(group.Key.FundEventId, scope.Currency, group.Key.PaymentDate!.Value, group.Sum(static row => row.Outstanding!.Value))));
            if (tie.Rows.Count(static row => row.Status != FundUnitLedgerTieStatus.Matched) is > 0 and var unmatched)
                notes.Add($"Class '{tie.ShareClassId}' has {unmatched} line(s) that do not match posted capital. Amounts owed follow the register.");
        }
        if (redemptions.Count > 0)
            notes.Add($"Redemptions are assumed due {request.RedemptionPaymentDays} calendar days after dealing.");

        // An order can wait in one class only, but its identifier is unique within that class alone until it deals.
        var pending = views.SelectMany(view => view.PendingSubscriptions.Select(item => new FundPendingSubscription($"{view.ShareClassId}:{item.OrderId}", item.InvestorId,
            scope.Currency, item.RequestedForDealingDate, item.CashAmount))).ToArray();

        var (positions, calls, receipts) = await ReadCommitmentsAsync(scope, request.AsOf, notes, ct).ConfigureAwait(false);
        if (request.SettledCash is { } bank && postedCash is { } book && bank != book)
            notes.Add($"Bank cash and posted cash differ by {bank - book} {scope.Currency}. The ladder starts from the bank figure.");
        // A payment made but not yet posted is still listed as owed, so the ladder errs low rather than high.
        var ladder = FundCapitalLiquidityLadderBuilder.Build(new(scope.FundProfileId, request.AsOf, request.HorizonEnd,
            [new(scope.Currency, request.SettledCash, request.SettledCashSource?.Trim() ?? "not supplied")],
            positions, calls, receipts, pending, redemptions, distributions, request.OtherCashflows));
        return new(ladder, postedCash, commitments is not null, notes);
    }

    private async Task<(IReadOnlyList<FundCapitalCommitmentPosition>, IReadOnlyList<FundCapitalCallNotice>, IReadOnlyList<FundCapitalCallReceipt>)> ReadCommitmentsAsync(
        PrivateCapitalScopeDto scope, DateOnly asOf, List<string> notes, CancellationToken ct)
    {
        if (commitments is null)
        {
            notes.Add("No commitment authority is configured, so capital calls and commitments are missing from this ladder.");
            return ([], [], []);
        }
        var posted = (await commitments.ListPostingReceiptsAsync(scope, ct).ConfigureAwait(false)).Where(item => item.EffectiveDate <= asOf).ToArray();
        var due = (await commitments.ListCallsAsync(scope, ct).ConfigureAwait(false)).ToDictionary(static call => call.CallId, static call => call.DueDate, StringComparer.OrdinalIgnoreCase);
        // Only a posted issuance is owed; a planned call is not.
        var calls = posted.Where(static item => item.Kind == "Issuance").Select(item => new FundCapitalCallNotice(item.InstallmentId, item.CommitmentId,
            due.TryGetValue(item.CallId, out var date) ? date : throw new InvalidDataException($"Posted call '{item.CallId}' has no retained plan."), item.Amount)).ToArray();
        var receipts = posted.Where(static item => item.Kind == "Funding").Select(static item =>
            new FundCapitalCallReceipt(item.PostingId, item.InstallmentId, item.EffectiveDate, item.Amount)).ToArray();

        var positions = new List<FundCapitalCommitmentPosition>();
        foreach (var revisions in (await commitments.ListCommitmentsAsync(scope, ct).ConfigureAwait(false))
            .Where(item => item.ApprovalStatus == PrivateCapitalCommitmentApprovalStatus.Approved && item.EffectiveFrom <= asOf).GroupBy(static item => item.CommitmentId, StringComparer.Ordinal))
        {
            var current = revisions.OrderByDescending(static item => item.EffectiveFrom).ThenByDescending(static item => item.Revision).First();
            var called = calls.Where(call => call.CommitmentId == current.CommitmentId).Sum(static call => call.CalledAmount);
            if (current.IsActive)
                positions.Add(new(current.CommitmentId, current.InvestorId, scope.Currency, current.TotalCommitment));
            else if (called > 0m)
            {
                // What was called stays owed, but a closed commitment offers no further capacity.
                positions.Add(new(current.CommitmentId, current.InvestorId, scope.Currency, called));
                notes.Add($"Commitment '{current.CommitmentId}' is closed; only its called amount is counted.");
            }
        }
        return (positions, calls, receipts);
    }
}
