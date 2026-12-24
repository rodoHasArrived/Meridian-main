using Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

/// <summary>Says whether other providers agreed with the price a strategy is acting on.</summary>
public interface IStrategyDecisionAgreementSource
{
    /// <summary>Called while an order is being placed, so it must only read memory.</summary>
    /// <param name="symbol">Symbol of the market event.</param>
    /// <param name="trigger"><see cref="StrategyDecisionTriggers.Trade"/> or <see cref="StrategyDecisionTriggers.Quote"/>.</param>
    /// <param name="source">The provider that supplied the event.</param>
    /// <param name="at">The event's time.</param>
    StrategyDecisionAgreement Read(string symbol, string trigger, string source, DateTimeOffset at);
}
