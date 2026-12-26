using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A quoted value applies the contract multiplier or refuses, and reads the price in the currency
/// its source states.
/// </summary>
[Trait("Category", "Unit")]
public sealed class QuotedPriceContractAndCurrencyTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 1, 5, 21, 0, 0, TimeSpan.Zero);
    private static readonly Guid SecurityId = Guid.Parse("44444444-0000-4000-8000-000000000009");

    [Fact]
    public async Task AFuture_IsRefusedBecauseNotionalIsNotMarketValue()
    {
        // Two index futures at 5,000 with multiplier 50: notional is $500,000 and was shown as $10,000.
        var result = await ValueAsync("Future", new { multiplier = 50m }, quantity: 2m, price: 5_000m);

        result.IsBlocked.Should().BeTrue();
        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("MarginedContractNotValued");
        result.MarketValue.Should().BeNull();
    }

    [Theory]
    [InlineData("Option", 100, 3, 4.25, 1_275)]
    [InlineData("Option", 10, 3, 4.25, 127.5)]
    [InlineData("Warrant", 5, 200, 1.5, 1_500)]
    [InlineData("Option", 100, -3, 4.25, -1_275)]
    public async Task AContractWithAMultiplier_ScalesTheQuote(
        string assetClass, int multiplier, int contracts, double price, double expected)
    {
        var result = await ValueAsync(assetClass, new { multiplier }, contracts, (decimal)price);

        result.IsBlocked.Should().BeFalse();
        result.MarketValue.Should().Be((decimal)expected);
        result.Price.Should().Be((decimal)price, "the quote itself is not scaled");
        result.Quantity.Should().Be(contracts, "the position stays in contracts");
        result.Diagnostics.Should().Contain(note => note.StartsWith("ContractMultiplierApplied"));
    }

    [Theory]
    [InlineData("Option")]
    [InlineData("Warrant")]
    public async Task AContractWithoutAMultiplier_IsRefused(string assetClass)
    {
        var result = await ValueAsync(assetClass, new { strike = 100m }, 3m, 4.25m);

        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractMultiplierUnavailable");
        result.MarketValue.Should().BeNull();
    }

    [Theory]
    // A lot of 1,000 barrels at 72.50 is worth 72,500, not 72.50.
    [InlineData(1000, 145_000)]
    [InlineData(1, 145)]
    public async Task ACommodity_ScalesByItsContractSize(int contractSize, int expected)
        => (await ValueAsync("Commodity", new { commodityType = "Crude oil", contractSize }, 2m, 72.50m)).MarketValue.Should().Be(expected);

    [Fact]
    public async Task ACommodityWithoutAContractSize_IsRefused()
    {
        var result = await ValueAsync("Commodity", new { commodityType = "Crude oil" }, 2m, 72.50m);

        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractMultiplierUnavailable");
        result.MarketValue.Should().BeNull("one lot must not be read as one unit");
    }

    [Fact]
    public async Task AContractQuotedInPercentOfPar_IsRefused()
    {
        var result = await ValueAsync("Option", new { multiplier = 100m }, 3m, 4.25m, SecurityPriceUnit.PercentOfPar);

        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractQuoteUnitUnsupported");
    }

    [Fact]
    public async Task WithoutAQuantity_AContractStillShowsItsPrice()
    {
        var result = await ValueAsync("Future", new { multiplier = 50m }, quantity: null, price: 5_000m);

        result.IsBlocked.Should().BeFalse();
        result.Price.Should().Be(5_000m);
        result.MarketValue.Should().BeNull();
    }

    [Fact]
    public async Task PenceOnASterlingSecurity_ConvertsAtOneHundredToOne()
    {
        var result = await ValueAsync("Equity", new { shareClass = "Ordinary" }, 1_000m, 250m, quoteCurrency: "GBX", securityCurrency: "GBP");

        result.IsBlocked.Should().BeFalse();
        result.Price.Should().Be(2.50m);
        result.MarketValue.Should().Be(2_500m);
        result.Currency.Should().Be("GBP");
        result.Diagnostics.Should().ContainSingle().Which.Should().StartWith("MinorUnitConverted");
    }

    [Theory]
    [InlineData("EUR", "GBP")]
    [InlineData("GBX", "USD")]
    [InlineData("GBP", "GBX")]
    public async Task AnotherStatedCurrency_IsRefused(string quoteCurrency, string securityCurrency)
    {
        var result = await ValueAsync("Equity", new { shareClass = "Ordinary" }, 1_000m, 250m,
            quoteCurrency: quoteCurrency, securityCurrency: securityCurrency);

        var blocker = result.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be("PriceCurrencyMismatch");
        blocker.Reason.Should().Contain(quoteCurrency).And.Contain(securityCurrency);
        result.MarketValue.Should().BeNull();
    }

    [Fact]
    public async Task APercentOfParPriceInPence_IsRefusedRatherThanDividedByOneHundred()
    {
        var result = await ValueAsync("Bond", new { par = 100m, maturity = "2030-01-01" }, 100_000m, 98m,
            SecurityPriceUnit.PercentOfPar, "GBX", "GBP");

        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("PriceCurrencyMismatch");
    }

    [Fact]
    public async Task AnUnstatedCurrency_KeepsTodaysValueAndSaysSo()
    {
        var result = await ValueAsync("Equity", new { shareClass = "Ordinary" }, 1_000m, 250m, securityCurrency: "GBP");

        result.MarketValue.Should().Be(250_000m);
        result.Diagnostics.Should().ContainSingle().Which.Should().StartWith("QuoteCurrencyUnstated").And.Contain("GBP");
    }

    [Fact]
    public async Task TheMatchingCurrency_NeedsNoNote()
    {
        var result = await ValueAsync("Equity", new { shareClass = "Common" }, 1_000m, 12.5m, quoteCurrency: "USD");

        result.MarketValue.Should().Be(12_500m);
        result.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("gbx", "GBX")]
    [InlineData("usd", "USD")]
    [InlineData(null, null)]
    public async Task RecordingAPrice_RetainsTheCanonicalQuoteCurrency(string? stated, string? retained)
    {
        var store = Substitute.For<ISecurityMasterPricingStore>();

        await Pricing(store).RecordRawPriceAsync(Raw(stated));

        await store.Received(1).RecordRawPriceAsync(
            Arg.Is<RecordRawPriceRequest>(request => request.QuoteCurrency == retained), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("ZAr")]
    [InlineData("ZZZ")]
    [InlineData("pence")]
    public async Task RecordingAPrice_RefusesAnUnknownQuoteCurrency(string stated)
    {
        var store = Substitute.For<ISecurityMasterPricingStore>();

        await Pricing(store).Invoking(service => service.RecordRawPriceAsync(Raw(stated)))
            .Should().ThrowAsync<ArgumentException>();

        await store.DidNotReceive().RecordRawPriceAsync(Arg.Any<RecordRawPriceRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Selection_CarriesTheCurrencyAndDoesNotCompareAcrossCurrencies()
    {
        var store = Substitute.For<ISecurityMasterPricingStore>();
        store.GetHierarchyAsOfAsync(SecurityId, null, AsOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityPricingHierarchyDto(SecurityId, null, [new(1, "lse", "LSE", 3)], AsOf.AddDays(-30), "operator"));
        store.GetRawPricesAsync(SecurityId, AsOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(new SecurityRawPriceDto[]
        {
            new("lse", 250m, AsOf, SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = "GBX" },
            new("dealer", 2.5m, AsOf, SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = "GBP" }
        });

        var selection = await Pricing(store).GetGoldenCopyPriceAsOfAsync(SecurityId, null, AsOf);

        selection!.QuoteCurrency.Should().Be("GBX");
        var comparison = selection.ComparisonPrices.Should().ContainSingle().Subject;
        comparison.QuoteCurrency.Should().Be("GBP");
        comparison.PctDiffFromGoldenCopy.Should().BeNull("a 99% difference between pence and pounds is not a price difference");
    }

    [Fact]
    public async Task ASourceWithoutACurrency_IsComparedInTheSecurityCurrency()
    {
        var store = Substitute.For<ISecurityMasterPricingStore>();
        store.GetHierarchyAsOfAsync(SecurityId, null, AsOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityPricingHierarchyDto(SecurityId, null, [new(1, "lse", "LSE", 3)], AsOf.AddDays(-30), "operator"));
        store.GetRawPricesAsync(SecurityId, AsOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(new SecurityRawPriceDto[]
        {
            new("lse", 2.50m, AsOf, SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = "GBP" },
            new("retired", 2.55m, AsOf, SecurityPriceUnit.CurrencyPerUnit)
        });

        var selection = await Pricing(store).GetGoldenCopyPriceAsOfAsync(SecurityId, null, AsOf);

        var comparison = selection!.ComparisonPrices.Should().ContainSingle().Subject;
        comparison.QuoteCurrency.Should().BeNull("what the source stated is retained as it was");
        comparison.PctDiffFromGoldenCopy.Should().Be(2m);
    }

    [Fact]
    public void APriceWithoutACurrency_KeepsItsRetainedJson()
    {
        JsonSerializer.Serialize(Raw(null)).Should().NotContain("QuoteCurrency");
        JsonSerializer.Serialize(new SecurityRawPriceDto("lse", 1m, AsOf, SecurityPriceUnit.CurrencyPerUnit)).Should().NotContain("QuoteCurrency");
        JsonSerializer.Serialize(Selection(1m, SecurityPriceUnit.CurrencyPerUnit, null)).Should().NotContain("QuoteCurrency");
    }

    [Theory]
    [InlineData("GBX", "GBX", "MinorUnitPrice")]
    [InlineData("GBP", null, "IncomparableQuoteCurrency")]
    [InlineData("GBP", "GBP", null)]
    [InlineData(null, null, null)]
    public void AClosePrice_IsBlockedWhenItsCurrencyCannotBeRead(string? selected, string? other, string? expectedBlocker)
    {
        var selection = Selection(10m, SecurityPriceUnit.CurrencyPerUnit, selected);
        var line = new SecurityClosePriceLineDto(SecurityId, selection,
        [
            new("lse", 10m, AsOf, SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = selected },
            new("dealer", 10m, AsOf, SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = other }
        ], null, 10m, SecurityPriceUnit.CurrencyPerUnit);

        SecurityClosePriceEvidence.Assess([line], 5m).Select(blocker => blocker.Code)
            .Should().Equal(expectedBlocker is null ? [] : [expectedBlocker]);
    }

    private static SecurityMasterPricingService Pricing(ISecurityMasterPricingStore store)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(Security("Equity", new { shareClass = "Ordinary" }, "GBP"));
        return new SecurityMasterPricingService(store, query, NullLogger<SecurityMasterPricingService>.Instance);
    }

    private static RecordRawPriceRequest Raw(string? currency)
        => new(SecurityId, "lse", 250m, AsOf, "operator", SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = currency };

    private static SecurityPriceGoldenCopyDto Selection(decimal price, SecurityPriceUnit unit, string? quoteCurrency)
        => new(SecurityId, price, SecurityPriceKind.MarketGoldenCopy, "lse", AsOf, false, 0, [], unit,
            AsOf, AsOf.AddDays(-30), AsOf, Guid.NewGuid())
        { QuoteCurrency = quoteCurrency };

    private static SecurityDetailDto Security(string assetClass, object terms, string currency)
        => new(SecurityId, assetClass, SecurityStatusDto.Active, assetClass, currency,
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(terms), [], [], 1, AsOf.AddYears(-1), null);

    private static Task<SecurityValuationResult> ValueAsync(
        string assetClass, object terms, decimal? quantity, decimal price,
        SecurityPriceUnit unit = SecurityPriceUnit.CurrencyPerUnit, string? quoteCurrency = null, string securityCurrency = "USD")
    {
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        pricing.GetGoldenCopyPriceAsOfAsync(SecurityId, Arg.Any<string?>(), AsOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(Selection(price, unit, quoteCurrency));
        return new QuotedPriceValuationModel(pricing).ValueAsync(
            new SecurityValuationRequest(SecurityId, AsOf, Quantity: quantity), Security(assetClass, terms, securityCurrency), CancellationToken.None);
    }
}
