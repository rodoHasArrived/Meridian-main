using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

public sealed class CrossEngineReconciliationTests
{
    [Fact]
    public void Reference_SubmissionBarClose_MatchesHandCalculation()
    {
        var result = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);

        result.Status.Should().Be(EngineRunStatus.Completed);
        result.Fills.Select(f => f.Price).Should().Equal(100.50m, 102.40m);
        result.Fills.Select(f => f.Fee).Should().Equal(0.5m, 0.5m);
        // 100,000 − 10,050 − 0.50 + 10,240 − 0.50
        result.EndingCash["USD"].Should().Be(100_189m);
        result.Positions.Should().BeEmpty();
    }

    [Fact]
    public void Reference_NextBarMidpoint_MatchesHandCalculation()
    {
        var result = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.NextBarOpenCloseMidpoint);

        result.Fills.Select(f => f.Price).Should().Equal(101.175m, 101.70m);
        // 100,000 − 10,117.50 − 0.50 + 10,170 − 0.50
        result.EndingCash["USD"].Should().Be(100_051.5m);
    }

    [Fact]
    public async Task NativeEngine_AgreesWithIndependentExpectationForItsDeclaredConvention()
    {
        var scenario = RoundTrip();

        var native = await NativeScenarioRunner.RunAsync(scenario);
        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint);
        var reconciliation = CrossEngineReconciler.Reconcile(reference, native);

        native.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", native.Errors.Concat(native.Unsupported)));
        reconciliation.Discrepancies.Should().BeEmpty();
        reconciliation.Agrees.Should().BeTrue();
    }

    [Fact]
    public async Task NativeVersusSubmissionCloseEngine_EveryDifferenceIsAttributedToFillConvention()
    {
        var scenario = RoundTrip();
        var native = await NativeScenarioRunner.RunAsync(scenario);
        var closeEngine = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose);

        var reconciliation = CrossEngineReconciler.Reconcile(native, closeEngine);

        reconciliation.Agrees.Should().BeFalse();
        reconciliation.AssumptionsComparable.Should().BeFalse();
        reconciliation.Unexplained.Should().BeEmpty("the only declared difference is the fill convention, and it explains every number");
        reconciliation.Discrepancies.Should().Contain(d =>
            d.Category == EngineDiscrepancyCategory.FillPrice && d.Subject == "order at bar 0 (buy)" && d.Difference == 100.50m - 101.175m);
        reconciliation.Discrepancies.Should().Contain(d =>
            d.Category == EngineDiscrepancyCategory.EndingCash && d.Difference == 100_189m - 100_051.5m
            && d.AttributedTo == EngineAssumptionKeys.FillConvention);
    }

    [Fact]
    public void DeliberateFeeDifference_IsIdentifiedAndAttributedToTheFeeAssumption()
    {
        var baseline = ReferenceScenarioCalculator.Calculate(RoundTrip(0.005m), BarFillConventions.SubmissionBarClose);
        var costlier = ReferenceScenarioCalculator.Calculate(RoundTrip(0.01m), BarFillConventions.SubmissionBarClose);

        var reconciliation = CrossEngineReconciler.Reconcile(baseline, costlier);

        reconciliation.Discrepancies.Where(d => d.Category == EngineDiscrepancyCategory.Fee)
            .Should().HaveCount(2).And.OnlyContain(d => d.Difference == 0.5m && d.AttributedTo == EngineAssumptionKeys.FeePerUnit);
        reconciliation.Discrepancies.Should().ContainSingle(d => d.Category == EngineDiscrepancyCategory.EndingCash)
            .Which.Difference.Should().Be(-1m);
        reconciliation.Discrepancies.Should().NotContain(d => d.Category == EngineDiscrepancyCategory.FillPrice);
    }

    [Fact]
    public void SameDeclaredAssumptionsButDifferentNumbers_IsAnUnexplainedDisagreement()
    {
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);
        var drifted = reference with
        {
            Engine = new EngineIdentity("test.engine", "1", null),
            Fills = [reference.Fills[0] with { Price = 100.51m }, reference.Fills[1]],
            EndingCash = new Dictionary<string, decimal> { ["USD"] = 100_188m }
        };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, drifted);

        reconciliation.AssumptionsComparable.Should().BeTrue();
        reconciliation.Unexplained.Select(d => d.Category)
            .Should().BeEquivalentTo([EngineDiscrepancyCategory.FillPrice, EngineDiscrepancyCategory.EndingCash]);
        CrossEngineReconciler.Reconcile(reference, drifted, priceTolerance: 0.01m, cashTolerance: 1m).Agrees.Should().BeTrue();
    }

    [Fact]
    public void Reconciliation_RecordsTheTolerancesItUsed_AndARetainedRecordStatesThem()
    {
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);
        var drifted = reference with
        {
            Engine = new EngineIdentity("test.engine", "1", null),
            Fills = [reference.Fills[0] with { Price = reference.Fills[0].Price + 0.01m }, reference.Fills[1]]
        };
        var failed = EngineRunResult.NotRun(reference.Engine, EngineRunStatus.TimedOut, ["stopped"]);

        var exact = CrossEngineReconciler.Reconcile(reference, drifted);
        var tolerant = CrossEngineReconciler.Reconcile(reference, drifted, priceTolerance: 0.05m, cashTolerance: 2m);
        var notRun = CrossEngineReconciler.Reconcile(reference, failed, priceTolerance: 0.05m, cashTolerance: 2m);

        exact.Should().Match<CrossEngineReconciliation>(r => r.PriceTolerance == 0m && r.CashTolerance == 0m && !r.Agrees);
        tolerant.Should().Match<CrossEngineReconciliation>(r => r.PriceTolerance == 0.05m && r.CashTolerance == 2m && r.Agrees);
        notRun.Should().Match<CrossEngineReconciliation>(r => r.PriceTolerance == 0.05m && r.CashTolerance == 2m && !r.BothCompleted);
        var record = CrossEngineReproductionRecords.Create("run-1", tolerant, DateTimeOffset.UnixEpoch);
        record.Agrees.Should().BeTrue();
        record.PriceTolerance.Should().Be(0.05m, "a record states the tolerance the agreement allowed, not an exact match");
        record.CashTolerance.Should().Be(2m);
    }

    [Fact]
    public void UndeclaredAssumption_IsNeverPresumedEqual()
    {
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);
        var silent = reference with { EffectiveAssumptions = new Dictionary<string, string>() };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, silent);

        reconciliation.AssumptionsComparable.Should().BeFalse();
        reconciliation.Agrees.Should().BeFalse("identical numbers under undeclared assumptions are not evidence of agreement");
    }

    [Fact]
    public void CashInDifferentCurrencies_IsComparedPerCurrencyAndNeverNetted()
    {
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);
        var other = reference with { EndingCash = new Dictionary<string, decimal> { ["USD"] = 100_000m, ["EUR"] = 189m } };

        var cash = CrossEngineReconciler.Reconcile(reference, other).Discrepancies
            .Where(d => d.Category == EngineDiscrepancyCategory.EndingCash).ToList();

        cash.Should().HaveCount(2);
        cash.Should().Contain(d => d.Subject == "cash EUR" && d.Left == "(missing)" && d.Difference == null);
        cash.Should().Contain(d => d.Subject == "cash USD" && d.Difference == -189m);
    }

    [Fact]
    public void FailedRun_IsNeverReportedAsAgreement()
    {
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.SubmissionBarClose);
        var failed = EngineRunResult.NotRun(reference.Engine, EngineRunStatus.TimedOut, ["stopped"]) with
        {
            EffectiveAssumptions = reference.EffectiveAssumptions
        };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, failed);

        reconciliation.BothCompleted.Should().BeFalse();
        reconciliation.Agrees.Should().BeFalse();
    }

    [Fact]
    public void Reference_RejectsUnsupportedOrderTypesAndShortSalesRatherThanApproximating()
    {
        var limit = RoundTrip() with { Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.Limit, 99m)] };
        var shortSale = RoundTrip() with { Orders = [new ScheduledOrder(0, ScenarioOrderSide.Sell, 10m)] };

        ReferenceScenarioCalculator.Calculate(limit, BarFillConventions.SubmissionBarClose).Status.Should().Be(EngineRunStatus.Rejected);
        var rejected = ReferenceScenarioCalculator.Calculate(shortSale, BarFillConventions.SubmissionBarClose);
        rejected.Status.Should().Be(EngineRunStatus.Rejected);
        rejected.Unsupported.Should().Contain(u => u.Contains("sell short"));
    }
}
