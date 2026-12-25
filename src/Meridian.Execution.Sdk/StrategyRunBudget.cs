namespace Meridian.Execution.Sdk;

/// <summary>
/// The share of an account one strategy run may use, set when the run is approved. Amounts are in
/// the account's currency. Runs on the same account each have their own.
/// </summary>
/// <param name="MaxGrossNotional">Largest gross position value, working orders included.</param>
/// <param name="MaxLoss">Realised plus unrealised loss at which the run may no longer add risk.</param>
/// <param name="MaxCumulativeNotional">Largest total value the run may ever trade; null for no limit.</param>
public sealed record StrategyRunBudget(decimal MaxGrossNotional, decimal MaxLoss, decimal? MaxCumulativeNotional = null)
{
    /// <summary>Why the budget cannot be used, or null when it can.</summary>
    public string? Validate() =>
        MaxGrossNotional <= 0m || MaxLoss <= 0m || MaxCumulativeNotional is <= 0m
            ? "A run budget needs a positive gross limit and loss limit, and a positive total traded limit when one is given."
            : null;
}

/// <summary>What a budgeted run's own fills have used so far.</summary>
/// <param name="Budget">The budget the run was approved with.</param>
/// <param name="NetCash">Cash the run's fills moved, commissions included; a purchase is negative.</param>
/// <param name="TradedNotional">Absolute value of every fill.</param>
/// <param name="Holdings">The run's open positions by symbol.</param>
/// <param name="BookedQuantityByOrder">Filled quantity already counted here, by client order id.</param>
/// <param name="Unavailable">Why the figures cannot be relied on; null when they can.</param>
public sealed record StrategyRunBudgetUsage(
    StrategyRunBudget Budget,
    decimal NetCash,
    decimal TradedNotional,
    IReadOnlyDictionary<string, StrategyRunHolding> Holdings,
    IReadOnlyDictionary<string, decimal> BookedQuantityByOrder,
    string? Unavailable = null)
{
    /// <summary>True when <see cref="Holdings"/> is the run's whole position, even if its loss or traded total is not known.</summary>
    public bool HoldingsKnown { get; init; } = Unavailable is null;
}

/// <param name="Quantity">Positive when long, negative when short.</param>
/// <param name="ValueFactor">Money per unit of quantity per unit of price.</param>
public sealed record StrategyRunHolding(decimal Quantity, decimal ValueFactor);

/// <summary>Reads the budget usage of the runs this host is executing, executed, or could not start.</summary>
public interface IStrategyRunBudgetSource
{
    /// <summary>Null when this host does not know the run, or it was approved without a budget.</summary>
    StrategyRunBudgetUsage? Read(string runId);
}
