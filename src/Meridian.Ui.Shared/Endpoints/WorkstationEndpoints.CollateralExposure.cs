using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Collateral exposure snapshot composition for the workstation API surface: builds the
/// counterparty/product exposure, margin, collateral-call, threshold-breach, and trend view from
/// collateral input rows. When no rows have been ingested the snapshot is honestly empty —
/// fabricated demo rows are never substituted. Money and ratios are kept apart: a shortfall is an
/// amount in the exposure's currency, a breach is a ratio against a ratio, and exposures in
/// different currencies are never added. The buffer holds current state, not history, so the trend
/// carries only what was observed: one point per currency at its newest observation. Split out of the WorkstationEndpoints core partial
/// as a behavior-preserving relocation; the inline collateral route lambda and the shared
/// NormalizeOperatorInboxToken helper remain in core.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static ExposureSnapshotDto BuildCollateralExposureSnapshot(
        CollateralExposureService service,
        IReadOnlyList<CollateralInputRow> rows)
    {
        var now = DateTimeOffset.UtcNow;
        var snapshots = service.BuildSnapshots(rows);
        var breaches = service.EvaluateBreaches(snapshots);
        var breachDtos = breaches.Select(breach => new ThresholdBreachDto(
            breach.Counterparty,
            breach.Severity.ToString(),
            breach.CoverageRatio,
            breach.Severity == ThresholdSeverity.HardBreach ? breach.HardBreachLevel : breach.EarlyWarningLevel,
            now,
            breach.Message,
            breach.Currency)).ToArray();

        var counterpartyDtos = snapshots.Select(static snapshot => new CounterpartyExposureDto(
            snapshot.Counterparty,
            snapshot.NetExposure,
            snapshot.GrossExposure,
            snapshot.CollateralBalance,
            snapshot.HaircutAdjustedCollateral,
            new MarginRequirementDto(snapshot.InitialMargin, snapshot.VariationMargin, snapshot.RequiredCollateral),
            snapshot.HaircutAdjustedCollateral >= snapshot.RequiredCollateral,
            snapshot.ProductDecomposition.Select(static product => new ProductExposureDto(
                product.ProductType,
                product.NetExposure,
                product.GrossExposure)).ToArray(),
            snapshot.Currency,
            snapshot.AsOf)).ToArray();

        // A computed shortfall, in money. The collateral needed to bring coverage back to the
        // hard-breach level is that level times the requirement; what is held is the haircut-adjusted
        // balance; the shortfall is the difference. No counterparty issued this, so it has no due
        // date and its status says what it is.
        var calls = breaches
            .Where(static breach => breach.Severity == ThresholdSeverity.HardBreach)
            .Select(static breach =>
            {
                var needed = breach.RequiredCollateral * breach.HardBreachLevel;
                return new CollateralCallDto(
                    breach.Currency is null
                        ? $"call-{NormalizeOperatorInboxToken(breach.Counterparty)}"
                        : $"call-{NormalizeOperatorInboxToken(breach.Counterparty)}:{breach.Currency.ToLowerInvariant()}",
                    breach.Counterparty,
                    needed,
                    breach.HaircutAdjustedCollateral,
                    null,
                    "ComputedShortfall",
                    breach.Message,
                    Math.Max(0m, needed - breach.HaircutAdjustedCollateral),
                    breach.Currency);
            })
            .ToArray();

        var trend = snapshots
            .GroupBy(static snapshot => snapshot.Currency)
            .Select(static group => new ExposureTrendPointDto(
                group.Max(static snapshot => snapshot.AsOf),
                group.Sum(static snapshot => snapshot.NetExposure),
                group.Min(static snapshot => snapshot.CollateralCoverageRatio),
                group.Key))
            .ToArray();

        return new ExposureSnapshotDto(
            snapshots.Count == 0 ? now : snapshots.Max(static snapshot => snapshot.AsOf),
            rows.Count == 0 ? "micro-batch buffer (empty)" : "micro-batch buffer",
            counterpartyDtos,
            breachDtos,
            calls,
            trend);
    }
}
