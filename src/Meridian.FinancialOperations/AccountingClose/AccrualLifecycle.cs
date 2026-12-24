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

/// <summary>A cash payment that may settle an accrual. <paramref name="Amount"/> is the positive amount paid.</summary>
public sealed record AccrualSettlementPayment(
    string LineId,
    DateOnly Date,
    decimal Amount,
    string Currency,
    string CashAccountCode,
    string? ObligationKey = null,
    string? Counterparty = null);

/// <summary>Outcome of matching one accrual to payments.</summary>
public enum AccrualTrueUpOutcome
{
    /// <summary>One payment matched and a settlement draft is proposed.</summary>
    Proposed,

    /// <summary>No payment matched yet; the accrual stays open.</summary>
    Unmatched,

    /// <summary>More than one payment, or a payment shared with another accrual, matched; an operator decides.</summary>
    Ambiguous,

    /// <summary>The accrual cannot be trued up (wrong shape or no accrued amount).</summary>
    Blocked
}

/// <summary>A draft settlement and true-up for the manual journal workbench.</summary>
public sealed record AccrualTrueUpDraft(
    string IdempotencyKey,
    string AccrualJournalId,
    string PaymentLineId,
    DateOnly AccountingDate,
    string Currency,
    string Description,
    IReadOnlyList<AccrualJournalLine> Lines,
    decimal AccruedAmount,
    decimal ActualAmount,
    decimal Variance,
    bool RequiresReview);

/// <summary>The true-up decision for one accrual.</summary>
public sealed record AccrualTrueUpProposal(
    string AccrualJournalId,
    AccrualTrueUpOutcome Outcome,
    AccrualTrueUpDraft? Draft,
    IReadOnlyList<string> CandidatePaymentLineIds,
    string Reason);

/// <summary>
/// Closes the loop from estimate to actual. A payment matches an accrual by obligation key, or by
/// counterparty with an amount within tolerance; it must be in the accrual's currency and dated on
/// or after it. Only one-to-one matches are proposed.
/// For a settling accrual the draft clears the liability and books the difference to expense.
/// For a reversing accrual the reversal already removed the estimate, so the draft books the full
/// actual to expense and reports the variance for review.
/// </summary>
public static class AccrualTrueUpPlanner
{
    public static IReadOnlyList<AccrualTrueUpProposal> Propose(
        IReadOnlyList<PostedAccrual> openAccruals,
        IReadOnlyList<AccrualSettlementPayment> payments,
        decimal matchTolerancePercent = 10m,
        decimal reviewVariancePercent = 5m)
    {
        ArgumentNullException.ThrowIfNull(openAccruals);
        ArgumentNullException.ThrowIfNull(payments);
        ArgumentOutOfRangeException.ThrowIfNegative(matchTolerancePercent);
        ArgumentOutOfRangeException.ThrowIfNegative(reviewVariancePercent);

        var candidates = openAccruals.ToDictionary(accrual => accrual.JournalId,
            accrual => payments.Where(payment => IsCandidate(accrual, payment, matchTolerancePercent)).ToArray(), StringComparer.Ordinal);
        var claims = candidates.Values.SelectMany(list => list).GroupBy(payment => payment.LineId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var proposals = new List<AccrualTrueUpProposal>();
        foreach (var accrual in openAccruals)
        {
            var accrued = accrual.AccruedAmount;
            var found = candidates[accrual.JournalId];
            var ids = found.Select(payment => payment.LineId).ToArray();
            if (accrued <= 0m)
            {
                proposals.Add(new(accrual.JournalId, AccrualTrueUpOutcome.Blocked, null, ids,
                    "The accrual does not credit its accrued liability account, so it is not an expense accrual this planner supports."));
                continue;
            }

            if (found.Length == 0)
            {
                proposals.Add(new(accrual.JournalId, AccrualTrueUpOutcome.Unmatched, null, ids, "No payment matches this accrual yet."));
                continue;
            }

            if (found.Length > 1 || claims[found[0].LineId] > 1)
            {
                proposals.Add(new(accrual.JournalId, AccrualTrueUpOutcome.Ambiguous, null, ids,
                    "More than one payment could settle this accrual, or the payment could settle another accrual too."));
                continue;
            }

            var payment = found[0];
            var actual = payment.Amount;
            var variance = actual - accrued;
            var reviewLimit = Math.Abs(accrued) * reviewVariancePercent / 100m;
            AccrualJournalLine[] lines;
            string description;
            if (accrual.ReverseOnNextPeriodOpen)
            {
                lines = [new(accrual.ExpenseAccountCode, actual, 0m), new(payment.CashAccountCode, 0m, actual)];
                description = $"Actual for reversed accrual {accrual.JournalId}";
            }
            else
            {
                var expenseLine = variance switch
                {
                    > 0m => new AccrualJournalLine(accrual.ExpenseAccountCode, variance, 0m),
                    < 0m => new AccrualJournalLine(accrual.ExpenseAccountCode, 0m, -variance),
                    _ => null
                };
                lines = new[] { new AccrualJournalLine(accrual.AccruedLiabilityAccountCode, accrued, 0m), expenseLine, new AccrualJournalLine(payment.CashAccountCode, 0m, actual) }
                    .Where(line => line is not null).Select(line => line!).ToArray();
                description = $"Settlement and true-up of accrual {accrual.JournalId}";
            }

            var draft = new AccrualTrueUpDraft($"accrual-true-up:{accrual.JournalId}:{payment.LineId}", accrual.JournalId, payment.LineId,
                payment.Date, accrual.Currency, description, lines, accrued, actual, variance, Math.Abs(variance) > reviewLimit);
            proposals.Add(new(accrual.JournalId, AccrualTrueUpOutcome.Proposed, draft, ids,
                variance == 0m ? "The payment equals the accrual." : $"The payment differs from the accrual by {variance}."));
        }

        return proposals;
    }

    private static bool IsCandidate(PostedAccrual accrual, AccrualSettlementPayment payment, decimal tolerancePercent)
    {
        if (payment.Amount <= 0m || payment.Date < accrual.AccrualDate ||
            !string.Equals(payment.Currency.Trim(), accrual.Currency.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(accrual.ObligationKey) && !string.IsNullOrWhiteSpace(payment.ObligationKey))
            return string.Equals(accrual.ObligationKey.Trim(), payment.ObligationKey.Trim(), StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(accrual.Counterparty) || string.IsNullOrWhiteSpace(payment.Counterparty) ||
            !string.Equals(accrual.Counterparty.Trim(), payment.Counterparty.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        var accrued = accrual.AccruedAmount;
        return accrued > 0m && Math.Abs(payment.Amount - accrued) <= accrued * tolerancePercent / 100m;
    }
}
