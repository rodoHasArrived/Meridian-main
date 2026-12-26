using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The holder when the ex-date begins to trade is owed the dividend. 1,000 shares at $0.50
/// is $500; the ex-date is Thursday 9 July 2026 unless a case says otherwise.
/// </summary>
public sealed class AutomatedJournalDividendEntitlementTests
{
    private static readonly Guid SecurityId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateOnly ExDate = new(2026, 7, 9);

    [Fact]
    public async Task SoldOnTheExDate_KeepsTheDividend()
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 8), 1_000m), Held(At(2026, 7, 9), 0m));

        production.Skipped.Should().BeEmpty();
        var declared = production.Events.Should().ContainSingle().Subject;
        declared.Amount.Should().Be(500m);
        declared.EvidenceReferences.Should().Contain(reference => reference.EvidenceId == "snapshot-2026-07-08",
            "the snapshot that decided entitlement is the evidence");
    }

    [Fact]
    public async Task BoughtOnTheExDate_EarnsNothingAndLeavesANote()
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 8), 0m), Held(At(2026, 7, 9), 1_000m));

        production.Events.Should().BeEmpty();
        var note = production.Skipped.Should().ContainSingle().Subject;
        note.IsInformational.Should().BeTrue();
        note.Reason.Should().Contain("2026-07-09").And.Contain("is zero").And.Contain("2026-07-08");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task MondayExDate_UsesFridaysSnapshot(int maximumAgeDays)
    {
        var production = await ProduceAsync(new DateOnly(2026, 7, 13), maximumAgeDays,
            Held(At(2026, 7, 10), 1_000m), Held(At(2026, 7, 13), 0m));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Theory]
    // 19:30 in winter and 20:30 in summer are both 00:30 UTC on the ex-date.
    [InlineData("XNYS", "2026-01-15", "2026-01-14T21:00Z", "2026-01-15T00:30Z")]
    [InlineData("XNAS", "2026-07-09", "2026-07-08T20:00Z", "2026-07-09T00:30Z")]
    // A nightly job at 03:00 New York is still before the ex-date trades.
    [InlineData("XNAS", "2026-07-09", "2026-07-08T20:00Z", "2026-07-09T07:00Z")]
    // A Monday ex-date: bought on Friday, seen by Friday's evening sync.
    [InlineData("XNYS", "2026-07-13", "2026-07-10T19:00Z", "2026-07-11T00:30Z")]
    // London in summer opens at 07:00 UTC; Tokyo's ex-date opens at 22:00 UTC the day before.
    [InlineData("XLON", "2026-07-09", "2026-07-08T12:00Z", "2026-07-09T05:30Z")]
    [InlineData("XTKS", "2026-07-09", "2026-07-08T01:00Z", "2026-07-08T09:00Z")]
    [InlineData("XASX", "2026-01-15", "2026-01-14T00:30Z", "2026-01-14T08:00Z")]
    public async Task BoughtBeforeTheExDateOpens_IsOwedTheDividend(string mic, string exDate, string before, string bought)
    {
        var production = await ProduceAsync(DateOnly.Parse(exDate), 7, mic, Held(Utc(before), 0m), Held(Utc(bought), 1_000m));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Theory]
    [InlineData("XNYS", "2026-01-15", "2026-01-15T00:30Z", "2026-01-15T14:45Z")]
    [InlineData("XLON", "2026-07-09", "2026-07-08T16:00Z", "2026-07-09T07:30Z")]
    // A Tokyo ex-date opens just after midnight UTC, and a Sydney one on the UTC day before.
    [InlineData("XTKS", "2026-07-09", "2026-07-08T09:00Z", "2026-07-09T00:05Z")]
    [InlineData("XTKS", "2026-07-09", "2026-07-08T09:00Z", "2026-07-09T01:00Z")]
    [InlineData("XASX", "2026-01-15", "2026-01-14T08:00Z", "2026-01-14T23:30Z")]
    public async Task TradedOnTheExDate_DoesNotChangeEntitlement(string mic, string exDate, string before, string onExDate)
    {
        var date = DateOnly.Parse(exDate);

        var bought = await ProduceAsync(date, 7, mic, Held(Utc(before), 0m), Held(Utc(onExDate), 1_000m));
        bought.Events.Should().BeEmpty();
        bought.Skipped.Should().ContainSingle().Which.IsInformational.Should().BeTrue();

        var sold = await ProduceAsync(date, 7, mic, Held(Utc(before), 1_000m), Held(Utc(onExDate), 0m));
        sold.Skipped.Should().BeEmpty();
        sold.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Theory]
    // Bought before a New York evening sync, or on the morning of a Tokyo ex-date: nobody can tell.
    [InlineData(null, "2026-07-08T16:00Z", 0, "2026-07-09T00:30Z", 1000)]
    [InlineData("XJSE", "2026-07-08T09:00Z", 0, "2026-07-08T23:45Z", 1000)]
    [InlineData(null, "2026-07-08T18:30Z", 0, "2026-07-08T23:45Z", 1000)]
    [InlineData(null, "2026-07-08T16:00Z", 1000, "2026-07-09T00:30Z", 1500)]
    public async Task UnknownListingMarket_WithSnapshotsThatDisagree_BlocksAndAsksForTheMarket(
        string? mic, string first, int firstQuantity, string second, int secondQuantity)
    {
        var production = await ProduceAsync(ExDate, 7, mic, Held(Utc(first), firstQuantity), Held(Utc(second), secondQuantity));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse("the schedule must not finish as if nothing were owed");
        skip.Reason.Should().Contain("uncertain").And.Contain("primaryListingMic").And.Contain($"{firstQuantity}").And.Contain($"{secondQuantity}");
    }

    [Theory]
    [InlineData("2026-07-08T20:00Z", 1000, "2026-07-09T00:30Z", 1000)]
    // Every market is still closed at 20:00 UTC, so the change on the day before is certain.
    [InlineData("2026-07-07T20:00Z", 0, "2026-07-08T20:00Z", 1000)]
    public async Task UnknownListingMarket_WithNothingInDoubt_AccruesAsBefore(string first, int firstQuantity, string second, int secondQuantity)
    {
        var production = await ProduceAsync(ExDate, 7, (string?)null, Held(Utc(first), firstQuantity), Held(Utc(second), secondQuantity));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Theory]
    // A top-up on 8 July, first seen by a sync before the ex-date opens: $250 was accrued instead of $500.
    [InlineData("XNYS", "2026-07-08T11:00Z", 500, "2026-07-09T11:00Z", 1000)]
    // Bought after hours on 8 July: the dividend was noted as not receivable.
    [InlineData("XNYS", "2026-07-08T20:30Z", 0, "2026-07-09T11:00Z", 1000)]
    [InlineData("XTKS", "2026-07-08T09:00Z", 0, "2026-07-08T23:45Z", 1000)]
    // Sold on 8 July after the morning sync: $500 was accrued although nothing was held.
    [InlineData("XNYS", "2026-07-08T11:00Z", 1000, "2026-07-09T11:00Z", 0)]
    public async Task APositionFirstSeenBeforeTheExDateOpens_AsksForTheQuantity(string mic, string before, int held, string next, int seen)
    {
        var production = await ProduceAsync(ExDate, 7, mic, Held(Utc(before), held), Held(Utc(next), seen));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse();
        skip.Reason.Should().Contain("uncertain").And.Contain("before the market opened").And.Contain($"{seen}");
    }

    [Theory]
    // Covered and bought on the ex-date, after a snapshot from before the last close.
    [InlineData("XNYS", "2026-07-08T14:00Z", -1000, "2026-07-09T20:00Z", 100)]
    [InlineData("XNYS", "2026-07-08T11:00Z", -1000, "2026-07-09T11:00Z", 0)]
    // Sold short after the last snapshot, perhaps before the ex-date.
    [InlineData("XNYS", "2026-07-08T14:00Z", 0, "2026-07-09T20:00Z", -1000)]
    [InlineData("XNYS", "2026-07-08T20:30Z", 0, "2026-07-09T11:00Z", -1000)]
    [InlineData("XNYS", "2026-07-08T14:00Z", 400, "2026-07-09T20:00Z", -1000)]
    // No listing market: the two snapshots may lie on either side of the opening.
    [InlineData(null, "2026-07-08T20:00Z", -1000, "2026-07-09T01:30Z", 100)]
    [InlineData(null, "2026-07-08T20:00Z", 0, "2026-07-09T01:30Z", -1000)]
    public async Task AShortWhosePositionIsUncertain_StillNamesThePaymentInLieu(string? mic, string before, int held, string next, int seen)
    {
        var production = await ProduceAsync(ExDate, 7, mic, Held(Utc(before), held), Held(Utc(next), seen));

        production.Events.Should().BeEmpty();

        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.PaymentInLieu.Should().NotBeNull("it is what keeps the month open until someone settles it");
        skip.PaymentInLieu!.IsUncertain.Should().BeTrue("a journal cannot be compared with an uncertain amount");
        skip.IsInformational.Should().BeFalse();
        skip.Reason.Should().Contain("payment in lieu of USD 500.00").And.Contain("uncertain");
    }

    [Theory]
    // Daily syncs without a trade, or with one that is clearly on the ex-date.
    [InlineData("2026-07-08T11:00Z", 1000, "2026-07-09T11:00Z", 1000)]
    [InlineData("2026-07-08T20:30Z", 1000, "2026-07-09T11:00Z", 400)]
    [InlineData("2026-07-08T20:30Z", 1000, "2026-07-09T20:30Z", 0)]
    public async Task AnOrdinarySync_IsNotQuestioned(string before, int held, string next, int seen)
    {
        var production = await ProduceAsync(ExDate, 7, "XNYS", Held(Utc(before), held), Held(Utc(next), seen));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Fact]
    public void ListingMarket_FallsBackToTheOneMarketTheListingIdentifiersName()
    {
        var security = Security(null);
        SecurityIdentifierDto Listing(string value) => new(SecurityIdentifierKind.ListingId, value, false, At(2020, 1, 1));

        DividendEntitlementCutoff.ListingMarketOf(security with { Identifiers = [Listing("KO:XNYS")] }, ExDate).Should().Be("XNYS");
        DividendEntitlementCutoff.ListingMarketOf(security with { Identifiers = [Listing("KO:XNYS"), Listing("KO:XLON")] }, ExDate).Should().BeNull();
        DividendEntitlementCutoff.ListingMarketOf(security, ExDate).Should().BeNull();
    }

    [Fact]
    public async Task OnlyAnExDateSnapshot_IsAGapToInvestigate()
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 9), 1_000m));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse("nobody knows what was held before the ex-date");
        skip.Reason.Should().Contain("before ex-date 2026-07-09");
    }

    [Fact]
    public async Task SnapshotOlderThanTheFreshnessWindow_IsAGapToInvestigate()
    {
        var production = await ProduceAsync(ExDate, 1, Held(At(2026, 7, 6), 1_000m));

        production.Events.Should().BeEmpty();
        production.Skipped.Should().ContainSingle().Which.IsInformational.Should().BeFalse();
    }

    [Fact]
    public async Task ShortBeforeTheExDate_EarnsNothingAndOwesAPaymentInLieu()
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 8), -1_000m));

        production.Events.Should().BeEmpty();
        var owed = production.Skipped.Should().ContainSingle().Subject;
        owed.IsInformational.Should().BeFalse("the fund owes its lender the dividend");
        owed.Reason.Should().Contain("short 1000").And.Contain("payment in lieu of USD 500.00").And.Contain("2026-07-09");
    }

    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("GBX", "GBX")]
    [InlineData("ZAr", "ZAr")]
    public async Task ADividendInAMinorUnit_NeverAccruesAsTheMajorCurrency(string retained, string named)
    {
        // 12.5 pence on 1,000 shares is GBP 125. Reading "GBp" as GBP accrued 12,500.
        var production = await ProduceAsync(ExDate, 7, amount: 12.5m, currency: retained,
            scope: retained == "ZAr" ? "ZAR" : "GBP", Held(At(2026, 7, 8), 1_000m));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse();
        skip.Reason.Should().Contain(named).And.Contain("does not match");
    }

    private static DateTimeOffset Utc(string text)
        => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task UsEveningSync_CountsForTheDayItDescribes()
    {
        // Bought on 8 July; the 21:30 New York sync is 01:30 UTC on the ex-date. The older snapshot
        // showed nothing held, so the $500 was reported as not owed.
        var production = await ProduceListedAsync("XNYS", ExDate,
            Held(At(2026, 7, 7), 0m), Held(Utc(2026, 7, 9, 1, 30), 1_000m), Held(At(2026, 7, 9), 1_000m));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Fact]
    public async Task TokyoExDateSession_IsNotReadAsTheDayBefore()
    {
        // 23:30 UTC on 8 July is 08:30 in Tokyo on the ex-date: a sale booked by then is an ex-date sale.
        var production = await ProduceListedAsync("XTKS", ExDate,
            Held(Utc(2026, 7, 8, 7, 0), 1_000m), Held(Utc(2026, 7, 8, 23, 30), 0m));

        production.Skipped.Should().BeEmpty();
        production.Events.Should().ContainSingle().Which.Amount.Should().Be(500m);
    }

    [Theory]
    [InlineData("XNYS", 14)]
    // The London close is 15:35 UTC in summer.
    [InlineData("XLON", 12)]
    [InlineData(null, 16)]
    public async Task NothingHeldBeforeTheLastCloseButHeldAfterwards_IsInvestigated(string? mic, int zeroHourUtc)
    {
        var production = await ProduceAsync(ExDate, 7, mic,
            Held(Utc(2026, 7, 8, zeroHourUtc, 0), 0m), Held(Utc(2026, 7, 9, 20, 0), 1_000m));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse("the shares may have been bought before the ex-date");
        skip.Reason.Should().Contain("uncertain").And.Contain("1000");
    }

    [Theory]
    [InlineData(0, 1_000)]
    [InlineData(1_000, 0)]
    public async Task UnknownListingMarket_WithADifferentHoldingJustAfterTheUtcDay_IsInvestigated(int before, int after)
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 8), before), Held(Utc(2026, 7, 9, 1, 30), after));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse();
        skip.Reason.Should().Contain("uncertain").And.Contain("primaryListingMic");
    }

    [Fact]
    public void EveryBundledMarket_HasHoursExceptDerivatives_AndNoneClosesAfterTheFallback()
    {
        // The trading date of a derivatives exchange starts the evening before, so none is stated.
        string[] derivatives = ["XCBO", "XCBT", "XCME", "XNYM", "IFUS"];
        foreach (var mic in MicReference.Codes.Except(derivatives))
        {
            foreach (var date in new[] { new DateOnly(2026, 1, 15), new DateOnly(2026, 7, 15) })
            {
                ListingMarketDay.TryGetStart(mic, date, out var start).Should().BeTrue(mic);
                ListingMarketDay.TryGetClose(mic, date, out var close).Should().BeTrue(mic);
                ListingMarketDay.TryGetOpen(mic, date, out var open).Should().BeTrue(mic);
                start.Should().BeBefore(open, mic);
                open.Should().BeBefore(close, mic);
                close.Should().BeOnOrBefore(ListingMarketDay.LatestClose(date), mic);
            }
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute)
        => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static Task<AutomatedJournalEventProduction> ProduceListedAsync(
        string mic, DateOnly exDate, params DividendAccrualPosition[] positions)
        => ProduceAsync(exDate, 7, mic, positions);

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 20, 0, 0, TimeSpan.Zero);

    private static DividendAccrualPosition Held(DateTimeOffset asOf, decimal quantity)
    {
        var id = FormattableString.Invariant($"snapshot-{asOf:yyyy-MM-dd}");
        return new DividendAccrualPosition("KO", quantity, SecurityId, "custody-1", asOf,
            [new JournalEvidenceReference(id, $"evidence://position-snapshots/{id}", "position-snapshot",
                "position-snapshot-store", asOf, "automated-journal", "custody-1")]);
    }

    private static Task<AutomatedJournalEventProduction> ProduceAsync(
        DateOnly exDate, int maximumAgeDays, params DividendAccrualPosition[] positions)
        => ProduceAsync(exDate, maximumAgeDays, 0.50m, "USD", "USD", positions);

    private static Task<AutomatedJournalEventProduction> ProduceAsync(
        DateOnly exDate, int maximumAgeDays, string? mic, params DividendAccrualPosition[] positions)
        => ProduceAsync(exDate, maximumAgeDays, 0.50m, "USD", "USD", mic, positions);

    private static Task<AutomatedJournalEventProduction> ProduceAsync(
        DateOnly exDate, int maximumAgeDays, decimal amount, string currency, string scope, params DividendAccrualPosition[] positions)
        => ProduceAsync(exDate, maximumAgeDays, amount, currency, scope, null, positions);

    private static Task<AutomatedJournalEventProduction> ProduceAsync(
        DateOnly exDate, int maximumAgeDays, decimal amount, string currency, string scope, string? mic, DividendAccrualPosition[] positions)
    {
        var action = new CorporateActionDto(
            CorpActId: Guid.NewGuid(), SecurityId: SecurityId, EventType: CorporateActionEventTypes.Dividend,
            ExDate: exDate, PayDate: exDate.AddDays(20), DividendPerShare: amount, Currency: currency,
            SplitRatio: null, NewSecurityId: null, DistributionRatio: null, AcquirerSecurityId: null,
            ExchangeRatio: null, SubscriptionPricePerShare: null, RightsPerShare: null, RecordDate: exDate);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(new[] { action });
        securityMaster.GetByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Security(mic));
        return new CorporateActionDividendEventProducer(securityMaster).ProduceAsync(new CorporateActionDividendRequest(
            positions, scope, new DateOnly(exDate.Year, exDate.Month, 1), new DateOnly(exDate.Year, exDate.Month, 31),
            new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero), MaximumPositionAgeDays: maximumAgeDays));
    }

    private static SecurityDetailDto Security(string? mic) => new(
        SecurityId, "Equity", SecurityStatusDto.Active, "Coca-Cola Co", "USD",
        mic is null ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(new { primaryListingMic = mic }),
        JsonSerializer.SerializeToElement(new { }), [], [], 1, At(2020, 1, 1), null);
}
