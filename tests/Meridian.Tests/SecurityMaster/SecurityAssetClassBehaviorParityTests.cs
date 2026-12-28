using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Domain;
using Meridian.ReferenceData.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// One answer about each class: what the passport reports is derived from the F# registry, the
/// asset-class catalog and the term schema, for every compiled class.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityAssetClassBehaviorParityTests
{
    public static TheoryData<string> AssetClasses
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in AssetClassRegistry.assetClasses)
            {
                data.Add(name);
            }

            return data;
        }
    }

    [Fact]
    public void EveryCompiledClass_IsCovered()
        => AssetClassRegistry.assetClasses.ToArray().Should().HaveCount(32)
            .And.BeEquivalentTo(SecurityAssetClassCatalog.AssetClasses);

    [Theory]
    [MemberData(nameof(AssetClasses))]
    public void Behavior_AgreesWithTheRegistryAndCatalog(string assetClass)
    {
        var behavior = SecurityAssetClassBehavior.For(assetClass);
        var descriptor = SecurityAssetClassCatalog.GetOrDefault(assetClass);
        var profile = SecurityKindMapping.GetCompatibilityProfile(assetClass)!;

        behavior.IsDerivative.Should().Be(AssetClassRegistry.tryDescriptorByName(assetClass)!.Value.IsDerivative);
        behavior.IsTradeable.Should().Be(descriptor.IsTradeable);
        behavior.ProducesCashFlows.Should().Be(descriptor.CashFlowBehavior != SecurityCashFlowBehavior.None);
        if (descriptor.PaysNoContractualCoupon)
        {
            behavior.PaysContractualCoupon.Should().BeFalse();
            profile.RequiredEconomicTerms.Concat(profile.ValidationRules).Concat(profile.LifecycleEvents)
                .Should().NotContain(term => term.Contains("coupon", StringComparison.OrdinalIgnoreCase),
                    $"{assetClass} is a discount instrument");
        }

        if (behavior.IsDerivative && behavior.RequiresUnderlying)
        {
            SecurityAssetTermsSchema.Fields(assetClass).Should().Contain(field => field.Required && field.UnderlyingRole != null);
        }
    }

    // The classes the instrument-type descriptors contradicted or did not describe.
    [Theory]
    [InlineData("FxForward", true, true, false, false)]
    [InlineData("NonDeliverableForward", true, true, false, false)]
    [InlineData("CreditDefaultSwap", true, true, true, false)]
    [InlineData("Swaption", true, true, false, false)]
    [InlineData("CapFloor", true, true, true, false)]
    [InlineData("Swap", true, true, false, false)]
    [InlineData("TreasuryBill", false, true, false, true)]
    [InlineData("CommercialPaper", false, true, false, true)]
    [InlineData("CertificateOfDeposit", false, true, false, true)]
    [InlineData("InvestmentFund", false, true, false, true)]
    [InlineData("Commodity", false, true, false, true)]
    [InlineData("Warrant", true, true, true, true)]
    [InlineData("DirectLoan", false, false, false, true)]
    [InlineData("FxSpot", false, true, false, false)]
    public void Behavior_IsPinned_ForTheClassesThatDisagreed(
        string assetClass, bool derivative, bool tradeable, bool requiresUnderlying, bool lots)
    {
        var behavior = SecurityAssetClassBehavior.For(assetClass);

        behavior.IsDerivative.Should().Be(derivative);
        behavior.IsTradeable.Should().Be(tradeable);
        behavior.RequiresUnderlying.Should().Be(requiresUnderlying);
        behavior.RequiresLotTracking.Should().Be(lots);
    }

    [Fact]
    public void TreasuryBill_RequiresItsOwnTerms_NotTheBondsItRoutesAs()
        => SecurityKindMapping.GetCompatibilityProfile("TreasuryBill")!.RequiredEconomicTerms.Should().Equal("maturity");

    [Fact]
    public void UnknownClass_ClaimsNothing()
        => SecurityAssetClassBehavior.For("Tulip").Should().Be(
            new SecurityAssetClassBehavior(false, false, false, false, false, false, false));
}
