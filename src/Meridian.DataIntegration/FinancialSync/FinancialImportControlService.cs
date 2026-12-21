using Meridian.Contracts.Integrations;

namespace Meridian.DataIntegration.FinancialSync;

public sealed record FinancialBalanceWindow(Guid AccountId, string Currency, DateOnly OpeningDate,
    decimal Opening, DateOnly ClosingDate, decimal Closing, Guid? OpeningBatchId = null, Guid? ClosingBatchId = null);

public static class FinancialImportControlService
{
    public static FinancialImportPlan Validate(FinancialSyncRequest request, int attempt, IReadOnlyList<FinancialSyncPage> pages,
        IReadOnlyList<FinancialTransactionRevision> current, IReadOnlyList<FinancialBalanceWindow> balances,
        IReadOnlySet<int>? exclusions = null)
    {
        if (pages.Count == 0 || pages.Where((p, i) => p.Evidence.Attempt != attempt || p.Evidence.Ordinal != i + 1 ||
            p.Evidence.HasMore != (i < pages.Count - 1) || p.Evidence.Received != p.Records.Count || !p.MatchesDigest()).Any())
            throw new InvalidDataException("Financial controls require one complete, ordered attempt.");

        var received = pages.Sum(p => p.Evidence.Received);
        var rows = pages.SelectMany(p => p.Records).ToArray();
        if (current.Any(r => request.Scope.SourceKey(r.Observation.ExternalAccountId, r.Observation.TransactionId) != r.SourceKey ||
            !request.Accounts.Any(a => a.AccountId == r.AccountId && a.ExternalAccountId == r.Observation.ExternalAccountId)))
            throw new InvalidDataException("The current projection belongs to another financial mapping.");
        var plan = FinancialTransactionRevisionPlanner.Plan(request, rows, current, exclusions);
        if (!plan.Counts.Balanced || plan.Counts.Received != received || plan.Counts.Excluded != (exclusions?.Count ?? 0))
            throw new InvalidDataException("Every received operation must have one disposition.");

        var effective = current.ToDictionary(r => r.SourceKey, StringComparer.Ordinal);
        foreach (var revision in plan.Revisions)
            effective[revision.SourceKey] = revision;

        var issues = plan.Issues.ToList();
        var controls = new List<FinancialControlTotal>();
        foreach (var account in request.Accounts)
        {
            var activity = effective.Values.Where(r => r.AccountId == account.AccountId &&
                r.Observation.IsPosted && r.Observation.Currency == account.Currency).Select(r => r.Observation).ToArray();
            var dates = plan.Revisions.Where(r => r.AccountId == account.AccountId)
                .SelectMany(r => new[] { r.PreviousDate, r.Observation.BookingDate }).OfType<DateOnly>().ToArray();
            var comparable = balances.Where(b => b.AccountId == account.AccountId && b.Currency == account.Currency &&
                b.OpeningDate < b.ClosingDate && dates.All(d => d > b.OpeningDate && d <= b.ClosingDate)).ToArray();
            var window = comparable.Length == 1 && plan.Issues.Count == 0 && plan.Counts.Excluded == 0 ? comparable[0] : null;
            if (window is not null)
                activity = activity.Where(o => o.BookingDate > window.OpeningDate && o.BookingDate <= window.ClosingDate).ToArray();

            var inflows = -activity.Where(o => o.ProviderAmount < 0).Sum(o => o.ProviderAmount!.Value);
            var outflows = activity.Where(o => o.ProviderAmount > 0).Sum(o => o.ProviderAmount!.Value);
            var expected = window?.Opening + inflows - outflows;
            var variance = window?.Closing - expected;
            var verification = variance switch
            {
                null => FinancialVerification.Unavailable,
                0 => FinancialVerification.Verified,
                _ => FinancialVerification.Variance
            };
            if (verification == FinancialVerification.Variance)
                issues.Add(new(Guid.NewGuid(), 0, account.AccountId, "balance-variance", false, account.Currency));
            controls.Add(new(account.AccountId, account.Currency, window?.OpeningDate.AddDays(1), window?.ClosingDate,
                window?.Opening, inflows, outflows, window?.Closing, expected, variance, verification, window?.OpeningBatchId, window?.ClosingBatchId));
        }
        var overall = controls.Any(t => t.Verification == FinancialVerification.Variance) ? FinancialVerification.Variance :
            controls.Count > 0 && controls.All(t => t.Verification == FinancialVerification.Verified)
                ? FinancialVerification.Verified : FinancialVerification.Unavailable;
        return new(plan.Revisions, plan.Counts, issues, controls, overall);
    }
}
