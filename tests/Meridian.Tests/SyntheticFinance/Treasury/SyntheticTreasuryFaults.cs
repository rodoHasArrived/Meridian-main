namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>Deliberate inconsistencies a treasury world can carry. Each changes test inputs only.</summary>
public enum SyntheticTreasuryFault
{
    /// <summary>The first holding's 6% coupon is entered as 6 (percent) instead of 0.06 (fraction).</summary>
    CouponRateEnteredAsPercent,

    /// <summary>The first scheduled principal repayment is delivered twice.</summary>
    DuplicatePrincipalRepayment,

    /// <summary>The first holding's first coupon receipt is missing from the receipts the ladder sees.</summary>
    DroppedFirstCouponReceipt,

    /// <summary>The first obligation's amount is unknown.</summary>
    UnavailableObligationAmount,

    /// <summary>The first obligation is delivered twice under the same identity.</summary>
    DuplicateObligationDelivery,

    /// <summary>The first obligation not in the reporting currency is relabelled into it.</summary>
    ObligationCurrencyMislabelled,

    /// <summary>The first opening cash observation is counted twice.</summary>
    OpeningCashDoubleCounted
}

/// <summary>Where a fault was caught, if anywhere.</summary>
public enum SyntheticFaultOutcome
{
    /// <summary>The world offers nothing for the fault to change.</summary>
    NotApplicable,

    /// <summary>A production service refused the inputs before producing an outcome.</summary>
    Prevented,

    /// <summary>A production service produced an outcome but flagged it (blocker, incomplete ladder or issue).</summary>
    DetectedByProductionControl,

    /// <summary>Production raised nothing new, but the outcome disagreed with the independent expectation.</summary>
    DetectedByIndependentExpectation,

    /// <summary>Nothing caught it.</summary>
    Undetected
}

/// <summary>The financial relationship each fault breaks, and the deterministic way it is applied.</summary>
public static class SyntheticTreasuryFaults
{
    public static string Violates(SyntheticTreasuryFault fault) => fault switch
    {
        SyntheticTreasuryFault.CouponRateEnteredAsPercent => "coupon = outstanding face × annual rate (fraction) × accrual fraction",
        SyntheticTreasuryFault.DuplicatePrincipalRepayment => "principal repaid in total equals face, once per scheduled repayment",
        SyntheticTreasuryFault.DroppedFirstCouponReceipt => "every contractual receipt reaches the liquidity ladder",
        SyntheticTreasuryFault.UnavailableObligationAmount => "an unknown obligation is never treated as zero",
        SyntheticTreasuryFault.DuplicateObligationDelivery => "each obligation identity is paid once",
        SyntheticTreasuryFault.ObligationCurrencyMislabelled => "an obligation is funded only from its own currency",
        SyntheticTreasuryFault.OpeningCashDoubleCounted => "opening liquidity per currency is one settled observation",
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>Whether the fault has anything to change in <paramref name="world"/>.</summary>
    public static bool AppliesTo(SyntheticTreasuryWorld world, SyntheticTreasuryFault fault) => fault switch
    {
        SyntheticTreasuryFault.CouponRateEnteredAsPercent => world.Holdings.Any(h => h.AnnualCouponRate != 0m),
        SyntheticTreasuryFault.DuplicatePrincipalRepayment => world.Holdings.Any(h => h.PrincipalRepayments.Count > 0),
        SyntheticTreasuryFault.DroppedFirstCouponReceipt => world.Holdings.Any(h => h.AnnualCouponRate != 0m),
        SyntheticTreasuryFault.UnavailableObligationAmount => world.Obligations.Any(o => o.Amount is > 0m),
        SyntheticTreasuryFault.DuplicateObligationDelivery => world.Obligations.Count > 0,
        SyntheticTreasuryFault.ObligationCurrencyMislabelled => MislabelTarget(world) is not null,
        SyntheticTreasuryFault.OpeningCashDoubleCounted => world.OpeningCash.Any(c => c.Amount != 0m),
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>
    /// Returns the faulted world. <see cref="SyntheticTreasuryFault.DroppedFirstCouponReceipt"/>
    /// leaves the world unchanged; the harness drops the receipt in its bridge instead.
    /// </summary>
    public static SyntheticTreasuryWorld Apply(SyntheticTreasuryWorld world, SyntheticTreasuryFault fault)
    {
        if (!AppliesTo(world, fault))
            throw new InvalidOperationException($"{fault} does not apply to {world.Name}.");
        var faulted = world with { Origin = $"{world.Origin}+fault:{fault}" };
        switch (fault)
        {
            case SyntheticTreasuryFault.CouponRateEnteredAsPercent:
                return faulted with { Holdings = ReplaceFirst(world.Holdings, h => h.AnnualCouponRate != 0m, h => h with { AnnualCouponRate = h.AnnualCouponRate * 100m }) };
            case SyntheticTreasuryFault.DuplicatePrincipalRepayment:
                return faulted with { Holdings = ReplaceFirst(world.Holdings, h => h.PrincipalRepayments.Count > 0, h => h with { PrincipalRepayments = [.. h.PrincipalRepayments, h.PrincipalRepayments[0]] }) };
            case SyntheticTreasuryFault.DroppedFirstCouponReceipt:
                return faulted;
            case SyntheticTreasuryFault.UnavailableObligationAmount:
                return faulted with { Obligations = ReplaceFirst(world.Obligations, o => o.Amount is > 0m, o => o with { Amount = null }) };
            case SyntheticTreasuryFault.DuplicateObligationDelivery:
                return faulted with { Obligations = [.. world.Obligations, world.Obligations[0]] };
            case SyntheticTreasuryFault.ObligationCurrencyMislabelled:
                var reporting = world.OpeningCash[0].Currency;
                var target = MislabelTarget(world)!;
                return faulted with { Obligations = world.Obligations.Select(o => ReferenceEquals(o, target) ? o with { Currency = reporting } : o).ToArray() };
            case SyntheticTreasuryFault.OpeningCashDoubleCounted:
                var first = world.OpeningCash.First(c => c.Amount != 0m);
                return faulted with { OpeningCash = [.. world.OpeningCash, first] };
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }
    }

    /// <summary>
    /// Runs the clean and faulted world through production and classifies the fault against the
    /// independent expectation of the clean world.
    /// </summary>
    public static (SyntheticFaultOutcome Outcome, IReadOnlyList<string> Evidence) Classify(SyntheticTreasuryWorld world, SyntheticTreasuryFault fault)
    {
        if (!AppliesTo(world, fault))
            return (SyntheticFaultOutcome.NotApplicable, []);
        var clean = SyntheticTreasuryHarness.Run(world);
        var faulted = SyntheticTreasuryHarness.Run(world, fault);
        if (faulted.WasRefused)
            return (SyntheticFaultOutcome.Prevented, faulted.Refusals);
        var baseline = SyntheticTreasuryHarness.ProductionFindings(clean).ToHashSet(StringComparer.Ordinal);
        var raised = SyntheticTreasuryHarness.ProductionFindings(faulted).Where(f => !baseline.Contains(f)).ToArray();
        if (raised.Length > 0)
            return (SyntheticFaultOutcome.DetectedByProductionControl, raised);
        var differences = SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), faulted);
        return differences.Count > 0
            ? (SyntheticFaultOutcome.DetectedByIndependentExpectation, differences)
            : (SyntheticFaultOutcome.Undetected, []);
    }

    private static SyntheticObligation? MislabelTarget(SyntheticTreasuryWorld world)
        => world.OpeningCash.Count == 0 ? null
            : world.Obligations.FirstOrDefault(o => o.Currency != world.OpeningCash[0].Currency);

    private static T[] ReplaceFirst<T>(IReadOnlyList<T> items, Func<T, bool> match, Func<T, T> replace)
    {
        var index = items.ToList().FindIndex(i => match(i));
        return items.Select((item, i) => i == index ? replace(item) : item).ToArray();
    }
}
