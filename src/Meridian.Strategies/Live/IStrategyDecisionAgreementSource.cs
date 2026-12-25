using Meridian.Contracts.Domain.Events;
using Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

/// <summary>Says whether other providers agreed with the price a strategy is acting on.</summary>
public interface IStrategyDecisionAgreementSource
{
    /// <summary>Called while an order is being placed, so it must only read memory.</summary>
    /// <param name="symbol">Symbol of the market event.</param>
    /// <param name="source">The provider that supplied the event.</param>
    /// <param name="at">The event's time.</param>
    /// <param name="observation">The trade or quote itself; its own price is the one judged.</param>
    StrategyDecisionAgreement Read(string symbol, string source, DateTimeOffset at, MarketEventPayload observation);
}
