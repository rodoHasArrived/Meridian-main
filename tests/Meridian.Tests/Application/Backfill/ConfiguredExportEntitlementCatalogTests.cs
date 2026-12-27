using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Xunit;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// The export boundary reads the same operator declarations acquisition routing uses, and never widens them.
/// </summary>
public sealed class ConfiguredExportEntitlementCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSnapshot_RetainsRestrictionsEvenWhenConnectorCannotRun(bool enabled)
    {
        var catalog = new ConfiguredExportEntitlementCatalog(() => new BackfillConfig(
            DeclarativeConnectors: [new(" vendor-a ", Enabled: enabled, PermittedUses: ["valuation"])]));

        var snapshot = catalog.GetSnapshot();

        snapshot["VENDOR-A"].PermittedUses.Should().Equal(HistoricalDataUse.Valuation);
        snapshot["vendor-a"].DeclarationBasis.Should().Be("declarative-connector");
    }

    [Fact]
    public void GetSnapshot_ReadsSourceDeclarationsCaseInsensitively()
    {
        var catalog = Catalog(new HistoricalSourceDeclarationConfig("Tiingo", ["research", "Redistribution"]));

        var snapshot = catalog.GetSnapshot();

        snapshot["tiingo"].PermittedUses.Should().BeEquivalentTo([HistoricalDataUse.Research, HistoricalDataUse.Redistribution]);
        snapshot["tiingo"].DeclarationBasis.Should().Be("source-declaration");
    }

    [Fact]
    public void GetSnapshot_DropsUnreadableUseNamesInsteadOfGuessing()
    {
        var catalog = Catalog(new HistoricalSourceDeclarationConfig("stooq", ["research", "resale", "1", "", "backtest,display", "+3"]));

        catalog.GetSnapshot()["stooq"].PermittedUses.Should().Equal(HistoricalDataUse.Research);
    }

    [Fact]
    public void GetSnapshot_RepeatedDeclarations_KeepOnlyTheUsesBothPermit()
    {
        var catalog = Catalog(
            new HistoricalSourceDeclarationConfig("stooq", ["research", "redistribution"]),
            new HistoricalSourceDeclarationConfig("STOOQ", ["research", "valuation"]));

        catalog.GetSnapshot()["stooq"].PermittedUses.Should().Equal(HistoricalDataUse.Research);
    }

    [Fact]
    public void GetSnapshot_DeclarationWithoutUses_LeavesTheSourceUndeclared()
    {
        var catalog = Catalog(new HistoricalSourceDeclarationConfig("stooq", PermittedUses: null, Currency: "USD"));

        catalog.GetSnapshot().Should().NotContainKey("stooq");
    }

    [Fact]
    public void GetSnapshot_UnreadableConfiguration_BlocksExportWithoutLeakingDetails()
    {
        var catalog = new ConfiguredExportEntitlementCatalog(() => throw new IOException("locked"));

        var read = () => catalog.GetSnapshot();
        read.Should().Throw<InvalidOperationException>().WithMessage("Export usage rights are unavailable*")
            .Which.Message.Should().NotContain("locked");
    }

    [Fact]
    public void GetSnapshot_ReadsConfigurationOnEveryCall()
    {
        var config = new BackfillConfig(SourceDeclarations: [new("stooq", ["research"])]);
        var catalog = new ConfiguredExportEntitlementCatalog(() => config);
        catalog.GetSnapshot()["stooq"].PermittedUses.Should().Equal(HistoricalDataUse.Research);

        config = new BackfillConfig(SourceDeclarations: [new("stooq", ["redistribution"])]);

        catalog.GetSnapshot()["stooq"].PermittedUses.Should().Equal(HistoricalDataUse.Redistribution);
    }

    private static ConfiguredExportEntitlementCatalog Catalog(params HistoricalSourceDeclarationConfig[] declarations)
        => new(() => new BackfillConfig(SourceDeclarations: declarations));
}
