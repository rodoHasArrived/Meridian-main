using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

public sealed partial class BondWorkflowServiceTests
{
    private static BondWorkflowService Business252Service(IBusinessDayCalendar calendar)
    {
        var bond = Bond();
        var terms = JsonSerializer.Deserialize<Dictionary<string, object?>>(bond.AssetSpecificTerms.GetRawText())!;
        terms["dayCount"] = "BUS/252";
        terms["scheduleConventions"] = new
        {
            accrualAdjusted = false,
            businessDayConvention = "Unadjusted",
            couponRateUnit = "Percent",
            couponCashBasis = "DayCount",
            paymentCalendars = new[] { "LOCAL" }
        };
        return Service(bond with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) }, calendar: calendar);
    }

    [Theory]
    [InlineData("LOCAL", 2, 31)]
    [InlineData("LOCAL", 1, 30)]
    [InlineData("OTHER", 1, 31)]
    public async Task UnadjustedBusiness252_IncompleteOrUnknownCalendarBlocksIncome(string id, int start, int end)
    {
        var service = Business252Service(new HolidayBusinessDayCalendar(id, 1,
            coverage: new(new(2026, 1, start), new(2027, 12, end))));
        var request = new BondWorkflowRequest(Id, Context(), 1000m, 100m);
        foreach (var result in new[] { await service.CalculateAsync(request),
                     await service.CalculateIncomeScheduleAsync(request, new(2026, 1, 1)) })
        {
            result!.IsBlocked.Should().BeTrue();
            result.CashFlows.Should().BeEmpty();
            result.AccruedInterest.Should().BeNull();
        }
    }

    [Fact]
    public async Task UnadjustedBusiness252_RetainsHolidayEvidenceAndRefusesCorrectedCalendarOnRestart()
    {
        var coverage = new CalendarCoverage(new(2026, 1, 1), new(2027, 12, 31));
        var original = new HolidayBusinessDayCalendar("LOCAL", 1, [new(2026, 1, 1)], coverage: coverage);
        var corrected = new HolidayBusinessDayCalendar("LOCAL", 2, coverage: coverage);
        var request = new BondWorkflowRequest(Id, Context(), 1000m, 100m);
        var retained = (await Business252Service(original).CalculateIncomeScheduleAsync(request, new(2026, 1, 1)))!;
        retained.IsBlocked.Should().BeFalse(string.Join(", ", retained.Issues.Select(i => i.Reason)));
        retained.Inputs.Should().ContainSingle(i => i.Kind == "Calendar" && i.ContentSha256 == original.ContentHash);
        retained.CashFlows.First().Interest.Should().BeApproximately(50m * 260 / 252, 0.00000001m);
        var before = JsonSerializer.Serialize(retained);
        var reloaded = JsonSerializer.Deserialize<BondWorkflowResult>(before)!;
        (await Business252Service(original).ReplayAsync(reloaded))!.CashFlows.Should().BeEquivalentTo(retained.CashFlows);
        var restart = Business252Service(corrected);
        var current = (await restart.CalculateIncomeScheduleAsync(request, new(2026, 1, 1)))!;
        current.CashFlows.First().Interest.Should().BeApproximately(50m * 261 / 252, 0.00000001m);
        var replay = () => restart.ReplayAsync(reloaded);
        await replay.Should().ThrowAsync<ArgumentException>().WithMessage("*original calendar*");
        JsonSerializer.Serialize(reloaded).Should().Be(before);
    }
}
