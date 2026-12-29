using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityContractNoticeServiceTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 1);

    [Fact]
    public async Task List_ReadsEveryDeclaredNoticeDate_InTheWindow_SoonestFirst()
    {
        var future = Security("Future", "ZN Mar 2027", new { rootSymbol = "ZN", expiry = "2027-03-22", lastTradingDt = "2027-03-19", firstNoticeDt = "2026-12-31" });
        var option = Security("Option", "AAPL Dec 2026 200 Call", new { expiry = "2026-12-18", lastTradingDt = "2026-12-17" });
        var ndf = Security("NonDeliverableForward", "USD/BRL NDF", new { fixingDate = "2026-12-10", valueDate = "2026-12-14" });
        var put = Security("Bond", "Metro Water 2040", new { maturity = "2040-06-01", mandatoryPutDate = "2026-12-20", callDate = "2030-06-01" });
        var expired = Security("Warrant", "Lapsed warrant", new { expiry = "2026-11-30" });

        var list = (await Service([future, option, ndf, put, expired]).ListAsync(AsOf))!;

        list.Through.Should().Be(new DateOnly(2026, 12, 31));
        list.SecuritiesRead.Should().Be(5);
        list.Notices.Select(static notice => (notice.DisplayName, notice.Kind, notice.NoticeDate, notice.DaysAway)).Should().Equal(
            ("USD/BRL NDF", SecurityNoticeDateRole.Fixing, new DateOnly(2026, 12, 10), 9),
            ("AAPL Dec 2026 200 Call", SecurityNoticeDateRole.LastTrade, new DateOnly(2026, 12, 17), 16),
            ("AAPL Dec 2026 200 Call", SecurityNoticeDateRole.Expiry, new DateOnly(2026, 12, 18), 17),
            ("Metro Water 2040", SecurityNoticeDateRole.Put, new DateOnly(2026, 12, 20), 19),
            ("ZN Mar 2027", SecurityNoticeDateRole.FirstNotice, new DateOnly(2026, 12, 31), 30));
        list.Covered.Should().NotBeEmpty();
        list.NotCovered.Should().NotBeEmpty("an empty list must not be read as nothing due");
    }

    [Fact]
    public async Task List_UsesTheScheduleReadersDeadline_AndNeverTheScalarCallDate()
    {
        // 30 calendar days before the 2027-01-15 call.
        var bond = Project(BondExerciseNoticeWatchTests.Bond([Call(minimumNoticeDays: 30)]));

        var notice = (await Service([bond]).ListAsync(AsOf, 60))!.Notices.Should().ContainSingle().Subject;

        notice.Kind.Should().Be(SecurityNoticeDateRole.Call);
        notice.NoticeDate.Should().Be(new DateOnly(2026, 12, 16));
        notice.ContractDate.Should().Be(new DateOnly(2027, 1, 15));
        notice.FieldPath.Should().Be("assetSpecificTerms.callSchedule");
    }

    [Fact]
    public async Task List_ShowsAnElapsedDeadline_OnItsExerciseDate()
    {
        var bond = Project(BondExerciseNoticeWatchTests.Bond([Call(minimumNoticeDays: 30)]));

        var notice = (await Service([bond]).ListAsync(new DateOnly(2027, 1, 4)))!.Notices.Should().ContainSingle().Subject;

        notice.DeadlineElapsed.Should().BeTrue();
        notice.NoticeDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task List_KeepsAMissedDeadline_WhenTheExerciseDateIsBeyondTheWindow()
    {
        // 45 calendar days before the 2027-01-15 call: the last notice day is 2026-12-01.
        var service = Service([Project(BondExerciseNoticeWatchTests.Bond([Call(minimumNoticeDays: 45)]))]);

        (await service.ListAsync(AsOf))!.Notices.Should().ContainSingle().Which.DeadlineElapsed.Should().BeFalse("today is the last day");
        var missed = (await service.ListAsync(AsOf.AddDays(1)))!.Notices.Should().ContainSingle().Subject;

        missed.DeadlineElapsed.Should().BeTrue();
        missed.ContractDate.Should().Be(new DateOnly(2027, 1, 15));
        (await service.ListAsync(new DateOnly(2027, 1, 15)))!.Notices.Should().ContainSingle("the call itself is still ahead or today");
        (await service.ListAsync(new DateOnly(2027, 1, 16)))!.Notices.Should().BeEmpty("the exercise date has passed");
    }

    [Fact]
    public async Task List_ReportsAScheduleItCannotResolve_InsteadOfAnEmptyList()
    {
        var floater = Project(BondExerciseNoticeWatchTests.Bond([Call(30)], extra: new() { ["couponType"] = "Floating" }));

        var list = (await Service([floater]).ListAsync(AsOf, 60))!;

        list.Notices.Should().BeEmpty();
        list.Unresolved.Should().ContainSingle().Which.Reason.Should().Contain("Fixed and ZeroCoupon");
    }

    [Fact]
    public async Task List_ForAnAccount_ReadsOnlyItsHeldSecurities_AndCountsUnidentifiedPositions()
    {
        var account = Guid.NewGuid();
        var held = Security("Option", "Held option", new { expiry = "2026-12-18" });
        var sold = Security("Option", "Sold option", new { expiry = "2026-12-18" });
        var other = Security("Option", "Other option", new { expiry = "2026-12-18" });
        var holdings = Substitute.For<IAccountBondHoldingsSource>();
        holdings.GetHoldingsAsync(account, AsOf, null, Arg.Any<CancellationToken>()).Returns(new AccountBondHoldingsSnapshotDto(
            account, new DateOnly(2026, 11, 30), Guid.NewGuid(), "hash", "statement-1",
            [Position(account, held.SecurityId, 10m), Position(account, sold.SecurityId, 0m), Position(account, null, 5m)]));

        var service = Service([held, sold, other], holdings);
        var list = (await service.ListAsync(AsOf, accountId: account))!;

        list.Notices.Select(static notice => notice.DisplayName).Should().Equal("Held option");
        list.HoldingsAsOf.Should().Be(new DateOnly(2026, 11, 30));
        list.UnidentifiedHoldings.Should().Be(1);
        (await service.ListAsync(AsOf, accountId: Guid.NewGuid())).Should().BeNull("an account without a statement must not fall back to every security");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(181)]
    public async Task List_RefusesAWindowOutsideTheLimit(int days)
        => await Service([]).Invoking(service => service.ListAsync(AsOf, days)).Should().ThrowAsync<ArgumentOutOfRangeException>();

    [Fact]
    public void EveryNoticeRole_IsDeclaredByAClass_OnADateTerm()
    {
        var declared = SecurityAssetClassCatalog.AssetClasses
            .SelectMany(static name => SecurityAssetTermsSchema.Fields(name))
            .Where(static field => field.NoticeRole is not null)
            .ToArray();

        declared.Should().OnlyContain(static field => field.Type == SecurityAssetTermFieldType.Date);
        declared.Select(static field => field.NoticeRole!.Value).Distinct().Should().BeEquivalentTo(Enum.GetValues<SecurityNoticeDateRole>());
    }

    private static SecurityContractNoticeService Service(SecurityProjectionRecord[] securities, IAccountBondHoldingsSource? holdings = null)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(securities);
        return new SecurityContractNoticeService(
            store, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), policy: null, holdings);
    }

    private static Dictionary<string, object?> Call(int minimumNoticeDays) => new()
    {
        ["callDate"] = "2027-01-15",
        ["callPrice"] = 101m,
        ["exerciseStyle"] = "European",
        ["priceBasis"] = "PercentOfPar",
        ["minimumNoticeDays"] = minimumNoticeDays,
        ["noticeDayType"] = "Calendar"
    };

    private static CustodianPositionLineDto Position(Guid account, Guid? securityId, decimal quantity)
        => new(Guid.NewGuid(), Guid.NewGuid(), account, new DateOnly(2026, 11, 30), "ID", "Isin", quantity, 0m, "USD", null, null, false, SecurityId: securityId);

    private static SecurityProjectionRecord Project(SecurityDetailDto detail)
        => Security(detail.AssetClass, detail.DisplayName, detail.AssetSpecificTerms) with { SecurityId = detail.SecurityId };

    private static SecurityProjectionRecord Security(string assetClass, string name, object terms)
        => new(
            Guid.NewGuid(), assetClass, SecurityStatusDto.Active, name, "USD", "Ticker", "TEST",
            JsonSerializer.SerializeToElement(new { currency = "USD" }),
            terms as JsonElement? ?? JsonSerializer.SerializeToElement(terms),
            JsonSerializer.SerializeToElement(new { }), 1, new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero), null, [], []);
}
