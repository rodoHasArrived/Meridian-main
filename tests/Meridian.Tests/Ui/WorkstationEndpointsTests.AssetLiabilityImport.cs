using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task LiabilityCsv_FeedsAnAnalysisAndWarnsAboutARecordedPaymentWithoutChangingTheRun()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        var due = fixture.Date.AddYears(1);
        var store = Substitute.For<IAccountCashForecastStore>();
        var recorded = new AccountCashFlowDto("loan-1", "loan-1.v1", fixture.Scope.AccountId, fixture.Scope.BookId, AccountCashFlowStatus.Expected,
            "LoanPayment", -110m, "USD", due, due, due, null!);
        store.GetHistoryAsync(fixture.Scope, Arg.Any<CancellationToken>()).Returns([new AccountCashForecastSnapshotDto("s", "h", "v",
            new("r", fixture.Scope, fixture.Date, due, null, null, [recorded], [], DateTimeOffset.UtcNow), null, null, null, null, null, false, null!, [])]);
        await using var app = await CreateAppAsync(services => { fixture.Configure(services); services.AddSingleton(store); },
            currentUserPermissions: UserPermission.ViewLedgerReports, currentUserTenantId: fixture.Scope.TenantId,
            currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var transport = BondWorkflowEndpointsTests.Transport;

        using var response = await client.PostAsJsonAsync(fixture.Route + "/asset-liability-profile-import", new AlmLiabilityCsvImportRequest(
            $"paymentDate,currency,amount,basis\n{due:yyyy-MM-dd},USD,110.00,Contractual", "p", "Loans", "v1", "Synthetic bank"), transport);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var imported = (await response.Content.ReadFromJsonAsync<AlmLiabilityCsvImportResult>(transport))!;
        imported.FinancingCheck!.Matches.Single().Strength.Should().Be(AlmFinancingMatchStrength.Likely);

        var request = new AssetLiabilityAnalysisRequest(fixture.Context, imported.Profile, [new("USD", 0m, "synthetic statement")], null, due) { RunId = "csv-run" };
        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request, transport);
        analyzed.StatusCode.Should().Be(HttpStatusCode.OK, await analyzed.Content.ReadAsStringAsync());
        var before = await client.GetStringAsync(fixture.Route + "/asset-liability/csv-run");
        var check = (await client.GetFromJsonAsync<AlmFinancingCheckDto>(fixture.Route + "/asset-liability/csv-run/financing-check", transport))!;
        check.Matches.Single().RecordId.Should().Be("loan-1");
        (await client.GetStringAsync(fixture.Route + "/asset-liability/csv-run")).Should().Be(before).And.NotContain("loan-1");
        (await client.GetAsync(fixture.Route + "/asset-liability/missing/financing-check")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var elsewhere = fixture.Route.Replace(fixture.Scope.AccountId, Guid.NewGuid().ToString("D"), StringComparison.OrdinalIgnoreCase);
        (await client.GetAsync(elsewhere + "/asset-liability/csv-run/financing-check")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
