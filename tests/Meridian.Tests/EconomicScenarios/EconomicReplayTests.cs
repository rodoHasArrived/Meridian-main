using System.Text.Json;
using Meridian.Application.EconomicScenarios;
using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Tests.EconomicScenarios;

public sealed class EconomicReplayTests
{
    private static readonly EconomicCase Case = SyntheticStudy.Cases()[0];

    [Theory]
    [InlineData("2026-12-14", 2)]
    [InlineData("2026-12-14T12:00:00", 2)]
    [InlineData("2026-12-14T12:00:00Z", 0)]
    [InlineData("2026-12-14T07:00:00-05:00", 0)]
    public void RankingRequiresAnExplicitInstant(string cutoff, int expectedExitCode)
    {
        var path = Path.GetTempFileName();
        try
        {
            var input = JsonSerializer.SerializeToNode(new[] { Case })!;
            input[0]!["Cutoff"] = cutoff;
            File.WriteAllText(path, input.ToJsonString());
            Assert.Equal(expectedExitCode, EconomicScenarioCli.Run(["--economic-scenarios", "rank", path]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MinimumPrecedesRoundingAndPrincipalIsNotExpense()
    {
        var pair = EconomicReplay.Compare(Case);
        Assert.Equal(99_900m, pair.First!.RawDelivery);
        Assert.Equal(0, pair.First.Delivery);
        Assert.Equal(80_000m, pair.First.CashAfterDelivery);
        Assert.Equal(100_100m, pair.Second!.RawDelivery);
        Assert.Equal(110_000m, pair.Second.Delivery);
        Assert.Equal(-30_000m, pair.Second.CashAfterDelivery);
        Assert.Equal(30_000m, pair.Second.FundingGap);
        Assert.Equal(10m, pair.Second.EstimatedInterest);
        Assert.Equal(-110_000m, pair.CashDelta);
        Assert.True(pair.TransferChanged && pair.FundingChanged);
        Assert.Null(EconomicReplay.Compare(Case with { AnnualRate = null }).Second!.EstimatedInterest);
    }

    [Fact]
    public void EqualAtMinimumAndReturnRules()
    {
        var same = EconomicReplay.Compare(Case with
        {
            First = Case.First with { Price = 100 },
            Second = Case.Second with { Price = 100 }
        });
        Assert.Equal(100_000m, same.First!.Delivery);
        Assert.Equal(0m, same.CashDelta);
        Assert.False(same.FundingChanged || same.TransferChanged);
        Assert.Null(EconomicReplay.Compare(Case with { Posted = 110_000 }).Blocker);
        Assert.NotNull(EconomicReplay.Compare(Case with { Posted = 250_000 }).Blocker);
    }

    [Fact]
    public void StableAcrossBranchOrderAndDecimalScaleButBoundToEvidence()
    {
        var pair = EconomicReplay.Compare(Case);
        Assert.Equal(pair, EconomicReplay.Compare(Case with { First = Case.Second, Second = Case.First }));
        Assert.Equal(pair.Digest, EconomicReplay.Compare(Case with { Face = 1_000_000.00m }).Digest);
        Assert.NotEqual(pair.Digest, EconomicReplay.Compare(Case with { TermsVersion = "new" }).Digest);
        var actual = new SettlementEvidence(Case.Scope, pair.Digest, "B", Case.Cutoff,
            Case.Cutoff.AddDays(2), "tx", 12);
        Assert.Equal(2m, EconomicReplay.InterestError(Case, actual));
        Assert.Throws<ArgumentException>(() => EconomicReplay.InterestError(Case, actual with { Scope = "other" }));
    }

    [Fact]
    public void MandatoryWorkSurvivesBadOptionalCases()
    {
        var cases = new[]
        {
            Case with { Mandatory = true, Id = "mandatory" },
            Case with { Id = "calendar", CoverageBlocker = "Missing settlement calendar" },
            Case with { Id = "cash", AvailableCash = null },
            Case with { Id = "late", First = Case.First with { RecordedAt = Case.Cutoff.AddTicks(1) } },
            Case with { Id = "overflow", Face = decimal.MaxValue },
            Case with { Id = "tiny", Face = 0.0000000000000000000000000001m,
                First = Case.First with { Price = 0.01m } }
        };
        var queue = InvestigationQueue.Rank(cases, 0);
        Assert.Single(queue.Mandatory);
        Assert.Equal(5, queue.Blocked.Length);
        Assert.Empty(queue.Decision);
        Assert.All(queue.Blocked, x => Assert.Null(x.First));
        Assert.Throws<ArgumentException>(() => InvestigationQueue.Rank([Case, Case], 2));
        Assert.Throws<ArgumentException>(() => InvestigationQueue.Rank([Case, Case with { Id = "2", Scope = "B" }], 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MandatoryDecisionsNeverConsumeOptionalBudget(bool blocked)
    {
        var required = Case with { Id = "required", Mandatory = true, CoverageBlocker = blocked ? "Missing evidence" : null };
        var additional = Case with { Id = "extra", DecisionId = "other-review" };
        var queue = InvestigationQueue.Rank([Case, additional, required], 1);

        Assert.Equal(required.Id, Assert.Single(queue.Mandatory).Known.Id);
        Assert.Equal(blocked, queue.Blocked.Any(x => x.Known.Id == required.Id));
        Assert.Equal(additional.Id, Assert.Single(queue.Optional).Known.Id);
        foreach (var selection in new[] { queue.Percentage, queue.Valuation, queue.Threshold, queue.Decision })
            Assert.Equal(additional.Id, Assert.Single(selection));
    }

    [Fact]
    public void SameBudgetAndIndependentLabelsDoNotAwardAutomaticLift()
    {
        var queue = InvestigationQueue.Rank(SyntheticStudy.Cases().Reverse(), 10);
        Assert.Equal(10, queue.Mandatory.Length);
        Assert.Equal(20, queue.Blocked.Length);
        Assert.Equal(70, queue.Optional.Length);
        Assert.Equal(10, queue.Decision.Length);
        var score = SyntheticStudy.Evaluate(queue);
        Assert.Equal(20, score.Threshold);
        Assert.Equal(15, score.Decision);
        Assert.Equal(-0.25m, score.RelativeLift);
        Assert.Null(new CaptureScore(0, 0, 0, 10).RelativeLift);
        var duplicate = InvestigationQueue.Rank([Case, Case with { Id = "copy" }], 10);
        Assert.Single(duplicate.Decision);
    }
}
