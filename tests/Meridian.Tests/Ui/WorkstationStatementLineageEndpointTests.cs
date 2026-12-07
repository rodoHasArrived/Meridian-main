using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// HTTP coverage for the read-only statement transaction lineage and history routes: ownership is
/// checked before a byte is parsed, and an owned account gets its lineage and a portable CSV history.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    private const string LineageCsv =
        "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId\n"
        + "external-alpha,EXAMPLE-EQUITY,100,10.00,-1005.00,BUY,2026-06-02,2026-06-04,USD,5.00,T-1\n";

    [Fact]
    public async Task StatementLineage_ForeignTenantAccount_IsRefusedBeforeParsing()
    {
        var root = LineageRoot();
        try
        {
            var connector = new RecordingFetchingStatementConnector();
            var importService = new StatementImportService(
                new StatementConnectorRegistry([connector]),
                new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root)),
                new EndpointStatementRunWorkflowService(),
                root);
            await using var app = await CreateAppAsync(
                services =>
                {
                    services.AddSingleton(importService);
                    RegisterStatementReportAuthority(services,
                        new FundProfileOwnership(StatementReportFundId.ToString("D"), "tenant-other", "company-other"));
                },
                currentUserPermissions: UserPermission.AdminMaintenance);
            using var content = BuildStatementReconciliationReportContent();

            var lineage = await app.GetTestClient().PostAsync(UiApiRoutes.ReconciliationStatementImportLineage, content);
            var history = await app.GetTestClient().GetAsync(HistoryRoute("external-alpha", "csv"));

            lineage.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            history.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            connector.ParseCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StatementLineage_OwnedAccount_ReturnsLineageAndPortableHistory()
    {
        var root = LineageRoot();
        try
        {
            var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root));
            var importService = new StatementImportService(
                new StatementConnectorRegistry([new CsvStatementConnector(catalog)]),
                catalog,
                new EndpointStatementRunWorkflowService(),
                root);
            await using var app = await CreateAppAsync(
                services =>
                {
                    services.AddSingleton(importService);
                    RegisterStatementReportAuthority(services);
                },
                currentUserPermissions: UserPermission.AdminMaintenance);
            using var content = BuildStatementReconciliationReportContent(connectorId: CsvStatementConnector.ConnectorId, source: LineageCsv);

            var lineage = await app.GetTestClient().PostAsync(UiApiRoutes.ReconciliationStatementImportLineage, content);
            var lineageBody = await lineage.Content.ReadAsStringAsync();
            var history = await app.GetTestClient().GetAsync(HistoryRoute("external-alpha", "csv"));
            var unbound = await app.GetTestClient().GetAsync(HistoryRoute("external-unbound", "json"));

            lineage.StatusCode.Should().Be(HttpStatusCode.OK, lineageBody);
            lineageBody.Should().Contain(StatementTransactionLineageReport.SchemaId).And.Contain("\"New\"");
            history.StatusCode.Should().Be(HttpStatusCode.OK);
            history.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
            (await history.Content.ReadAsStringAsync()).Should().StartWith("# schema=" + StatementTransactionHistory.SchemaId);
            unbound.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the external account must be bound to the fund account");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static string LineageRoot()
        => Path.Combine(Path.GetTempPath(), "meridian-statement-lineage", Guid.NewGuid().ToString("N"));

    private static string HistoryRoute(string externalAccountId, string format)
        => UiApiRoutes.ReconciliationStatementTransactionHistory
           + $"?fundAccountId={StatementReportAccountId:D}&sourceInstitution={Uri.EscapeDataString("Broker Alpha")}"
           + $"&externalAccountId={Uri.EscapeDataString(externalAccountId)}&format={format}";
}
