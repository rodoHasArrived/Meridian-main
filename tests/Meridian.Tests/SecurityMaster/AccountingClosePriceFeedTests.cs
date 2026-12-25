using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Platform.Scheduling;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ISecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class AccountingClosePriceFeedTests
{
    private const string IexSource = "alpaca-iex-close";
    private static readonly Guid SecurityId = Guid.NewGuid();

    // Thursday 2026-12-24 is a half day (13:00 ET close); Friday is a holiday.
    private static readonly DateOnly HalfDay = new(2026, 12, 24);
    private static readonly DateTimeOffset HalfDayClose = new(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly ISecurityMasterPricingStore _store = Substitute.For<ISecurityMasterPricingStore>();
    private readonly ISecurityMasterPricingService _pricing = Substitute.For<ISecurityMasterPricingService>();
    private readonly ISecurityMasterQueryService _securities = Substitute.For<ISecurityMasterQueryService>();
    private readonly IMarkPriceSource _closes = Substitute.For<IMarkPriceSource>();
    private readonly List<RecordRawPriceRequest> _recorded = [];

    public AccountingClosePriceFeedTests()
    {
        UseSources(IexSource);
        UseRetained();
        UseSecurity(Security());
        UseOwners(SecurityId);
        _closes.GetMarkPriceAsync(Arg.Any<string>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => Quote(call.Arg<DateOnly>()));
        _pricing.RecordRawPriceAsync(Arg.Do<RecordRawPriceRequest>(_recorded.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Records_LastFiveCompletedSessions_AtTheirActualCloseTimes()
    {
        var results = await RunAsync();

        results.Should().HaveCount(5).And.OnlyContain(item => item.Outcome == AccountingClosePriceFeedOutcome.Recorded);
        results.Select(item => item.Session).Should().Equal(
            new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 23), HalfDay);
        _recorded[^1].Should().Be(new RecordRawPriceRequest(
            SecurityId, IexSource, 101.25m, HalfDayClose, AccountingClosePriceFeed.Actor, SecurityPriceUnit.CurrencyPerUnit)
        { QuoteCurrency = "USD" });
        _recorded[0].PriceAsOf.Should().Be(new DateTimeOffset(2026, 12, 18, 21, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task SummerSession_UsesDaylightSavingClose()
    {
        await RunAsync(new DateTimeOffset(2026, 7, 9, 6, 0, 0, TimeSpan.Zero));

        _recorded[^1].PriceAsOf.Should().Be(new DateTimeOffset(2026, 7, 8, 20, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(-1, 23)]
    [InlineData(0, 24)]
    public async Task Session_IsReadOnlyAfterTheSettleDelay(int minutesFromReady, int lastSessionDay)
    {
        await RunAsync(HalfDayClose + AccountingClosePriceFeed.SettleDelay + TimeSpan.FromMinutes(minutesFromReady));

        _recorded[^1].PriceAsOf.Day.Should().Be(lastSessionDay);
    }

    [Fact]
    public async Task NoHierarchyNamesACloseSource_FetchesNothing()
    {
        UseSources();

        (await RunAsync()).Should().BeEmpty();
        await _closes.DidNotReceiveWithAnyArgs().GetMarkPriceAsync(default!, default, default);
    }

    [Fact]
    public async Task RetainedClose_IsNotFetchedOrRecordedAgain()
    {
        UseRetained(new SecurityRawPriceDto(IexSource, 99m, HalfDayClose, SecurityPriceUnit.CurrencyPerUnit));

        (await LatestOutcomeAsync()).Should().Be(AccountingClosePriceFeedOutcome.AlreadyRecorded);
        await _closes.DidNotReceive().GetMarkPriceAsync(Arg.Any<string>(), HalfDay, Arg.Any<CancellationToken>());
        _recorded.Should().NotContain(request => request.PriceAsOf == HalfDayClose);
    }

    [Theory]
    [InlineData("CryptoCurrency", "USD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Cfd", "USD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("PrivateCompanyEquity", "USD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Bond", "USD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Option", "USD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Equity", "CAD", null, "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Equity", "USD", "XLON", "Active", AccountingClosePriceFeedOutcome.UnsupportedSecurity)]
    [InlineData("Equity", "USD", "XNYS", "Inactive", AccountingClosePriceFeedOutcome.SecurityUnavailable)]
    [InlineData("Equity", "USD", "XNYS", "Active", AccountingClosePriceFeedOutcome.Recorded)]
    [InlineData("InvestmentFund", "USD", null, "Active", AccountingClosePriceFeedOutcome.Recorded)]
    public async Task OnlyActiveUsListedUsdEquitiesAndFunds_AreRecorded(
        string assetClass, string currency, string? mic, string status, AccountingClosePriceFeedOutcome expected)
    {
        UseSecurity(Security(assetClass, currency, mic) with { Status = Enum.Parse<SecurityStatusDto>(status) });

        (await LatestOutcomeAsync()).Should().Be(expected);
        _recorded.Any().Should().Be(expected == AccountingClosePriceFeedOutcome.Recorded);
    }

    [Fact]
    public async Task RenamedSecurity_IsPricedByTheTickerInForceOnEachSession()
    {
        var renamedAt = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        UseSecurity(Security() with
        {
            Identifiers =
            [
                new(SecurityIdentifierKind.Ticker, "OLD", true, DateTimeOffset.UnixEpoch, renamedAt),
                new(SecurityIdentifierKind.Ticker, "NEW", true, renamedAt)
            ]
        });

        await RunAsync();

        await _closes.Received(1).GetMarkPriceAsync("OLD", new DateOnly(2026, 12, 22), Arg.Any<CancellationToken>());
        await _closes.Received(1).GetMarkPriceAsync("NEW", new DateOnly(2026, 12, 23), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TickerChangeEnteredLate_IsAppliedToTheSessionsItCovers()
    {
        // The rename took effect on the 23rd but was entered after that close. What was recorded at the
        // close still says OLD, which another company may now use.
        var renamedAt = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        SecurityIdentifierDto old = new(SecurityIdentifierKind.Ticker, "OLD", true, DateTimeOffset.UnixEpoch);
        _securities.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Security() with { Identifiers = [old] });
        UseSecurity(Security() with
        {
            Identifiers = [old with { ValidTo = renamedAt }, new(SecurityIdentifierKind.Ticker, "NEW", true, renamedAt)]
        });

        await RunAsync();

        await _closes.DidNotReceive().GetMarkPriceAsync("OLD", new DateOnly(2026, 12, 23), Arg.Any<CancellationToken>());
        await _closes.Received(1).GetMarkPriceAsync("NEW", new DateOnly(2026, 12, 23), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task TickerWithoutExactlyOneOwner_IsNotFetched(int owners)
    {
        UseOwners([.. new[] { SecurityId, Guid.NewGuid() }.Take(owners)]);

        (await LatestOutcomeAsync()).Should().Be(AccountingClosePriceFeedOutcome.AmbiguousTicker);
        await _closes.DidNotReceiveWithAnyArgs().GetMarkPriceAsync(default!, default, default);
        await _securities.Received().FindTickerOwnersAsync("TEST", HalfDayClose, HalfDayClose, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SecondNamedSourceTheProviderNeverServes_IsNotFetchedEveryHour()
    {
        UseSources(IexSource, "alpaca-sip-close");
        var feed = Feed();
        await feed.RunAsync(Now);
        UseRetained([.. _recorded.Select(price => new SecurityRawPriceDto(price.SourceId, price.Price, price.PriceAsOf, price.Unit))]);
        _closes.ClearReceivedCalls();

        var results = await feed.RunAsync(Now.AddHours(1));

        results.Should().HaveCount(5).And.OnlyContain(item => item.Outcome == AccountingClosePriceFeedOutcome.AlreadyRecorded);
        await _closes.DidNotReceiveWithAnyArgs().GetMarkPriceAsync(default!, default, default);
    }

    [Fact]
    public async Task UnlistedSource_IsRetriedDailyOrWhenTheHierarchyAddsIt()
    {
        UseSources("alpaca-sip-close");
        var feed = Feed();
        await feed.RunAsync(Now);
        _closes.ClearReceivedCalls();

        (await feed.RunAsync(Now.AddHours(1))).Should().OnlyContain(item => item.Outcome == AccountingClosePriceFeedOutcome.SourceNotInHierarchy);
        await _closes.DidNotReceiveWithAnyArgs().GetMarkPriceAsync(default!, default, default);

        await feed.RunAsync(Now.AddDays(1));
        await _closes.Received(1).GetMarkPriceAsync("TEST", HalfDay, Arg.Any<CancellationToken>());

        UseSources(IexSource);
        (await feed.RunAsync(Now.AddDays(1).AddHours(1))).Should().OnlyContain(item => item.Outcome == AccountingClosePriceFeedOutcome.Recorded);
    }

    [Fact]
    public async Task UnusableCloses_AreReportedAndNotRecorded()
    {
        var valid = Quote(HalfDay);
        var cases = new (MarkPriceQuote? Quote, AccountingClosePriceFeedOutcome Expected)[]
        {
            (null, AccountingClosePriceFeedOutcome.NoClose),
            (valid with { PriceAsOf = HalfDay.AddDays(-1) }, AccountingClosePriceFeedOutcome.NoClose),
            (valid with { Feed = null }, AccountingClosePriceFeedOutcome.NoClose),
            (valid with { Provenance = DataProvenance.Simulated }, AccountingClosePriceFeedOutcome.SimulatedPrice),
            (valid with { Confidence = DailyPortfolioPriceConfidence.Low }, AccountingClosePriceFeedOutcome.DisputedPrice),
            (valid with { Feed = "sip" }, AccountingClosePriceFeedOutcome.SourceNotInHierarchy)
        };

        foreach (var (quote, expected) in cases)
        {
            _recorded.Clear();
            _closes.GetMarkPriceAsync(Arg.Any<string>(), HalfDay, Arg.Any<CancellationToken>()).Returns(quote);
            (await LatestOutcomeAsync()).Should().Be(expected);
            _recorded.Should().NotContain(request => request.PriceAsOf == HalfDayClose);
        }
    }

    [Fact]
    public async Task OneFailure_DoesNotStopOtherSessions()
    {
        _closes.GetMarkPriceAsync(Arg.Any<string>(), new DateOnly(2026, 12, 22), Arg.Any<CancellationToken>())
            .Returns<MarkPriceQuote?>(_ => throw new HttpRequestException("down"));

        var results = await RunAsync();

        results.Count(item => item.Outcome == AccountingClosePriceFeedOutcome.Failed).Should().Be(1);
        results.Count(item => item.Outcome == AccountingClosePriceFeedOutcome.Recorded).Should().Be(4);
    }

    [Fact]
    public async Task Cancellation_StopsTheRun()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => Feed().RunAsync(Now, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        _recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task HostWithoutPricingStorage_IsInactive()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var host = new AccountingClosePriceFeedHostedService(
            services, TimeProvider.System, NullLogger<AccountingClosePriceFeedHostedService>.Instance);

        (await host.RunOnceAsync()).Should().BeNull();
    }

    private AccountingClosePriceFeed Feed() => new(
        _store, _pricing, _securities, _closes, new TradingCalendar(), NullLogger<AccountingClosePriceFeed>.Instance);

    private Task<IReadOnlyList<AccountingClosePriceFeedItem>> RunAsync(DateTimeOffset? now = null) => Feed().RunAsync(now ?? Now);

    private async Task<AccountingClosePriceFeedOutcome> LatestOutcomeAsync() => (await RunAsync())[^1].Outcome;

    private void UseSources(params string[] sources)
        => _store.ListHierarchySourcesAsync(AccountingClosePriceFeed.SourceIdSuffix, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(sources.Select(source => new SecurityPricingSourceUse(SecurityId, source)).ToArray());

    private void UseRetained(params SecurityRawPriceDto[] prices)
        => _store.GetRawPricesAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(call => prices.Where(price => price.PriceAsOf <= call.ArgAt<DateTimeOffset>(1)).ToArray());

    private void UseSecurity(SecurityDetailDto security)
        => _securities.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);

    private void UseOwners(params Guid[] owners)
        => _securities.FindTickerOwnersAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(owners.Select(owner => new SecurityIdentityClaim(owner, true)).ToArray());

    private static MarkPriceQuote Quote(DateOnly session)
        => new(101.25m, "Alpaca", "meridian://accounting-close/v1?provider=alpaca", FairValueLevel.Level1, session) { Feed = "iex" };

    private static SecurityDetailDto Security(string assetClass = "Equity", string currency = "USD", string? mic = null)
        => new(SecurityId, assetClass, SecurityStatusDto.Active, "Test", currency,
            JsonSerializer.SerializeToElement(new { primaryListingMic = mic }), JsonSerializer.SerializeToElement(new { }),
            [new(SecurityIdentifierKind.Ticker, "TEST", true, DateTimeOffset.UnixEpoch)], [], 1, DateTimeOffset.UnixEpoch, null);
}
