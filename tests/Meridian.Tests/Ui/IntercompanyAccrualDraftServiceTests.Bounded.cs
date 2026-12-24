using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;

namespace Meridian.Tests.Ui;

/// <summary>
/// The evidence guard for rule intercompany-accrual-v4: a pinned slice earns its fixing held inside the pinned floor
/// and cap, plus the spread. v2 evidence never carries a bound, and v4 evidence always carries one.
/// </summary>
public sealed partial class IntercompanyAccrualDraftServiceTests
{
    [Fact]
    public async Task EvidenceGuard_AcceptsV4WhenTheRateIsTheBoundedFixingPlusSpread()
    {
        // The 4.25% fixing floored at 5.00% plus 125 bps earns 6.25%.
        var draft = await BoundedDraftAsync(IntercompanyAccrualRules.BoundedFloatingRuleVersion, floor: 0.05m, cap: null, rate: 0.0625m);

        Assert.Null(IntercompanyAccrualEvidenceGuard.Validate(draft));
    }

    [Fact]
    public async Task EvidenceGuard_RefusesV4WhenTheRateIgnoresItsPinnedBound()
    {
        var draft = await BoundedDraftAsync(IntercompanyAccrualRules.BoundedFloatingRuleVersion, floor: 0.05m, cap: null, rate: 0.055m);

        Assert.Contains("pinned fixing", IntercompanyAccrualEvidenceGuard.Validate(draft));
    }

    [Fact]
    public async Task EvidenceGuard_RefusesABoundOnV2Evidence_AndV4EvidenceWithoutABound()
    {
        var boundedV2 = await BoundedDraftAsync(IntercompanyAccrualRules.FloatingRuleVersion, floor: 0.04m, cap: null, rate: 0.055m);
        var unboundedV4 = await BoundedDraftAsync(IntercompanyAccrualRules.BoundedFloatingRuleVersion, floor: null, cap: null, rate: 0.055m);
        var inverted = await BoundedDraftAsync(IntercompanyAccrualRules.BoundedFloatingRuleVersion, floor: 0.05m, cap: 0.04m, rate: 0.0525m);

        Assert.Contains("pinned fixing", IntercompanyAccrualEvidenceGuard.Validate(boundedV2));
        Assert.Contains("pinned fixing", IntercompanyAccrualEvidenceGuard.Validate(unboundedV4));
        Assert.Contains("pinned fixing", IntercompanyAccrualEvidenceGuard.Validate(inverted));
    }

    [Theory]
    [InlineData(0.03, 0.04, null, 0.04)]
    [InlineData(0.06, null, 0.05, 0.05)]
    [InlineData(0.045, 0.04, 0.05, 0.045)]
    [InlineData(-0.01, 0.0, null, 0.0)]
    public void BoundedIndexRate_HoldsTheFixingInsideItsDeclaredBounds(double index, double? floor, double? cap, double expected)
        => Assert.Equal((decimal)expected, IntercompanyAccrualRules.BoundedIndexRate((decimal)index, (decimal?)floor, (decimal?)cap));

    /// <summary>A real v2 draft whose evidence is restated under <paramref name="rule"/> with the given pin bounds and slice rate.</summary>
    private static async Task<ManualJournalEntryDraftDto> BoundedDraftAsync(string rule, decimal? floor, decimal? cap, decimal rate)
    {
        var (fixings, _) = await FixingsAsync(approve: true);
        var draft = (await Service(floating: true, fixings: fixings).PreviewAsync("tenant-a", "company-a", "preparer", Request())).Draft!;
        var evidence = IntercompanyAccrualEvidenceGuard.Deserialize(draft.IntercompanyAccrualEvidenceJson!)!;
        var slice = evidence.Computation.Slices[0];
        var restated = evidence with
        {
            RuleVersion = rule,
            Computation = evidence.Computation with
            {
                RuleVersion = rule,
                Slices = [slice with { AnnualRate = rate, Fixing = slice.Fixing! with { IndexFloor = floor, IndexCap = cap } }]
            }
        };
        var json = IntercompanyAccrualEvidenceGuard.Serialize(restated);
        return draft with
        {
            IntercompanyAccrualEvidenceJson = json,
            IntercompanyAccrualEvidenceDigest = IntercompanyAccrualEvidenceGuard.Digest(json)
        };
    }
}
