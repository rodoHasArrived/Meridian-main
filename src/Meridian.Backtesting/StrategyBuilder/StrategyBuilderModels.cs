using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Result of checking a strategy definition.</summary>
/// <param name="IsRunnable">True when the definition has no errors and can be backtested.</param>
/// <param name="Diagnostics">Every error and warning, each with a path into the definition.</param>
public sealed record StrategyBuilderValidation(
    bool IsRunnable,
    IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics)
{
    /// <summary>Validates <paramref name="definition"/> against the built-in vocabulary.</summary>
    public static StrategyBuilderValidation Of(StrategyDefinition definition)
    {
        var diagnostics = StrategyDefinitionValidator.Validate(definition);
        return new StrategyBuilderValidation(StrategyDefinitionValidator.IsRunnable(diagnostics), diagnostics);
    }
}

/// <summary>A ready-made definition offered as a starting point.</summary>
/// <param name="ExampleId">Stable identifier.</param>
/// <param name="Title">Short display title.</param>
/// <param name="Summary">What the example demonstrates.</param>
/// <param name="Definition">The definition itself.</param>
public sealed record StrategyBuilderExample(string ExampleId, string Title, string Summary, StrategyDefinition Definition);

/// <summary>A saved definition with its storage identity.</summary>
/// <param name="DefinitionId">Identifier within the tenant and company.</param>
/// <param name="Revision">Content hash of the saved definition; pass it back to save a change.</param>
/// <param name="UpdatedAt">When this revision was saved.</param>
/// <param name="UpdatedBy">Who saved it.</param>
/// <param name="Definition">The definition.</param>
public sealed record StrategyBuilderSavedDefinition(
    string DefinitionId,
    string Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    StrategyDefinition Definition);

/// <summary>One row of the saved-definition list.</summary>
public sealed record StrategyBuilderDefinitionSummary(
    string DefinitionId,
    string Name,
    string Description,
    string Version,
    string Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    IReadOnlyList<string> Symbols,
    int RuleCount);

/// <summary>Request to save a definition.</summary>
/// <param name="Definition">The definition to save. It may contain errors: a draft can be saved before it is runnable.</param>
/// <param name="DefinitionId">Identifier to save under; derived from the definition's name when omitted.</param>
/// <param name="ExpectedRevision">
/// Revision this change was made from. Required to overwrite an existing definition, so a
/// concurrent edit is refused instead of lost; omit only when creating.
/// </param>
public sealed record StrategyBuilderSaveRequest(
    StrategyDefinition? Definition,
    string? DefinitionId = null,
    string? ExpectedRevision = null);

/// <summary>Result of saving a definition.</summary>
public sealed record StrategyBuilderSaveResponse(StrategyBuilderSavedDefinition Saved, StrategyBuilderValidation Validation);

/// <summary>A cash payment per share to apply during a backtest, such as a preferred dividend.</summary>
/// <param name="Symbol">Symbol the payment applies to.</param>
/// <param name="Date">Date the payment is credited to holders.</param>
/// <param name="CashPerShare">Cash paid per share held.</param>
public sealed record StrategyBuilderCashEvent(string Symbol, DateOnly Date, decimal CashPerShare);

/// <summary>Request to backtest a definition over stored daily bars.</summary>
/// <param name="Definition">The definition to run.</param>
/// <param name="From">First day, inclusive.</param>
/// <param name="To">Last day, inclusive.</param>
/// <param name="InitialCash">Starting cash.</param>
/// <param name="MaxParticipationRate">Largest fraction of a day's volume one order may fill; 0 removes the cap.</param>
/// <param name="SlippageBasisPoints">Slippage applied to fills.</param>
/// <param name="CommissionPerShare">Commission per share; 0 for none.</param>
/// <param name="CommissionMinimum">Minimum commission per order.</param>
/// <param name="CashEvents">Dividends or other per-share cash payments to credit. Supplying any runs on unadjusted prices.</param>
public sealed record StrategyBuilderBacktestRequest(
    StrategyDefinition? Definition,
    DateOnly From,
    DateOnly To,
    decimal InitialCash = 100_000m,
    decimal MaxParticipationRate = 0.10m,
    decimal SlippageBasisPoints = 5m,
    decimal CommissionPerShare = 0.005m,
    decimal CommissionMinimum = 1m,
    IReadOnlyList<StrategyBuilderCashEvent>? CashEvents = null);

/// <summary>Headline results of a backtest.</summary>
public sealed record StrategyBuilderBacktestSummary(
    decimal InitialCapital,
    decimal FinalEquity,
    decimal NetPnl,
    decimal TotalReturn,
    decimal AnnualizedReturn,
    double? SharpeRatio,
    decimal MaxDrawdownPercent,
    int TotalTrades,
    double? WinRate,
    decimal TotalCommissions,
    decimal CashEventIncome,
    int FillCount,
    int TradingDays);

/// <summary>One fill.</summary>
public sealed record StrategyBuilderFill(DateOnly Date, string Symbol, long Quantity, decimal Price, decimal Commission);

/// <summary>Portfolio value at one day's close.</summary>
public sealed record StrategyBuilderEquityPoint(DateOnly Date, decimal Equity);

/// <summary>Result of a backtest request.</summary>
/// <param name="Validation">Findings about the definition. When it is not runnable nothing else is populated.</param>
/// <param name="Summary">Headline results; null when the run did not happen.</param>
/// <param name="Equity">Portfolio value per day.</param>
/// <param name="Fills">Every fill, in order; truncated to <see cref="StrategyBuilderBacktestService.MaxReturnedFills"/>.</param>
/// <param name="Journal">Per-day series values and decisions, restricted to days on which something was decided.</param>
/// <param name="SeriesNames">Names of the definition's series, in declared order.</param>
/// <param name="Warnings">Things that limit how far the result can be trusted.</param>
/// <param name="Error">Why the run could not be completed, when it could not.</param>
public sealed record StrategyBuilderBacktestResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderBacktestSummary? Summary = null,
    IReadOnlyList<StrategyBuilderEquityPoint>? Equity = null,
    IReadOnlyList<StrategyBuilderFill>? Fills = null,
    IReadOnlyList<ComposedStrategyObservation>? Journal = null,
    IReadOnlyList<string>? SeriesNames = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
