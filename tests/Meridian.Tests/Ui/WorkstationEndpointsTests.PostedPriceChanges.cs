using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly string PriceChangesUrl =
        $"{UiApiRoutes.LedgerPostedPriceChanges}?fundProfileId=fund&ledgerBookId={AssetBook:D}&from=2026-07-01&to=2026-07-31";

    private static IManualJournalEntryDraftStore EmptyPriceJournals()
    {
        var drafts = Substitute.For<IManualJournalEntryDraftStore>();
        drafts.ListAsync(default!, default, default, default, default).ReturnsForAnyArgs([]);
        return drafts;
    }

    [Fact]
    public async Task PostedPriceChanges_Reader_CanCheckButNotAccept_AndTheReadIsScopedAndSavesNothing()
    {
        var drafts = EmptyPriceJournals();
        await using var app = await CreateAppAsync(services =>
                services.AddSingleton(new ValuationMarkCorrectionService(drafts, Substitute.For<IMarkPriceSource>())),
            mapLedgerApi: true, currentUserPermissions: UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();

        var response = await client.GetAsync(PriceChangesUrl);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var report = await response.Content.ReadFromJsonAsync(PostedPriceChangeJsonContext.Default.PostedPriceChangeReport);
        report!.CanReview.Should().BeFalse();
        report.IsComplete.Should().BeFalse("this host has no ledger to read the period states from");
        await drafts.Received(1).ListAsync("fund", AssetBook, Arg.Any<CancellationToken>(), "tenant-test", "tenant-test");
        await drafts.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);

        (await client.PostAsJsonAsync(UiApiRoutes.LedgerPostedPriceChangeReviews,
            new AcceptPostedPriceChangeRequest("fund", AssetBook, new(2026, 7, 15), new string('a', 64), "ok"),
            PostedPriceChangeJsonContext.Default.AcceptPostedPriceChangeRequest)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"{UiApiRoutes.LedgerPostedPriceChanges}?fundProfileId=fund&ledgerBookId={AssetBook:D}")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostedPriceChanges_WithoutAPriceSourceOrPermission_IsRefused_NotEmpty()
    {
        await using (var app = await CreateAppAsync(mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports))
            (await app.GetTestClient().GetAsync(PriceChangesUrl)).StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        await using (var app = await CreateAppAsync(mapLedgerApi: true, currentUserPermissions: UserPermission.ViewReporting))
            (await app.GetTestClient().GetAsync(PriceChangesUrl)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PostedPriceChanges_StoreFailure_IsUnavailable_AndDoesNotShowInternals()
    {
        var drafts = Substitute.For<IManualJournalEntryDraftStore>();
        drafts.ListAsync(default!, default, default, default, default).ReturnsForAnyArgs(
            Task.FromException<IReadOnlyList<ManualJournalEntryDraftDto>>(new IOException("/secret/path")));
        await using var app = await CreateAppAsync(services =>
                services.AddSingleton(new ValuationMarkCorrectionService(drafts, Substitute.For<IMarkPriceSource>())),
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports);

        var response = await app.GetTestClient().GetAsync(PriceChangesUrl);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("/secret/path");
    }

    [Fact]
    public async Task ResearchUsingPrice_NeedsStrategyAccess()
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ManageLedgerReports);

        (await app.GetTestClient().GetAsync($"{UiApiRoutes.WorkstationResearchUsingPrice}?symbol=SPY&date=2026-07-15")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }
}
