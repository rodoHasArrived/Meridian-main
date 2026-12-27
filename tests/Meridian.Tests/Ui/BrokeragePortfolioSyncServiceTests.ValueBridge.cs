using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
                "cash dated on the opening date is assumed to be in the opening value");
            Amount(bridge, BrokerageValueBridgeLineKind.DividendsAndInterest).Should().Be(15.123456789012345678m);
            Amount(bridge, BrokerageValueBridgeLineKind.FeesAndInterestCharged).Should().Be(-7.75m);
            Amount(bridge, BrokerageValueBridgeLineKind.OtherCash).Should().Be(-20m);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(2_012.626543210987654322m);
            AssertSumsToClosing(bridge);

            bridge.Lines[^1].Label.Should().Be("Price movement and unrecorded activity");
            bridge.Lines[2].Entries.Select(row => row.TransactionId).Should().BeEquivalentTo("margin", "fee");
            bridge.Lines.SelectMany(line => line.Entries).Should().NotContain(row => row.TransactionId == "opening-day");
            bridge.Notes.Should().Contain(note => note.Contains("1 cash row(s) dated on the opening date are not counted"));
            bridge.Notes.Should().Contain(note => note.Contains("1 cash row(s) are unclassified"));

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
            between.NearestOpeningDates.Should().Equal([new DateOnly(2026, 7, 29)], "a period cannot open on its closing date");
            between.NearestClosingDates.Should().BeEmpty();
            between.Reasons.Should().Contain(
                "No balance is recorded for 2026-07-30. The nearest recorded date is 2026-07-29.");

            var late = await service.GetValueBridgeAsync(id, new DateOnly(2026, 7, 29), new DateOnly(2026, 8, 5), ct);
            AssertBridgeWithheld(late);
            late.NearestClosingDates.Should().Equal(new DateOnly(2026, 7, 31));
        }, openingSecurities: 0m);

    [Theory]
    [InlineData("2026-07-30", null, "2026-07-29", null)]
    [InlineData("2026-07-30", "2026-08-05", "2026-07-29", "2026-07-31")]
    [InlineData("2026-08-02", null, "2026-07-29", null)]
    [InlineData("2026-08-02", "2026-08-05", "2026-07-29", null)]
    [InlineData("2026-07-20", "2026-07-29", null, null)]
    [InlineData("2026-07-31", "2026-08-05", null, null)]
    [InlineData(null, "2026-07-20", null, "2026-07-31")]
    public Task ValueBridge_SuggestedDates_AlwaysLeaveAPeriodThatRunsForward(
        string? from, string? to, string? opening, string? closing)
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            static DateOnly? Date(string? value) => value is null ? null : DateOnly.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            static DateOnly[] One(string? value) => Date(value) is { } date ? [date] : [];
            var bridge = await service.GetValueBridgeAsync(id, Date(from), Date(to), ct);
            AssertBridgeWithheld(bridge);
            bridge.NearestOpeningDates.Should().Equal(One(opening));
            bridge.NearestClosingDates.Should().Equal(One(closing));
        }, openingSecurities: 0m);

    [Theory]
    [InlineData("ACATS", BrokerageActivitySubtype.AcatsSecurity, -1)]
    [InlineData("JNLS", BrokerageActivitySubtype.SecurityJournal, -1)]
    [InlineData("XFER", BrokerageActivitySubtype.SecurityTransfer, 0)]
    // Dated on the opening day: the opening balance may or may not hold it.
    [InlineData("ACATS", BrokerageActivitySubtype.AcatsSecurity, -2)]
    public Task HoldingsTransferredInThePeriod_WithholdTheReturnAndTheBridge(string code, BrokerageActivitySubtype subtype, int day)
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            // The 5,000 rise is shares moved in from another broker, not a gain.
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            performance.ReturnFigures.Should().HaveCount(2).And.OnlyContain(figure => figure.Status == "ReviewRequired"
                && figure.Value == null && figure.AnnualizedValue == null
                && figure.Reasons.Any(reason => reason.Contains($"{code} 25 ACME")));
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Reasons.Should().Contain(reason => reason.StartsWith("Holdings were transferred in or out"));
        }, activity => activity.Events =
        [
            new("move", code, BrokerageActivityCategory.Transfer, subtype, CashEnd.AddDays(day - 1), "USD", 0m, "ACME", Quantity: 25m)
        ], openingSecurities: 0m);

    [Fact]
    public Task HoldingsTransferredBeforeThePeriod_DoNotWithholdOrWarn()
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            performance.ReturnFigures!.Single(figure => figure.Convention == "TimeWeighted").Status.Should().Be("Reported");
            performance.Warnings.Should().NotContain(warning => warning.Contains("transfer"));
            (await service.GetValueBridgeAsync(id, null, null, ct)).IsAvailable.Should().BeTrue();

            // Removing the retained transfer must not turn withheld evidence into clean evidence.
            var path = Path.Combine(activity.Root, "activity-history", $"{id:N}.json");
            var history = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
            history["holdingTransfers"]!.AsArray().Clear();
            await File.WriteAllTextAsync(path, history.ToJsonString(), ct);
            AssertPerformanceUnavailable(await service.GetPerformanceAsync(id, null, null, ct));
        }, activity => activity.Events =
        [
            new("move", "ACATS", BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.AcatsSecurity, CashEnd.AddDays(-4), "USD", 0m, "ACME", Quantity: 25m)
        ], openingSecurities: 0m);

    [Theory]
    [InlineData(false, "does not show whether holdings were transferred")]
    [InlineData(true, "1 activity record(s) have a type Meridian does not recognize")]
    public Task HoldingsTransferThatCannotBeRuledOut_IsWarnedAboutAndDoesNotWithhold(bool typed, string expected)
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            performance.ReturnFigures!.Single(figure => figure.Convention == "TimeWeighted").Status.Should().Be("Reported");
            performance.Warnings.Should().Contain(warning => warning.Contains(expected));
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            bridge.IsAvailable.Should().BeTrue(string.Join(" ", bridge.Reasons));
            bridge.Notes.Should().Contain(note => note.Contains(expected));
        }, activity => activity.Events = typed
            ? [new("odd", "NEWCODE", BrokerageActivityCategory.Other, BrokerageActivitySubtype.Other, BridgeDay, "USD", 0m, "ACME", Quantity: 25m)]
            : null, openingSecurities: 0m);

    [Fact]
    public Task CashDatedOnTheOpeningDayWithNoTime_IsNotClaimedToBeInTheOpeningBalance()
        => WithCashHistoryAsync([new("date-only", "DEPOSIT", 5_000m, "USD", CashEnd.AddDays(-3))], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            Amount(bridge, BrokerageValueBridgeLineKind.DepositsLessWithdrawals).Should().Be(0m);
            bridge.Notes.Should().ContainSingle(note => note.Contains("opening date")).Which.Should().Be(
                "1 cash row(s) dated on the opening date are not counted. The opening balance was taken and may not include them. If it does not, the last line holds their amount.");
            // The return makes the same assumption, so it says so too.
            (await service.GetPerformanceAsync(id, null, null, ct)).ReturnFigures.Should().OnlyContain(
                figure => figure.Reasons.Any(reason => reason.Contains("1 deposit, withdrawal or cash transfer row(s) share a date with a balance")));
        }, openingSecurities: 0m);

    [Theory]
    [InlineData("DIVCGL", BrokerageActivitySubtype.CapitalGainDistribution, 40, BrokerageValueBridgeLineKind.CapitalGainDistributions, "Capital Gain Distribution")]
    [InlineData("DIVROC", BrokerageActivitySubtype.ReturnOfCapital, 40, BrokerageValueBridgeLineKind.ReturnOfCapital, "Return of Capital")]
    [InlineData("DIVNRA", BrokerageActivitySubtype.DividendWithholding, -40, BrokerageValueBridgeLineKind.WithholdingTax, "Withholding Tax")]
    [InlineData("TAX", BrokerageActivitySubtype.TaxWithholding, -40, BrokerageValueBridgeLineKind.WithholdingTax, "Withholding Tax")]
    [InlineData("MA", BrokerageActivitySubtype.Merger, 40, BrokerageValueBridgeLineKind.Remainder, "Merger Cash")]
    public Task CashTheBrokerIdentified_IsNamedAndIsNeitherIncomeNorUnclassified(
        string code, BrokerageActivitySubtype subtype, int amount, BrokerageValueBridgeLineKind kind, string category)
        => WithCashHistoryAsync([new("named", code, amount, "USD", BridgeDay, "ACME")], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            bridge.IsAvailable.Should().BeTrue(string.Join(" ", bridge.Reasons));
            var line = bridge.Lines.Single(item => item.Kind == kind);
            line.Entries.Should().ContainSingle().Which.Category.Should().Be(category);
            if (kind == BrokerageValueBridgeLineKind.Remainder)
                line.Amount.Should().Be(5_000m, "cash paid for a holding in a merger replaces the holding");
            else
                line.Amount.Should().Be(amount);
            Amount(bridge, BrokerageValueBridgeLineKind.DividendsAndInterest).Should().Be(0m);
            Amount(bridge, BrokerageValueBridgeLineKind.OtherCash).Should().Be(0m);
            bridge.Notes.Should().NotContain(note => note.Contains("unclassified"));
            AssertSumsToClosing(bridge);
            // It is part of the return, not money paid in or out: 120,000 to 125,000.
            (await service.GetPerformanceAsync(id, null, null, ct)).ReturnFigures!
                .Single(figure => figure.Convention == "TimeWeighted").Value.Should().Be(0.0416666667m);
        }, activity => activity.Events =
        [
            new("named", code, BrokerageActivityCategory.Other, subtype, BridgeDay, "USD", amount, "ACME")
        ], openingSecurities: 0m);

    [Theory]
    [InlineData("DIVNRA", null, "Withholding Tax")]
    [InlineData("DIVROC", null, "Return of Capital")]
    [InlineData("DIVCGS", null, "Capital Gain Distribution")]
    [InlineData("Dividend withholding tax", null, "Withholding Tax")]
    [InlineData("CREDIT", "Interest net of withholding", "Interest")]
    public Task CashWithNoTypedEvent_IsNotCalledADividendFromItsText(string code, string? description, string category)
        => WithCashHistoryAsync([new("untyped", code, -40m, "USD", BridgeDay, "ACME", description)], async (service, id, _, ct) =>
            (await service.GetCashFlowAsync(id, null, null, ct)).Entries.Should().ContainSingle().Which.Category.Should().Be(category));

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

    [Fact]
    public Task ValueBridge_CashDatedOnTheClosingDay_IsCountedAndSaysTheBalanceMayMissIt()
        => WithCashHistoryAsync([new("closing-day", "DEPOSIT", 5_000m, "USD", CashClose)], async (service, id, activity, ct) =>
        {
            var unknownTime = await service.GetValueBridgeAsync(id, null, null, ct);
            unknownTime.Notes.Should().Contain(note => note.Contains("1 cash row(s) dated on the closing date") && note.Contains("may not include them"));

            // The balance was taken an hour after the deposit posted, so nothing is known to be missing.
            var known = await WithBalanceTakenAt(activity, CashClose.AddHours(1)).GetValueBridgeAsync(id, null, null, ct);
            known.IsAvailable.Should().BeTrue(string.Join(" ", known.Reasons));
            known.Notes.Should().Contain(note => note.Contains("taken at 21:00 UTC"));
            AssertSumsToClosing(known);
        }, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_DepositAfterThatDaysBalance_IsWithheldRatherThanShownAsALoss()
        => WithCashHistoryAsync([
            new("later", "DEPOSIT", 5_000m, "USD", CashClose),
            new("later-trade", "BUY", -100m, "USD", CashClose, "ACME")
        ], async (service, id, activity, ct) =>
        {
            var bridge = await WithBalanceTakenAt(activity, CashClose.AddHours(-11)).GetValueBridgeAsync(id, null, null, ct);
            AssertBridgeWithheld(bridge);
            bridge.Reasons.Should().Contain(
                "1 cash row(s) posted after the 2026-07-31 balance was taken at 09:00 UTC. That balance may not include them. Choose another date.");
        }, closingEquity: 120_000m, openingSecurities: 0m);

    [Fact]
    public Task ValueBridge_FillsWithNoCashRow_AreListedOnceAndTheirCommissionIsNoted()
        => WithCashHistoryAsync([
            new("cash-buy", "BUY", -500m, "USD", BridgeDay, "BETA"),
            new("same-id", "SELL", 77m, "USD", BridgeDay, "GAMMA")
        ], async (service, id, _, ct) =>
        {
            var bridge = await service.GetValueBridgeAsync(id, null, null, ct);
            bridge.IsAvailable.Should().BeTrue(string.Join(" ", bridge.Reasons));
            var trades = bridge.Lines[^1].Entries;
            trades.Select(row => row.TransactionId).Should().BeEquivalentTo("acme", "beta-second", "cash-buy", "same-id");
            var acme = trades.Single(row => row.TransactionId == "acme");
            acme.Amount.Should().BeNull("a fill states no cash amount and no currency");
            acme.Description.Should().Be("Buy 10 at 3000, commission 5");
            bridge.Lines.Take(4).Should().OnlyContain(line => line.Amount == 0m && line.Entries.Count == 0);
            Amount(bridge, BrokerageValueBridgeLineKind.Remainder).Should().Be(-5m);
            bridge.Notes.Should().Contain(note => note.StartsWith("1 trade(s) carried a commission"));
            AssertSumsToClosing(bridge);
        }, activity => activity.Fills =
        [
            new("acme", "o1", "ACME", OrderSide.Buy, 10m, 3_000m, BridgeDay, Commission: 5m),
            new("beta-first", "o2", "BETA", OrderSide.Buy, 5m, 100m, BridgeDay),
            new("beta-second", "o3", "BETA", OrderSide.Buy, 5m, 100m, BridgeDay),
            new("same-id", "o4", "GAMMA", OrderSide.Sell, 1m, 76m, BridgeDay),
            new("opening-day", "o5", "ACME", OrderSide.Buy, 1m, 3_000m, CashClose.AddDays(-2), Commission: 9m)
        ], closingEquity: 119_995m, openingSecurities: 0m);

    /// <summary>
    /// Why the "What changed in your books" section on Today gives no value change. Synthetic accounts sync on
    /// each of five days, with the balance moving every time. With two syncs a day no pair of days can be explained. With one, the
    /// newest day cannot be explained until a later sync has read its cash to midnight. If this test starts
    /// to fail because more pairs are explained, the value part can be reconsidered.
    /// </summary>
    [Theory]
    [InlineData(new[] { 20 }, 3, "The activity read has gaps.")]
    [InlineData(new[] { 14, 20 }, 0, "Multiple valuations share a UTC date.")]
    public async Task ValueBridge_BalancesSyncedOverFiveDays_CountsThePairsThatCanBeExplained(int[] syncHours, int explainedBeforeNewestDay, string whyWithheld)
    {
        var root = CreateTempRoot();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var time = new FixedTimeProvider(CashClose);
            var portfolio = new MovingPortfolioAdapter(time);
            var activity = new CashWindowAdapter();
            var (service, services) = CreateService(root, portfolio, activity, includeSecurityLookup: true, timeProvider: time);
            await using var provider = services;
            var id = Guid.NewGuid();
            await provider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(id,
                AccountTypeDto.Brokerage, "SYNTH-DAILY", "Synthetic daily", "USD", CashClose.AddDays(-30), "tests"), ct);
            await service.LinkAccountAsync(id, new BrokerageAccountLinkRequestDto("alpaca", "SYNTH-DAILY"), ct);

            var days = Enumerable.Range(27, 5).Select(day => new DateOnly(2026, 7, day)).ToArray();
            foreach (var at in days.SelectMany(day => syncHours.Select(hour => new DateTimeOffset(day, new TimeOnly(hour, 0), TimeSpan.Zero))))
            {
                time.UtcNow = at;
                portfolio.Equity += 100m;
                activity.Window = new(CashEnd.AddDays(-30), at);
                activity.RetrievedAt = at;
                await service.RunSyncAsync(id, ct: ct);
            }

            var bridges = new List<BrokerageValueBridgeDto>();
            foreach (var (opening, closing) in days.Zip(days.Skip(1)))
                bridges.Add(await service.GetValueBridgeAsync(id, opening, closing, ct));

            AssertBridgeWithheld(bridges[^1]);
            bridges.Where(bridge => !bridge.IsAvailable).Should().OnlyContain(bridge => bridge.Reasons.Any(reason => reason.StartsWith(whyWithheld)));
            bridges.SkipLast(1).Count(bridge => bridge.IsAvailable).Should().Be(explainedBeforeNewestDay,
                string.Join(" | ", bridges.Select(bridge => string.Join(" ", bridge.Reasons))));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class MovingPortfolioAdapter(TimeProvider time) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";
        public decimal Equity { get; set; } = 125_000m;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => new FixedPortfolioAdapter(ProviderId, time.GetUtcNow(), equity: Equity).GetPortfolioSnapshotAsync(externalAccountId, ct);
    }

    /// <summary>The same retained evidence, read as if the sync had recorded its balance at this time.</summary>
    private static BrokeragePortfolioSyncService WithBalanceTakenAt(CashWindowAdapter activity, DateTimeOffset takenAt)
    {
        var accounts = DispatchProxy.Create<IFundAccountService, BalanceTimeProxy>();
        ((BalanceTimeProxy)(object)accounts).Inner = activity.Services.GetRequiredService<IFundAccountService>();
        ((BalanceTimeProxy)(object)accounts).TakenAt = takenAt;
        return new BrokeragePortfolioSyncService(
            new BrokeragePortfolioSyncOptions(activity.Root, TimeSpan.FromMinutes(30), "alpaca"),
            catalogs: [],
            portfolioAdapters: [],
            activityAdapters: [activity],
            services: new ServiceCollection().AddSingleton(accounts)
                .AddSingleton(activity.Services.GetRequiredService<TimeProvider>()).BuildServiceProvider(),
            logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
    }

    public class BalanceTimeProxy : DispatchProxy
    {
        public IFundAccountService Inner { get; set; } = null!;
        public DateTimeOffset TakenAt { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            return result is Task<IReadOnlyList<AccountBalanceSnapshotDto>> balances ? Retime(balances) : result;
        }

        private async Task<IReadOnlyList<AccountBalanceSnapshotDto>> Retime(Task<IReadOnlyList<AccountBalanceSnapshotDto>> balances)
            => (await balances).Select(row => row.Source.StartsWith("brokerage-sync:", StringComparison.Ordinal)
                ? row with { RecordedAt = TakenAt } : row).ToArray();
    }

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
