using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task StatementInbox_BindsReviewToRetainedFileAccountAndPeriod_AndReplaysOneRun()
    {
        var root = Directory.CreateTempSubdirectory("meridian-inbox-");
        try
        {
            await ExerciseInboxAsync(root);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task ExerciseInboxAsync(DirectoryInfo root)
    {
        var inbox = new StatementInbox(root.FullName, null);
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root.FullName));
        var statements = new JsonCanonicalStatementStore(root.FullName, new AtomicFileWriterAdapter());
        var runs = StatementRunWorkflowService.CreateEphemeralForTesting(statements,
            new JsonReconciliationCaseStore(root.FullName, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(root.FullName, new AtomicFileWriterAdapter()),
            new CsvBrokerStatementService(statements),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()));
        var intake = new RecordingStatementReconciliationIntakeAuthority();
        var imports = new StatementImportService(new StatementConnectorRegistry([new CsvStatementConnector(catalog)]),
            catalog, runs, root.FullName);
        var workflow = new StatementReconciliationReportWorkflowService(imports, new EndpointStatementEvidenceRetainer(),
            runs, root.FullName, logger: null, breakQueue: null, intakeAuthority: intake);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(inbox);
            services.AddSingleton(catalog);
            services.AddSingleton(workflow);
            services.AddSingleton(imports);
            services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
            RegisterStatementReportAuthority(services);
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.ManageDirectLending);
        var account = await app.Services.GetRequiredService<IAccountQueryService>().GetAccountAsync(StatementReportAccountId);
        var scope = StatementInbox.Scope(account!, "tenant-test", "tenant-test");
        var bytes = Encoding.UTF8.GetBytes("account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n" +
            "ACCOUNT-ALLOWED,ONE,1,10,0,position,2026-06-30,USD");
        var id = Sha256Digest.Compute(bytes);
        await inbox.RetainAsync(scope, new(id, "june", "Local", StatementMappingProfileRegistry.CanonicalCsvV1ProfileId,
            DateTimeOffset.UtcNow, "custody", "operator"), bytes, CancellationToken.None);
        using var client = app.GetTestClient();
        static string Url(Guid accountId) =>
            UiApiRoutes.ReconciliationStatementInbox.Replace("{accountId:guid}", accountId.ToString("D"), StringComparison.Ordinal);
        var list = Url(StatementReportAccountId);
        using var denied = await client.GetAsync(Url(Guid.NewGuid()));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var view = await client.GetFromJsonAsync<StatementInboxView>(list, ServerJsonOptions);
        view!.Items.Should().ContainSingle().Which.Id.Should().Be(id);

        MultipartFormDataContent Delivery(string? reviewId = null, string end = "2026-06-30")
        {
            var content = new MultipartFormDataContent();
            content.Add(new StringContent(id), "deliveryId");
            content.Add(new StringContent("custodian"), "sourceKind");
            content.Add(new StringContent("Broker Alpha"), "sourceInstitution");
            content.Add(new StringContent(StatementReportAccountId.ToString("D")), "fundAccountId");
            content.Add(new StringContent("ACCOUNT-ALLOWED"), "externalAccountId");
            content.Add(new StringContent("2026-06-01"), "periodStart");
            content.Add(new StringContent(end), "periodEnd");
            if (reviewId is not null)
                content.Add(new StringContent(reviewId), "reviewId");
            return content;
        }
        using var wrongPeriod = Delivery(end: "2026-06-29");
        using var outOfRange = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportPreview, wrongPeriod);
        outOfRange.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var mixed = Delivery();
        mixed.Add(new ByteArrayContent(bytes), "file", "other.csv");
        using var rejected = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportPreview, mixed);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var unreviewed = Delivery();
        using var refused = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportCommit, unreviewed);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var first = Delivery();
        using var response = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportPreview, first);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var preview = await response.Content.ReadFromJsonAsync<StatementImportPreviewDto>(ServerJsonOptions);
        preview!.ReviewId.Should().NotBeNullOrWhiteSpace();
        intake.PublishCount.Should().Be(0);

        async Task<string> CommitAsync()
        {
            using var content = Delivery(preview.ReviewId);
            using var receipt = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportCommit, content);
            receipt.StatusCode.Should().Be(HttpStatusCode.OK, await receipt.Content.ReadAsStringAsync());
            return (await receipt.Content.ReadFromJsonAsync<StatementImportCommitResultDto>(ServerJsonOptions))!.RunId;
        }
        var result = await CommitAsync();
        (await CommitAsync()).Should().Be(result);
        intake.PublishCount.Should().Be(1);
        var after = await client.GetFromJsonAsync<StatementInboxView>(list, ServerJsonOptions);
        after!.Items.Should().ContainSingle().Which.RunId.Should().Be(result);
    }
}
