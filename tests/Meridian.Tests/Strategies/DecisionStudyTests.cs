using Meridian.Strategies.DecisionAnalysis;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed class DecisionStudyTests
{
    private readonly DecisionStudy _input = DecisionStudyExample.Create();

    [Fact]
    public void DecisionChangeOutranksLargeDisagreement()
    {
        var report = DecisionStudyCalculator.Evaluate(_input);
        Assert.True(report.AdvisoryOnly);
        Assert.Equal(_input.Scope, report.Scope);
        Assert.Equal("near-trigger", report.Information![0].Id);
        Assert.Equal(420m, report.Information![0].NetResolutionValue);
        Assert.Equal(-50m, report.Information![1].NetResolutionValue);
    }

    [Fact]
    public void RemovingHedgeWorsensLiquidityAndDrawdown()
    {
        var result = DecisionStudyCalculator.Evaluate(_input).Withdrawal!;
        Assert.Equal(-610m, result.PnlChange);
        Assert.Equal(-2510m, result.FreeCashChange);
        Assert.Equal(910m, result.Without.MaxDrawdownAmount);
        Assert.Equal(5000m, result.Without.PeakAbsoluteNetExposure);
    }

    [Fact]
    public void ShortCrossesBreakEvenAfterDividend()
    {
        var result = DecisionStudyCalculator.Evaluate(_input).Short!;
        Assert.Equal(-1000m, result.RemainingNet);
        Assert.Equal(0.20m, result.BreakEvenAnnualRate);
        Assert.Equal(93m, result.BreakEvenCoverPrice);
        var atLimit = _input.Short! with { AnnualBorrowRate = result.BreakEvenAnnualRate };
        Assert.Equal(0m, DecisionStudyCalculator.Evaluate(_input with { Short = atLimit }).Short!.RemainingNet);
    }

    [Fact]
    public void PositiveValueCanStillRequireCash()
    {
        var result = DecisionStudyCalculator.Evaluate(_input).Amendment!;
        Assert.Equal(146m, result.IncrementalPvBeforeFee);
        Assert.Equal(2500m, result.MinimumUpfrontFee);
        Assert.Equal(2000m, result.AdditionalFeeNeeded);
    }

    [Fact]
    public void UpfrontFeeSatisfiesBothConstraintsOnce()
    {
        var amendment = _input.Amendment! with { Steps = [_input.Amendment!.Steps[0]] };
        var result = DecisionStudyCalculator.Evaluate(_input with { Amendment = amendment }).Amendment!;
        Assert.Equal(4950m, result.MinimumUpfrontFee);
        Assert.Equal(4450m, result.AdditionalFeeNeeded);
    }

    [Fact]
    public void NoDiversificationCreditForCommonOutage()
    {
        var result = DecisionStudyCalculator.Evaluate(_input).Dependency!;
        Assert.Equal(0m, result.States[1].LossAvoided);
        Assert.Equal(400m, result.BreakEvenAnnualPrice);
        Assert.Equal(100m, result.AnnualNetBenefit);
    }

    [Fact]
    public void RejectsFutureOrExpiredEvidence()
    {
        var t = _input.Scope.AsOf;
        Reject(_input with { Scope = _input.Scope with { LatestKnowledge = t.AddSeconds(1) } });
        Reject(_input with { Scope = _input.Scope with { ValidThrough = t.AddSeconds(-1) } });
    }

    [Fact]
    public void RejectsUnalignedReplay()
    {
        var w = _input.Withdrawal!;
        Reject(_input with { Withdrawal = w with { Without = [w.Without[1]] } });
    }

    [Fact]
    public void RejectsInvalidAssumptions()
    {
        Reject(_input with { Short = _input.Short! with { Basis = 0 } });
        Reject(_input with { Questions = [_input.Questions![0] with { ProbabilityA = -1 }] });
        Reject(_input with { Amendment = _input.Amendment! with { Steps = [] } });
        var s = _input.Dependency!.States;
        Reject(_input with { Dependency = _input.Dependency! with { States = [s[0] with { Probability = 1 }, s[1]] } });
    }

    [Fact]
    public void SingleCaseDoesNotManufactureOtherResults()
    {
        var result = DecisionStudyCalculator.Evaluate(new(_input.Scope, Short: _input.Short));
        Assert.Equal(-1000m, result.Short!.RemainingNet);
        Assert.Null(result.Withdrawal);
        Assert.Null(result.Information);
        Assert.Null(result.Amendment);
        Assert.Null(result.Dependency);
        Reject(new(_input.Scope));
    }

    [Fact]
    public void ExistingDeficitIsNotAnIncrementalCost()
    {
        var amendment = _input.Amendment!;
        var step = amendment.Steps[0] with { ExistingCash = 0 };
        var result = DecisionStudyCalculator.Evaluate(new(_input.Scope,
            Amendment: amendment with { Steps = [step] })).Amendment!;
        Assert.Equal(2500m, result.ExistingLiquidityGap);
        Assert.Equal(0m, result.IncrementalLiquidityGap);
        Assert.Equal(2500m, result.MinimumUpfrontFee);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ImpossibleStateCannotChangeDecision(int probability)
    {
        var question = _input.Questions![1] with { ProbabilityA = probability };
        var report = DecisionStudyCalculator.Evaluate(new(_input.Scope, Questions: [question]));
        var result = Assert.Single(report.Information!);
        Assert.False(result.ChangesDecision);
        Assert.Equal(0m, result.PerfectInformationValue);
    }

    [Fact]
    public void RejectsUnderflowedNotionalAndArithmeticOverflow()
    {
        Reject(new(_input.Scope, Short: _input.Short! with { Shares = 1e-20m, Mark = 1e-20m }));
        Reject(new(_input.Scope, Short: _input.Short! with { Shares = decimal.MaxValue }));
    }

    private static void Reject(DecisionStudy input) =>
        Assert.Throws<ArgumentException>(() => DecisionStudyCalculator.Evaluate(input));
}
