using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// Opening value is 120,000 USD on 2026-07-29 and closing value is 125,000 USD on 2026-07-31 unless a
/// test says otherwise. Every bridge must add up to the closing value exactly.
/// </summary>
public sealed partial class BrokeragePortfolioSyncServiceTests
{
    private static readonly DateTimeOffset BridgeDay = CashClose.AddDays(-1);

    [Fact]
    public Task ValueBridge_SeparatesCapitalIncomeCostsAndUnclassifiedCash_AndSumsExactly()
        => WithCashHistoryAsync([
            new("in", "DEPOSIT", 4_000m, "USD", BridgeDay),
            new("out", "WITHDRAWAL", -1_000m, "USD", BridgeDay),
            new("div", "DIV", 12.123456789012345678m, "USD", BridgeDay, "ACME"),
            new("credit", "INTEREST", 3m, "USD", BridgeDay),
            new("margin", "INTEREST", -7.5m, "USD", BridgeDay),
            new("fee", "FEE", -0.25m, "USD", CashClose),
            new("odd", "UNKNOWN", -20m, "USD", CashClose),
            new("opening-day", "DEPOSIT", 50_000m, "USD", CashClose.AddDays(-2))
        ], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);

            bridge.IsAvailable.Should().BeTrue(string.Join(" ", bridge.Reasons));
            bridge.Currency.Should().Be("USD");
            bridge.OpeningDate.Should().Be(new DateOnly(2026, 7, 29));
            bridge.ClosingDate.Should().Be(new DateOnly(2026, 7, 31));
            Amount(bridge, BrokerageValueBridgeLineKind.DepositsLessWithdrawals).Should().Be(3_000m,
                "cash dated on the opening date is already in the opening value");
            Amount(bridge, BrokerageValueBridgeLineKind.DividendsAndInterest).Should().Be(15.123456789012345678m);
            Amount(bridge, BrokerageValueBridgeLineKind.FeesAndInterestCharged).Should().Be(-7.75m);
            Amount(bridge, BrokerageValueBridgeLineKind.OtherCash).Should().Be(-20m);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(2_012.626543210987654322m);
            AssertSumsToClosing(bridge);

            bridge.Lines[^1].Label.Should().Be("Price movement and unrecorded activity");
            bridge.Lines[2].Entries.Select(row => row.TransactionId).Should().BeEquivalentTo("margin", "fee");
            bridge.Lines.SelectMany(line => line.Entries).Should().NotContain(row => row.TransactionId == "opening-day");
            bridge.Notes.Should().Contain(note => note.Contains("1 cash row(s) dated on the opening date"));
            bridge.Notes.Should().Contain(note => note.Contains("did not say what the other cash was for"));

            var json = JsonSerializer.SerializeToElement(bridge, JsonSerializerOptions.Web);
            json.GetProperty("lines")[1].GetProperty("amount").GetString().Should().Be("15.123456789012345678");
            json.GetProperty("lines")[1].GetProperty("kind").GetString().Should().Be("DividendsAndInterest");
        }, openingSecurities: 0m);

    [Theory]
    [InlineData("TRADE", null)]
    [InlineData("FILL", null)]
    [InlineData("BUY", "Vanguard Dividend Appreciation ETF")]
    [InlineData("BUY", "Bought 10 ACME, commission included")]
    public Task ValueBridge_BuyingStock_IsNotALossOrAFee(string type, string? description)
        // 30,000 of cash becomes 30,000 of stock and nothing else happens, so the value is unchanged.
        => WithCashHistoryAsync([new("buy", type, -30_000m, "USD", BridgeDay, "ACME", description)],
            async (service, id, _, ct) =>
            {
                var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
                bridge.IsAvailable.Should().BeTrue(string.Join(" ", bridge.Reasons));
                bridge.Lines.Should().OnlyContain(line => line.Amount == 0m);
                bridge.Lines.Take(4).Should().OnlyContain(line => line.Entries.Count == 0);
                bridge.Lines[^1].Entries.Should().ContainSingle(row => row.TransactionId == "buy" && row.Amount == -30_000m);
                AssertSumsToClosing(bridge);
            }, closingEquity: 120_000m, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_SaleAtAGain_LeavesOnlyTheGainInTheRemainder()
        => WithCashHistoryAsync([new("sell", "SELL", 45_000m, "USD", BridgeDay, "ACME")], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(5_000m, "the 45,000 of proceeds replaced the holding");
            bridge.Lines.Take(4).Should().OnlyContain(line => line.Amount == 0m);
        }, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_TypedTradeSettlement_IsAnExchangeAndDoesNotBlockTheReturn()
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            activity.Rows = [new("settle", "FILL", -30_000m, "USD", BridgeDay, "ACME")];
            activity.Events =
            [
                new("settle", "FILL", BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeFill, BridgeDay, "USD", -30_000m, "ACME")
            ];
            await service.RunSyncAsync(id, ct: ct);

            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            Amount(bridge, BrokerageValueBridgeLineKind.OtherCash).Should().Be(0m);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(5_000m);
            (await service.GetPerformanceAsync(id, null, null, ct)).ReturnFigures!
                .Single(figure => figure.Convention == "TimeWeighted").Status.Should().Be("Reported");
        }, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_BackDatedDeposit_MovesTheDepositLineOutOfTheRemainder()
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            var before = await service.GetValueBridgeAsync(id, null, null, ct);
            Amount(before, BrokerageValueBridgeLineKind.DepositsLessWithdrawals).Should().Be(0m);
            Amount(before, BrokerageValueBridgeLineKind.Remainder).Should().Be(5_000m);

            // The broker now reports a deposit dated inside the window it had already
            // read; the closing balance was recorded with the money in place.
            activity.Window = null;
            activity.Rows = [new("late", "DEPOSIT", 5_000m, "USD", BridgeDay)];
            await service.RunSyncAsync(id, ct: ct);

            var after = await service.GetValueBridgeAsync(id, null, null, ct);
            after.IsAvailable.Should().BeTrue(string.Join(" ", after.Reasons));
            Amount(after, BrokerageValueBridgeLineKind.DepositsLessWithdrawals).Should().Be(5_000m);
            Amount(after, BrokerageValueBridgeLineKind.Remainder).Should().Be(0m, "money added is not performance");
            (after.OpeningValue, after.ClosingValue).Should().Be((before.OpeningValue, before.ClosingValue));
            AssertSumsToClosing(after);
        }, openingSecurities: 0m);

    [Fact]
    public Task ReturnFigures_DividendReceived_DoesNotReduceTheReturn()
        => WithCashHistoryAsync([new("div", "DIV", 1_200m, "USD", BridgeDay, "ACME")], async (service, id, _, ct) =>
        {
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            // 120,000 to 126,000 with 1,200 of it a dividend is a 5% return, not 4%.
            performance.ReturnFigures!.Single(figure => figure.Convention == "TimeWeighted").Value.Should().Be(0.05m);
            performance.CashAdjustedReturn.Should().Be(4_800m, "the older all-cash figure still deducts it");
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            Amount(bridge, BrokerageValueBridgeLineKind.DividendsAndInterest).Should().Be(1_200m);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(4_800m);
        }, closingEquity: 126_000m, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_MissingEndpoint_NamesTheNearestRecordedDates()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var between = await service.GetValueBridgeAsync(id, new DateOnly(2026, 7, 30), new DateOnly(2026, 7, 31), ct);
            AssertBridgeWithheld(between);
            between.NearestOpeningDates.Should().Equal(new DateOnly(2026, 7, 29), new DateOnly(2026, 7, 31));
            between.NearestClosingDates.Should().BeEmpty();
            between.Reasons.Should().Contain(
                "No balance is recorded for 2026-07-30. The nearest recorded dates are 2026-07-29 and 2026-07-31.");

            var late = await service.GetValueBridgeAsync(id, new DateOnly(2026, 7, 29), new DateOnly(2026, 8, 5), ct);
            AssertBridgeWithheld(late);
            late.NearestClosingDates.Should().Equal(new DateOnly(2026, 7, 31));
        }, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_CashOnlyBalance_DoesNotTreatUnknownHoldingsAsZero()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Reasons.Should().Contain(reason => reason.Contains("2026-07-29") && reason.Contains("cash only"));
        });

    [Fact]
    public Task ValueBridge_CoverageGap_IsWithheld()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Coverage!.Status.Should().Be("Gaps");
            bridge.Reasons.Should().Contain(reason => reason.Contains("gaps"));
        }, activity => activity.Window = new(CashEnd.AddDays(-1), CashEnd), openingSecurities: 0m);

    [Theory]
    [InlineData("CAD")]
    [InlineData("???")]
    public Task ValueBridge_CashInAnotherOrUnknownCurrency_IsWithheld(string currency)
        => WithCashHistoryAsync([new("other", "DEPOSIT", 100m, currency, BridgeDay)], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Reasons.Should().Contain(reason => reason.Contains("one recognized currency"));
        }, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_TwoValuationsOnOneDay_IsWithheld()
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            await activity.Services.GetRequiredService<IFundAccountService>().RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(id, new DateOnly(2026, 7, 31), "USD", 130_000m, "manual-close",
                    SecuritiesMarketValue: 0m), ct);
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Reasons.Should().Contain(reason => reason.Contains("Multiple valuations"));
        }, openingSecurities: 0m);

    private static decimal Amount(BrokerageValueBridgeDto bridge, BrokerageValueBridgeLineKind kind)
        => bridge.Lines.Single(line => line.Kind == kind).Amount;

    private static void AssertSumsToClosing(BrokerageValueBridgeDto bridge)
        => (bridge.OpeningValue + bridge.Lines.Sum(line => line.Amount)).Should().Be(bridge.ClosingValue);

    private static void AssertBridgeWithheld(BrokerageValueBridgeDto bridge)
    {
        bridge.IsAvailable.Should().BeFalse();
        bridge.Lines.Should().BeEmpty();
        bridge.OpeningValue.Should().BeNull();
        bridge.ClosingValue.Should().BeNull();
        bridge.Currency.Should().BeNull();
        bridge.Reasons.Should().NotBeEmpty();
    }
}
