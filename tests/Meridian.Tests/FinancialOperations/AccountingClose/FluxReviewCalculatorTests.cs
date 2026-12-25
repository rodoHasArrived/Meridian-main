using FluentAssertions;
using Meridian.FinancialOperations.AccountingClose;
using Xunit;

namespace Meridian.Tests.FinancialOperations.AccountingClose;

/// <summary>Period-over-period flux review. Expected changes and percentages are written by hand.</summary>
public sealed class FluxReviewCalculatorTests
{
    private static readonly FluxThresholdPolicy Policy = new("flux-default", 2,
    [
        new FluxThresholdRule("", 1000m, 10m),
        new FluxThresholdRule("6", 250m, 5m),
        new FluxThresholdRule("61", 5000m, 50m, FluxThresholdMode.Both)
    ]);

    private static FluxSnapshot Snapshot(string id, DateOnly asOf, params (string Code, string Currency, decimal Balance)[] balances) =>
        new(id, asOf, balances.Select(b => new FluxAccountBalance(b.Code, $"Account {b.Code}", b.Currency, b.Balance)).ToArray());

    private static readonly DateOnly Feb = new(2026, 2, 28);
    private static readonly DateOnly Mar = new(2026, 3, 31);

    private static FluxExplanation Explain(string code, string snapshot, string text = "Annual audit fee accrued in March.", string prior = "s-feb", int minutes = 0) =>
        new(code, "USD", snapshot, prior, text, "controller", DateTimeOffset.UnixEpoch.AddMinutes(minutes), ["journal:M-1"]);

    [Fact]
    public void MovementWithinLimits_DoesNotBlockClose()
    {
        // 1000 -> 1050: change 50 (5%) is inside the default 1,000 / 10% limits.
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("1000", "USD", 1050m)), Snapshot("s-feb", Feb, ("1000", "USD", 1000m)), Policy);

        var line = result.Lines.Should().ContainSingle().Subject;
        line.Change.Should().Be(50m);
        line.PercentChange.Should().Be(5m);
        line.Status.Should().Be(FluxLineStatus.WithinThreshold);
        result.ClearsClose.Should().BeTrue();
    }

    [Fact]
    public void BreachWithoutExplanation_BlocksClose()
    {
        // Expense 6200 moves 2,000 -> 2,400: 400 passes the "6" rule's 250 limit.
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy);

        var line = result.Lines.Single();
        line.AppliedRule.AccountCodePrefix.Should().Be("6");
        line.PercentChange.Should().Be(20m);
        line.Status.Should().Be(FluxLineStatus.ExplanationRequired);
        result.CloseBlockers.Should().ContainSingle().Which.Should().StartWith("6200 (USD)");
    }

    [Fact]
    public void ExplanationForTheCurrentSnapshot_ClearsTheBlocker()
    {
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy,
            [Explain("6200", "s-mar")]);

        result.Lines.Single().Status.Should().Be(FluxLineStatus.Explained);
        result.ClearsClose.Should().BeTrue();
    }

    [Fact]
    public void ExplanationForAnEarlierSnapshot_IsStale()
    {
        var result = FluxReviewCalculator.Review(Snapshot("s-mar-v2", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy,
            [Explain("6200", "s-mar-v1")]);

        result.Lines.Single().Status.Should().Be(FluxLineStatus.ExplanationStale);
        result.ClearsClose.Should().BeFalse();
    }

    [Fact]
    public void PlaceholderExplanation_DoesNotClearTheBlocker()
    {
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy,
            [Explain("6200", "s-mar", "ok")]);

        result.Lines.Single().Status.Should().Be(FluxLineStatus.ExplanationRequired);
    }

    [Fact]
    public void BothModeRule_NeedsBothLimitsPassed()
    {
        // 6110: 10,000 -> 16,000 is 6,000 (60%): passes both 5,000 and 50%. 6120: 10,000 -> 11,000 passes neither.
        var result = FluxReviewCalculator.Review(
            Snapshot("s-mar", Mar, ("6110", "USD", 16000m), ("6120", "USD", 11000m)),
            Snapshot("s-feb", Feb, ("6110", "USD", 10000m), ("6120", "USD", 10000m)), Policy);

        result.Lines.Single(l => l.AccountCode == "6110").ThresholdBreached.Should().BeTrue();
        result.Lines.Single(l => l.AccountCode == "6120").ThresholdBreached.Should().BeFalse();
    }

    [Fact]
    public void NewAndClearedAccounts_AreComparedAgainstZero()
    {
        var result = FluxReviewCalculator.Review(
            Snapshot("s-mar", Mar, ("1500", "USD", 3000m)),
            Snapshot("s-feb", Feb, ("1600", "USD", 2000m)), Policy);

        var added = result.Lines.Single(l => l.AccountCode == "1500");
        added.PriorBalance.Should().Be(0m);
        added.PercentChange.Should().BeNull();
        added.ThresholdBreached.Should().BeTrue();
        var cleared = result.Lines.Single(l => l.AccountCode == "1600");
        cleared.Change.Should().Be(-2000m);
        cleared.PercentChange.Should().Be(-100m);
    }

    [Fact]
    public void SameAccountInTwoCurrencies_IsNeverNetted()
    {
        var result = FluxReviewCalculator.Review(
            Snapshot("s-mar", Mar, ("1000", "USD", 100m), ("1000", "EUR", 900m)),
            Snapshot("s-feb", Feb, ("1000", "USD", 100m), ("1000", "EUR", 100m)), Policy);

        result.Lines.Should().HaveCount(2);
        result.Lines.Single(l => l.Currency == "USD").Change.Should().Be(0m);
        result.Lines.Single(l => l.Currency == "EUR").Change.Should().Be(800m);
    }

    [Fact]
    public void SimulatedSnapshot_CannotClearClose()
    {
        var current = Snapshot("s-mar", Mar, ("1000", "USD", 100m)) with { IsSimulated = true };
        var result = FluxReviewCalculator.Review(current, Snapshot("s-feb", Feb, ("1000", "USD", 100m)), Policy);

        result.ClearsClose.Should().BeFalse();
        result.CloseBlockers.Should().ContainSingle().Which.Should().Contain("simulated");
    }

    [Fact]
    public void PriorSnapshotMustBeEarlier_AndPolicyNeedsADefault()
    {
        var act = () => FluxReviewCalculator.Review(Snapshot("a", Feb), Snapshot("b", Mar), Policy);
        act.Should().Throw<ArgumentException>();

        var noDefault = new FluxThresholdPolicy("p", 1, [new FluxThresholdRule("6", 1m, 1m)]);
        var act2 = () => FluxReviewCalculator.Review(Snapshot("a", Mar), Snapshot("b", Feb), noDefault);
        act2.Should().Throw<ArgumentException>().WithMessage("*default rule*");
    }

    [Fact]
    public void ExplanationForADifferentPriorSnapshot_IsStale()
    {
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy,
            [Explain("6200", "s-mar", prior: "s-jan")]);

        result.Lines.Single().Status.Should().Be(FluxLineStatus.ExplanationStale);
    }

    [Fact]
    public void LaterExplanationForOtherSnapshots_DoesNotHideAValidOne()
    {
        var result = FluxReviewCalculator.Review(Snapshot("s-mar", Mar, ("6200", "USD", 2400m)), Snapshot("s-feb", Feb, ("6200", "USD", 2000m)), Policy,
            [Explain("6200", "s-mar"), Explain("6200", "s-apr", prior: "s-mar", minutes: 60)]);

        result.Lines.Single().Status.Should().Be(FluxLineStatus.Explained);
        result.ClearsClose.Should().BeTrue();
    }
}
