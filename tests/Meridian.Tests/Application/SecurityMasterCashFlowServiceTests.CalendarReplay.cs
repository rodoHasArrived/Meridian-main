using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Application;

public sealed partial class SecurityMasterCashFlowServiceTests
{
    [Fact]
    public async Task CapturedBusiness252_RestartRefusesCorrectedCalendarAndKeepsOriginalReceipt()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var id = Guid.NewGuid();
            var start = ScheduleCharacterizationT0();
            var terms = DeclaredBondObject("""{"paymentCalendars":["LOCAL"]}""", start, start.AddYears(1), "SemiAnnual",
                dayCount: "BUS/252");
            terms["termsFormat"] = "flat";
            var security = BuildSecurity(id, JsonSerializer.SerializeToElement(terms));
            var query = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
            query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(security);
            var store = StoreWith(id, StructuredCashFlowSourceKind.CalculatedBullet);
            SecurityMasterCashFlowService Restart(IBusinessDayCalendar calendar) =>
                new(new StaticBusinessDayCalendarSource([calendar]), store, [], query,
                    NullLogger<SecurityMasterCashFlowService>.Instance,
                    receiptStore: new FileSecurityCashFlowReceiptStore(directory.FullName));
            var first = new HolidayBusinessDayCalendar("LOCAL", 1);
            var corrected = new HolidayBusinessDayCalendar("LOCAL", 2,
                [Enumerable.Range(0, 7).Select(start.AddDays).First(first.IsBusinessDay)]);
            var context = new BondCalculationContext(new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
            var original = (await Restart(first).CaptureProjectionAsync(id, StructuredCashFlowScenario.Base, context))!;
            original.Projection.BlockedReason.Should().BeNull();
            original.Projection.ScheduleEvidence!.Calendars.Should().ContainSingle(c => c.ContentHash == first.ContentHash);
            var current = (await Restart(corrected).CaptureProjectionAsync(id, StructuredCashFlowScenario.Base, context))!;
            current.Projection.Schedule[0].InterestAmount.Should().NotBe(original.Projection.Schedule[0].InterestAmount);
            var refused = await Restart(corrected).ReplayProjectionAsync(original);
            refused.BlockedReason.Should().Contain("Retained calendar");
            refused.Schedule.Should().BeEmpty();
            // The correction lands after the receipt check but before schedule construction.
            var changing = Substitute.For<IBusinessDayCalendarSource>();
            changing.TryGet("LOCAL", out Arg.Any<IBusinessDayCalendar?>())
                .Returns(call => { call[1] = first; return true; });
            changing.TryResolve(Arg.Any<IReadOnlyList<string>>(), out Arg.Any<IBusinessDayCalendar?>())
                .Returns(call => { call[1] = corrected; return true; });
            var racing = new SecurityMasterCashFlowService(changing, store, [], query,
                NullLogger<SecurityMasterCashFlowService>.Instance,
                receiptStore: new FileSecurityCashFlowReceiptStore(directory.FullName));
            var raced = await racing.ReplayProjectionAsync(original);
            raced.BlockedReason.Should().Contain("no longer reproduce");
            raced.Schedule.Should().BeEmpty();
            var restored = await Restart(first).ReplayProjectionAsync(original);
            restored.Schedule.Should().BeEquivalentTo(original.Projection.Schedule);
            var persisted = await new FileSecurityCashFlowReceiptStore(directory.FullName).GetAsync(original.ContentSha256);
            JsonSerializer.Serialize(persisted).Should().Be(JsonSerializer.Serialize(original));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
