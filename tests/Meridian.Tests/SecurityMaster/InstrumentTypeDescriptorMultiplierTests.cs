using FluentAssertions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The multiplier requirement has one answer: the asset-class catalog, which the server's trading
/// readiness reads. The instrument-type descriptor used to answer it separately and said a warrant
/// or commodity contract needed none, so the desktop called one complete that the server refused.
/// </summary>
public sealed class InstrumentTypeDescriptorMultiplierTests
{
    [Theory]
    [InlineData("Option")]
    [InlineData("Future")]
    [InlineData(" option ")]
    [InlineData("Warrant")]     // lots are contracts scaled by the warrant's multiplier
    [InlineData("Commodity")]   // sized by the contractSize term
    public void RequiresContractMultiplier_IsTrue_WhereTheCatalogSizesLotsByOne(string assetClass)
        => SecurityAssetClassBehavior.For(assetClass).RequiresContractMultiplier.Should().BeTrue();

    [Theory]
    [InlineData("Equity")]      // listed as compatible on SingleStockFuture, which needs one
    [InlineData("Swap")]
    [InlineData("Derivative")]
    [InlineData("")]
    [InlineData(null)]
    public void RequiresContractMultiplier_IsFalse_ForClassesWithoutOne(string? assetClass)
        => SecurityAssetClassBehavior.For(assetClass).RequiresContractMultiplier.Should().BeFalse();
}
