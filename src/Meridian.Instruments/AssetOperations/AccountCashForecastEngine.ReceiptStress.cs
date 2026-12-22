using Meridian.Contracts.AssetOperations;

namespace Meridian.Instruments.AssetOperations;

public static partial class AccountCashForecastEngine
{
    /// <summary>
    /// Condition on one retained forecast. Withhold only native positive residuals, individually
    /// and together, through the inclusive end. Observations, obligations and FX are never moved.
    /// </summary>
    public static ReceiptStressDto StressReceipts(AccountCashForecastSnapshotDto snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var input = snapshot.Inputs;
        if (snapshot.EngineVersion != NativeEngineVersion || input.CalculationVersion != NativeEngineVersion)
            throw new ArgumentException("Prepare a v4 forecast to inspect receipt dependencies.");
        var asOf = DateOnly.FromDateTime(input.RecordedAtUtc.UtcDateTime);
        if (asOf < input.PeriodStart || asOf > input.PeriodEnd || input.ClosingCash is not null || input.NativeClosingBalances?.Count > 0)
            throw new ArgumentException("Choose an open forecast recorded within the cash period, without closing observations.");
        if (input.Flows.Count > 2000)
            throw new ArgumentException("Receipt analysis supports up to 2,000 flows per snapshot.");

        // Trust only deterministic replay. An absent closing observation is normal for an open
        // forecast. Missing translation cannot affect a native ladder. Reject all other issues.
        var replay = Build(input);
        if (replay.SnapshotId != snapshot.SnapshotId || replay.EvidenceHash != snapshot.EvidenceHash)
            throw new InvalidDataException("Retained receipt evidence changed.");
        if (replay.CurrencyLadders is not { Count: > 0 } ladders || replay.Residuals is null ||
            replay.Blockers.Any(issue => issue.Code is not ("cash-forecast.closing-required" or "cash-forecast.fx-required")) ||
            ladders.Any(row => !row.IsDecisionReady || row.Liquidity is null))
            throw new ArgumentException("Resolve native cash evidence blockers before comparing deferrals.");

        if (input.Flows.Any(row => string.IsNullOrWhiteSpace(row.FlowId)))
            throw new ArgumentException("Every cash movement requires a retained flow identity.");
        var expected = input.Flows.Where(row => row.Status == AccountCashFlowStatus.Expected)
            .ToDictionary(row => row.FlowId, StringComparer.Ordinal);
        var outstanding = replay.Residuals.Where(row => row.IncludedInForecast && row.RemainingAmount > 0m).ToArray();
        if (outstanding.Length > 250)
            throw new ArgumentException("Receipt analysis supports up to 250 included outstanding credits.");
        var results = new List<CurrencyReceiptStressDto>();
        try
        {
            foreach (var ladder in ladders)
            {
                ct.ThrowIfCancellationRequested();
                var currency = ladder.BaseCurrency;
                // Decimal can discard low digits on addition without throwing. Bound the
                // absolute sum (including gross allocations) before relying on minor units.
                var scale = CurrencyMinorUnits(currency) switch { 0 => 1m, 3 => 1000m, _ => 100m };
                var magnitude = Math.Abs(ladder.OpeningCash) + Math.Abs(ladder.MinimumCashThreshold)
                    + input.Flows.Where(row => row.Currency == currency).Sum(row => Math.Abs(row.Amount))
                    + ladder.Contributions.Sum(row => Math.Abs(row.Amount));
                if (magnitude >= decimal.MaxValue / scale ||
                    Round(ladder.MinimumCashThreshold, currency) != ladder.MinimumCashThreshold)
                    throw new ArgumentException("Amounts or reserve exceed supported native currency precision.");
                // Anchor after observed cash (including any already received today). Earlier
                // shortages must not mask a new breach. Only prospective residuals remain.
                var opening = ladder.OpeningCash + ladder.Contributions
                    .Where(row => row.DisplayName.StartsWith("receipt:", StringComparison.Ordinal))
                    .Sum(row => row.Amount);
                var future = ladder.Contributions
                    .Where(row => row.DisplayName.StartsWith("residual:", StringComparison.Ordinal)).ToArray();
                if (future.Any(row => row.DueDate < asOf) || ladder.Contributions.Any(row =>
                    !row.DisplayName.StartsWith("receipt:", StringComparison.Ordinal) &&
                    !row.DisplayName.StartsWith("residual:", StringComparison.Ordinal)))
                    throw new InvalidDataException("Native cash has unrecognized receipt semantics.");
                var baseline = Without(_ => true);
                var rows = new List<ReceiptDeferralDto>();
                var omitted = new HashSet<string>(StringComparer.Ordinal);
                foreach (var residual in outstanding.Where(row => row.Currency == currency))
                {
                    ct.ThrowIfCancellationRequested();
                    var flow = expected[residual.ExpectedFlowId];
                    // BuildV2 namespaces residual and observed rows separately before BuildV1
                    // carries their FlowId into DisplayName. Check the full binding before use.
                    var key = $"residual:{flow.FlowId}";
                    var credit = ladder.Contributions.SingleOrDefaultIfUnique(row => row.DisplayName == key);
                    if (credit is null || credit.Currency != currency || credit.SecurityId != (flow.SecurityId ?? Guid.Empty)
                        || credit.SourceEntityId != flow.Provenance.SourceEntityId
                        || credit.DueDate != (residual.RevisedReceiptDate ?? residual.OriginalReceiptDate)
                        || credit.Amount != Round(residual.RemainingAmount, currency) || !omitted.Add(key))
                        throw new InvalidDataException("Outstanding receipt cannot be traced to its native contribution.");

                    var single = Without(row => row.DisplayName != key);
                    rows.Add(new(flow.FlowId, flow.VersionId, credit.DueDate, credit.Amount, single,
                        single.AdditionalFundingRequired - baseline.AdditionalFundingRequired));
                }

                var joint = Without(row => !omitted.Contains(row.DisplayName));
                var increase = joint.AdditionalFundingRequired - baseline.AdditionalFundingRequired;
                var withheld = joint.MinimumAtOpening ? 0m :
                    rows.Where(row => row.ReceiptDate <= joint.MinimumCashDate).Sum(row => row.Amount);
                var original = joint.MinimumAtOpening ? opening : opening +
                    future.Where(row => row.DueDate <= joint.MinimumCashDate).Sum(row => row.Amount);
                if (original - withheld != joint.MinimumCash || increase < 0m ||
                    rows.Any(row => row.Increase < 0m || row.Increase > increase))
                    throw new InvalidDataException("Receipt stress does not reconcile to native cash.");
                results.Add(new(currency, ladder.MinimumCashThreshold, baseline, joint, increase,
                    increase > 0m && rows.All(row => row.Increase == 0m), original, withheld,
                    rows.OrderByDescending(row => row.Increase).ThenBy(row => row.Deferred.FirstBreachDate)
                        .ThenBy(row => row.ReceiptDate).ThenBy(row => row.ExpectedFlowId, StringComparer.Ordinal).ToArray()));

                PortfolioCashLiquidityDto Without(Func<PortfolioCashLadderContributionDto, bool> keep) =>
                    PortfolioCashLadderEngine.BuildFromRetainedContributions(asOf, input.PeriodEnd,
                        currency, opening, future.Where(keep).ToArray(),
                        ladder.MinimumCashThreshold, input.PeriodEnd.DayNumber - asOf.DayNumber + 1, input.RecordedAtUtc, [], daily: true).Liquidity!;
            }
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Receipt scenarios exceed supported decimal arithmetic.", ex);
        }
        return new("native-receipt-deferral-v1", replay.SnapshotId, input.Scope, input.RecordedAtUtc, input.PeriodEnd, results);
    }
}
