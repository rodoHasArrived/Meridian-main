using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Application.Reconciliation;

public sealed class CashAssignmentDiagnosticsTests
{
    private static readonly DateTimeOffset Posted = new(2026, 5, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = DateOnly.FromDateTime(Posted.UtcDateTime);
    private static readonly StatementToleranceProfile Profile = new("synthetic", 1,
        [new CashToleranceRule("two-cents", 0.02m, null, TimeSpan.FromMinutes(5))], [], []);

    private static ReconciliationRun Run(decimal[] a, decimal[] b)
    {
        static DataSourceSnapshot Snapshot(string id, ReconciliationSourceType type, decimal[] amounts) =>
            new(id, type, Posted, "v1", [], amounts.Select((amount, i) =>
                new NormalizedCashEntry($"row-{i}", "account", amount, "USD", amount, "USD", Posted, Day, $"{id}-{i}")).ToArray());

        return new(Guid.Empty, Day, Posted, false, 1, "test",
            [Snapshot("left", ReconciliationSourceType.Prime, a), Snapshot("right", ReconciliationSourceType.Custodian, b)]);
    }

    [Fact]
    public void PreviewCashCorrection_OffsettingDifferences_PreservesGrossExposure()
    {
        var engine = new ReconciliationMatchingEngine();
        var run = Run([100m, 200m], [99.98m, 200.02m]);
        var change = engine.PreviewCashCorrection(run, Profile, "right", "row-1", 200m);

        change.Before.SignedDiscrepancy.Should().Be(0m);
        change.Before.AbsoluteDiscrepancy.Should().Be(0.04m);
        change.ChangeInMatchedPairs.Should().Be(0);
        change.ChangeInAbsoluteDiscrepancy.Should().Be(-0.02m);
        change.Original.SourceReference.Should().Be("right-1");
        change.Original.AmountBase.Should().Be(200.02m);
        run.SourceSnapshots[1].CashEntries.Select(x => x.AmountBase).Should().Equal(99.98m, 200.02m);
    }

    [Fact]
    public void OffGridAmounts_DoNotClaimMinorUnitRounding()
    {
        var result = new ReconciliationMatchingEngine().DiagnoseCash(Run([100.001m], [100.009m]), Profile);
        var pair = result.Buckets.Single().Maximum.Single();
        pair.BeyondRoundingBound.Should().BeNull();
        pair.SignedDifference.Should().Be(-0.008m);
    }

    [Fact]
    public void ExactTiesAreAmbiguousEvenWithoutToleranceRules()
    {
        var result = new ReconciliationMatchingEngine().DiagnoseCash(Run([1m, 1m], [1m, 1m]), Profile with { CashRules = [] });
        result.Buckets.Single().Alternative.Should().HaveCount(2);
    }

    [Fact]
    public void ASeparateCurrencyOrAccountCannotSupplyACounterparty()
    {
        var run = Run([1m, 2m], [1m, 2m]);
        var right = run.SourceSnapshots[1];
        var other = right with
        {
            CashEntries = [right.CashEntries[0] with { BaseCurrency = "JPY" }, right.CashEntries[1] with { AccountId = "other" }]
        };
        var result = new ReconciliationMatchingEngine().DiagnoseCash(run with { SourceSnapshots = [run.SourceSnapshots[0], other] }, Profile);
        result.Buckets.Should().HaveCount(3);
        result.Buckets.SelectMany(x => x.Maximum).Should().BeEmpty();
        result.Buckets.SelectMany(x => x.Deficiencies).Sum(d => d.MinimumUnmatched).Should().Be(4);
    }

    [Fact]
    public void CorrectionPreview_RecomputesPairCoverageWithoutEditingSource()
    {
        var run = Run([100m, 100.03m], [99.90m, 100.01m]);
        var change = new ReconciliationMatchingEngine().PreviewCashCorrection(run, Profile, "right", "row-0", 99.98m);
        change.Original.SourceReference.Should().Be("right-0");
        change.ChangeInMatchedPairs.Should().Be(1);
        change.ChangeInAbsoluteDiscrepancy.Should().Be(0.03m);
        run.SourceSnapshots[1].CashEntries[0].AmountBase.Should().Be(99.90m);
    }

    [Fact]
    public void GlobalAssignment_FindsBothPairsAndPreservesAllFourCents()
    {
        var engine = new ReconciliationMatchingEngine();
        var run = Run([100m, 100.03m], [99.98m, 100.01m]);
        var before = engine.Run(run, Profile);
        var result = engine.DiagnoseCash(run, Profile).Buckets.Single();

        result.BestFirst.Should().ContainSingle().Which.SignedDifference.Should().Be(-0.01m);
        result.AvoidableUnmatchedRows.Should().Be(2);
        result.Maximum.Should().HaveCount(2);
        result.Maximum.Should().OnlyContain(p => p.SignedDifference == 0.02m && p.BeyondRoundingBound == 0.01m);
        result.Maximum.Select(p => p.Right.SourceReference).Should().BeEquivalentTo("right-0", "right-1");
        result.AbsoluteDiscrepancy.Should().Be(0.04m);
        result.SignedDiscrepancy.Should().Be(0.04m);
        result.Alternative.Should().BeNull();
        result.Deficiencies.Should().BeEmpty();
        engine.Run(run, Profile).matches.Should().BeEquivalentTo(before.matches);
        before.matches.Should().ContainSingle();
    }

    [Fact]
    public void CompetingRows_ShowTheDeficientSetAndAnAlternative()
    {
        var result = new ReconciliationMatchingEngine().DiagnoseCash(Run([10m, 10.02m], [10.01m]), Profile).Buckets.Single();
        var witness = result.Deficiencies.Should().ContainSingle().Which;
        witness.Rows.Should().HaveCount(2);
        witness.EligibleCounterparties.Should().ContainSingle();
        witness.MinimumUnmatched.Should().Be(1);
        result.Alternative!.Single().Left.EntryId.Should().NotBe(result.Maximum.Single().Left.EntryId);
        result.Maximum.Single().BeyondRoundingBound.Should().Be(0m);
    }

    [Fact]
    public void ExhaustiveThreeByThree_MatchesBruteForceCardinalityAmbiguityAndDeficiency()
    {
        for (var mask = 0; mask < 512; mask++)
        {
            var edges = Enumerable.Range(0, 9).Where(i => (mask & (1 << i)) != 0).Select(i => (i / 3, 3 + i % 3)).ToArray();
            var result = new CashAssignmentSearch([0, 0, 0, 1, 1, 1], edges).Solve();
            var sizes = Enumerable.Range(0, 1 << edges.Length).Select(bits =>
                edges.Where((_, i) => (bits & (1 << i)) != 0).ToArray())
                .Where(set => set.Select(e => e.Item1).Distinct().Count() == set.Length &&
                    set.Select(e => e.Item2).Distinct().Count() == set.Length)
                .Select(set => set.Length).ToArray();
            var best = sizes.Max();
            result.Maximum.Count(i => i >= 0).Should().Be(2 * best);
            (result.Alternative != null).Should().Be(sizes.Count(s => s == best) > 1);
            result.Deficiencies.Sum(d => d.Members.Length - d.Neighbors.Length).Should().Be(6 - 2 * best);
        }
    }
}
