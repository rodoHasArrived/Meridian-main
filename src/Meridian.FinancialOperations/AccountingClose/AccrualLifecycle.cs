namespace Meridian.FinancialOperations.AccountingClose;

/// <summary>One line of an accrual or of a draft the accrual planners propose.</summary>
public sealed record AccrualJournalLine(string AccountCode, decimal Debit, decimal Credit);

/// <summary>
/// A posted expense accrual: a debit to <paramref name="ExpenseAccountCode"/> and a credit to
/// <paramref name="AccruedLiabilityAccountCode"/>. When <paramref name="ReverseOnNextPeriodOpen"/>
/// is true the accrual is reversed on the first day of the next open period and the later
/// invoice or payment is booked in full; otherwise the payment clears the liability directly and
/// any difference is trued up to expense.
/// </summary>
public sealed record PostedAccrual(
    string JournalId,
    DateOnly AccrualDate,
    string Currency,
    IReadOnlyList<AccrualJournalLine> Lines,
    string ExpenseAccountCode,
    string AccruedLiabilityAccountCode,
    bool ReverseOnNextPeriodOpen,
    string? ObligationKey = null,
    string? Counterparty = null)
{
    /// <summary>Net credit on the accrued liability account; positive for an expense accrual.</summary>
    public decimal AccruedAmount => Lines
        .Where(line => string.Equals(line.AccountCode, AccruedLiabilityAccountCode, StringComparison.OrdinalIgnoreCase))
        .Sum(line => line.Credit - line.Debit);
}

/// <summary>An accounting period and whether it is locked.</summary>
public sealed record AccrualAccountingPeriod(string PeriodId, DateOnly Start, DateOnly End, bool IsLocked);

/// <summary>What the reversal planner decided for one accrual.</summary>
public enum AccrualReversalOutcome
{
    Planned,
    AlreadyReversed,
    NotReversing,
    Blocked
}

/// <summary>A draft reversal for the manual journal workbench.</summary>
public sealed record AccrualReversalDraft(
    string IdempotencyKey,
    string ReversesJournalId,
    string PeriodId,
    DateOnly AccountingDate,
    string Currency,
    string Description,
    IReadOnlyList<AccrualJournalLine> Lines);

/// <summary>The reversal decision for one accrual.</summary>
public sealed record AccrualReversalPlan(string JournalId, AccrualReversalOutcome Outcome, AccrualReversalDraft? Draft, string Reason);

/// <summary>
/// Plans reversals of accruals marked to reverse. Each reversal swaps every line's debit and
/// credit, is dated on the first day of the first unlocked period after the accrual's period,
/// and carries a stable idempotency key so a rerun never reverses the same accrual twice.
/// </summary>
public static class AccrualReversalPlanner
{
    public static string IdempotencyKey(string journalId) => $"accrual-reversal:{journalId}";

    public static IReadOnlyList<AccrualReversalPlan> Plan(
        IEnumerable<PostedAccrual> accruals,
        IReadOnlyList<AccrualAccountingPeriod> periods,
        IReadOnlySet<string> existingIdempotencyKeys)
    {
        ArgumentNullException.ThrowIfNull(accruals);
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentNullException.ThrowIfNull(existingIdempotencyKeys);
        var ordered = periods.OrderBy(period => period.Start).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].Start <= ordered[i - 1].End)
                throw new ArgumentException($"Periods '{ordered[i - 1].PeriodId}' and '{ordered[i].PeriodId}' overlap.", nameof(periods));
        }

        var plans = new List<AccrualReversalPlan>();
        foreach (var accrual in accruals)
        {
            if (!accrual.ReverseOnNextPeriodOpen)
            {
                plans.Add(new(accrual.JournalId, AccrualReversalOutcome.NotReversing, null, "The accrual is cleared by its settlement, not reversed."));
                continue;
            }

            var key = IdempotencyKey(accrual.JournalId);
            if (existingIdempotencyKeys.Contains(key))
            {
                plans.Add(new(accrual.JournalId, AccrualReversalOutcome.AlreadyReversed, null, "A reversal with this key already exists."));
                continue;
            }

            if (accrual.Lines.Sum(line => line.Debit) != accrual.Lines.Sum(line => line.Credit))
            {
                plans.Add(new(accrual.JournalId, AccrualReversalOutcome.Blocked, null, "The accrual does not balance, so it cannot be reversed."));
                continue;
            }

            var home = Array.FindIndex(ordered, period => accrual.AccrualDate >= period.Start && accrual.AccrualDate <= period.End);
            if (home < 0)
            {
                plans.Add(new(accrual.JournalId, AccrualReversalOutcome.Blocked, null, $"No declared period contains {accrual.AccrualDate:yyyy-MM-dd}."));
                continue;
            }

            var target = ordered.Skip(home + 1).FirstOrDefault(period => !period.IsLocked);
            if (target is null)
            {
                plans.Add(new(accrual.JournalId, AccrualReversalOutcome.Blocked, null, "No open period follows the accrual's period; declare or reopen one first."));
                continue;
            }

            var lines = accrual.Lines.Select(line => new AccrualJournalLine(line.AccountCode, line.Credit, line.Debit)).ToArray();
            var skipped = ordered[home + 1].PeriodId != target.PeriodId ? $" Locked period(s) after the accrual were skipped." : string.Empty;
            plans.Add(new(accrual.JournalId, AccrualReversalOutcome.Planned,
                new AccrualReversalDraft(key, accrual.JournalId, target.PeriodId, target.Start, accrual.Currency,
                    $"Reversal of accrual {accrual.JournalId}", lines),
                $"Reverses on {target.Start:yyyy-MM-dd}, the first day of period {target.PeriodId}.{skipped}"));
        }

        return plans;
    }
}

/// <summary>
/// A posted cash payment that may settle an accrual. <paramref name="Amount"/> is the positive
/// amount paid. The payment journal itself (debit the liability or expense, credit cash) is
/// drafted and posted by the bank payment workflow; this planner never books cash.
/// </summary>
public sealed record AccrualSettlementPayment(
    string LineId,
    DateOnly Date,
    decimal Amount,
    string Currency,
    string CashAccountCode,
    string? ObligationKey = null,
    string? Counterparty = null);

/// <summary>
/// Ledger facts the true-up needs. <see cref="PostedReversalDates"/> maps an accrual journal id to
/// the accounting date of its posted reversal. <see cref="SettledAmounts"/> maps an accrual
/// journal id to what posted payments other than the one being planned have already paid.
/// </summary>
public sealed record AccrualTrueUpContext(
    IReadOnlyList<AccrualAccountingPeriod> Periods,
    IReadOnlyDictionary<string, DateOnly> PostedReversalDates,
    IReadOnlyDictionary<string, decimal> SettledAmounts);

/// <summary>Outcome of matching one accrual to payments.</summary>
public enum AccrualTrueUpOutcome
{
    /// <summary>A final payment left a difference on the liability; a true-up draft is proposed.</summary>
    Proposed,

    /// <summary>A final payment cleared the open balance exactly; nothing to true up.</summary>
    Settled,

    /// <summary>The payment covers only part of the open balance; the rest stays open and nothing is trued up.</summary>
    PartiallySettled,

    /// <summary>A reversed accrual was paid; the payment books the actual, so only the variance is reported.</summary>
    VarianceReported,

    /// <summary>No payment matched yet; the accrual stays open.</summary>
    Unmatched,

    /// <summary>More than one payment, or a payment shared with another accrual, matched; an operator decides.</summary>
    Ambiguous,

    /// <summary>The accrual cannot be trued up: wrong shape, already settled, reversal not posted, locked period or overpayment.</summary>
    Blocked
}

/// <summary>
/// A draft true-up for the manual journal workbench. It only moves the remaining accrual balance
/// between the accrued liability and expense; it carries no cash line.
/// </summary>
public sealed record AccrualTrueUpDraft(
    string IdempotencyKey,
    string AccrualJournalId,
    string PaymentLineId,
    DateOnly AccountingDate,
    string Currency,
    string Description,
    IReadOnlyList<AccrualJournalLine> Lines,
    decimal AccruedAmount,
    decimal OpenBalanceBefore,
    decimal PaymentAmount,
    decimal Variance,
    bool RequiresReview);

/// <summary>The true-up decision for one accrual.</summary>
public sealed record AccrualTrueUpProposal(
    string AccrualJournalId,
    AccrualTrueUpOutcome Outcome,
    AccrualTrueUpDraft? Draft,
    IReadOnlyList<string> CandidatePaymentLineIds,
    decimal Variance,
    bool RequiresReview,
    string Reason);

/// <summary>
/// Closes the loop from estimate to actual without booking cash. A payment matches an accrual by
/// obligation key or by counterparty; it must be in the accrual's currency, dated on or after the
/// accrual, and outside any locked period. Only one-to-one matches count.
/// <para>
/// For a settling accrual the open balance is the accrued amount less posted payments. A payment
/// within tolerance of the open balance is final: any difference left on the liability is moved
/// to expense. A smaller payment is partial and leaves the rest open; a larger one is refused.
/// </para>
/// <para>
/// For a reversing accrual the reversal must already be posted and the payment dated on or after
/// it; otherwise the estimate and the actual would both sit in expense. The payment books the full
/// actual, so nothing is drafted and the variance is reported for review.
/// </para>
/// </summary>
public static class AccrualTrueUpPlanner
{
    public static IReadOnlyList<AccrualTrueUpProposal> Propose(
        IReadOnlyList<PostedAccrual> openAccruals,
        IReadOnlyList<AccrualSettlementPayment> payments,
        AccrualTrueUpContext context,
        decimal finalPaymentTolerancePercent = 10m,
        decimal reviewVariancePercent = 5m)
    {
        ArgumentNullException.ThrowIfNull(openAccruals);
        ArgumentNullException.ThrowIfNull(payments);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfNegative(finalPaymentTolerancePercent);
        ArgumentOutOfRangeException.ThrowIfNegative(reviewVariancePercent);

        var candidates = openAccruals.ToDictionary(accrual => accrual.JournalId,
            accrual => payments.Where(payment => IsCandidate(accrual, payment)).ToArray(), StringComparer.Ordinal);
        var claims = candidates.Values.SelectMany(list => list).GroupBy(payment => payment.LineId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var proposals = new List<AccrualTrueUpProposal>();
        foreach (var accrual in openAccruals)
        {
            var accrued = accrual.AccruedAmount;
            var found = candidates[accrual.JournalId];
            var ids = found.Select(payment => payment.LineId).ToArray();
            AccrualTrueUpProposal Decide(AccrualTrueUpOutcome outcome, string reason, decimal variance = 0m, bool review = false, AccrualTrueUpDraft? draft = null) =>
                new(accrual.JournalId, outcome, draft, ids, variance, review, reason);

            if (accrued <= 0m)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Blocked,
                    "The accrual does not credit its accrued liability account, so it is not an expense accrual this planner supports."));
                continue;
            }

            if (found.Length == 0)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Unmatched, "No payment matches this accrual yet."));
                continue;
            }

            if (found.Length > 1 || claims[found[0].LineId] > 1)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Ambiguous,
                    "More than one payment could settle this accrual, or the payment could settle another accrual too."));
                continue;
            }

            var payment = found[0];
            if (context.Periods.FirstOrDefault(period => payment.Date >= period.Start && payment.Date <= period.End) is not { IsLocked: false })
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Blocked, $"The payment date {payment.Date:yyyy-MM-dd} is in a locked or undeclared period."));
                continue;
            }

            var reviewLimit = accrued * reviewVariancePercent / 100m;
            if (accrual.ReverseOnNextPeriodOpen)
            {
                if (!context.PostedReversalDates.TryGetValue(accrual.JournalId, out var reversedOn))
                {
                    proposals.Add(Decide(AccrualTrueUpOutcome.Blocked,
                        "The accrual is marked to reverse, but no posted reversal exists. Post the reversal first, or settle the liability instead."));
                    continue;
                }

                if (payment.Date < reversedOn)
                {
                    proposals.Add(Decide(AccrualTrueUpOutcome.Blocked,
                        $"The payment on {payment.Date:yyyy-MM-dd} predates the reversal on {reversedOn:yyyy-MM-dd}; booking it to expense would count the expense twice. Settle the liability instead."));
                    continue;
                }

                var reversedVariance = payment.Amount - accrued;
                proposals.Add(Decide(AccrualTrueUpOutcome.VarianceReported,
                    $"The reversal removed the estimate of {accrued}; the payment of {payment.Amount} books the actual. Nothing is drafted.",
                    reversedVariance, Math.Abs(reversedVariance) > reviewLimit));
                continue;
            }

            var settled = context.SettledAmounts.GetValueOrDefault(accrual.JournalId);
            var open = accrued - settled;
            if (open <= 0m)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Blocked, "Posted payments already settle this accrual in full."));
                continue;
            }

            var tolerance = accrued * finalPaymentTolerancePercent / 100m;
            var variance = payment.Amount - open;
            if (variance < -tolerance)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.PartiallySettled,
                    $"The payment of {payment.Amount} covers part of the open balance of {open}; {open - payment.Amount} stays open.", variance));
                continue;
            }

            if (variance > tolerance)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Blocked,
                    $"The payment of {payment.Amount} exceeds the open balance of {open} by more than the tolerance; an operator must decide.", variance, true));
                continue;
            }

            if (variance == 0m)
            {
                proposals.Add(Decide(AccrualTrueUpOutcome.Settled, "The payment clears the open balance exactly."));
                continue;
            }

            // After the payment the liability holds open - payment = -variance. Move it to expense.
            AccrualJournalLine[] lines = variance < 0m
                ? [new(accrual.AccruedLiabilityAccountCode, -variance, 0m), new(accrual.ExpenseAccountCode, 0m, -variance)]
                : [new(accrual.ExpenseAccountCode, variance, 0m), new(accrual.AccruedLiabilityAccountCode, 0m, variance)];
            var review = Math.Abs(variance) > reviewLimit;
            var draft = new AccrualTrueUpDraft($"accrual-true-up:{accrual.JournalId}:{payment.LineId}", accrual.JournalId, payment.LineId,
                payment.Date, accrual.Currency, $"True-up of accrual {accrual.JournalId} after final payment {payment.LineId}", lines,
                accrued, open, payment.Amount, variance, review);
            proposals.Add(Decide(AccrualTrueUpOutcome.Proposed,
                $"The final payment differs from the open balance by {variance}; the difference moves from the liability to expense.", variance, review, draft));
        }

        return proposals;
    }

    private static bool IsCandidate(PostedAccrual accrual, AccrualSettlementPayment payment)
    {
        if (payment.Amount <= 0m || payment.Date < accrual.AccrualDate ||
            !string.Equals(payment.Currency.Trim(), accrual.Currency.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(accrual.ObligationKey) && !string.IsNullOrWhiteSpace(payment.ObligationKey))
            return string.Equals(accrual.ObligationKey.Trim(), payment.ObligationKey.Trim(), StringComparison.OrdinalIgnoreCase);
        return !string.IsNullOrWhiteSpace(accrual.Counterparty) && !string.IsNullOrWhiteSpace(payment.Counterparty) &&
            string.Equals(accrual.Counterparty.Trim(), payment.Counterparty.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
