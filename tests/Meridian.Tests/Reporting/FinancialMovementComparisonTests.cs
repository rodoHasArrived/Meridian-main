using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Reporting;
using Xunit;

namespace Meridian.Tests.Reporting;

public sealed class FinancialMovementComparisonTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 11, 0, 0, TimeSpan.Zero);
    private static readonly Guid Journal = Guid.Parse("44349784-0bc7-4d9f-9478-abd722cdb959");
    private static readonly Guid Line = Guid.Parse("7dacbd02-59b8-4907-a977-4753a82fc3b2");

    [Fact]
    public void Revisions_DifferentBaselinesRetainSelectedSupportAndExactAmounts()
    {
        var first = Input("published", 0m);
        var late = new FinancialMovementPart(Journal, "Investment income", 9007199254740993.123456789123m, [Line]);
        var updated = Input("revision", late.Amount, late);
        var correction = new FinancialMovementPart(Guid.NewGuid(), "Correction", -0.000000000001m, [Guid.NewGuid()]);
        var latest = Input("latest", late.Amount + correction.Amount, late, correction);
        var original = FinancialMovementComparisonEngine.Compare(first, latest, Now);
        var revision = FinancialMovementComparisonEngine.Compare(updated, latest, Now);
        original.Movement.Should().Be(latest.Amount);
        original.Contributions.Should().HaveCount(2);
        revision.Status.Should().Be("Reconciled");
        revision.Movement.Should().Be(correction.Amount);
        revision.Baseline.Report.RunId.Should().Be("revision");
        revision.Contributions.Single().LedgerEntryIds.Should().Equal(correction.LedgerEntryIds);
        var metadata = ReportingIncomeComparisonJsonContext.Default.FinancialMovementComparisonDto;
        var serialized = JsonSerializer.Serialize(revision, metadata);
        serialized.Should().Contain("\"9007199254740993.123456789123\"").And.Contain("\"-0.000000000001\"");
        JsonSerializer.Deserialize(serialized, metadata).Should().BeEquivalentTo(revision);
    }

    [Fact]
    public void MutatedJournalAndOffsettingUnsupportedAmounts_NeverReconcileAtZero()
    {
        var part = new FinancialMovementPart(Journal, "Expense", 12m, [Line]);
        var prior = Input("prior", 12m, part);
        var next = Input("restated", 12m, part) with
        {
            JournalFingerprints = new Dictionary<Guid, string> { [Journal] = Sha256Digest.ComputeUtf8("changed") }
        };
        var result = FinancialMovementComparisonEngine.Compare(prior, next, Now);
        result.Status.Should().Be("Unexplained");
        result.ResidualAmount.Should().Be(0);
        result.Contributions.Select(p => p.Amount).Should().Equal(-12m, 12m);
        result.Contributions.Should().OnlyContain(p => p.Kind == "Unexplained");
        result.Warnings.Should().ContainSingle();
    }

    [Fact]
    public void NonReproducingTotals_DoNotDisappearWhenBothBaselinesHaveTheSameError()
    {
        var result = FinancialMovementComparisonEngine.Compare(Input("past", 100), Input("next", 100), Now);
        result.Warnings.Should().HaveCount(2);
        result.ResidualAmount.Should().Be(0);
        result.Status.Should().Be("Unexplained");
    }

    [Fact]
    public void IndependentPeriods_RequireAnOrderedWindowAndRetainWindowEffects()
    {
        var part = new FinancialMovementPart(Journal, "Interest", 14m, [Line]);
        var prior = Input("may", 14m, part);
        var next = Input("june", 0m);
        next = next with
        {
            Run = next.Run with
            {
                Report = next.Run.Report with { PeriodId = "2026-06", AsOfDate = "2026-06-30" },
                PeriodStart = Now,
                PeriodEnd = Now.AddMonths(1).AddTicks(-1),
                Cutoff = Now.AddDays(29)
            },
            JournalFingerprints = prior.JournalFingerprints
        };
        var comparison = FinancialMovementComparisonEngine.Compare(prior, next, Now);
        comparison.Status.Should().Be("Reconciled");
        comparison.Contributions.Single().Kind.Should().Be("Period");
        comparison.Movement.Should().Be(-14m);
        FinancialMovementComparisonEngine.Compare(next, prior, Now).Status.Should().Be("Incompatible");
    }

    [Theory]
    [InlineData("Population")]
    [InlineData("Ledger book")]
    [InlineData("Accounting basis")]
    [InlineData("Currency")]
    [InlineData("Period")]
    [InlineData("Methodology")]
    public void IncompatibleScope_DoesNotCalculateMoneyAcrossDifferentUnits(string dimension)
    {
        var a = Input("a", 1m);
        var b = Input("b", 2m);
        var run = b.Run;
        b = dimension switch
        {
            "Population" => b with { PopulationIdentity = "other" },
            "Ledger book" => b with { Run = run with { BookId = "other" } },
            "Accounting basis" => b with { Run = run with { Report = run.Report with { AccountingBasis = "Tax" } } },
            "Currency" => b with { Run = run with { Report = run.Report with { Currency = "JPY" } } },
            "Period" => b with { Run = run with { Cutoff = run.Cutoff.AddMinutes(-1) } },
            _ => b with { Run = run with { Methodology = "changed" } }
        };
        var result = FinancialMovementComparisonEngine.Compare(a, b, Now);
        result.Status.Should().Be("Incompatible");
        result.Differences.Should().ContainSingle(d => !d.Compatible && d.Dimension == dimension);
        result.Movement.Should().BeNull();
        result.ResidualAmount.Should().BeNull();
        result.Contributions.Should().BeEmpty();
    }

    [Fact]
    public void SameRunOrInconsistentLineSupport_IsRefused()
    {
        var a = Input("a", 0m);
        var b = Input("b", 1m, new FinancialMovementPart(Journal, "Distribution", 1m, [Line, Line]));
        FluentActions.Invoking(() => FinancialMovementComparisonEngine.Compare(a, a, Now)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => FinancialMovementComparisonEngine.Compare(a, b, Now)).Should().Throw<InvalidDataException>();
    }

    private static FinancialMovementInput Input(string id, decimal amount, params FinancialMovementPart[] parts)
    {
        var report = new ReportingIncomeComparisonRunDto(id, "control", "1", "Originally published",
            1, null, "Released", "2026-05", "2026-05-31", "All entities", "Primary", "USD", []);
        var cutoff = Now.Date.AddTicks(-1);
        return new(new(report, "primary", new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            new(cutoff, TimeSpan.Zero), new(cutoff, TimeSpan.Zero), "controls/v1", "checkpoint"),
            "scope", new("Income Statement", "net-income", "Total", "Net income"), amount,
            parts.Select(p => p.JournalEntryId).Distinct().ToDictionary(id => id, id => Sha256Digest.ComputeUtf8(id.ToString("D"))), parts);
    }
}
