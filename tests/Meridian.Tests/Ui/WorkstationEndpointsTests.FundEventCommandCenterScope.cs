using System.Net;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task FundEventCommandCenterEndpoint_PassesTheSignedInTenantAndCompany()
    {
        var commandCenter = Substitute.For<IPrivateCapitalFundEventCommandCenterService>();
        await using var app = await CreateAppAsync(
            services => services.AddSingleton(commandCenter),
            currentUserPermissions: UserPermission.AdminMaintenance,
            currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha",
            mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(
            $"{UiApiRoutes.LedgerPrivateCapitalFundEventCommandCenter}?fundProfileId=fund-alpha&fundEventId=event-1");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await commandCenter.Received(1).GetCommandCenterAsync(
            "fund-alpha", null, "event-1", Arg.Any<CancellationToken>(), "tenant-alpha", "company-alpha");
    }
}
