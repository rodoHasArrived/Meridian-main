using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>Evidence-backed suggestions only; an unexplained cash residual never creates a journal.</summary>
public static class ThreeWayAdjustmentProposalBuilder
{
    public static IReadOnlyList<ThreeWayAdjustmentProposalDto> Build(IReadOnlyList<ThreeWaySourceSnapshotDto> sources,
        IReadOnlyList<ThreeWayReconciliationCheckDto> checks, DateTimeOffset cutoff)
    {
        var proposals = new List<ThreeWayAdjustmentProposalDto>();
        foreach (var check in checks.Where(check => check.Measure == "cash" && check.Status == "Break"))
        {
            var ledger = sources.SingleOrDefault(source => source.Source == "ledger");
            var broker = sources.SingleOrDefault(source => source.Source == "broker");
            var candidateFees = broker?.CashActivities.Where(activity => activity.PostedAtUtc <= cutoff
                && activity.PostedAtUtc <= broker.AsOfUtc && activity.Amount < 0m && activity.Currency == "USD"
                && string.Equals(activity.TransactionType, "FEE", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(activity.TransactionId)
                && !string.IsNullOrWhiteSpace(activity.EvidenceReference)
                && !(ledger?.PostedExternalTransactionIds.Contains(activity.TransactionId, StringComparer.Ordinal) ?? true))
                .OrderBy(activity => activity.PostedAtUtc).ThenBy(activity => activity.TransactionId, StringComparer.Ordinal).ToArray() ?? [];
            if (check.LeftSource != "ledger" || check.RightSource != "broker" || ledger is null || broker is null ||
                ledger.CoverageFailures.Count != 0 || broker.CoverageFailures.Count != 0 ||
                !ledger.TransactionIdentityCoverageComplete || !ledger.AccountingPeriodVersion.HasValue ||
                candidateFees.Length == 0 || broker.CashActivities.GroupBy(activity => activity.TransactionId, StringComparer.Ordinal).Any(group => group.Count() > 1) ||
                !check.LeftAmount.HasValue || !check.RightAmount.HasValue ||
                check.LeftAmount.Value + candidateFees.Sum(fee => fee.Amount) != check.RightAmount.Value ||
                checks.Any(other => other.Measure == "quantity" && other.Status != "Matched"))
            {
                proposals.Add(new(check.CheckId, "InsufficientEvidence",
                    "The independently retained, unposted USD fees do not exactly explain this cash difference with complete transaction-identity coverage.",
                    null, "USD", [], string.Empty));
                continue;
            }
            // Several fees are corrected oldest first. Once one posts, the rest still explain what remains.
            var fee = candidateFees[0];
            var description = candidateFees.Length == 1
                ? "Review the independently evidenced missing broker fee; prepare expense/cash draft only."
                : FormattableString.Invariant($"Review the oldest of {candidateFees.Length} missing broker fees that together explain the difference; prepare expense/cash draft only. Compare again after it posts for the next one.");
            var proof = Sha256Digest.ComputeUtf8(string.Join("\n", ledger.EvidenceReference, broker.EvidenceReference,
                fee.TransactionId, fee.Amount.ToString(CultureInfo.InvariantCulture), fee.Currency, fee.PostedAtUtc.ToString("O"),
                check.LeftAmount.Value.ToString(CultureInfo.InvariantCulture), check.RightAmount.Value.ToString(CultureInfo.InvariantCulture),
                ledger.AccountingPeriodVersion.Value.ToString(CultureInfo.InvariantCulture)));
            proposals.Add(new(check.CheckId, "Ready", description,
                -fee.Amount, fee.Currency, [fee.TransactionId], proof));
        }
        // A dividend's tax character and accrual are a person's decision, so this names the entry to
        // review instead of offering a draft. Only a "Ready" proposal can prepare one.
        foreach (var check in checks.Where(check => check is { Status: "Break", RightAmount: not null, LeftAmount: null }
            && check.Measure == ThreeWayCorporateActionMatcher.Measure
            && check.Classification == ThreeWayCorporateActionClassification.Unbooked))
        {
            var receipt = check.RightAmount > 0m;
            proposals.Add(new(check.CheckId, "ManualReview",
                $"{check.Explanation} Suggested entry after review: {(receipt ? "debit cash, credit" : "credit cash, debit")} the matching dividend or corporate-action account for {check.Symbol}, through its corporate-action case.",
                Math.Abs(check.RightAmount.Value), "USD", check.EvidenceIds, string.Empty));
        }
        return proposals;
    }
}
