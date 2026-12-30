using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services;

public static partial class HoldingsLossStudyPresentation
{
    private static bool Matches(HoldingsLossStudyDto study, HoldingsLossDistributionDto d) =>
        study.Current is not null && d is { Current: not null, Method: "distribution/1", Convention: "Equal sessions, population moments (N)" } &&
        d.Sessions == study.Sessions && d.From == study.From && d.To == study.To &&
        d.Currency == study.Currency && d.SkippedSessions == study.SkippedSessions && d.CoveredGrossShare == study.CoveredGrossShare;

    private static string DistributionNote(HoldingsLossStudyDto study) =>
        study.Distribution is { } d && Matches(study, d)
            ? $"Today’s holdings replayed over {d.Sessions} stored sessions ({d.Currency ?? "currency unknown"}). "
                + $"Positive means loss. Gains and flat days count too. {d.Convention}. {d.Method}. "
                + (study.Reading == HoldingsLossStudyTokens.ReadingSmallSample ? "Limited evidence. " : "")
                + "Shape can be unstable. A lower value alone does not imply less risk. This replay is neither account performance nor a forecast."
            : "Daily loss distribution unavailable for this study.";

    private static HoldingsLossMeasureRow[] DistributionRows(HoldingsLossStudyDto study)
    {
        if (study.Distribution is not { } d || !Matches(study, d))
            return [];

        HoldingsLossMeasureRow Row(string label, Func<HoldingsLossShapeDto, HoldingsLossStatisticDto> read, bool money)
        {
            string Format(HoldingsLossShapeDto? shape, bool signed = false)
            {
                var metric = shape is null ? null : read(shape);
                if (metric?.Value is not { } x || !double.IsFinite(x))
                    return metric?.Unavailable ?? d.ComparisonUnavailable ?? "Not measured";
                // Suppress a signed zero only at display precision. The unrounded DTO stays intact.
                if (Math.Abs(x) < (money ? 0.005 : 0.0005))
                    x = 0;
                if (money)
                    return signed ? Signed(x, study.Currency) : Amount(x, study.Currency);
                return (signed && x > 0 ? "+" : "") + x.ToString("N3", CultureInfo.InvariantCulture);
            }

            var proposal = study.Proposed is null ? null : d.Proposed;
            var delta = proposal is not null && !string.IsNullOrWhiteSpace(d.Currency) && d.ComparisonUnavailable is null
                ? d.Change : null;
            return new(label, Format(d.Current), Format(proposal), Format(delta, true));
        }

        return
        [
            Row("Mean daily loss", x => x.MeanLoss, true),
            Row("Standard deviation", x => x.StandardDeviation, true),
            Row("Skewness", x => x.Skewness, false),
            Row("Excess kurtosis", x => x.ExcessKurtosis, false)
        ];
    }
}
