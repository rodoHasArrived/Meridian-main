using Meridian.Backtesting.Sdk;
using Meridian.Execution.Interfaces;

namespace Meridian.Strategies.Live;

internal sealed record LivePortfolioObservation(decimal Cash, decimal Equity,
    IReadOnlyDictionary<string, Position> Positions,
    IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts,
    PositionAccountingEvidenceSnapshot? AccountingEvidence)
{
    /// <summary>The price each holding of the run's own book was valued at; null for an account.</summary>
    public IReadOnlyDictionary<string, decimal>? Marks { get; init; }
}
