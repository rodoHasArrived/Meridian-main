using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The cross-domain obligation agenda route: each source is read only with its own permission and
/// scope, an unreadable source is reported rather than counted as zero, and reading never runs the
/// receipt queue (which would capture evidence and could open exceptions).
/// </summary>
public sealed class WorkstationObligationAgendaEndpointTests
{
    private static readonly Guid BookId = Guid.Parse("941d8a91-c293-4408-910d-d030447edbbb");
    private static readonly Guid EntityId = Guid.Parse("538da494-83da-487f-81fb-1278cb5a68a6");
    private static readonly DateOnly Date = new(2026, 11, 20);
    private static readonly BookReceiptScopeDto Scope = new("tenant-a", "company-a", BookId);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static BookReceiptRunDto RetainedRun() => new("retained-run", "book-receipts-v1", Scope, Date, "input-hash",
        [new BookReceiptQueueItemDto("coupon-1", Guid.NewGuid(), Guid.NewGuid(), "Synthetic 5% 2030", "Coupon", new DateOnly(2026, 11, 15),
            "USD", "PartiallyReceived", 100m, 60m, 0m, 40m, 5, null, null, true, [], [], [], [], [])],
        [new BookReceiptCoverageDto("Holdings", true)], new([], [], [], []), 1);

    [Fact]
    public async Task Ledger_reader_sees_retained_bond_income_and_every_other_source_is_reported_not_zero()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        queue.GetRunsAsync(Scope, Arg.Any<CancellationToken>()).Returns([RetainedRun()]);
        await using var app = await AppAsync(queue, permission: UserPermission.ViewLedgerReports);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20&ledgerBookId={BookId}", Json);

        agenda!.Status.Should().Be("Partial");
        var item = agenda.Items.Should().ContainSingle().Subject;
        (item.Source, item.ExpectedAmount, item.SettledAmount, item.OutstandingAmount, item.Attention)
            .Should().Be(("BondIncome", 100m, 60m, 40m, "PastDue"));
        Status(agenda, "BondIncome").Should().Be("Included");
        Status(agenda, "Loans").Should().Be("NotAuthorized");
        Status(agenda, "Dividends").Should().Be("NotAuthorized");
        Status(agenda, "Settlements").Should().Be("NoAuthority");
        Status(agenda, "Intercompany").Should().Be("NotConfigured");
        agenda.Totals.Should().ContainSingle().Which.OutstandingAmount.Should().Be(40m);
        _ = queue.DidNotReceive().RunAsync(Arg.Any<BookReceiptQueryDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_a_ledger_book_book_scoped_sources_ask_for_one_and_are_not_read()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, permission: UserPermission.ViewLedgerReports);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20", Json);

        Status(agenda!, "BondIncome").Should().Be("RequiresLedgerBook");
        Status(agenda!, "Intercompany").Should().Be("RequiresLedgerBook");
        Status(agenda!, "CapitalCalls").Should().Be("RequiresLedgerBook");
        agenda!.Items.Should().BeEmpty();
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("foreign-tenant", "company-a")]
    [InlineData("tenant-a", "foreign-company")]
    public async Task Foreign_book_is_reported_not_authorized_and_its_runs_are_not_read(string tenant, string company)
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, permission: UserPermission.ViewLedgerReports, ownerTenant: tenant, ownerCompany: company);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20&ledgerBookId={BookId}", Json);

        Status(agenda!, "BondIncome").Should().Be("NotAuthorized");
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Direct_lending_reader_gets_loan_rows_but_no_ledger_income()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        var lending = new InMemoryDirectLendingService();
        await using var app = await AppAsync(queue, services => services.AddSingleton<IDirectLendingService>(lending),
            permission: UserPermission.ViewDirectLending);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20&ledgerBookId={BookId}", Json);

        Status(agenda!, "Loans").Should().Be("Included", "an empty loan book is current, not unavailable");
        Status(agenda!, "BondIncome").Should().Be("NotAuthorized", "direct-lending authority does not grant ledger receipt authority");
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Direct_lending_manager_sees_capital_call_funding_from_posted_receipts_and_nothing_is_written()
    {
        var store = Substitute.For<IPrivateCapitalStore>();
        var capitalScope = new PrivateCapitalScopeDto("tenant-a", "company-a", EntityId.ToString("D"), "fund-a", BookId, "USD");
        var call = new PrivateCapitalCallDto("call-1", capitalScope, Guid.NewGuid().ToString("D"), new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 15), 100m, "Synthetic", "plan-hash",
            [new PrivateCapitalCallLineDto("call-1:inv-a", "commit-a", 1, "inv-a", "account-a", 100m, 500m, 400m)], "preparer", DateTimeOffset.UnixEpoch);
        store.ListCallsAsync(Arg.Any<PrivateCapitalScopeDto>(), Arg.Any<CancellationToken>()).Returns([call]);
        store.ListPostingReceiptsAsync(Arg.Any<PrivateCapitalScopeDto>(), Arg.Any<CancellationToken>()).Returns(
        [
            new PrivateCapitalPostingReceiptDto("issue-1", capitalScope, "commit-a", "call-1", "call-1:inv-a", "Issuance", 100m, Guid.NewGuid(), new DateOnly(2026, 11, 1)),
            new PrivateCapitalPostingReceiptDto("fund-1", capitalScope, "commit-a", "call-1", "call-1:inv-a", "Funding", 60m, Guid.NewGuid(), new DateOnly(2026, 11, 14), "receipt-1", "bank-1")
        ]);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(
            BookId, "fund-a", EntityId, FundStructureNodeKindDto.Entity, "Synthetic book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        await using var app = await AppAsync(Substitute.For<IBookReceiptQueueService>(), services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(new PrivateCapitalLifecycleService(store));
        }, permission: UserPermission.ManageDirectLending);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20&ledgerBookId={BookId}", Json);

        Status(agenda!, "CapitalCalls").Should().Be("Included");
        var item = agenda!.Items.Should().ContainSingle(row => row.Source == "CapitalCalls").Subject;
        (item.ExpectedAmount, item.SettledAmount, item.OutstandingAmount, item.SourceStatus, item.Attention)
            .Should().Be((100m, 60m, 40m, "PartiallyFunded", "PastDue"));
        item.DrillThrough.Should().Be($"/accounting/capital-calls?ledgerBookId={BookId:D}");
        await store.DidNotReceiveWithAnyArgs().SaveCallAsync(default!, default);
        await store.DidNotReceiveWithAnyArgs().SaveCommitmentDraftAsync(default!, default, default);
    }

    [Fact]
    public async Task Ledger_reader_without_direct_lending_authority_does_not_read_capital_calls()
    {
        var store = Substitute.For<IPrivateCapitalStore>();
        await using var app = await AppAsync(Substitute.For<IBookReceiptQueueService>(),
            services => services.AddSingleton(new PrivateCapitalLifecycleService(store)), permission: UserPermission.ViewLedgerReports);

        var agenda = await app.GetTestClient().GetFromJsonAsync<FinancialObligationAgendaDto>(
            $"{UiApiRoutes.WorkstationObligationAgenda}?asOf=2026-11-20&ledgerBookId={BookId}", Json);

        Status(agenda!, "CapitalCalls").Should().Be("NotAuthorized");
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("horizonDays=5000")]
    [InlineData("dueSoonDays=91")]
    [InlineData("ledgerBookId=00000000-0000-0000-0000-000000000000")]
    public async Task Out_of_range_windows_and_empty_books_are_rejected(string query)
    {
        await using var app = await AppAsync(Substitute.For<IBookReceiptQueueService>());
        (await app.GetTestClient().GetAsync($"{UiApiRoutes.WorkstationObligationAgenda}?{query}")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
    }

    private static string Status(FinancialObligationAgendaDto agenda, string source)
        => agenda.Sources.Single(row => row.Source == source).Status;

    private static async Task<WebApplication> AppAsync(IBookReceiptQueueService queue, Action<IServiceCollection>? services = null,
        UserPermission permission = UserPermission.ManageLedgerReports, bool scopedGrant = true,
        string ownerTenant = "tenant-a", string ownerCompany = "company-a", bool bookAuthority = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(queue);
        services?.Invoke(builder.Services);
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter(UiEndpoints.MutationRateLimitPolicy,
            limiter => { limiter.PermitLimit = 100; limiter.Window = TimeSpan.FromMinutes(1); }));
        var authorization = Substitute.For<IScopedAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(),
            Arg.Any<Guid?>(), Arg.Any<UserPermission>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var actor = callInfo.ArgAt<string>(0);
                var required = callInfo.ArgAt<UserPermission>(1);
                var kind = callInfo.ArgAt<AccessScopeKindDto>(2);
                var id = callInfo.ArgAt<Guid?>(3);
                return new ScopedAuthorizationDecisionDto(
                    scopedGrant && kind == AccessScopeKindDto.LegalEntity && id == EntityId,
                    actor, required, kind, id, "Synthetic scoped grant");
            });
        builder.Services.AddSingleton(authorization);
        if (bookAuthority)
        {
            var journals = Substitute.For<ILedgerJournalStore>();
            journals.GetLedgerBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(
                BookId, "fund-a", EntityId, FundStructureNodeKindDto.Entity, "Synthetic book", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync("fund-a", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("fund-a", ownerTenant, ownerCompany));
            builder.Services.AddSingleton(journals);
            builder.Services.AddSingleton(owners);
        }
        var app = builder.Build();
        app.UseRouting();
        app.Use(async (http, next) =>
        {
            http.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
            http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Scope.TenantId;
            http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Scope.CompanyId;
            await next(http);
        });
        app.UseRateLimiter();
        var group = app.MapGroup("/api/workstation");
        typeof(WorkstationEndpoints).GetMethod("MapObligationAgendaEndpoints", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [group, new JsonSerializerOptions(JsonSerializerDefaults.Web)]);
        await app.StartAsync();
        return app;
    }
}
