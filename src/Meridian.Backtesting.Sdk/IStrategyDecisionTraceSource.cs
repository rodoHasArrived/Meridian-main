using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// Optional capability for a strategy that records why it traded. A host that runs the strategy
/// (backtest engine, paper or live session) can read the recorded decisions after or during the
/// run and attach them to the run record.
/// </summary>
public interface IStrategyDecisionTraceSource
{
    /// <summary>
    /// Decisions recorded so far, oldest first. Only changes of decision are recorded, never every
    /// evaluation.
    /// </summary>
    IReadOnlyList<StrategyDecisionRecord> DecisionTraces { get; }
}
