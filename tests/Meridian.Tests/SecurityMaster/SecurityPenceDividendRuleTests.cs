using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>A 12.5 pence dividend retained as 12.50 GBP before pence were kept as GBX.</summary>
public sealed class SecurityPenceDividendRuleTests
{
    private static readonly Guid SecurityId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid Pence = Guid.Parse("c0000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Pounds = Guid.Parse("c0000000-0000-0000-0000-0000000000a2");

    [Theory]
    [InlineData("GBP", 2.50)]
    [InlineData("GBX", 250.0)]
    public async Task ADividendLargerThanItsSharePriceAllows_IsListed(string quote, double price)
    {
        var violation = (await RunAsync([Dividend(Pence, 12.5m), Dividend(Pounds, 0.125m)], Price(quote, (decimal)price)))
            .Should().ContainSingle().Subject;

        violation.SecurityId.Should().Be(SecurityId);
        violation.Severity.Should().Be(DataQualityRuleSeverity.Warning);
        violation.Message.Should().Contain($"{Pence:D} ex 2026-06-04 12.5 GBP").And.Contain("2.5 GBP on 2026-07-01")
            .And.NotContain($"{Pounds:D}");
    }

    [Theory]
    [InlineData("XLON", "GBX")]
    [InlineData("XNYS", "GBP")]
    public async Task PenceKeptAsPence_AndOtherMarkets_AreNotListed(string mic, string currency)
        => (await RunAsync([Dividend(Pence, 12.5m, currency)], Price("GBP", 2.50m), mic)).Should().BeEmpty();

    [Fact]
    public async Task ACancelledDividend_IsNotListed()
    {
        var cancelled = Dividend(Pounds, 12.5m) with { LifecycleState = "Cancelled", SupersedesCorpActId = Pence };

        (await RunAsync([Dividend(Pence, 12.5m), cancelled], Price("GBP", 2.50m))).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)] // no retained price at all
    [InlineData("")]   // a price that does not say whether it is pounds or pence
    public async Task WithoutAUsablePrice_OnlyAProvidersDividendIsListed(string? quote)
    {
        var prices = quote is null ? [] : new[] { Price("GBP", 250m)[0] with { QuoteCurrency = null } };

        var violation = (await RunAsync([Dividend(Pence, 12.5m), Dividend(Pounds, 0.125m)], prices, supplied: Pence)).Should().ContainSingle().Subject;

        violation.Message.Should().Contain($"{Pence:D}").And.Contain("no retained price").And.NotContain($"{Pounds:D}");
    }

    private static CorporateActionDto Dividend(Guid id, decimal amount, string currency = "GBP") => new(
        CorpActId: id, SecurityId: SecurityId, EventType: CorporateActionEventTypes.Dividend, ExDate: new DateOnly(2026, 6, 4),
        PayDate: null, DividendPerShare: amount, Currency: currency, SplitRatio: null, NewSecurityId: null, DistributionRatio: null,
        AcquirerSecurityId: null, ExchangeRatio: null, SubscriptionPricePerShare: null, RightsPerShare: null);

    private static SecurityRawPriceDto[] Price(string currency, decimal price)
        => [new("vendor", price, new DateTimeOffset(2026, 7, 1, 16, 0, 0, TimeSpan.Zero), SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = currency }];

    private static async Task<DataQualityRuleViolationDto[]> RunAsync(CorporateActionDto[] actions, SecurityRawPriceDto[] prices,
        string mic = "XLON", Guid? supplied = null)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new SecurityProjectionRecord(SecurityId, "Equity", SecurityStatusDto.Active, "Example plc", "GBP", "Ticker", "EXPL",
                JsonSerializer.SerializeToElement(new { displayName = "Example plc", currency = "GBP", primaryListingMic = mic }),
                JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), 1,
                DateTimeOffset.UtcNow.AddDays(-1), null, [], [])
        });
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.LoadCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(actions);
        var pricing = Substitute.For<ISecurityMasterPricingStore>();
        pricing.GetRawPricesAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(prices);
        var operations = Substitute.For<ICorporateActionOperationsStore>();
        operations.ListSourceProposalsAsync(SecurityId, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
            actions.Where(action => action.CorpActId == supplied).Select(action => new CorporateActionSourceProposalDto(
                Guid.NewGuid(), SecurityId, new("twelvedata", "event-1", "1", DateTimeOffset.UnixEpoch, null, null, CorporateActionProviderReleaseStatusDto.ReviewOnly), action, 1, new string('a', 64), "Accepted", 1, null,
                action.CorpActId, null, "test", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)).ToArray());

        var report = await new SecurityMasterDataQualityService(store, Substitute.For<ISecurityMasterQualityReportStore>(),
            NullLogger<SecurityMasterDataQualityService>.Instance, null, null, events, pricing, operations).RunQualityChecksAsync();

        return report.Violations.Where(static violation => violation.RuleId == "CA001").ToArray();
    }
}
