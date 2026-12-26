using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private async Task<WebApplication> EndpointAsync(UserPermission permission, bool owned = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        var scope = _subject.Scope;
        var accountId = scope.FundAccountId!.Value;
        var fund = scope.FundProfileId!;
        tenancy.ResolveAsync(fund, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund, _subject.TenantId, owned ? _subject.CompanyId : "foreign"));
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(accountId, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(
            accountId, AccountTypeDto.Custody, Guid.Parse(scope.EntityId!), Guid.Parse(fund), null, null,
            _subject.ExternalAccountId, "Synthetic custody", "USD", _subject.Institution, true, DateTimeOffset.UtcNow.AddYears(-1),
            null, null, null, null, null));
        var intake = Substitute.For<IStatementReconciliationIntakeAuthority>();
        intake.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns(args => _authority.Closed && !args.Arg<StatementReconciliationIntakeScopeRequest>().AllowClosedPeriodForRetainedWorkflow
                ? throw new InvalidOperationException("Period closed.") : _subject.Authorization().AccountingScope);
        builder.Services.AddSingleton(tenancy);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(intake);
        builder.Services.AddSingleton(OpenBatch());
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = _subject.CompanyId;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = _subject.TenantId;
            await next();
        });
        typeof(WorkstationEndpoints).GetMethod("MapFinancialImportBatchEndpoints", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [app.MapGroup("/api/workstation")]);
        await app.StartAsync();
        return app;
    }

    private FinancialBatchSource Source() => new(_subject.Scope.FundAccountId!.Value, _subject.Institution,
        _subject.ExternalAccountId, "broker", _subject.Start, _subject.End);

    [Theory]
    [InlineData(false, UserPermission.AdminMaintenance)]
    [InlineData(true, UserPermission.ViewLedgerReports)]
    public async Task HttpRequiresReconciliationPermissionsAndExactCompanyOwnership(bool owned, UserPermission permission)
    {
        await using var app = await EndpointAsync(permission, owned);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ReconciliationFinancialBatches,
            new FinancialBatchAction("Create", Source(), Guid.NewGuid()));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task HttpCreateUploadValidateInspectPublishAndReplayRetainExactAmountsAndRejectStaleWrites()
    {
        await using var app = await EndpointAsync(UserPermission.AdminMaintenance);
        var client = app.GetTestClient();
        const string route = UiApiRoutes.ReconciliationFinancialBatches;
        var id = Guid.NewGuid();
        var source = Source();
        var create = new FinancialBatchAction("Create", source, id);
        var response = await client.PostAsJsonAsync(route, create);
        response.EnsureSuccessStatusCode();
        var created = (await response.Content.ReadFromJsonAsync<FinancialImportBatch>())!;
        created.History.Single().Actor.Should().Be("operator");
        using var upload = new MultipartFormDataContent();
        upload.Add(new StringContent(JsonSerializer.Serialize(create with
        {
            Action = "Stage",
            Version = created.Version,
            SegmentStart = _subject.Start,
            SegmentEnd = _subject.End
        })), "batch");
        upload.Add(new ByteArrayContent(Csv("FUND-A,,0,0,-1,fee,2026-06-10,USD,FEE1").Content.ToArray()), "file", "fees.csv");
        var stagedResponse = await client.PostAsync(UiApiRoutes.ReconciliationFinancialSegments, upload);
        stagedResponse.EnsureSuccessStatusCode();
        var staged = (await stagedResponse.Content.ReadFromJsonAsync<FinancialImportBatch>())!;
        var validation = create with
        {
            Action = "Validate",
            Version = staged.Version,
            Controls =
            [
                new("USD", null, "9007199254740993.01", "9007199254740992.01", "Custodian p.2", Count: 1)
            ]
        };
        var rounded = validation with { Controls = [validation.Controls[0] with { Opening = "9007199254740993.010000000000001" }] };
        (await client.PostAsJsonAsync(route, rounded)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var assessedResponse = await client.PostAsJsonAsync(route, validation);
        assessedResponse.EnsureSuccessStatusCode();
        (await assessedResponse.Content.ReadAsStringAsync()).Should().Contain("\"9007199254740993.01\"");
        var assessed = (await assessedResponse.Content.ReadFromJsonAsync<FinancialImportBatch>())!;
        assessed.Status.Should().Be(FinancialBatchStatus.Complete);
        (await client.PostAsJsonAsync(route, validation)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var read = await client.PostAsJsonAsync(route, create with { Action = "Rows", Version = assessed.Version });
        (await read.Content.ReadFromJsonAsync<FinancialImportRowPage>())!.Rows.Single().Number.Should().Be(2);
        var publish = create with { Action = "Publish", Version = assessed.Version };
        _authority.Ingestion = (_, _) => throw new StatementSecurityMasterUnavailableException();
        var outage = await client.PostAsJsonAsync(route, publish);
        outage.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await outage.Content.ReadAsStringAsync()).Should().Contain("Security Master could not be read");
        _authority.Ingestion = Commit;
        var interrupted = await client.PostAsJsonAsync(route, create with { Action = "List" });
        publish = publish with { Version = (await interrupted.Content.ReadFromJsonAsync<FinancialImportBatch[]>())!.Single().Version };
        var published = await client.PostAsJsonAsync(route, publish);
        published.EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(route, publish)).EnsureSuccessStatusCode();
        _attempts.Should().ContainSingle();
        var list = await client.PostAsJsonAsync(route, create with { Action = "List" });
        var accepted = (await list.Content.ReadFromJsonAsync<FinancialImportBatch[]>())!.Single();
        accepted.Status.Should().Be(FinancialBatchStatus.Accepted);
        accepted.IsReadOnly.Should().BeFalse();
        _authority.Closed = true;
        var history = await client.PostAsJsonAsync(route, create with { Action = "List" });
        (await history.Content.ReadFromJsonAsync<FinancialImportBatch[]>())!.Single().IsReadOnly.Should().BeTrue();
        var closedRows = await client.PostAsJsonAsync(route, create with { Action = "Rows", Version = accepted.Version });
        (await closedRows.Content.ReadFromJsonAsync<FinancialImportRowPage>())!.Rows.Single().Number.Should().Be(2);
        (await client.PostAsJsonAsync(route, publish)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _authority.Bound = false;
        (await client.PostAsJsonAsync(route, create with { Action = "List" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
