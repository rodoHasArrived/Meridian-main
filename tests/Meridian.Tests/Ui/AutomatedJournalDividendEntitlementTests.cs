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
/// The holder at the end of the day before the ex-date is owed the dividend. 1,000 shares at $0.50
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
    public async Task ShortBeforeTheExDate_EarnsNothingAndLeavesANote()
    {
        var production = await ProduceAsync(ExDate, 7, Held(At(2026, 7, 8), -1_000m));

        production.Events.Should().BeEmpty();
        var note = production.Skipped.Should().ContainSingle().Subject;
        note.IsInformational.Should().BeTrue();
        note.Reason.Should().Contain("is short");
    }

    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("GBX", "GBX")]
    [InlineData("ZAr", "ZAr")]
    public async Task ADividendInAMinorUnit_NeverAccruesAsTheMajorCurrency(string retained, string named)
    {
        // 12.5 pence on 1,000 shares is GBP 125. Reading "GBp" as GBP accrued 12,500.
        var production = await ProduceAsync(ExDate, 7, amount: 12.5m, currency: retained,
            scope: retained == "ZAr" ? "ZAR" : "GBP", positions: [Held(At(2026, 7, 8), 1_000m)]);

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse();
        skip.Reason.Should().Contain(named).And.Contain("does not match");
    }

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
    [InlineData("a snapshot after local midnight but before the open", 20, 5)]
    [InlineData("no snapshot after the last close", 14, 20)]
    public async Task ZeroBeforeTheCutoffButHeldAfterIt_IsInvestigatedUnlessBoughtOnTheExDate(string because, int zeroHourUtc, int heldHourUtc)
    {
        var production = await ProduceListedAsync("XNYS", ExDate,
            Held(Utc(2026, 7, 8, zeroHourUtc, 0), 0m), Held(Utc(2026, 7, 9, heldHourUtc, 0), 1_000m));

        production.Events.Should().BeEmpty();
        var skip = production.Skipped.Should().ContainSingle().Subject;
        skip.IsInformational.Should().BeFalse(because);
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
        skip.Reason.Should().Contain("no recorded listing market");
    }

    [Fact]
    public void EveryBundledMarket_HasHours_AndNoneClosesAfterTheFallback()
    {
        foreach (var mic in MicReference.Codes)
        {
            ListingMarketHours.TryGet(mic, out var hours).Should().BeTrue(mic);
            foreach (var date in new[] { new DateOnly(2026, 1, 15), new DateOnly(2026, 7, 15) })
            {
                hours.ToUtc(date, hours.Close).Should().BeOnOrBefore(
                    ListingMarketHours.LastToClose.ToUtc(date, ListingMarketHours.LastToClose.Close), mic);
                hours.ToUtc(date, hours.Open).Should().BeBefore(hours.ToUtc(date, hours.Close), mic);
            }
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute)
        => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static Task<AutomatedJournalEventProduction> ProduceListedAsync(
        string mic, DateOnly exDate, params DividendAccrualPosition[] positions)
        => ProduceAsync(exDate, 7, 0.50m, "USD", "USD", positions, mic);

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
        DateOnly exDate, int maximumAgeDays, decimal amount, string currency, string scope, DividendAccrualPosition[] positions, string? listingMic = null)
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
            .Returns(new SecurityDetailDto(
                SecurityId, "Equity", SecurityStatusDto.Active, "Coca-Cola Co", "USD",
                JsonSerializer.SerializeToElement(new { primaryListingMic = listingMic }), JsonSerializer.SerializeToElement(new { }),
                [], [], 1, At(2020, 1, 1), null));
        return new CorporateActionDividendEventProducer(securityMaster).ProduceAsync(new CorporateActionDividendRequest(
            positions, scope, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31),
            new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero), MaximumPositionAgeDays: maximumAgeDays));
    }
}
