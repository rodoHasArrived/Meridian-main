using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly FundFeeScheduleInput FundFeeInput = new("fund", AssetBook, "entity", FundFeeScheduleService.ManagementFee, RecurringJournalCadence.Monthly,
        new(2026, 11, 30), [new("ima", "retained://ima", "management-agreement", "Vault", AssetNow.AddDays(-9), "custodian", EvidenceVersion: 1)], RatePercent: 2m, YearBasisDays: 365);

    private static async Task<(Meridian.Tests.TestHelpers.SharedEndpointGraph.EndpointTestApp App, string Root, IFundFeeCalculator Calculator)> CreateFundFeeAppAsync(
        UserPermission permissions = UserPermission.ManageLedgerReports)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-fund-fees-" + Guid.NewGuid().ToString("N"));
        var store = new FileRecurringJournalStore(root);
        await store.InitializeAsync();
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(AssetBook, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(AssetBook, "fund", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Fund book", "USD", AssetNow, AssetNow));
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(AssetNow);
        var calculator = Substitute.For<IFundFeeCalculator>();
        FeeIs(calculator, 1_000m);
        calculator.FindMonthlyFeeScheduleAsync(default!, default).ReturnsForAnyArgs((string?)null);
        var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IRecurringJournalStore>(store);
            services.AddSingleton(new FundFeeScheduleService(store, new MonthlyPeriods(null), Substitute.For<IManualJournalEntryDraftStore>(), calculator, ledger, clock));
        }, mapLedgerApi: true, currentUserPermissions: permissions);
        return (app, root, calculator);
    }

    private static void FeeIs(IFundFeeCalculator calculator, decimal amount)
        => calculator.CalculateAsync(default!, default!, default!, default!, default, default, default!, default!, default)
            .ReturnsForAnyArgs(new FundFeeAmount(amount, false, "net assets"));

    [Fact]
    public async Task FundFees_PreviewRetainAndEnd_OverHttp()
    {
        var (app, root, calculator) = await CreateFundFeeAppAsync();
        await using var _ = app;
        try
        {
            var client = app.GetTestClient();
            async Task<(HttpStatusCode Status, string Body)> Send(string route, object body)
            {
                using var response = await client.PostAsJsonAsync(route, body, ServerJsonOptions);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            async Task<FundFeePreviewDto> Preview() => (await (await client.PostAsJsonAsync(UiApiRoutes.LedgerFundFeePreview, FundFeeInput, ServerJsonOptions))
                .Content.ReadFromJsonAsync<FundFeePreviewDto>(ServerJsonOptions))!;

            var preview = await Preview();
            preview.Runs[0].Should().BeEquivalentTo(new { Amount = 1_000m, Certainty = "Exact", PeriodMissing = false });
            preview.Runs[2].PeriodMissing.Should().BeTrue("no 2027 period exists yet");

            FeeIs(calculator, 900m);
            var stale = await Send(UiApiRoutes.LedgerFundFeeSchedules, new RetainFundFeeScheduleRequest(FundFeeInput, preview.Fingerprint));
            stale.Status.Should().Be(HttpStatusCode.Conflict);
            stale.Body.Should().Contain("FUND_FEE_PREVIEW_STALE");
            var saved = await Send(UiApiRoutes.LedgerFundFeeSchedules, new RetainFundFeeScheduleRequest(FundFeeInput, (await Preview()).Fingerprint));
            saved.Status.Should().Be(HttpStatusCode.OK, saved.Body);

            var url = $"{UiApiRoutes.LedgerFundFees}?fundProfileId=fund&ledgerBookId={AssetBook:D}";
            var schedule = (await client.GetFromJsonAsync<FundFeeWorkbenchDto>(url, ServerJsonOptions))!.Schedules.Should().ContainSingle().Subject;
            schedule.Should().BeEquivalentTo(new { CreatedBy = "ops-user", LastRunOn = (DateOnly?)null, Kind = FundFeeScheduleService.ManagementFee });

            string Route(string template) => template.Replace("{scheduleId}", Uri.EscapeDataString(schedule.ScheduleId));
            (await Send(Route(UiApiRoutes.LedgerFundFeeEnd), new EndFundFeeScheduleRequest("fund", Guid.NewGuid(), 1, null, "Wrong book"))).Status.Should().Be(HttpStatusCode.NotFound);
            (await Send(Route(UiApiRoutes.LedgerFundFeeRun), new RunFundFeeScheduleRequest("fund", Guid.NewGuid(), 1))).Status.Should().Be(HttpStatusCode.NotFound);
            (await Send(Route(UiApiRoutes.LedgerFundFeeEnd), new EndFundFeeScheduleRequest("fund", AssetBook, 1, null, " "))).Status.Should().Be(HttpStatusCode.BadRequest);
            var ended = await Send(Route(UiApiRoutes.LedgerFundFeeEnd), new EndFundFeeScheduleRequest("fund", AssetBook, 1, null, "Entered twice"));
            ended.Status.Should().Be(HttpStatusCode.OK, ended.Body);

            // It never ran, so the same terms can start again under their own identity.
            var again = await Send(UiApiRoutes.LedgerFundFeeSchedules, new RetainFundFeeScheduleRequest(FundFeeInput, (await Preview()).Fingerprint));
            again.Status.Should().Be(HttpStatusCode.OK, again.Body);
            var schedules = (await client.GetFromJsonAsync<FundFeeWorkbenchDto>(url, ServerJsonOptions))!.Schedules;
            schedules.Should().HaveCount(2);
            schedules[0].Should().BeEquivalentTo(new { EndReason = "Entered twice", EndedBy = "ops-user" });
            schedules[1].EndedBy.Should().BeNull();

            calculator.FindMonthlyFeeScheduleAsync(default!, default).ReturnsForAnyArgs("legacy-monthly");
            (await Send(UiApiRoutes.LedgerFundFeePreview, FundFeeInput)).Body.Should().Contain("legacy-monthly");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FundFees_Reader_SeesSchedulesButCannotChangeThem()
    {
        var (app, root, _) = await CreateFundFeeAppAsync(UserPermission.ViewLedgerReports);
        await using var _app = app;
        try
        {
            var client = app.GetTestClient();
            var workbench = await client.GetFromJsonAsync<FundFeeWorkbenchDto>($"{UiApiRoutes.LedgerFundFees}?fundProfileId=fund&ledgerBookId={AssetBook:D}", ServerJsonOptions);
            workbench!.CanManage.Should().BeFalse();
            foreach (var (route, body) in new (string, object)[]
            {
                (UiApiRoutes.LedgerFundFeePreview, FundFeeInput),
                (UiApiRoutes.LedgerFundFeeSchedules, new RetainFundFeeScheduleRequest(FundFeeInput, "x")),
                (UiApiRoutes.LedgerFundFeeRun.Replace("{scheduleId}", "s"), new RunFundFeeScheduleRequest("fund", AssetBook, 1)),
                (UiApiRoutes.LedgerFundFeeEnd.Replace("{scheduleId}", "s"), new EndFundFeeScheduleRequest("fund", AssetBook, 1, null, "x"))
            })
                (await client.PostAsJsonAsync(route, body, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden, route);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
