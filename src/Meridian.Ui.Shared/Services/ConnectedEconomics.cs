using Meridian.Application.EconomicScenarios;
using Meridian.Contracts.EconomicScenarios;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Strategies.DecisionAnalysis;

namespace Meridian.Ui.Shared.Services;

// Only hypothetical terms cross the input boundary. Holdings, account and observation times
// always come from the linked portfolio observation, including for a read-only adapter.
internal sealed record CapitalTerms(decimal IncumbentCash, decimal IncumbentMargin, decimal IncumbentProfit,
    decimal IncumbentCost, decimal CandidateCash, decimal CandidateMargin, decimal CandidateProfit,
    decimal CandidateCost, decimal BorrowLimit, decimal AnnualRate, decimal MarginBudget, int Days);
internal sealed record MarkTerms(string Symbol, decimal AlternatePrice, decimal Threshold, decimal MinimumTransfer,
    decimal Rounding, decimal Posted, decimal Reserve, decimal AnnualRate, int Days, decimal BorrowLimit,
    decimal Undisputed, decimal HandlingFee, string DisputeAuthority);
internal sealed record CouponTerms(decimal Principal, decimal QuarterlyCoupon, decimal CashFraction,
    decimal CashFloor, decimal FirstNetFlow, decimal SecondNetFlow, decimal OfferedFee);
internal sealed record ExitTerms(decimal Request, decimal SaleCost, decimal FinancingCost, decimal BorrowLimit,
    decimal DepartingShare, decimal FirstCohortWeight, string SaleAuthority, string FacilityAuthority);
internal sealed record EconomicInputs(decimal? AssumedSettledCash = null, CapitalTerms? Capital = null,
    MarkTerms? Collateral = null, CouponTerms? Credit = null, ExitTerms? Redemption = null);
internal sealed record EconomicReport(string Model, EconomicInputs Assumptions, decimal? ProviderExcessLiquidity,
    AllocationResult[]? Allocations = null, EconomicComparison? Marks = null, ResponseResult[]? Responses = null,
    CreditResult[]? Amendments = null, RedemptionResult[]? Redemptions = null);

internal static class ConnectedEconomics
{
    private const string Model = "linked-usd-v1";

    internal static EconomicReport Evaluate(StudyScope scope, BrokeragePortfolioSnapshotDto snapshot,
        List<StudyHolding> holdings, EconomicInputs input, out decimal cash, out string source)
    {
        if (new object?[] { input.Capital, input.Collateral, input.Credit, input.Redemption }.Count(x => x != null) != 1)
            throw new ArgumentException("Select exactly one economic comparison.");
        static bool Omitted(BrokerageAccountSnapshotDto account, string key) =>
            string.Equals(account.SourceAttributes?.GetValueOrDefault(key), "false", StringComparison.OrdinalIgnoreCase);
        if (scope.Currency != "USD" || snapshot.AccountSnapshot is not { } detail ||
            detail.ReportedCash is null || detail.ReportedEquity is null ||
            snapshot.Balance.ReportedCash is null || snapshot.Balance.ReportedEquity is null ||
            detail.AccountBlocked || detail.TransfersBlocked || detail.TradingBlocked == true ||
            detail.Restrictions is { Count: > 0 } || !string.Equals(detail.Status, "active", StringComparison.OrdinalIgnoreCase) ||
            Omitted(detail, BrokerReportedAccountState.BlocksNotReportedAttribute) ||
            Omitted(detail, "accountBlockReported") || Omitted(detail, "transferBlockReported"))
            throw new InvalidDataException("An active, unrestricted USD account with complete cash and equity evidence is required.");
        var settled = detail.SettledCash ?? input.AssumedSettledCash ??
            throw new InvalidDataException("Supply a settled cash assumption when the provider omits it.");
        if (settled < 0 || detail.Cash < 0)
            throw new InvalidDataException("This comparison does not model an opening debit.");
        cash = Math.Min(settled, detail.Cash);
        source = detail.SettledCash.HasValue ? "Provider settled cash capped by cash" : "Operator assumption capped by cash";
        var report = new EconomicReport(Model, input, detail.ExcessLiquidity);
        if (input.Capital is { } terms)
        {
            if (terms.Days is < 1 or > 3660 || detail.TradingBlocked != false ||
                detail.ExcessLiquidity is null or < 0 || terms.MarginBudget > detail.ExcessLiquidity)
                throw new ArgumentException("Check trading permission, days and margin budget against reported excess liquidity.");
            // Both commitments are prospective. Existing broker holdings are already in the opening evidence.
            var allocation = new AllocationCase("Candidate",
                [new("Incumbent", 1, 0, terms.Days, terms.IncumbentCash, terms.IncumbentMargin, terms.IncumbentProfit, terms.IncumbentCost),
                 new("Candidate", 0, 0, terms.Days, terms.CandidateCash, terms.CandidateMargin, terms.CandidateProfit, terms.CandidateCost)],
                [new("Base", cash, terms.MarginBudget, terms.BorrowLimit, terms.AnnualRate, 1),
                 new("No borrowing", cash, terms.MarginBudget, 0, terms.AnnualRate, 1)]);
            return report with { Allocations = CapitalCompetition.Compare(allocation).ToArray() };
        }

        if (input.Credit is { } loan)
        {
            var grid = new Meridian.Contracts.EconomicScenarios.AmendmentCase(loan.Principal, cash,
                loan.CashFloor, [loan.FirstNetFlow, loan.SecondNetFlow], loan.QuarterlyCoupon,
                [loan.CashFraction, 1], [1], [0, loan.OfferedFee]);
            return report with { Amendments = OperationalAlternatives.Amendments(grid).ToArray() };
        }

        if (input.Redemption is { } exit)
        {
            if (detail.TradingBlocked != false || cash != detail.Cash || holdings.Any(h => h.AssetClass != AlpacaAssetClassCodes.UsEquity || h.Quantity <= 0))
                throw new InvalidDataException("Use a fully settled, long-only equity account for this comparison.");
            if (exit.DepartingShare is < 0 or > 1 || exit.SaleCost < 0 || exit.FinancingCost < 0)
                throw new ArgumentException("Check plan costs and departing cost share.");
            var opening = cash;
            RedemptionPlan Plan(string name, decimal cost, string authority, bool sell)
            {
                var required = exit.Request + cost * (1 - exit.DepartingShare);
                var use = Math.Min(opening, required);
                return new(name, string.IsNullOrWhiteSpace(authority) ? null : true, authority,
                    use, sell ? required - use : 0, 0, sell ? 0 : required - use,
                    sell ? cost : 0, sell ? 0 : cost, exit.DepartingShare);
            }
            var redemption = new RedemptionCase(cash, holdings.Sum(h => h.MarketValue), 0,
                exit.BorrowLimit, exit.Request, [exit.FirstCohortWeight, 1 - exit.FirstCohortWeight],
                [Plan("Sell equities", exit.SaleCost, exit.SaleAuthority, true),
                 Plan("Draw facility", exit.FinancingCost, exit.FacilityAuthority, false)]);
            return report with { Redemptions = OperationalAlternatives.Redemption(redemption).ToArray() };
        }

        var termsMark = input.Collateral!;
        var shortPosition = holdings.SingleOrDefault(h => h.AssetClass == AlpacaAssetClassCodes.UsEquity &&
            h.Quantity < 0 && h.Symbol.Equals(termsMark.Symbol, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Choose an observed short equity position.");
        // The offline calculator quotes per 100. Scale quantity so exposure is shares × price.
        var scenario = new EconomicCase(scope.EvidenceVersion, scope.ScopeId, scope.ScopeId, "Hypothetical",
            shortPosition.Symbol, Model, "Funding review", scope.AsOf, scope.AsOf, false,
            new("Broker", shortPosition.Mark, snapshot.RetrievedAt, snapshot.RetrievedAt),
            new("Scenario", termsMark.AlternatePrice, snapshot.RetrievedAt, scope.AsOf),
            -100 * shortPosition.Quantity, termsMark.Threshold, termsMark.MinimumTransfer, termsMark.Rounding,
            termsMark.Posted, cash, termsMark.Reserve, termsMark.AnnualRate, termsMark.Days, null);
        var pair = EconomicReplay.Compare(scenario);
        if (pair.Blocker != null)
            throw new InvalidDataException(pair.Blocker);
        var call = pair.Second!.Delivery;
        if (call <= 0)
            return report with { Marks = pair, Responses = [] };
        if (termsMark.Undisputed < 0 || termsMark.Undisputed > call || termsMark.HandlingFee < 0)
            throw new ArgumentException("Check the undisputed amount and handling fee against the hypothetical call.");
        var dispute = new DisputeCase(scenario, "Scenario", termsMark.BorrowLimit, 0,
            [new("Full call", true, "Modeled baseline", call, 0, 0, 0, 0, termsMark.Days, scope.AsOf, null),
             new("Challenge", string.IsNullOrWhiteSpace(termsMark.DisputeAuthority) ? null : true,
                 termsMark.DisputeAuthority, termsMark.Undisputed, 0, 0, 0, termsMark.HandlingFee,
                 termsMark.Days, scope.AsOf, termsMark.Undisputed)]);
        return report with { Marks = pair, Responses = OperationalAlternatives.Dispute(dispute).ToArray() };
    }
}
