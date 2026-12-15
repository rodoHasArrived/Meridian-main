using Meridian.Contracts.AssetOperations;

namespace Meridian.Instruments.AssetOperations;

public static partial class AccountCashForecastEngine
{
    /// <summary>Apply dates only after allocating observed cash. Never revise evidence or persist the result.</summary>
    public static AccountFundingPreviewDto Preview(AccountCashForecastSnapshotDto baseline,
        IReadOnlyList<AccountCashTimingDto> assumptions, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(assumptions);
        if (baseline.EngineVersion != NativeEngineVersion || baseline.Inputs.CalculationVersion != NativeEngineVersion)
            throw new ArgumentException("Funding previews require a retained v4 forecast.");
        var retained = Build(baseline.Inputs);
        if (retained.SnapshotId != baseline.SnapshotId || retained.EvidenceHash != baseline.EvidenceHash)
            throw new ArgumentException("Forecast inputs do not match the retained baseline.");
        var inputs = retained.Inputs;
        var today = DateOnly.FromDateTime(inputs.RecordedAtUtc.UtcDateTime);
        var timing = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        if (assumptions.Count == 0)
            throw new ArgumentException("Select at least one outstanding cash flow.");
        foreach (var change in assumptions)
        {
            ct.ThrowIfCancellationRequested();
            if (change is null || string.IsNullOrWhiteSpace(change.ExpectedFlowId)
                || !timing.TryAdd(change.ExpectedFlowId, change.PaymentDate)
                || change.PaymentDate < today || change.PaymentDate < inputs.PeriodStart
                || retained.Residuals!.SingleOrDefaultIfUnique(row => row.ExpectedFlowId == change.ExpectedFlowId)
                    is not { RemainingAmount: not 0m, Status: not "Unexplained" })
                throw new ArgumentException("Each change requires a unique outstanding expectation and a prospective date.");
        }

        try
        {
            var scenario = BuildV2(inputs, NativeEngineVersion, timing);
            ct.ThrowIfCancellationRequested();
            return new(retained.SnapshotId, timing.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new AccountCashTimingDto(pair.Key, pair.Value)).ToArray(),
                scenario.Residuals!, scenario.CurrencyLadders!, scenario.Blockers);
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Hypothetical cash exceeds supported decimal arithmetic.", ex);
        }
    }
}
