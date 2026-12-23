using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.FundStructure.Tests;

/// <summary>The fund forecast reads each corporate action once, on its terms in force and in its own currency.</summary>
public sealed partial class InMemoryFundStructureServiceTests
{
    [Fact]
    public async Task GetCashFlowViewAsync_AmendedDividend_ForecastsOnlyTheLatestTerms()
    {
        var security = Guid.NewGuid();
        var first = ForecastDividend(security, 0.50m);
        var second = ForecastDividend(security, 0.45m) with { SupersedesCorpActId = first.CorpActId };
        var third = ForecastDividend(security, 0.40m) with { SupersedesCorpActId = second.CorpActId };

        var view = await ForecastAsync(security, "USD", static fixture => fixture.SleeveAccountId, first, second, third);

        var entry = Assert.Single(view.ProjectedEntries);
        Assert.Equal(80m, entry.Amount);
    }

    [Fact]
    public async Task GetCashFlowViewAsync_CancelledDividend_IsNotForecast()
    {
        var security = Guid.NewGuid();
        var announced = ForecastDividend(security, 0.50m);
        var cancelled = announced with
        {
            CorpActId = Guid.NewGuid(),
            SupersedesCorpActId = announced.CorpActId,
            LifecycleState = CorporateActionLifecycleStates.Cancelled
        };

        var view = await ForecastAsync(security, "USD", static fixture => fixture.SleeveAccountId, announced, cancelled);

        Assert.Empty(view.ProjectedEntries);
    }

    [Theory]
    [InlineData("USD", 0)]
    [InlineData("EUR", 1)]
    public async Task GetCashFlowViewAsync_ForeignCurrencyDividend_AppearsOnlyInItsOwnCurrency(string viewCurrency, int expected)
    {
        var security = Guid.NewGuid();

        var view = await ForecastAsync(security, viewCurrency, static fixture => fixture.SleeveAccountId,
            ForecastDividend(security, 0.40m) with { Currency = "EUR" });

        Assert.Equal(expected, view.ProjectedEntries.Count);
        Assert.All(view.ProjectedEntries, entry => Assert.Equal((80m, "EUR"), (entry.Amount, entry.Currency)));
    }

    [Fact]
    public async Task GetCashFlowViewAsync_FundLevelAssignment_IsCountedOnceAcrossItsAccounts()
    {
        var security = Guid.NewGuid();

        var view = await ForecastAsync(security, "USD", static fixture => fixture.FundId, ForecastDividend(security, 0.40m));

        Assert.Equal(3, view.AccountCount);
        var entry = Assert.Single(view.ProjectedEntries);
        Assert.Equal(80m, entry.Amount);
        Assert.DoesNotContain(view.Accounts, static account => account.UsedTrendFallback);
    }

    private static async Task<GovernanceCashFlowViewDto> ForecastAsync(
        Guid security, string currency, Func<HybridFixture, Guid> node, params CorporateActionDto[] actions)
    {
        var fixture = await CreateHybridFixtureAsync(securityMasterQueryService: new FakeSecurityMasterQueryService(
            [CreateEconomicDefinition(security, "Synthetic Equity", "Equity", "CommonEquity", "USD", new { })],
            new Dictionary<Guid, IReadOnlyList<CorporateActionDto>> { [security] = actions }));
        await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            Guid.NewGuid(), node(fixture), "SecurityMasterInstrument",
            JsonSerializer.Serialize(new { securityId = security, units = 200m }),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "test"));
        // A rising balance would trigger the trend estimate on any account without its own forecast.
        foreach (var (day, cash) in new[] { (5, 1_000m), (7, 1_200m) })
        {
            await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                fixture.VehicleAccountId, new DateOnly(2026, 4, day), "USD", cash, "custody", "test"));
        }

        var fundWide = node(fixture) == fixture.FundId;
        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            fundWide ? GovernanceCashFlowScopeKindDto.Fund : GovernanceCashFlowScopeKindDto.Account,
            FundId: fundWide ? fixture.FundId : null,
            AccountId: fundWide ? null : fixture.SleeveAccountId,
            AsOf: new DateTimeOffset(2026, 4, 7, 12, 0, 0, TimeSpan.Zero),
            Currency: currency,
            HistoricalDays: 7,
            ForecastDays: 14,
            BucketDays: 7));
        return Assert.IsType<GovernanceCashFlowViewDto>(view);
    }

    private static CorporateActionDto ForecastDividend(Guid security, decimal amount)
        => new(Guid.NewGuid(), security, "Dividend", new DateOnly(2026, 4, 14), new DateOnly(2026, 4, 15), amount, "USD",
            null, null, null, null, null, null, null);
}
