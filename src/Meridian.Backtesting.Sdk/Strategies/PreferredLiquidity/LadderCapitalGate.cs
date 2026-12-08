using Meridian.Contracts.FundStructure;

namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>A proposed buy the gate decides: which sleeve pays and the most cash it can consume.</summary>
public sealed record LadderBuyProposal(string RequestId, string SleeveId, decimal Commitment);

/// <summary>
/// The strategy's capital state when it proposes buys. Amounts include fees.
/// </summary>
/// <param name="SettledCash">The account's settled cash (unsettled sale proceeds excluded).</param>
/// <param name="CoreSpent">Acquisition cost of core lots held.</param>
/// <param name="TradingSpent">Acquisition cost of trading lots held.</param>
/// <param name="WorkingCommitments">Cash working buys can still consume, by sleeve.</param>
public sealed record LadderCapitalState(
    decimal SettledCash,
    decimal CoreSpent,
    decimal TradingSpent,
    IReadOnlyList<LadderBuyProposal> WorkingCommitments);

/// <summary>
/// Admits buys against the core and trading budgets and the protected reserve using the shared
/// <see cref="SleeveCapitalReservationPlanner"/>, so a backtest applies the same
/// all-or-nothing, no-over-reservation policy as the fund-structure preview.
/// </summary>
/// <remarks>
/// A sleeve's remaining budget is its configured budget less the acquisition cost of the lots it
/// holds; working buys count as existing reservations. The cash available is settled cash above
/// the protected reserve. A fall in market value therefore never frees budget, and cash a
/// cancelled order might still consume stays committed until the order has ended.
/// </remarks>
public static class LadderCapitalGate
{
    public const string CoreSleeve = "core";
    public const string TradingSleeve = "trading";

    public static SleeveCapitalReservationPlan Evaluate(
        PreferredLiquidityHarvestingParameters parameters,
        LadderCapitalState state,
        IReadOnlyList<LadderBuyProposal> proposals,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(proposals);

        var request = new SleeveCapitalReservationPlanRequest(
            parameters.TradedSymbol,
            "USD",
            Math.Max(0m, state.SettledCash - parameters.ProtectedReserve),
            [
                new SleeveCapitalBudget(CoreSleeve, Math.Max(0m, parameters.CoreBudget - state.CoreSpent)),
                new SleeveCapitalBudget(TradingSleeve, Math.Max(0m, parameters.TradingBudget - state.TradingSpent))
            ],
            Transfers: null,
            ExistingReservations: state.WorkingCommitments
                .Where(static working => working.Commitment > 0m)
                .Select(working => new SleeveCapitalReservationRequest(working.RequestId, working.SleeveId, working.Commitment, at))
                .ToArray(),
            Requests: proposals
                .Select(proposal => new SleeveCapitalReservationRequest(proposal.RequestId, proposal.SleeveId, proposal.Commitment, at))
                .ToArray());

        return SleeveCapitalReservationPlanner.Plan(request);
    }
}
