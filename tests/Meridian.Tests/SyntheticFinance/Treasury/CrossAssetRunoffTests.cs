using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>Test-only bridge from Meridian's voluntary prepayment rates to competing exits
/// and a single senior claim. All amounts are synthetic, with no servicing or posting authority.</summary>
[Trait("Category", "Unit")]
public sealed class CrossAssetRunoffTests
{
    private static readonly DateOnly Origin = new(2026, 1, 1);

    private static decimal Fraction(CashFlowPrepaymentMethod method, decimal value, int month)
    {
        var start = Origin.AddMonths(month - 1);
        var end = start.AddMonths(1);
        return ContractualCashFlowEngine.PrepaymentFraction(new("mortgage", start, end, method, value, Origin), start, end);
    }

    [Fact]
    public void N1_CprEndpointsAreExact()
    {
        Assert.Equal(0m, Fraction(CashFlowPrepaymentMethod.Cpr, 0m, 1));
        Assert.Equal(1m, Fraction(CashFlowPrepaymentMethod.Cpr, 1m, 1));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(30, 60)]
    [InlineData(31, 60)]
    public void N3_PsaAnnualRateRampsAndThenLevelsOff(int month, int perThousand)
    {
        var survival = 1m - Fraction(CashFlowPrepaymentMethod.Psa, 1m, month);
        var annualSurvival = Enumerable.Repeat(survival, 12).Aggregate(1m, (x, y) => x * y);
        Assert.InRange(Math.Abs(1m - annualSurvival - perThousand / 1000m), 0m, .000000000001m);
    }

    private sealed record Recovery(string Id, int Month, decimal Amount);

    private static (decimal Balance, decimal Cash, decimal Loss, Recovery Tail) Project(
        decimal opening, decimal scheduled, decimal defaultRate, decimal smm, decimal severity, int lag)
    {
        var remaining = opening - scheduled;
        var failed = remaining * defaultRate;
        var prepaid = (remaining - failed) * Fraction(CashFlowPrepaymentMethod.Smm, smm, 1);
        var loss = failed * severity;
        return (remaining - failed - prepaid, scheduled + prepaid, loss, new("default-1", lag, failed - loss));
    }

    [Fact]
    public void X05_X06_DelayChangesPaymentDateWithoutChangingParOrRepeatingRecovery()
    {
        var original = Project(1000m, 100m, .1m, .2m, .4m, 2);
        var amended = Project(1000m, 100m, .1m, .2m, .4m, 3);
        foreach (var flow in new[] { original, amended })
        {
            Assert.Equal(648m, flow.Balance);
            Assert.Equal(262m, flow.Cash);
            Assert.Equal(36m, flow.Loss);
            Assert.Equal(54m, flow.Tail.Amount);
            Assert.Equal(1000m, flow.Balance + flow.Cash + flow.Loss + flow.Tail.Amount);
        }
        decimal Senior(Recovery tail, int month) => 500m - original.Cash -
            new[] { tail, tail }.DistinctBy(x => x.Id).Where(x => x.Month <= month).Sum(x => x.Amount);
        Assert.Equal(238m, Senior(original.Tail, 0));
        Assert.Equal(184m, Senior(original.Tail, 2));
        Assert.Equal(238m, Senior(amended.Tail, 2));
        Assert.Equal(184m, Senior(amended.Tail, 3));
        Assert.Equal(184m, Senior(original.Tail, 2));
    }
}
