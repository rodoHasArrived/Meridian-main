using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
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

public sealed class WorkstationBookReceiptEndpointTests
{
    private static readonly Guid BookId = Guid.Parse("941d8a91-c293-4408-910d-d030447edbbb");
    private static readonly Guid EntityId = Guid.Parse("538da494-83da-487f-81fb-1278cb5a68a6");
    private static readonly DateOnly Date = new(2026, 11, 20);
    private static readonly BookReceiptScopeDto Scope = new("tenant-a", "company-a", BookId);
    private static readonly BookReceiptRunDto Run = new("retained-run", "book-receipts-v1", Scope, Date,
        "input-hash", [], [], new([], [], [], []));

    [Fact]
    public async Task Run_derives_scope_from_authenticated_book_and_reads_never_capture()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        BookReceiptQueryDto? actual = null;
        queue.RunAsync(Arg.Any<BookReceiptQueryDto>(), Arg.Any<CancellationToken>()).Returns(Run).AndDoes(callInfo => { var query = callInfo.ArgAt<BookReceiptQueryDto>(0); actual = query; });
        queue.GetRunsAsync(Scope, Arg.Any<CancellationToken>()).Returns([Run]);
        queue.GetRunAsync(Scope, Run.RunId, Arg.Any<CancellationToken>()).Returns(Run);
        await using var app = await AppAsync(queue);
        var client = app.GetTestClient();
        var created = await client.PostAsJsonAsync(UiApiRoutes.WorkstationBookReceiptRuns,
            new { ledgerBookId = BookId, asOfDate = Date, tenantId = "forged", companyId = "forged" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(new BookReceiptQueryDto(Scope, Date), actual);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        var replay = await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}/{Run.RunId}?ledgerBookId={BookId}");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var filtered = await client.GetFromJsonAsync<BookReceiptRunDto[]>($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}&asOfDate=2026-11-19");
        Assert.Empty(filtered!);
        _ = queue.Received(1).RunAsync(Arg.Any<BookReceiptQueryDto>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("foreign-tenant", "company-a")]
    [InlineData("tenant-a", "foreign-company")]
    public async Task Foreign_book_is_denied_before_loading_or_capturing_evidence(string tenant, string company)
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, ownerTenant: tenant, ownerCompany: company);
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(UiApiRoutes.WorkstationBookReceiptRuns,
            new { ledgerBookId = BookId, asOfDate = Date })).StatusCode);
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Global_ledger_permission_cannot_read_or_run_an_unassigned_entity_book()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, scopedGrant: false);
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(UiApiRoutes.WorkstationBookReceiptRuns,
            new { ledgerBookId = BookId, asOfDate = Date })).StatusCode);
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Report_viewer_can_replay_but_cannot_run_or_mutate_exceptions()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        queue.GetRunsAsync(Scope, Arg.Any<CancellationToken>()).Returns([Run]);
        await using var app = await AppAsync(queue, permission: UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(UiApiRoutes.WorkstationBookReceiptRuns,
            new { ledgerBookId = BookId, asOfDate = Date })).StatusCode);
        _ = queue.DidNotReceive().RunAsync(Arg.Any<BookReceiptQueryDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Direct_lending_authority_does_not_grant_ledger_receipt_authority()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, permission: UserPermission.ManageDirectLending);
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(UiApiRoutes.WorkstationBookReceiptRuns,
            new { ledgerBookId = BookId, asOfDate = Date })).StatusCode);
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_book_authority_is_unavailable_and_not_an_empty_queue()
    {
        var queue = Substitute.For<IBookReceiptQueueService>();
        await using var app = await AppAsync(queue, bookAuthority: false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.GetTestClient().GetAsync(
            $"{UiApiRoutes.WorkstationBookReceiptRuns}?ledgerBookId={BookId}")).StatusCode);
        queue.ReceivedCalls().Should().BeEmpty();
    }

    private static async Task<WebApplication> AppAsync(IBookReceiptQueueService queue,
        UserPermission permission = UserPermission.ManageLedgerReports, bool scopedGrant = true,
        string ownerTenant = "tenant-a", string ownerCompany = "company-a", bool bookAuthority = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(queue);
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
        typeof(WorkstationEndpoints).GetMethod("MapBookReceiptQueueEndpoints", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [group, new JsonSerializerOptions(JsonSerializerDefaults.Web)]);
        await app.StartAsync();
        return app;
    }
}
