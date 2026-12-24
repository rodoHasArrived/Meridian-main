using System.Globalization;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Live;

namespace Meridian;

/// <summary>Reads a strategy decision's provider agreement from the live cross-provider comparison.</summary>
internal sealed class CrossProviderDecisionAgreementSource(CrossProviderComparisonService comparisons) : IStrategyDecisionAgreementSource
{
    public StrategyDecisionAgreement Read(string symbol, string trigger, string source, DateTimeOffset at)
    {
        var verdicts = comparisons.GetPriceVerdicts(
            symbol, trigger == StrategyDecisionTriggers.Quote ? "Quote" : "Trade", source, at);
        if (verdicts.Count == 0)
            return new(StrategyDecisionAgreementStatuses.NotCompared);

        var disputed = verdicts.Where(static verdict => verdict.Discrepancy is not null)
            .MaxBy(static verdict => verdict.Discrepancy!.RelativeDifferencePercent ?? 0m);
        if (disputed?.Discrepancy is not { } difference)
            return new(StrategyDecisionAgreementStatuses.WithinTolerance, verdicts.Max(static verdict => verdict.At));

        var (first, second) = (disputed.Value1.ToString(CultureInfo.InvariantCulture), disputed.Value2.ToString(CultureInfo.InvariantCulture));
        var sourceIsFirst = string.Equals(difference.Provider1, source, StringComparison.OrdinalIgnoreCase);
        return new(StrategyDecisionAgreementStatuses.Disputed, disputed.At)
        {
            Dispute = new(
                difference.Field,
                sourceIsFirst ? first : second,
                sourceIsFirst ? difference.Provider2 : difference.Provider1,
                sourceIsFirst ? second : first,
                difference.RelativeDifferencePercent is { } percent ? Math.Round(percent, 6, MidpointRounding.ToEven) : null,
                difference.PolicyResolution is { } policy
                    ? trigger == StrategyDecisionTriggers.Quote ? policy.Tolerances.QuoteTolerancePercent : policy.Tolerances.PriceTolerancePercent
                    : null)
        };
    }
}
