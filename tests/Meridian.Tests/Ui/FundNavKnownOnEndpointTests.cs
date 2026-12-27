using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>GET /api/fund-structure/nav-known-on: dates, company ownership and who may see the journals.</summary>
public sealed class FundNavKnownOnEndpointTests
{
    private const string Fund = "fund-alpha";
    private const string Query = "/api/fund-structure/nav-known-on?fundProfileId=fund-alpha&navDate=2026-11-30&knownOn=2026-12-05";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("&navDate=2026-11-30")]
    [InlineData("&knownOn=2026-12-05")]
    [InlineData("&navDate=2026-11-31&knownOn=2026-12-05")]
    [InlineData("&navDate=2026-11-30T00:00:00Z&knownOn=2026-12-05")]
    public async Task MissingOrMalformedDates_AreRefusedRatherThanDefaulted(string dates)
    {
        await using var app = await CreateAppAsync(UserPermission.AdminMaintenance);

        var response = await app.GetTestClient().GetAsync("/api/fund-structure/nav-known-on?fundProfileId=" + Fund + dates);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("tenant-a", "company-a", HttpStatusCode.OK)]
    [InlineData("tenant-a", null, HttpStatusCode.OK)]
    [InlineData("tenant-a", "company-b", HttpStatusCode.Forbidden)]
    [InlineData("tenant-b", "company-a", HttpStatusCode.Forbidden)]
    public async Task AFundHeldByAnotherTenantOrCompany_IsForbidden(string ownerTenant, string? ownerCompany, HttpStatusCode expected)
    {
        await using var app = await CreateAppAsync(UserPermission.AdminMaintenance, new FundProfileOwnership(Fund, ownerTenant, ownerCompany));

        var response = await app.GetTestClient().GetAsync(Query);

        response.StatusCode.Should().Be(expected);
        if (expected == HttpStatusCode.Forbidden)
        {
            (await response.Content.ReadAsStringAsync()).Should().NotContain("late fee");
        }
    }

    [Theory]
    [InlineData(UserPermission.ManageFundStructure, false)]
    [InlineData(UserPermission.ManageFundStructure | UserPermission.ViewLedgerReports, true)]
    [InlineData(UserPermission.ManageDirectLending, true)]
    [InlineData(UserPermission.AdminMaintenance, true)]
    public async Task TheJournalsNeedLedgerReadAccess_TheFiguresAndCountDoNot(UserPermission permissions, bool seesJournals)
    {
        await using var app = await CreateAppAsync(permissions);

        var response = await app.GetTestClient().GetAsync(Query);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Contains("late fee", StringComparison.Ordinal).Should().Be(seesJournals);
        var result = JsonSerializer.Deserialize<FundNavKnownOnDto>(body, JsonOptions)!;
        result.Comparison.Lines.Single(static line => line.IsTotal).Change.Should().Be(5m);
        result.LateJournalCount.Should().Be(1);
        result.LateJournalsWithheld.Should().Be(!seesJournals);
    }

    [Fact]
    public async Task AdminCannotObtainHistoricalFiguresFromTransactionStartTimes()
    {
        await using var app = await CreateAppAsync(UserPermission.AdminMaintenance, provesCommitVisibility: false);
        var response = await app.GetTestClient().GetAsync(Query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("late fee");
        var result = JsonSerializer.Deserialize<FundNavKnownOnDto>(body, JsonOptions)!;
        result.Comparison.Reason.Should().Contain("committed by the cutoff");
        result.Comparison.Lines.Should().BeEmpty();
        result.LateJournalCount.Should().BeNull();
        result.LateJournals.Should().BeEmpty();
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions, FundProfileOwnership? owner = null,
        bool provesCommitVisibility = true)
    {
        var navDay = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(Guid.NewGuid(), Fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Primary book", "USD", navDay, navDay);
        var store = Substitute.For<ILedgerJournalStore>();
        store.StampsRecordingTime.Returns(true);
        store.ProvesCommitVisibility.Returns(provesCommitVisibility);
        store.ListLedgerBooksAsync(Fund, ct: Arg.Any<CancellationToken>()).ReturnsForAnyArgs([book]);
        store.QueryAsync(default!, default).ReturnsForAnyArgs(
            [Record("opening", 100m, 1, navDay, navDay), Record("late fee", 5m, 2, navDay, navDay.AddDays(10))]);
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.ResolveAsync(Fund, Arg.Any<CancellationToken>()).Returns(owner);
        var securityMaster = new Meridian.Application.SecurityMaster.NullSecurityMasterQueryService();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new FundOperationsWorkspaceReadService(new InMemoryFundAccountService(), new StrategyRunStore(),
            new PortfolioReadService(), new NavAttributionService(securityMaster), new ReportGenerationService(securityMaster),
            ledgerJournalStore: store));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "nav-reader";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-a";
            await next(context);
        });
        app.MapFundStructureEndpoints(JsonOptions);
        await app.StartAsync();
        return app;
    }

    private static LedgerJournalEntryRecord Record(string description, decimal amount, long sequence, DateTimeOffset at, DateTimeOffset recordedAt)
    {
        var id = Guid.NewGuid();
        return new(new JournalEntry(id, at, description,
            [
                new(Guid.NewGuid(), id, at, new("Assets:Cash", LedgerAccountType.Asset), amount, 0m, description),
                new(Guid.NewGuid(), id, at, new("Equity:Capital", LedgerAccountType.Equity), 0m, amount, description)
            ]), Guid.NewGuid(), Guid.NewGuid(), null, null, sequence, recordedAt);
    }
}
