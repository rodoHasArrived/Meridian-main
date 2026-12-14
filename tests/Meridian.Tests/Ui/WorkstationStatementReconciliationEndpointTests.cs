using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Shared.Evidence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly Guid StatementReportAccountId =
        Guid.Parse("8c5224d3-95d5-493f-a8c5-7272f8c49c14");
    private static readonly Guid StatementReportFundId =
        Guid.Parse("b581a990-d754-464c-8408-d18ae3f1621c");
    private static readonly Guid StatementReportLedgerBookId =
        Guid.Parse("287a2b1c-f05e-4ddf-a988-19ea3c812498");
    private static readonly Guid StatementReportPeriodId =
        Guid.Parse("e56a2c52-23cb-4d14-bda3-b91e9ce810a0");
    private static readonly Guid StatementReportOperationsWorkflowId =
        Guid.Parse("1dca2044-cdbf-4bc4-92c6-d1e23770fd39");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatementImportAccounts_OnlyListsActiveAuthorizedAccounts(bool foreignOwner)
    {
        await using var app = await CreateAppAsync(services => RegisterStatementReportAuthority(
            services, foreignOwner ? new FundProfileOwnership(StatementReportFundId.ToString("D"), "other", "other") : null));
        var accounts = await app.GetTestClient().GetFromJsonAsync<StatementImportAccountDto[]>(
            UiApiRoutes.ReconciliationStatementImportAccounts, ServerJsonOptions);
        if (foreignOwner)
            accounts.Should().BeEmpty();
        else
            accounts.Should().Equal(new StatementImportAccountDto(StatementReportAccountId, "ACCOUNT-ALLOWED", "Broker Alpha"));
    }

    [Fact]
    public async Task StatementImportQuarantine_RequiresScopedConfirmationAndDoesNotPublishIncompleteEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-statement-quarantine-{Guid.NewGuid():N}");
        try
        {
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root));
            var runs = new EndpointStatementRunWorkflowService();
            var imports = new StatementImportService(new StatementConnectorRegistry([new CsvStatementConnector(catalog)]),
                catalog, runs, root);
            var workflow = new StatementReconciliationReportWorkflowService(imports,
                new EndpointStatementEvidenceRetainer(), runs, root, logger: null, breakQueue: null, intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton(imports);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            var client = app.GetTestClient();
            const string source = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
                + "external-alpha,ONE,1,10,0,position,2026-06-30,USD\n"
                + "external-alpha,TWO,1,10,0,position,bad-date,USD";
            using var first = BuildStatementReconciliationReportContent(connectorId: CsvStatementConnector.ConnectorId, source: source);
            using var response = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportPreview, first);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var preview = await response.Content.ReadFromJsonAsync<StatementImportPreviewDto>(ServerJsonOptions);
            preview!.QuarantinedRows.Should().Equal(3);
            using var commit = BuildStatementReconciliationReportContent(connectorId: CsvStatementConnector.ConnectorId, source: source);
            commit.Add(new StringContent(preview.ReviewId!), "reviewId");
            commit.Add(new StringContent(preview.QuarantineToken!), "quarantineToken");
            using var receipt = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportCommit, commit);
            receipt.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = await receipt.Content.ReadFromJsonAsync<StatementImportCommitResultDto>(ServerJsonOptions);
            result!.Status.Should().Be("Quarantined");
            result.RecordCount.Should().Be(1);
            result.OperationsWorkflowId.Should().BeNull();
            result.StatementReconciliationReportWorkflowId.Should().BeNull();
            intake.PublishCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementImportCommit_ShouldDelegateToCanonicalIntakeAuthority()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "meridian-statement-import-authority-endpoint",
            Guid.NewGuid().ToString("N"));
        try
        {
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(
                new EndpointStatementImportService(),
                new EndpointStatementEvidenceRetainer(),
                new EndpointStatementRunWorkflowService(),
                root,
                logger: null,
                breakQueue: null,
                intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            using var content = BuildStatementReconciliationReportContent();

            var response = await app.GetTestClient().PostAsync(
                UiApiRoutes.ReconciliationStatementImportCommit,
                content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = await response.Content.ReadFromJsonAsync<StatementImportCommitResultDto>(
                ServerJsonOptions);
            result.Should().NotBeNull();
            result!.StatementReconciliationReportWorkflowId.Should().StartWith(
                "statement-reconciliation-report-");
            result.OperationsWorkflowId.Should().Be(StatementReportOperationsWorkflowId);
            result.AccountingScope.Should().BeEquivalentTo(
                new StatementReconciliationAccountingScopeDto(
                    StatementReportFundId.ToString("D"),
                    StatementReportLedgerBookId,
                    StatementReportPeriodId,
                    new DateOnly(2026, 6, 30)));
            result.EvidenceWorkbenchRoute.Should().Be(
                "/reporting/evidence?subjectKind=statement-run&subjectId=statement-run-endpoint&documentClassification=Statement");
            intake.ResolveCount.Should().Be(1);
            intake.PublishCount.Should().Be(1);
            intake.LastTenantId.Should().Be("tenant-test");
            intake.LastCompanyId.Should().Be("tenant-test");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementReconciliationReport_ShouldCompleteAndServeRetainedArtifact()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-statement-reconciliation-report-endpoint", Guid.NewGuid().ToString("N"));
        try
        {
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(
                new EndpointStatementImportService(),
                new EndpointStatementEvidenceRetainer(),
                new EndpointStatementRunWorkflowService(),
                root,
                logger: null,
                breakQueue: null,
                intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            var client = app.GetTestClient();
            using var content = BuildStatementReconciliationReportContent();

            var response = await client.PostAsync(UiApiRoutes.ReconciliationStatementReconciliationReport, content);

            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var result = await response.Content.ReadFromJsonAsync<StatementReconciliationReportWorkflowDto>(ServerJsonOptions);
            result.Should().NotBeNull();
            result!.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Completed);
            result.TenantId.Should().Be("tenant-test");
            result.RetainedArtifacts.Should().HaveCount(2);

            var status = await client.GetFromJsonAsync<StatementReconciliationReportWorkflowDto>(
                result.StatusRoute,
                ServerJsonOptions);
            status!.WorkflowId.Should().Be(result.WorkflowId);
            var artifactResponse = await client.GetAsync(result.RetainedArtifacts[0].DownloadRoute);
            artifactResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            (await artifactResponse.Content.ReadAsStringAsync()).Should().Contain(result.WorkflowId);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("statement.bai")]
    [InlineData("statement.bai2")]
    [InlineData("statement.camt")]
    [InlineData("statement.053")]
    public async Task MapWorkstationEndpoints_StatementReconciliationReport_ShouldAcceptRegisteredConnectorExtensions(string fileName)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-statement-connector-extension", Guid.NewGuid().ToString("N"));
        try
        {
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(
                new EndpointStatementImportService(),
                new EndpointStatementEvidenceRetainer(),
                new EndpointStatementRunWorkflowService(),
                root,
                logger: null,
                breakQueue: null,
                intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            using var content = BuildStatementReconciliationReportContent(fileName);

            var response = await app.GetTestClient().PostAsync(UiApiRoutes.ReconciliationStatementReconciliationReport, content);

            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CamtSelectorsRemainDistinctThroughRetainedReportIntake()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-statement-select-{Guid.NewGuid():N}");
        try
        {
            var imports = new EndpointStatementImportService();
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(imports,
                new EndpointStatementEvidenceRetainer(), new EndpointStatementRunWorkflowService(),
                root, logger: null, breakQueue: null, intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            var client = app.GetTestClient();
            var workflowIds = new List<string>();
            foreach (var selector in new[] { "selector-A", "selector-B", "selector-A" })
            {
                using var content = BuildStatementReconciliationReportContent("delivery.053");
                content.Add(new StringContent(selector), "statementSelector");
                using var response = await client.PostAsync(UiApiRoutes.ReconciliationStatementImportCommit, content);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                var result = await response.Content.ReadFromJsonAsync<StatementImportCommitResultDto>(ServerJsonOptions);
                workflowIds.Add(result!.StatementReconciliationReportWorkflowId!);
            }
            imports.Selectors.Should().Equal("selector-A", "selector-B");
            workflowIds[1].Should().NotBe(workflowIds[0]);
            workflowIds[2].Should().Be(workflowIds[0]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapWorkstationEndpoints_CamtMixedAccountsFailBeforeSourceRetention(bool report)
    {
        var root = Directory.CreateTempSubdirectory("meridian-camt-ownership-");
        try
        {
            var imports = new ServiceCollection();
            imports.AddStatementReconciliationServices(root.FullName);
            using var provider = imports.BuildServiceProvider();
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(
                provider.GetRequiredService<IStatementImportCommitService>(), new EndpointStatementEvidenceRetainer(),
                new EndpointStatementRunWorkflowService(), root.FullName, logger: null, breakQueue: null, intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(services);
            });
            using var content = BuildStatementReconciliationReportContent("delivery.xml", "camt053", """
                <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.02"><BkToCstmrStmt>
                  <Stmt><Acct><Id><Othr><Id>external-alpha</Id></Othr></Id></Acct></Stmt>
                  <Stmt><Acct><Id><Othr><Id>other-account</Id></Othr></Id></Acct></Stmt>
                </BkToCstmrStmt></Document>
                """);
            using var response = await app.GetTestClient().PostAsync(report
                ? UiApiRoutes.ReconciliationStatementReconciliationReport
                : UiApiRoutes.ReconciliationStatementImportCommit, content);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("CAMT_MULTIPLE_ACCOUNTS");
            root.GetFiles("delivery.xml", SearchOption.AllDirectories).Should().BeEmpty();
            intake.PublishCount.Should().Be(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementReconciliationReport_ForeignTenantAccountFailsBeforeInputRetention()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "meridian-statement-report-foreign-account",
            Guid.NewGuid().ToString("N"));
        try
        {
            var imports = new EndpointStatementImportService();
            var intake = new RecordingStatementReconciliationIntakeAuthority();
            var workflow = new StatementReconciliationReportWorkflowService(
                imports,
                new EndpointStatementEvidenceRetainer(),
                new EndpointStatementRunWorkflowService(),
                root,
                logger: null,
                breakQueue: null,
                intakeAuthority: intake);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflow);
                services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
                RegisterStatementReportAuthority(
                    services,
                    new FundProfileOwnership(
                        StatementReportFundId.ToString("D"),
                        "tenant-other",
                        "company-other"));
            });
            using var content = BuildStatementReconciliationReportContent();

            var response = await app.GetTestClient().PostAsync(
                UiApiRoutes.ReconciliationStatementReconciliationReport,
                content);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            imports.CommitCount.Should().Be(0);
            Directory.Exists(root).Should().BeFalse(
                "foreign account scope must be rejected before the workflow retains uploaded input");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementFetchPreview_ForeignTenantAccountFailsBeforeProviderFetch()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "meridian-statement-fetch-preview-foreign-account",
            Guid.NewGuid().ToString("N"));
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
                    RegisterStatementReportAuthority(
                        services,
                        new FundProfileOwnership(
                            StatementReportFundId.ToString("D"),
                            "tenant-other",
                            "company-other"));
                },
                currentUserPermissions: UserPermission.AdminMaintenance);

            var response = await app.GetTestClient().PostAsJsonAsync(
                UiApiRoutes.ReconciliationStatementFetchPreview,
                new
                {
                    connectorId = RecordingFetchingStatementConnector.ConnectorId,
                    externalAccountId = "external-alpha",
                    fundAccountId = StatementReportAccountId.ToString("D"),
                    sourceInstitution = "Broker Alpha",
                    sourceKind = "broker",
                    datasets = "activity"
                },
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            connector.FetchCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementFetchPreview_MissingCompanyScopeFailsBeforeProviderFetch()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "meridian-statement-fetch-preview-missing-company",
            Guid.NewGuid().ToString("N"));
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
                    RegisterStatementReportAuthority(services);
                },
                currentUserPermissions: UserPermission.AdminMaintenance,
                currentUserCompanyId: null,
                currentUserTenantId: "tenant-test");

            var response = await app.GetTestClient().PostAsJsonAsync(
                UiApiRoutes.ReconciliationStatementFetchPreview,
                new
                {
                    connectorId = RecordingFetchingStatementConnector.ConnectorId,
                    externalAccountId = "external-alpha",
                    fundAccountId = StatementReportAccountId.ToString("D"),
                    sourceInstitution = "Broker Alpha",
                    sourceKind = "broker",
                    datasets = "activity"
                },
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            connector.FetchCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementImportPreview_ForeignTenantAccountFailsBeforeParsing()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "meridian-statement-import-preview-foreign-account",
            Guid.NewGuid().ToString("N"));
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
                    RegisterStatementReportAuthority(
                        services,
                        new FundProfileOwnership(
                            StatementReportFundId.ToString("D"),
                            "tenant-other",
                            "company-other"));
                },
                currentUserPermissions: UserPermission.AdminMaintenance);
            using var content = BuildStatementReconciliationReportContent();

            var response = await app.GetTestClient().PostAsync(
                UiApiRoutes.ReconciliationStatementImportPreview,
                content);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            connector.ParseCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunRoutes_ShouldReturnListDetailExceptionsAndNotFound()
    {
        var service = new StubReconciliationApiService();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
        });
        var client = app.GetTestClient();

        var list = await client.GetFromJsonAsync<List<StatementRunSummaryDto>>(
            UiApiRoutes.ReconciliationStatementRuns,
            ServerJsonOptions);
        var detail = await client.GetFromJsonAsync<StatementRunSummaryDto>(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunById, "runId", "statement-run-1"),
            ServerJsonOptions);
        var exceptions = await client.GetFromJsonAsync<List<StatementRunExceptionDto>>(
            UiApiRoutes.ReconciliationStatementExceptions,
            ServerJsonOptions);
        var missing = await client.GetAsync(UiApiRoutes.WithParam(
            UiApiRoutes.ReconciliationStatementRunById,
            "runId",
            "missing-run"));

        list.Should().ContainSingle(run => run.RunId == "statement-run-1" && run.OpenExceptionCount == 1);
        detail.Should().NotBeNull();
        detail!.RunId.Should().Be("statement-run-1");
        exceptions.Should().ContainSingle(item => item.RunId == "statement-run-1" && item.ToleranceBreached);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        service.ObservedScopes.Should().OnlyContain(scope =>
            scope.TenantId == "tenant-test" &&
            scope.CompanyId == "tenant-test");
    }

    [Fact]
    public async Task StatementRunMutations_ManualMatch_RejectsViewOnlyOperatorBeforeLookingUpRecords()
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ViewDirectLending);
        var response = await app.GetTestClient().PostAsJsonAsync(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunManualMatch, "runId", "run"),
            new StatementManualMatchRequestDto([new("case", 1)], "review"), ServerJsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task StatementRunRoutes_ManualMatch_HidesUnownedRuns()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(new StubReconciliationApiService());
            services.AddSingleton<IStatementRunWorkflowService>(new EndpointStatementRunWorkflowService());
        });
        var response = await app.GetTestClient().GetAsync(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunManualMatch, "runId", "unowned-run"));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunRoutes_ShouldSurfaceRegistrationBlocker()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();

        var response = await client.GetAsync(UiApiRoutes.ReconciliationStatementRuns);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunMutationRoutes_ShouldTrustAuthenticatedActor()
    {
        var service = new StubReconciliationApiService();
        var accountId = Guid.NewGuid();
        var accounts = CreateStatementAccount(accountId);
        var intake = new FixedStatementIntakeAuthority();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
            services.AddSingleton<IAccountQueryService>(accounts);
            services.AddSingleton<IStatementReconciliationIntakeAuthority>(intake);
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.AdminMaintenance);
        var client = app.GetTestClient();

        var create = await client.PostAsJsonAsync(
            UiApiRoutes.ReconciliationStatementRuns,
            new StatementRunCreateDto(
                Broker: "custodian",
                SourceInstitution: "Sample Custodian",
                FundAccountId: accountId.ToString("D"),
                ExternalAccountId: "external-allowed",
                StatementPeriodStart: new DateOnly(2026, 5, 1),
                StatementPeriodEnd: new DateOnly(2026, 5, 31),
                SourcePath: @"C:\imports\statement.csv",
                OriginalFileName: "statement.csv",
                MappingProfileId: "mapping-v1",
                ToleranceProfileId: "tolerance-v1",
                ImportedBy: "browser-spoof"),
            ServerJsonOptions);
        var reconcile = await client.PostAsJsonAsync(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunReconcile, "runId", "statement-run-1"),
            new StatementRunReconcileRequestDto(Actor: "browser-spoof", Reason: "reconcile"),
            ServerJsonOptions);

        create.StatusCode.Should().Be(HttpStatusCode.Created);
        reconcile.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await reconcile.Content.ReadFromJsonAsync<StatementRunDto>(ServerJsonOptions);
        preview!.MatchingPreview.Should().Be(new StatementMatchingPreviewDto(2, 1, true));
        service.CreatedRequests.Should().ContainSingle();
        service.CreatedRequests[0].ImportedBy.Should().Be("ops-user");
        service.CreatedRequests[0].ResolvedAccountingScope.Should().Be(
            FixedStatementIntakeAuthority.ToDto(FixedStatementIntakeAuthority.DefaultScope));
        intake.Requests.Should().ContainSingle(item =>
            item.TenantId == "tenant-test" && item.CompanyId == "tenant-test" &&
            item.FundAccountId == accountId.ToString("D") && item.RequestedScope == null);
        service.ReconciledRequests.Should().ContainSingle();
        service.ReconciledRequests[0].RunId.Should().Be("statement-run-1");
        service.ReconciledRequests[0].Request.Actor.Should().Be("ops-user");
        service.ObservedScopes.Should().OnlyContain(scope =>
            scope.TenantId == "tenant-test" &&
            scope.CompanyId == "tenant-test");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunCreate_WhenTheIntakeAuthorityRefusesTheScope_CreatesNothing()
    {
        var service = new StubReconciliationApiService();
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
            services.AddSingleton<IAccountQueryService>(CreateStatementAccount(accountId));
            services.AddSingleton<IStatementReconciliationIntakeAuthority>(
                new FixedStatementIntakeAuthority(refusalCode: "STATEMENT_ACCOUNTING_PERIOD_REQUIRED"));
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.AdminMaintenance);

        var response = await app.GetTestClient().PostAsJsonAsync(
            UiApiRoutes.ReconciliationStatementRuns,
            StatementRunCreateRequest(accountId),
            ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("STATEMENT_ACCOUNTING_PERIOD_REQUIRED");
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunCreate_IgnoresAClientSuppliedAccountingScope()
    {
        var service = new StubReconciliationApiService();
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
            services.AddSingleton<IAccountQueryService>(CreateStatementAccount(accountId));
            services.AddSingleton<IStatementReconciliationIntakeAuthority>(new FixedStatementIntakeAuthority());
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.AdminMaintenance);
        var body = System.Text.Json.JsonSerializer.SerializeToNode(StatementRunCreateRequest(accountId), ServerJsonOptions)!.AsObject();
        body["resolvedAccountingScope"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{"fundProfileId":"other-fund","ledgerBookId":"44444444-4444-4444-4444-444444444444","accountingPeriodId":"55555555-5555-5555-5555-555555555555","asOfDate":"2026-05-31"}""");

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.ReconciliationStatementRuns,
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        service.CreatedRequests.Should().ContainSingle().Which.ResolvedAccountingScope.Should().Be(
            FixedStatementIntakeAuthority.ToDto(FixedStatementIntakeAuthority.DefaultScope));
    }

    private static StatementRunCreateDto StatementRunCreateRequest(Guid accountId)
        => new(
            Broker: "custodian",
            SourceInstitution: "Sample Custodian",
            FundAccountId: accountId.ToString("D"),
            ExternalAccountId: "external-allowed",
            StatementPeriodStart: new DateOnly(2026, 5, 1),
            StatementPeriodEnd: new DateOnly(2026, 5, 31),
            SourcePath: "/retained/statement.csv",
            OriginalFileName: "statement.csv",
            MappingProfileId: "mapping-v1",
            ToleranceProfileId: "tolerance-v1",
            ImportedBy: "browser-spoof");

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunRoutes_WithoutCompanyScope_ShouldFailClosed()
    {
        var service = new StubReconciliationApiService();
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IReconciliationApiService>(service),
            currentUserCompanyId: null,
            currentUserTenantId: "tenant-only");

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ReconciliationStatementRuns);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.ObservedScopes.Should().BeEmpty();
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunCreate_ShouldRejectUnboundExternalAccount()
    {
        var service = new StubReconciliationApiService();
        var accounts = CreateStatementAccount(Guid.NewGuid());
        var account = (await accounts.ListAccountsAsync(null, null, null)).Single();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
            services.AddSingleton<IAccountQueryService>(accounts);
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.AdminMaintenance);

        var response = await app.GetTestClient().PostAsJsonAsync(
            UiApiRoutes.ReconciliationStatementRuns,
            new StatementRunCreateDto(
                Broker: "custodian",
                SourceInstitution: "Sample Custodian",
                FundAccountId: account.AccountId.ToString("D"),
                ExternalAccountId: "external-other",
                StatementPeriodStart: new DateOnly(2026, 5, 1),
                StatementPeriodEnd: new DateOnly(2026, 5, 31),
                SourcePath: @"C:\imports\statement.csv",
                OriginalFileName: "statement.csv",
                MappingProfileId: "mapping-v1",
                ToleranceProfileId: "tolerance-v1",
                ImportedBy: "browser-spoof"),
            ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task MapWorkstationEndpoints_StatementRunCreate_ShouldRejectUnscopedAccount()
    {
        var service = new StubReconciliationApiService();
        var accounts = CreateStatementAccount(Guid.NewGuid());
        var account = (await accounts.ListAccountsAsync(null, null, null)).Single();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IReconciliationApiService>(service);
            services.AddSingleton<IAccountQueryService>(accounts);
        }, currentUserPermissions: Meridian.Identity.Auth.UserPermission.ManageDirectLending);

        var response = await app.GetTestClient().PostAsJsonAsync(
            UiApiRoutes.ReconciliationStatementRuns,
            new StatementRunCreateDto(
                Broker: "custodian",
                SourceInstitution: "Sample Custodian",
                FundAccountId: account.AccountId.ToString("D"),
                ExternalAccountId: "external-allowed",
                StatementPeriodStart: new DateOnly(2026, 5, 1),
                StatementPeriodEnd: new DateOnly(2026, 5, 31),
                SourcePath: @"C:\imports\statement.csv",
                OriginalFileName: "statement.csv",
                MappingProfileId: "mapping-v1",
                ToleranceProfileId: "tolerance-v1",
                ImportedBy: "browser-spoof"),
            ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.CreatedRequests.Should().BeEmpty();
    }

    private static InMemoryFundAccountService CreateStatementAccount(
        Guid accountId,
        Guid? fundId = null,
        string institution = "Sample Custodian",
        string externalAccountId = "external-allowed")
    {
        var accounts = new InMemoryFundAccountService();
        accounts.CreateAccountAsync(new Meridian.Contracts.FundStructure.CreateAccountRequest(
            accountId,
            Meridian.Contracts.FundStructure.AccountTypeDto.Custody,
            "ACCOUNT-ALLOWED",
            "Allowed statement account",
            "USD",
            DateTimeOffset.UtcNow,
            "test-operator",
            FundId: fundId,
            Institution: institution,
            CustodianDetails: new Meridian.Contracts.FundStructure.CustodianAccountDetailsDto(
                externalAccountId, null, null, null, null, null, null, null))).GetAwaiter().GetResult();
        return accounts;
    }

    private static void RegisterStatementReportAuthority(
        IServiceCollection services,
        FundProfileOwnership? ownership = null)
    {
        services.AddSingleton<IAccountQueryService>(
            CreateStatementAccount(
                StatementReportAccountId,
                StatementReportFundId,
                "Broker Alpha",
                "external-alpha"));
        services.AddSingleton<IFundProfileTenancyRegistry>(
            new FixedFundProfileTenancyRegistry(
                ownership ?? new FundProfileOwnership(
                    StatementReportFundId.ToString("D"),
                    "tenant-test",
                    "tenant-test")));
        services.AddSingleton<IScopedAuthorizationService>(
            new StatementReportScopedAuthorizationService(StatementReportAccountId));
    }

    private static MultipartFormDataContent BuildStatementReconciliationReportContent(
        string fileName = "statement.csv", string connectorId = "csv",
        string source = "account,symbol,quantity,price,cashAmount,activityType,tradeDate\nA,AAPL,1,100,0,position,2026-06-30")
    {
        var content = new MultipartFormDataContent();
        content.Add(
            new ByteArrayContent(Encoding.UTF8.GetBytes(source)),
            "file",
            fileName);
        content.Add(new StringContent(connectorId), "connectorId");
        content.Add(new StringContent("broker"), "sourceKind");
        content.Add(new StringContent("Broker Alpha"), "sourceInstitution");
        content.Add(new StringContent(StatementReportAccountId.ToString("D")), "fundAccountId");
        content.Add(new StringContent("external-alpha"), "externalAccountId");
        content.Add(new StringContent("2026-06-01"), "periodStart");
        content.Add(new StringContent("2026-06-30"), "periodEnd");
        return content;
    }

    private sealed class EndpointStatementImportService : IStatementImportCommitService
    {
        public int CommitCount { get; private set; }
        public List<string?> Selectors { get; } = [];

        // Endpoint identity tests inject the import boundary; real parser preflight is exercised separately.
        public Task ValidateRetentionScopeAsync(StatementImportCommitRequest request, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<StatementImportCommitResultDto> CommitAsync(
            StatementImportCommitRequest request,
            CancellationToken ct = default)
        {
            CommitCount++;
            Selectors.Add(request.Document.StatementSelector);
            return Task.FromResult(new StatementImportCommitResultDto(
                "statement-run-endpoint",
                Duplicate: false,
                RecordCount: 1,
                KindSummaries: [new StatementKindSummaryDto("Position", 1, [])],
                BreakCount: 0,
                CaseCount: 0,
                RetainedSourcePath: "reconciliation/source.csv",
                RetainedCanonicalPath: "reconciliation/canonical.csv",
                Status: "Imported",
                NextAction: "Build report."));
        }

        public Task<StatementImportValidationResult> ValidateAsync(
            StatementSourceDocument document,
            string? connectorId,
            CancellationToken ct = default)
            => Task.FromResult(new StatementImportValidationResult(true, 1, []));
    }

    private sealed class FixedFundProfileTenancyRegistry(FundProfileOwnership ownership)
        : IFundProfileTenancyRegistry
    {
        public Task<FundProfileOwnership> BindAsync(
            string fundProfileId,
            string tenantId,
            string? companyId = null,
            CancellationToken ct = default)
            => Task.FromResult(ownership);

        public Task<FundProfileOwnership?> ResolveAsync(
            string fundProfileId,
            CancellationToken ct = default)
            => Task.FromResult<FundProfileOwnership?>(
                string.Equals(
                    fundProfileId,
                    ownership.FundProfileId,
                    StringComparison.OrdinalIgnoreCase)
                    ? ownership
                    : null);

        public async Task<bool> IsAccessibleAsync(
            string fundProfileId,
            string tenantId,
            string? companyId = null,
            CancellationToken ct = default)
            => (await ResolveAsync(fundProfileId, ct))?.IsHeldBy(tenantId) == true;
    }

    private sealed class StatementReportScopedAuthorizationService(Guid accountId)
        : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(
            string actor,
            UserPermission requiredPermission,
            AccessScopeKindDto scopeKind,
            Guid? scopeId,
            UserPermission globalPermissions,
            CancellationToken ct = default)
            => Task.FromResult(
                new ScopedAuthorizationDecisionDto(
                    scopeKind == AccessScopeKindDto.Account && scopeId == accountId,
                    actor,
                    requiredPermission,
                    scopeKind,
                    scopeId,
                    "statement-report-test"));
    }

    private sealed class EndpointStatementEvidenceRetainer : IStatementImportEvidenceRetainer
    {
        public Task<StatementImportCommitResultDto> RetainAsync(
            StatementImportCommitResultDto result,
            StatementImportEvidenceBridgeRequest request,
            CancellationToken ct = default)
            => Task.FromResult(result with
            {
                EvidenceVaultIdentity = new EvidenceVaultIdentityDto(
                    "vault-endpoint",
                    "statement-run",
                    result.RunId,
                    "evidence/manifest.json",
                    "/api/workstation/evidence/vault-endpoint",
                    DateTimeOffset.Parse("2026-07-20T12:00:00Z"),
                    new string('A', 64),
                    1,
                    "File"),
                EvidenceWorkbenchRoute =
                    $"/reporting/evidence?subjectKind=statement-run&subjectId={Uri.EscapeDataString(result.RunId)}&documentClassification=Statement",
                ReconciliationRoute =
                    $"/accounting/reconciliation/match?runId={Uri.EscapeDataString(result.RunId)}"
            });
    }

    private sealed class RecordingStatementReconciliationIntakeAuthority
        : IStatementReconciliationIntakeAuthority
    {
        public int ResolveCount { get; private set; }
        public int PublishCount { get; private set; }
        public string? LastTenantId { get; private set; }
        public string? LastCompanyId { get; private set; }

        public Task<StatementAccountingScope> ResolveAccountingScopeAsync(
            StatementReconciliationIntakeScopeRequest request,
            CancellationToken ct = default)
        {
            ResolveCount++;
            LastTenantId = request.TenantId;
            LastCompanyId = request.CompanyId;
            return Task.FromResult(new StatementAccountingScope(
                StatementReportFundId.ToString("D"),
                StatementReportLedgerBookId,
                StatementReportPeriodId,
                new DateOnly(2026, 6, 30)));
        }

        public Task<StatementReconciliationIntakeReceipt> PublishAsync(
            string statementWorkflowId,
            StatementImportCommitResultDto import,
            StatementAccountingScope accountingScope,
            string tenantId,
            string companyId,
            string actor,
            string sourceInstitution,
            IReadOnlyList<string> evidenceReferences,
            CancellationToken ct = default)
        {
            PublishCount++;
            return Task.FromResult(new StatementReconciliationIntakeReceipt(
                accountingScope,
                StatementReportOperationsWorkflowId,
                PublishedCaseCount: 0,
                evidenceReferences));
        }
    }

    private sealed class EndpointStatementRunWorkflowService : IStatementRunWorkflowService
    {
        public Task<StatementRunWorkflowResult?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<StatementRunWorkflowResult?>(new StatementRunWorkflowResult(null!, [], []));

        public Task<IReadOnlyList<CanonicalStatementImport>> ListImportsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CanonicalStatementImport>>([]);

        public Task<StatementRunWorkflowResult> CreateAsync(StatementRunRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ReconciliationBreakRecord>> ListOpenBreaksAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReconciliationBreakRecord>>([]);

        public Task<IReadOnlyList<ReconciliationCase>> ListCasesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReconciliationCase>>([]);
    }

    private sealed class RecordingFetchingStatementConnector : IFetchingStatementConnector
    {
        public const string ConnectorId = "recording-statement-fetch";

        public int FetchCount { get; private set; }
        public int ParseCount { get; private set; }

        public StatementConnectorDescriptor Descriptor { get; } = new(
            ConnectorId,
            "Recording statement fetch",
            [".json"],
            SupportsFileImport: true,
            SupportsRemoteFetch: true,
            RequiresMappingProfile: false,
            DefaultProfileId: null);

        public bool CanHandle(StatementSourceDocument document) => true;

        public Task<StatementSourceDocument> FetchAsync(
            StatementFetchRequest request,
            CancellationToken ct = default)
        {
            FetchCount++;
            return Task.FromResult(new StatementSourceDocument(
                "recording-statement.json",
                "{}"u8.ToArray(),
                request.MappingProfileId,
                request.ExternalAccountId));
        }

        public Task<StatementParseResult> ParseAsync(
            StatementSourceDocument document,
            CancellationToken ct = default)
        {
            ParseCount++;
            throw new NotSupportedException("The authorization tests must fail before parsing.");
        }
    }
}
