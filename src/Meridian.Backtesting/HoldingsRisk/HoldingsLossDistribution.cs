using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>Only the displayed book and trade alternative. Never runs for provider comparisons.</summary>
internal static class HoldingsLossDistribution
{
    internal static HoldingsLossDistributionDto Create(HoldingsLossStudyDto study, double[] current, double[]? proposed)
    {
        // Alignment, inclusion, units and price basis are shared by construction. Refuse to mix
        // arrays from different measurements even when their counts happen to agree.
        var points = study.Series;
        bool aligned = points.Count == study.Sessions && current.Length == study.Sessions && points.Count > 0;
        bool paired = proposed is not null && proposed.Length == study.Sessions && study.Proposed is not null;
        for (int i = 0; aligned && i < points.Count; i++)
        {
            aligned = points[i].Change == current[i] && points[i].Date > (i == 0 ? study.From : points[i - 1].Date);
            paired = paired && points[i].ProposedChange == proposed![i];
        }
        aligned = aligned && points[^1].Date == study.To;
        const string mismatch = "Sessions do not match";
        var now = aligned ? Describe(current, study.Currency) : Missing(mismatch);
        var after = aligned && paired ? Describe(proposed!, study.Currency) : null;
        var reason = !aligned || (study.Proposed is not null && !paired) ? mismatch
            : after is null ? study.ProposalUnavailable ?? "No proposal"
            : string.IsNullOrWhiteSpace(study.Currency) ? "Currency unknown" : null;
        return new HoldingsLossDistributionDto(
            Distribution.Version, "Equal sessions, population moments (N)", study.Sessions,
            study.From!.Value, study.To!.Value, study.Currency, study.CoveredGrossShare, study.SkippedSessions,
            now, after, reason is null ? Difference(now, after!) : null, reason);
    }

    private static HoldingsLossShapeDto Describe(double[] changes, string? currency)
    {
        try
        {
            // L = -Change reverses odd moments only. No second array or change to the chart.
            var shape = Distribution.Describe(changes, string.IsNullOrWhiteSpace(currency) ? "unspecified" : currency, "day");
            return new HoldingsLossShapeDto(
                Read(shape.Cumulants[0], -1),
                Read(shape.StandardDeviation, 1),
                changes.Length < 3 ? new(null, "Need three sessions") : Read(shape.Skewness, -1),
                changes.Length < 4 ? new(null, "Need four sessions") : Read(shape.ExcessKurtosis, 1));
        }
        catch (Exception ex) when (ex is ArithmeticException or ArgumentException)
        {
            return Missing("Outside numeric range");
        }
    }

    private static HoldingsLossShapeDto Missing(string reason)
    {
        var absent = new HoldingsLossStatisticDto(null, reason);
        return new(absent, absent, absent, absent);
    }

    private static HoldingsLossStatisticDto Read(DistributionMetric metric, int sign) =>
        new(metric.Value == 0 ? 0 : metric.Value * sign, metric.Reason);

    private static HoldingsLossShapeDto Difference(HoldingsLossShapeDto now, HoldingsLossShapeDto after)
    {
        static HoldingsLossStatisticDto Delta(HoldingsLossStatisticDto a, HoldingsLossStatisticDto b) =>
            (b.Value - a.Value) is { } delta && double.IsFinite(delta)
                ? new(delta, null)
                : new(null, a.Unavailable ?? b.Unavailable ?? "Outside numeric range");

        return new(Delta(now.MeanLoss, after.MeanLoss), Delta(now.StandardDeviation, after.StandardDeviation),
            Delta(now.Skewness, after.Skewness), Delta(now.ExcessKurtosis, after.ExcessKurtosis));
    }
}
