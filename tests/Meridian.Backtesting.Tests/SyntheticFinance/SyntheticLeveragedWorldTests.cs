using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>
/// World A: a margin-financed equity position worked out by hand in
/// <see cref="SyntheticCanonicalWorlds.LeveragedEquity"/>. The hand figures check the oracle, the
/// oracle and hand figures check the real portfolio and ledger, and each injected fault must end
/// up with the outcome recorded in <see cref="ExpectedOutcomes"/>.
/// </summary>
public sealed class SyntheticLeveragedWorldTests
{
    private static readonly string Symbol = SyntheticCanonicalWorlds.LeveragedSymbol;

    /// <summary>
    /// Where each fault is caught today. A change here is a behaviour change: either a new
    /// production control now prevents or reports the fault (move it up), or one stopped doing so.
    /// </summary>
    internal static readonly IReadOnlyDictionary<SyntheticFinancialFaultKind, SyntheticFaultOutcome> ExpectedOutcomes =
        new Dictionary<SyntheticFinancialFaultKind, SyntheticFaultOutcome>
        {
            [SyntheticFinancialFaultKind.DuplicateFillDelivery] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DroppedFill] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DuplicateDividendDelivery] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.MissingDividend] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            // ProcessFill accepts a negative commission and credits it to cash, but the ledger posts
            // commission only when it is positive, so the production ledger-integrity check reports
            // the cash disagreement.
            [SyntheticFinancialFaultKind.CommissionSignInverted] = SyntheticFaultOutcome.DetectedByProductionControl,
            [SyntheticFinancialFaultKind.StaleFinalMark] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DuplicateFinancingAccrual] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.MissingFinancingAccrual] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
        };

    [Fact]
    public void Oracle_ReproducesTheHandCalculatedClosingState()
    {
        var expected = SyntheticCanonicalWorlds.LeveragedExpectation;

        var oracle = SyntheticPortfolioOracle.Evaluate(SyntheticCanonicalWorlds.LeveragedEquity());

        oracle.Cash.Should().Be(6_378.04m);
        oracle.Quantities.Should().BeEquivalentTo(expected.Quantities);
        oracle.OpenBasis.Should().BeEquivalentTo(expected.OpenBasis);
        oracle.Marks.Should().BeEquivalentTo(expected.Marks);
        oracle.TotalCommissions.Should().Be(120m);
        oracle.TotalDividends.Should().Be(500m);
        oracle.TotalFinancing.Should().Be(1.96m);
        oracle.RealizedGross.Should().Be(2_000m);
        oracle.MarketValue.Should().Be(100_000m);
        oracle.Equity.Should().Be(106_378.04m);
        oracle.UnrealizedGross.Should().Be(4_000m);
        // Equity bridge: realised + unrealised + dividends − commissions − financing.
        (oracle.RealizedGross + oracle.UnrealizedGross + oracle.TotalDividends - oracle.TotalCommissions - oracle.TotalFinancing)
            .Should().Be(oracle.Equity - oracle.OpeningCash);
    }

    [Fact]
    public void Portfolio_FollowsTheHandCalculatedCashPathStepByStep()
    {
        // Cash after each event, worked out in SyntheticCanonicalWorlds.LeveragedEquity's remarks.
        // The margin debit is the negative part of cash; the sale repays it.
        var world = SyntheticCanonicalWorlds.LeveragedEquity();
        decimal[] cashAfter = [-20_100m, -19_600m, -19_601.96m, 6_378.04m];
        decimal[] marginAfter = [-20_100m, -19_600m, -19_601.96m, 0m];

        for (var step = 0; step < world.Activity.Count; step++)
        {
            var prefix = world with { Activity = world.Activity.Take(step + 1).ToArray() };
            var run = SyntheticWorldHarness.Run(prefix);

            run.Portfolio.Cash.Should().Be(cashAfter[step], "step {0} ({1})", step, world.Activity[step]);
            run.Portfolio.MarginBalance.Should().Be(marginAfter[step], "step {0}", step);
            run.ControlFindings.Should().BeEmpty("step {0} leaves ledger and portfolio in agreement", step);
        }
    }

    [Fact]
    public void Portfolio_And_Ledger_AgreeWithTheHandCalculatedClosingState()
    {
        var expected = SyntheticCanonicalWorlds.LeveragedExpectation;

        var run = SyntheticWorldHarness.Run(SyntheticCanonicalWorlds.LeveragedEquity());

        run.ControlFindings.Should().BeEmpty();
        SyntheticExpectationComparer.Differences(run.Book, expected).Should().BeEmpty();
        run.Book.Equity.Should().Be(106_378.04m);
        run.Ledger.Journal.Should().OnlyContain(j => j.IsBalanced);
        var financing = run.Ledger.Journal
            .Where(j => j.Description.StartsWith("Margin interest", StringComparison.Ordinal))
            .SelectMany(j => j.Lines)
            .Sum(l => l.Credit);
        financing.Should().Be(1.96m, "one day at 1 bp on the 19,600 debit is charged once");
        run.Portfolio.GetClosedLots(Symbol).Sum(l => l.RealizedPnl).Should().Be(2_000m, "200 × (130 − 120) on FIFO relief");
    }

    [Fact]
    public void Faults_ThatTheWorldCannotCarry_AreReportedAsNotApplicable()
    {
        var world = SyntheticCanonicalWorlds.LeveragedEquity();

        SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateSplitDelivery).Should().BeNull("World A has no split");
        SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.MisidentifiedInstrument).Should().BeNull("World A has one instrument");
        ExpectedOutcomes.Keys.Should().BeEquivalentTo(SyntheticFaultInjector.AllKinds
            .Where(kind => SyntheticFaultInjector.TryInject(world, kind) is not null));
    }

    public static IEnumerable<object[]> ApplicableFaults()
        => ExpectedOutcomes.Keys.Select(kind => new object[] { kind });

    [Theory]
    [MemberData(nameof(ApplicableFaults))]
    public void EachInjectedFault_HasItsRecordedOutcome(SyntheticFinancialFaultKind kind)
    {
        var faulted = SyntheticFaultInjector.TryInject(SyntheticCanonicalWorlds.LeveragedEquity(), kind)!;

        var detection = SyntheticWorldHarness.Detect(faulted);

        detection.Outcome.Should().Be(ExpectedOutcomes[kind],
            "fault {0} on {1}: findings [{2}], differences [{3}]", kind, faulted.Target,
            string.Join("; ", detection.ProductionFindings), string.Join("; ", detection.ExpectationDifferences));
        detection.Outcome.Should().NotBe(SyntheticFaultOutcome.Undetected, "every World A fault changes cash, position or value");
    }

    [Fact]
    public void FaultedOutcomes_MatchHandCalculatedConsequences()
    {
        var world = SyntheticCanonicalWorlds.LeveragedEquity();

        // Duplicate dividend: a second 500 lands before the financing accrual, so the debit is
        // 19,100 and the day costs 1.91: cash 6,378.04 + 500 + 0.05 = 6,878.09.
        var duplicateDividend = SyntheticWorldHarness.Run(SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateDividendDelivery)!.Faulted);
        duplicateDividend.Book.Cash.Should().Be(6_878.09m);

        // Missing dividend: debit 20,100, one day costs 2.01: cash 6,378.04 − 500 − 0.05 = 5,877.99.
        var missingDividend = SyntheticWorldHarness.Run(SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.MissingDividend)!.Faulted);
        missingDividend.Book.Cash.Should().Be(5_877.99m);

        // Duplicate financing: the second day compounds on 19,601.96: 1.960196 more → 6,376.079804.
        var duplicateFinancing = SyntheticWorldHarness.Run(SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateFinancingAccrual)!.Faulted);
        duplicateFinancing.Book.Cash.Should().Be(6_376.079804m);

        // Stale mark: cash is untouched; 800 shares valued at 127 instead of 125 add 1,600 of equity.
        var staleMark = SyntheticWorldHarness.Run(SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.StaleFinalMark)!.Faulted);
        staleMark.Book.Cash.Should().Be(6_378.04m);
        staleMark.Book.Equity.Should().Be(107_978.04m);

        // Duplicate buy with the same fill id: 2,000 shares, a second 120,100 outflow, then
        // dividend 1,000 and one day on the 139,200 debit (13.92), then the 25,980 sale: cash −113,233.92.
        var duplicateFill = SyntheticWorldHarness.Run(SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateFillDelivery)!.Faulted);
        duplicateFill.Book.Quantities[Symbol].Should().Be(1_800);
        duplicateFill.Book.Cash.Should().Be(-113_233.92m);
    }

    [Fact]
    public void AMutatedExpectation_IsReportedAsADifference()
    {
        // Guard against a comparer that always agrees: a one-cent change to the hand-calculated
        // cash must surface as a cash and an equity difference.
        var run = SyntheticWorldHarness.Run(SyntheticCanonicalWorlds.LeveragedEquity());
        var mutated = SyntheticCanonicalWorlds.LeveragedExpectation with { Cash = 6_378.05m };

        var differences = SyntheticExpectationComparer.Differences(run.Book, mutated);

        differences.Should().HaveCount(2);
        differences[0].Should().StartWith("cash:");
        differences[1].Should().StartWith("equity:");
    }

    [Fact]
    public void TheWorld_IsReproducibleFromItsSource()
    {
        var first = SyntheticCanonicalWorlds.LeveragedEquity();
        var second = SyntheticCanonicalWorlds.LeveragedEquity();

        second.ContentDigest().Should().Be(first.ContentDigest());
        SyntheticWorldHarness.Run(second).Book.Should().BeEquivalentTo(SyntheticWorldHarness.Run(first).Book);
        foreach (var kind in ExpectedOutcomes.Keys)
        {
            SyntheticFaultInjector.TryInject(second, kind)!.Faulted.ContentDigest()
                .Should().Be(SyntheticFaultInjector.TryInject(first, kind)!.Faulted.ContentDigest(), "fault {0} is injected deterministically", kind);
            SyntheticFaultInjector.TryInject(first, kind)!.Faulted.ContentDigest()
                .Should().NotBe(first.ContentDigest(), "fault {0} changes the world's inputs", kind);
        }
    }
}
