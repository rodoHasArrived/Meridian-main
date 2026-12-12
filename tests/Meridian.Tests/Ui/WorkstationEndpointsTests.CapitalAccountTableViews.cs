using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Testing;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string CapitalCurrencyViewsPath = "/api/workstation/tables/capital-account-currency-roll-forward/views";

    [Theory]
    [InlineData(UserPermission.AdminMaintenance)]
    [InlineData(UserPermission.ManageDirectLending)]
    public async Task CapitalCurrencyViews_EitherWorkbenchPermissionCanSaveAndReload(UserPermission permission)
    {
        using var root = TestArtifactDirectory.Create("capital-currency-views");
        var store = new FileFinancialRecordExplorerSavedViewStore(root.RootPath,
            NullLogger<FileFinancialRecordExplorerSavedViewStore>.Instance);
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IFinancialRecordExplorerSavedViewStore>(store),
            currentUserPermissions: permission);
        using var client = app.GetTestClient();
        var request = new WorkstationTableViewSaveRequest("USD balances", "USD", ["currency", "ending"], "compact");

        using var save = await client.PostAsJsonAsync(CapitalCurrencyViewsPath, request);
        save.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await save.Content.ReadFromJsonAsync<WorkstationTableViewDto>();
        saved.Should().NotBeNull();

        var views = await client.GetFromJsonAsync<WorkstationTableViewDto[]>(CapitalCurrencyViewsPath);
        var view = views.Should().ContainSingle().Which;
        view.ViewId.Should().Be(saved!.ViewId);
        view.SearchText.Should().Be(request.SearchText);
        view.ColumnIds.Should().Equal(request.ColumnIds);
    }

    [Theory]
    [InlineData(UserPermission.None)]
    [InlineData(UserPermission.ViewDirectLending)]
    [InlineData(UserPermission.ViewLedgerReports)]
    [InlineData(UserPermission.ManageLedgerReports)]
    public async Task CapitalCurrencyViews_WithoutWorkbenchPermissionDeniedBeforeStoreAccess(UserPermission permission)
    {
        var store = Substitute.For<IFinancialRecordExplorerSavedViewStore>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(store),
            currentUserPermissions: permission);
        using var client = app.GetTestClient();

        using var load = await client.GetAsync(CapitalCurrencyViewsPath);
        using var save = await client.PostAsJsonAsync(CapitalCurrencyViewsPath,
            new WorkstationTableViewSaveRequest("USD balances", "USD", ["currency", "ending"], "compact"));

        load.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        save.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.ReceivedCalls().Should().BeEmpty();
    }
}
