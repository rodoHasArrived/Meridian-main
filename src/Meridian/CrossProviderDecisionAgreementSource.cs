using System.Globalization;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Live;

namespace Meridian;

/// <summary>
/// Compares the price a strategy is acting on with the latest price of each other provider. The
/// live comparison may not have reached that price yet, so its last result cannot be reused: it
/// can describe the tick before.
/// </summary>
internal sealed class CrossProviderDecisionAgreementSource(CrossProviderComparisonService comparisons) : IStrategyDecisionAgreementSource
{
    public StrategyDecisionAgreement Read(string symbol, string source, DateTimeOffset at, Contracts.Domain.Events.MarketEventPayload observation)
    {
        (string EventType, (string Field, decimal Price)[] Prices) seen = observation switch
        {
            Trade trade => ("Trade", [("Price", trade.Price)]),
            BboQuotePayload quote => ("Quote", [("BidPrice", quote.BidPrice), ("AskPrice", quote.AskPrice)]),
            _ => ("", [])
        };
        var verdicts = comparisons.GetPriceVerdicts(symbol, seen.EventType, source, at);
        if (verdicts.Count == 0)
            return new(StrategyDecisionAgreementStatuses.NotCompared);

        var tolerances = comparisons.ResolvePolicy(symbol).Tolerances;
        var tolerance = observation is BboQuotePayload ? tolerances.QuoteTolerancePercent : tolerances.PriceTolerancePercent;
        StrategyDecisionDispute? largest = null;
        DateTimeOffset? disputedAt = null, comparedAt = null;
        var everyPriceCompared = true;
        foreach (var (field, price) in seen.Prices.Where(static item => item.Price > 0m))
        {
            var compared = false;
            foreach (var verdict in verdicts.Where(verdict => verdict.Field == field))
            {
                var sourceIsFirst = string.Equals(verdict.Provider1, source, StringComparison.OrdinalIgnoreCase);
                var (provider, other) = sourceIsFirst ? (verdict.Provider2, verdict.Value2) : (verdict.Provider1, verdict.Value1);
                compared = true;
                comparedAt = comparedAt > verdict.At ? comparedAt : verdict.At;
                var percent = Math.Abs(price - other) / Math.Max(price, other) * 100m;
                if ((double)percent <= tolerance || percent <= largest?.DifferencePercent)
                    continue;
                disputedAt = verdict.At;
                largest = new(field, price.ToString(CultureInfo.InvariantCulture), provider, other.ToString(CultureInfo.InvariantCulture),
                    Math.Round(percent, 6, MidpointRounding.ToEven), tolerance);
            }

            everyPriceCompared &= compared;
        }

        if (largest is not null)
            return new(StrategyDecisionAgreementStatuses.Disputed, disputedAt) { Dispute = largest };
        return comparedAt is not null && everyPriceCompared
            ? new(StrategyDecisionAgreementStatuses.WithinTolerance, comparedAt)
            : new(StrategyDecisionAgreementStatuses.NotCompared);
    }
}
