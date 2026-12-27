using FluentAssertions;
using Meridian.Contracts.FixedIncome;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Notional-based paper fill costs for face-value bonds must be charged on the money the fill
/// moves (face x price / 100), not on face x quoted percentage-of-par price.
/// </summary>
public sealed partial class PaperBondAccruedInterestTests
{
    // Independent expectation: 100,000 face at a clean price of 101.25 (% of par) moves
    // 100,000 x 101.25 / 100 = 101,250 of principal. At 5 bp commission that is 50.625 -> 50.63,
    // and 2 bp slippage is 20.25. Before the fix the cost model used 100,000 x 101.25 = 10,125,000
    // as the notional and charged 5,062.50 commission and 2,025.00 slippage (100x too much).
    [Fact]
    public async Task FaceValueFill_BasisPointCostsAreChargedOnPercentOfParPrincipal()
    {
        var analytics = Substitute.For<IBondAnalyticsService>();
        analytics.CalculateAsync(Arg.Any<BondAnalyticsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Analytics(call.Arg<BondAnalyticsRequest>(), 0m));
        await using var gateway = BondGateway(Guid.NewGuid(), analytics, costOptions: new PaperTradingCostOptions
        {
            CommissionKind = PaperCommissionKind.BasisPointsOfNotional,
            CommissionRate = 5m,
            CommissionMinimum = 0m,
            SlippageBasisPoints = 2m,
            FeeBasisPoints = 1m
        });

        var report = await gateway.SubmitOrderAsync(BondOrder());

        report.ReportType.Should().Be(ExecutionReportType.Fill);
        report.UsesFaceValuePercentageOfPar.Should().BeTrue();
        report.FillPrice.Should().Be(101.25m);
        report.Commission.Should().Be(50.63m);
        report.SlippageCost.Should().Be(20.25m);
        report.Fees.Should().Be(10.13m, "1 bp of 101,250 is 10.125, rounded to 10.13");
    }

    [Fact]
    public void CostModel_FaceValueFactor_MatchesIndependentPrincipal()
    {
        var model = new PaperTradingCostModel(new PaperTradingCostOptions
        {
            CommissionKind = PaperCommissionKind.BasisPointsOfNotional,
            CommissionRate = 5m,
            CommissionMinimum = 0m,
            SlippageBasisPoints = 2m
        });

        // 1,000,000 face at 101.25 with a 101.20 mid: principal 1,012,500; commission 506.25;
        // slippage 202.50; spread |101.25 - 101.20| x 1,000,000 / 100 = 500.00.
        var costs = model.Compute(1_000_000m, 101.25m, 101.20m, contractMultiplier: 0.01m);

        costs.Commission.Should().Be(506.25m);
        costs.SlippageCost.Should().Be(202.50m);
        costs.SpreadCost.Should().Be(500.00m);
    }
}
