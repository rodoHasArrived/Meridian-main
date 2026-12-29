using Meridian.Application.EconomicScenarios;
using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Tests.EconomicScenarios;

public sealed class AlternativeTests
{
    [Fact]
    public void BindingMarginDisplacesProfitableTradeAndReleaseAllowsReuse()
    {
        TradeIntent[] trades =
        [
            new("existing", 1, 0, 2, 80, 80, 30, 2),
            new("candidate", 0, 0, 2, 50, 50, 20, 1),
            new("later", 1, 2, 3, 100, 100, 10, 2),
            new("small", 2, 1, 2, 5, 0, 1, 0)
        ];
        var input = new AllocationCase("candidate", trades,
            [new("normal", 100, 100, 5, 0.36m, 1), new("stress", 100, 100, 0, 0.36m, 1.2m)]);
        var rows = CapitalCompetition.Compare(input).ToArray();
        Assert.Equal(6, rows.Length);
        Assert.Equal(37m, rows[0].Net);
        Assert.Equal(0.005m, rows[1].Interest);
        Assert.Equal(7.595m, rows[1].Incremental);
        Assert.Equal(-9m, rows[2].Incremental);
        Assert.Equal("existing", Assert.Single(rows[2].Displaced));
        Assert.Contains("later", rows[2].Accepted);
        Assert.Contains("existing:margin", rows[2].Rejected);
        Assert.Contains("later:margin", rows[3].Rejected);
        Assert.Equal(rows.Select(x => x.Net),
            CapitalCompetition.Compare(input with { Trades = trades.Reverse().ToArray() }).Select(x => x.Net));
    }

    [Fact]
    public void DisputeRequiresPermissionTimingInventoryFundingAndHaircutCoverage()
    {
        var c = SyntheticStudy.Cases()[0];
        var full = new ResponseTerms("full", true, "terms", 110_000, 0, 0, 0, 0, 2, c.Deadline, null);
        var input = new DisputeCase(c, "B", 30_000, 125_000,
        [
            full,
            full with { Action = "unknown", Permitted = null },
            full with { Action = "late", DeliverableAt = c.Deadline.AddSeconds(1) },
            full with { Action = "discounted", CashPosted = 0, SecuritiesPosted = 110_000, Haircut = 0.1m },
            full with { Action = "eligible", CashPosted = 0, SecuritiesPosted = 125_000, Haircut = 0.1m },
            full with { Action = "inventory", CashPosted = 0, SecuritiesPosted = 125_001 },
            full with { Action = "limit", HandlingFee = 1 }
        ]);
        var rows = OperationalAlternatives.Dispute(input).ToArray();
        Assert.Equal(10m, rows[0].EconomicCost);
        Assert.Equal(0m, rows[4].EconomicCost);
        Assert.Equal(5, rows.Count(r => r.Blocker != null && r.EconomicCost == null));
        Assert.Throws<ArgumentException>(() =>
            OperationalAlternatives.Dispute(input with { Responses = [full, full] }).ToArray());
    }

    [Fact]
    public void PikIsNotCashAndFeeMustBridgeFirstShortfall()
    {
        var request = new AmendmentCase(1000, 50, 0, [-100, 0], 0.1m, [0], [1], [0, 50]);
        var plan = Assert.Single(OperationalAlternatives.Amendments(request));
        Assert.Equal(50m, plan.Fee);
        Assert.Equal(100m, plan.Schedule[0].Capitalized);
        Assert.Equal(0m, plan.Schedule[0].Cash);
        Assert.Equal(110m, plan.Schedule[1].Cash);
        Assert.Equal(1100m, plan.Schedule[1].Balance);
    }

    [Fact]
    public void CohortsAndDepartingInvestorReconcileAndUnfundedPlanIsBlocked()
    {
        var plan = new RedemptionPlan("sale", true, "policy", 50, 60, 0, 0, 8, 2, 0.2m);
        var input = new RedemptionCase(100, 300, 600, 0, 100, [0.3m, 0.7m],
            [plan, plan with { Name = "short", LiquidSales = 50 }, plan with { Name = "banned", Permitted = false }]);
        var rows = OperationalAlternatives.Redemption(input).ToArray();
        Assert.Equal(98m, rows[0].Proceeds);
        Assert.Equal(292m, rows[0].RemainingLiquidAssets);
        Assert.Equal(892m, rows[0].RemainingNav);
        Assert.Equal(10m, rows[0].RemainingCosts!.Sum() + input.Request - rows[0].Proceeds);
        Assert.All(rows.Skip(1), row => Assert.NotNull(row.Blocker));
    }
}
