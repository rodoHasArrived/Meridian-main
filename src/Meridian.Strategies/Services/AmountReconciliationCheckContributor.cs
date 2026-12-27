using Meridian.FSharp.Ledger;
using static Meridian.Strategies.Services.ReconciliationCheckInputs;

namespace Meridian.Strategies.Services;

internal sealed class AmountReconciliationCheckContributor : IReconciliationCheckContributor
{
    public string ContributorId => "amounts";
    public int Order => 100;

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs)
    {
        var checks = new List<PortfolioLedgerCheckDto>();
        var portfolio = inputs.Portfolio;
        var ledger = inputs.Ledger;

        if (portfolio is not null && ledger is not null)
        {
            if (ledger.BalanceComparisonUnavailableReason is not null)
            {
                checks.Add(CreateCoverageCheck("cash-balance", "Account cash population coverage", true, false,
                    portfolio.AsOf, ledger.AsOf, "summary", "account-stock-population", string.Empty));
                checks.Add(CreateCoverageCheck("net-equity", "Account net asset population coverage", true, false,
                    portfolio.AsOf, ledger.AsOf, "summary", "account-stock-population", string.Empty));
            }
            else
            {
                var ledgerCash = ledger.TrialBalance
                    .Where(static line => string.Equals(line.AccountName, "Cash", StringComparison.OrdinalIgnoreCase))
                    .Sum(static line => line.Balance);

                checks.Add(CreateAmountCheck("cash-balance", "Portfolio cash vs ledger cash", portfolio.Cash, ledgerCash, portfolio.AsOf, ledger.AsOf));

                var ledgerNetEquity = ledger.HistoricalCostNetAssets ?? ledger.AssetBalance - ledger.LiabilityBalance;
                if (ledger.HasUnresolvedValuation)
                    checks.Add(CreateCoverageCheck("historical-cost-equity-unavailable", "Historical-cost net asset evidence", true, false,
                        portfolio.AsOf, ledger.AsOf, "summary", "ledger", string.Empty));
                else
                    checks.Add(CreateAmountCheck("net-equity", "Portfolio equity excluding unrealized P&L vs ledger historical-cost net assets",
                        portfolio.TotalEquity - portfolio.UnrealizedPnl, ledgerNetEquity, portfolio.AsOf, ledger.AsOf));
            }
        }

        return DescribeRetainedChecks(checks);
    }
}
