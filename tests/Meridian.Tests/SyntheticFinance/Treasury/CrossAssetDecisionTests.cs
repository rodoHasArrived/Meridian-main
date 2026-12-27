using FluentAssertions;

namespace Meridian.Tests.SyntheticFinance.Treasury;

[Trait("Category", "Unit")]
public sealed class CrossAssetDecisionTests
{
    [Fact]
    public void FullSearch_MatchesIncrementalInReverseOrder()
    {
        var reference = CrossAssetSearch.Run(false);
        reference.Scenarios.Should().Be(30000);
        reference.Tenors.Should().Be(360000);
        CrossAssetSearch.Run(true, reverse: true).Should().Be(reference);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public void KnowledgeCutoff_ReconcilesAllSizesAndScenarios(int revision, int winner)
    {
        var correction = revision == 2 ? 5m : 0m;
        var rows = Enumerable.Range(0, 4).Select(n => (Base: CrossAssetDecision.Evaluate(n, revision, false),
            Stress: CrossAssetDecision.Evaluate(n, revision, true))).ToArray();
        foreach (var (basis, stress) in rows)
        {
            int n = basis.Units;
            foreach (var row in new[] { basis, stress })
            {
                row.DayOne.Should().Be(new decimal[] { 15, 85, 55, 25 }[n] - correction);
                row.DayTwo.Should().Be(new decimal[] { 25, 95, 65, 35 }[n] - correction);
                row.Capital.Should().Be(new[] { .50m, .80m, 1.30m, 2.20m }[n]);
                row.Exposure.Should().Be(new[] { .05m, .08m, .11m, .14m }[n] + (revision > 0 ? .005m : 0m));
                row.Gain.Should().Be(n == 0 ? 0m : 2m);
                if (n == 3)
                    row.Failures.Should().Equal("reserve", "issuer", "capital");
                else if (n == 2 && revision > 0)
                    row.Failures.Should().Equal("issuer");
                else
                    row.Failures.Should().BeEmpty();
            }
            basis.FinalCash.Should().Be(new decimal[] { 38, 38, 41, 44 }[n] - correction);
            stress.FinalCash.Should().Be(new decimal[] { 38, 34, 33, 32 }[n] - correction);
            basis.DeltaPv.Should().BeApproximately(new[] { 0m, 3.333333m, 4.761905m, 6.190476m }[n], .0000005m);
            stress.DeltaPv.Should().BeApproximately(new[] { 0m, -.476190m, -2.857143m, -5.238095m }[n], .0000005m);
        }
        if (revision == 0)
        {
            rows[2].Base.DeltaPv.Should().BeApproximately(4.76190476m, .00000001m);
            (rows[2].Base.DayOne - 30m).Should().Be(25m);
            (rows[3].Base.DayOne - 30m).Should().Be(-5m);
            (.11m - rows[3].Base.Exposure).Should().Be(-.03m);
            (1.30m - rows[3].Base.Capital).Should().Be(-.90m);
        }
        var feasible = rows.Where(x => x.Base.Failures.Count + x.Stress.Failures.Count == 0).ToArray();
        feasible.MaxBy(x => x.Base.DeltaPv).Base.Units.Should().Be(winner);
        feasible.MaxBy(x => Math.Min(x.Base.DeltaPv, x.Stress.DeltaPv)).Base.Units.Should().Be(0);
        CrossAssetDecision.Evaluate(2, 0, false).FinalCash.Should().Be(41m);
    }
}
