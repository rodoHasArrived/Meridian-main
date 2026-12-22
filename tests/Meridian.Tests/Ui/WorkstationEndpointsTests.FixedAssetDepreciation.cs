using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly Guid AssetBook = Guid.Parse("7d0d6c0b-2a7e-4a0f-9a55-0f6f0a3a1c01");
    private static readonly DateTimeOffset AssetNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(Meridian.Tests.TestHelpers.SharedEndpointGraph.EndpointTestApp App, string Root)> CreateFixedAssetAppAsync(
        UserPermission permissions = UserPermission.ManageLedgerReports, bool provisioned = true, DateOnly? closedThrough = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-fixed-assets-" + Guid.NewGuid().ToString("N"));
        var store = new FileRecurringJournalStore(Path.Combine(root, "recurring"));
        if (provisioned)
            await store.InitializeAsync();
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(AssetBook, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(AssetBook, "fund", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Fund book", "USD", AssetNow, AssetNow));
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(AssetNow);
        var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IRecurringJournalStore>(store);
            services.AddSingleton<IRecurringJournalPeriodAuthority>(new MonthlyPeriods(closedThrough));
            services.AddSingleton<IFixedAssetRegister>(new FileFixedAssetRegister(Path.Combine(root, "registers")));
            services.AddSingleton(ledger);
            services.AddSingleton(sp => new FixedAssetDepreciationService(sp.GetRequiredService<IFixedAssetRegister>(), store,
                sp.GetRequiredService<IRecurringJournalPeriodAuthority>(), Substitute.For<IManualJournalEntryDraftStore>(), ledger, clock));
        }, mapLedgerApi: true, currentUserPermissions: permissions);
        return (app, root);
    }

    private static RegisterFixedAssetRequest AssetRequest(DateOnly inService, DateOnly? depreciatedThrough = null, string currency = "USD",
        DepreciationMethod method = DepreciationMethod.StraightLine) => new("fund", AssetBook,
        new FixedAssetRecord(Guid.NewGuid(), "Server", currency, 36_000m, 0m, inService, 36, method, TotalUnits: 100), "evidence://invoice",
        DepreciatedThrough: depreciatedThrough);

    private static DepreciationScheduleInput DepreciationInput(DateOnly firstRun) => new("fund", AssetBook, "entity", RecurringJournalCadence.Monthly, firstRun,
        [new("policy", "retained://policy", "depreciation-policy", "Vault", AssetNow.AddDays(-9), "custodian", EvidenceVersion: 1)]);

    [Fact]
    public async Task FixedAssets_RegisterPreviewAndRetain_BindTheReviewedAmounts()
    {
        var (app, root) = await CreateFixedAssetAppAsync();
        await using var _ = app;
        try
        {
            var client = app.GetTestClient();
            (await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 1, 1), new(2026, 9, 30)), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            var input = DepreciationInput(new(2026, 11, 30));

            using var previewResponse = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationPreview, input, ServerJsonOptions);
            previewResponse.StatusCode.Should().Be(HttpStatusCode.OK, await previewResponse.Content.ReadAsStringAsync());
            var preview = (await previewResponse.Content.ReadFromJsonAsync<DepreciationPreviewDto>(ServerJsonOptions))!;

            // One run already due and the next twelve, all on month ends.
            preview.Runs.Should().HaveCount(13).And.OnlyContain(static run => run.EffectiveDate.AddDays(1).Day == 1);
            preview.Runs[0].Should().BeEquivalentTo(new { Amount = 2_000m, EarlierAmount = 1_000m, Blocker = (string?)null },
                "October was never charged and is not recorded, so it joins the first run");
            preview.Runs[1].Amount.Should().Be(1_000m);
            preview.Runs[2].PeriodMissing.Should().BeTrue("no 2027 period exists yet");
            preview.Runs[2].Amount.Should().Be(1_000m);

            // Another asset changes what the schedule would draft, so the review no longer holds.
            (await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 11, 1)), ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);
            var stale = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationSchedules, new RetainDepreciationScheduleRequest(input, preview.Fingerprint), ServerJsonOptions);
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await stale.Content.ReadAsStringAsync()).Should().Contain("DEPRECIATION_PREVIEW_STALE");

            preview = (await (await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationPreview, input, ServerJsonOptions))
                .Content.ReadFromJsonAsync<DepreciationPreviewDto>(ServerJsonOptions))!;
            preview.Runs[0].Amount.Should().Be(3_000m);
            var command = new RetainDepreciationScheduleRequest(input, preview.Fingerprint);
            var saved = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationSchedules, command, ServerJsonOptions);
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            var retried = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationSchedules, command, ServerJsonOptions);
            (await retried.Content.ReadAsStringAsync()).Should().Be(await saved.Content.ReadAsStringAsync());

            var second = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationPreview, DepreciationInput(new(2026, 12, 31)), ServerJsonOptions);
            second.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await second.Content.ReadAsStringAsync()).Should().Contain("already has a depreciation schedule");

            var workbench = (await client.GetFromJsonAsync<FixedAssetWorkbenchDto>(
                $"{UiApiRoutes.LedgerFixedAssetDepreciation}?fundProfileId=fund&ledgerBookId={AssetBook:D}", ServerJsonOptions))!;
            workbench.Schedules.Should().ContainSingle().Which.Should().BeEquivalentTo(new { CreatedBy = "ops-user", MonthEnd = true, EntityId = "entity" });
            workbench.Assets[0].Should().BeEquivalentTo(new { RecordedBefore = 9_000m, Posted = 0m, NetBookValue = 27_000m, Remaining = 27_000m });
            workbench.CanManage.Should().BeTrue();

            var otherBook = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationRun.Replace("{scheduleId}", Uri.EscapeDataString(preview.ScheduleId)),
                new RunDepreciationScheduleRequest("fund", Guid.NewGuid(), 1), ServerJsonOptions);
            otherBook.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FixedAssets_RefuseWhatWouldBlockEveryRun()
    {
        var (app, root) = await CreateFixedAssetAppAsync(closedThrough: new(2026, 10, 31));
        await using var _ = app;
        try
        {
            var client = app.GetTestClient();
            async Task<string> Refused(string route, object body)
            {
                var response = await client.PostAsJsonAsync(route, body, ServerJsonOptions);
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
                return await response.Content.ReadAsStringAsync();
            }

            (await Refused(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 11, 1), currency: "EUR"))).Should().Contain("not the book currency USD");
            (await Refused(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 11, 1), method: DepreciationMethod.UnitsOfProduction))).Should().Contain("units of production");
            (await Refused(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 11, 1)) with { LedgerBookId = Guid.NewGuid() })).Should().Contain("not found for this fund");
            (await Refused(UiApiRoutes.LedgerFixedAssetDepreciationPreview, DepreciationInput(new(2026, 11, 30)))).Should().Contain("Register at least one");
            (await Refused(UiApiRoutes.LedgerFixedAssetDepreciationPreview, DepreciationInput(new(2026, 11, 29)))).Should().Contain("last day of a month");

            // In service since January with nothing said about what is already recorded.
            (await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 1, 1)), ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);
            foreach (var (first, reason) in new[] { (new DateOnly(2026, 11, 30), "already depreciated through"), (new DateOnly(2026, 10, 31), "closed") })
            {
                var preview = (await (await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationPreview, DepreciationInput(first), ServerJsonOptions))
                    .Content.ReadFromJsonAsync<DepreciationPreviewDto>(ServerJsonOptions))!;
                preview.Runs[0].Blocker.Should().Contain(reason);
                var retain = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetDepreciationSchedules,
                    new RetainDepreciationScheduleRequest(DepreciationInput(first), preview.Fingerprint), ServerJsonOptions);
                retain.StatusCode.Should().Be(HttpStatusCode.Conflict);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FixedAssets_UnprovisionedHost_StillListsAssetsAndSaysWhoCanSetItUp()
    {
        foreach (var (permission, canSetUp) in new[] { (UserPermission.AdminMaintenance, true), (UserPermission.ViewLedgerReports, false) })
        {
            var (app, root) = await CreateFixedAssetAppAsync(permission, provisioned: false);
            await using var _ = app;
            try
            {
                var workbench = (await app.GetTestClient().GetFromJsonAsync<FixedAssetWorkbenchDto>(
                    $"{UiApiRoutes.LedgerFixedAssetDepreciation}?fundProfileId=fund&ledgerBookId={AssetBook:D}", ServerJsonOptions))!;
                workbench.SchedulingIssue.Should().Contain("not been provisioned");
                workbench.CanSetUpScheduling.Should().Be(canSetUp);
                workbench.CanManage.Should().BeFalse();
                if (!canSetUp)
                    (await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetRegister, AssetRequest(new(2026, 11, 1)), ServerJsonOptions))
                        .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }
    }

    /// <summary>
    /// The host maps these routes with plain camel-case options. The shared test app adds an enum converter,
    /// which hid that the browser's cadence, method and account-type names were refused in production.
    /// </summary>
    [Fact]
    public async Task FixedAssets_AndAccrualSchedules_AcceptEnumNames_WithTheHostsOwnJsonOptions()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-enum-names-" + Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFixedAssetRegister>(new FileFixedAssetRegister(root));
        builder.Services.AddSingleton<IRecurringJournalPeriodAuthority>(new MonthlyPeriods(null));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ManageLedgerReports;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
            await next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();

            using var asset = await client.PostAsJsonAsync(UiApiRoutes.LedgerFixedAssetRegister,
                AssetRequest(new(2026, 1, 1), method: DepreciationMethod.DecliningBalance), ServerJsonOptions);
            using var accrual = await client.PostAsJsonAsync(UiApiRoutes.LedgerAccrualSchedulePreview, AccrualInput(), ServerJsonOptions);

            asset.StatusCode.Should().Be(HttpStatusCode.OK, await asset.Content.ReadAsStringAsync());
            (await asset.Content.ReadAsStringAsync()).Should().Contain("\"DecliningBalance\"");
            accrual.StatusCode.Should().Be(HttpStatusCode.OK, await accrual.Content.ReadAsStringAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Calendar-month periods for 2026 only, closed through an optional date.</summary>
    private sealed class MonthlyPeriods(DateOnly? closedThrough) : IRecurringJournalPeriodAuthority
    {
        public Task<RecurringJournalPeriodState> ResolveAsync(RecurringJournalScope scope, DateOnly date, CancellationToken ct)
        {
            if (date.Year != 2026)
                throw new RecurringJournalPeriodMissingException();
            var start = new DateOnly(date.Year, date.Month, 1);
            var open = !(date <= closedThrough);
            return Task.FromResult(new RecurringJournalPeriodState($"{date:yyyy-MM}", 1, open, null, null, open ? null : "The period is closed.", start, start.AddMonths(1).AddDays(-1)));
        }
    }
}
