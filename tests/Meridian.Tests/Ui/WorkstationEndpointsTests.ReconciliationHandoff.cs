using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData(UserPermission.ModifySecurityMaster, true)]
    [InlineData(UserPermission.ViewSecurityMaster, false)]
    public async Task ReconciliationHandoff_uses_company_operators_and_authenticated_actor(UserPermission permission, bool canAssign)
    {
        var store = Substitute.For<IUserAccountStore>();
        var hash = PasswordHashing.HashPassword("test");
        store.LoadAccounts().Returns(new UserAccountConfig[]
        {
            new("trading-ops", hash, UserRole.Admin, CompanyId: TestReconciliationQueueScope.CompanyId),
            new("other-company", hash, UserRole.Admin, CompanyId: "other")
        });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            services.AddSingleton(new UserProfileRegistry(null, store, TenantScopeEnforcementOptions.FailClosed));
        }, currentUserPermissions: permission);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        const string breakId = "break-handoff";
        await repository.CreateIfMissingAsync(TestReconciliationQueueScope, BuildBreakQueueItem(breakId, null));
        var client = app.GetTestClient();
        var detail = await client.GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationBreakQueueById, "breakId", breakId), ServerJsonOptions);
        detail.Should().NotBeNull();
        var route = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationBreakAssign, "breakId", breakId);
        var command = new ReconciliationCaseworkCommand(breakId, ReconciliationCaseworkAction.Assign, "browser-spoof",
            "route-command", "route-correlation", "browser", detail!.Version, Reason: "Settlement", Assignee: "trading-ops")
        {
            Handoff = new("Trading Ops", new DateOnly(2027, 1, 20), "Check the wire.")
        };
        if (!canAssign)
        {
            detail.AssignmentOperators.Should().BeNull();
            (await client.PostAsJsonAsync(route, command, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            return;
        }

        detail.AssignmentOperators.Should().Equal("trading-ops");
        var refused = await client.PostAsJsonAsync(route, command with { Assignee = "other-company" }, ServerJsonOptions);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(route, command, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);
        var retained = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
        retained.AssignedTo.Should().Be("trading-ops");
        retained.Team.Should().Be("Trading Ops");
        retained.FollowUpDueDate.Should().Be(new DateOnly(2027, 1, 20));
        retained.Comments.Should().ContainSingle(comment => comment.AuthorId == "ops-user");
        retained.AssignmentOperators.Should().BeNull();
    }
}
