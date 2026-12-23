using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData("owner", HttpStatusCode.OK)]
    [InlineData("other-account", HttpStatusCode.Forbidden)]
    [InlineData("other-tenant", HttpStatusCode.Forbidden)]
    [InlineData("no-permission", HttpStatusCode.Forbidden)]
    public async Task BondHoldingsOverlap_ReadsHoldingsOnlyForTheAccountsOwner(string caller, HttpStatusCode expected)
    {
        var (book, account, bond) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var date = new DateOnly(2026, 1, 5);
        var reference = Substitute.For<IBondReferenceService>();
        reference.GetReferenceAsOfAsync(bond, date, Arg.Any<CancellationToken>()).Returns(new BondReferenceDto(bond, "Synthetic", "USD", "Alpha", null, "SYN", null, null, 1));
        var holdings = Substitute.For<IAccountBondHoldingsSource>();
        holdings.GetHoldingsAsync(account, date, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(new AccountBondHoldingsSnapshotDto(account, date, Guid.NewGuid(), new string('a', 64), "synthetic", []));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(book, OversightBook(book, account)));
            services.AddSingleton(OversightOwnership(new("oversight-fund", caller == "other-tenant" ? "foreign-tenant" : "tenant-test", "tenant-test")));
            services.AddSingleton<IBondHoldingsOverlapService>(new BondHoldingsOverlapService(reference, holdings));
        }, currentUserPermissions: caller == "no-permission" ? UserPermission.ViewMarketData : UserPermission.ViewLedgerReports, mapLedgerApi: true);

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(book, caller == "other-account" ? Guid.NewGuid() : account) + "/bond-holdings/overlap",
            new BondHoldingsOverlapRequest(date, new(2026, 1, 5, 18, 0, 0, TimeSpan.Zero), [bond]), BondWorkflowEndpointsTests.Transport);

        response.StatusCode.Should().Be(expected);
        if (expected == HttpStatusCode.OK)
            (await response.Content.ReadFromJsonAsync<BondHoldingsOverlapResult>(BondWorkflowEndpointsTests.Transport))!.HoldingsAsOf.Should().Be(date);
        else
            await holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default, default, default);
    }
}
