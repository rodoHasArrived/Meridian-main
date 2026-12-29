using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Identity.Auth;
using Meridian.Storage.Integrations;
using Meridian.Tests.Application.Integrations;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using IntegrationProviderConnectionDto = Meridian.Contracts.Integrations.ProviderConnectionDto;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string DefaultProviderIntegrationTenantId = "tenant-test";

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationTemplates_ReturnsStarterTemplatePack()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var templates = await client.GetFromJsonAsync<IReadOnlyList<ProviderIntegrationTemplateCatalogEntryDto>>(
                UiApiRoutes.WorkstationProviderIntegrationTemplates,
                ServerJsonOptions);

            templates.Should().NotBeNull();
            templates!.Select(template => template.ManifestId).Should().BeEquivalentTo(
                "template-manual-csv-upload-v1",
                "template-custodian-positions-v1",
                "template-brokerage-transactions-v1",
                "template-booked-bank-statement-v1",
                "template-fixed-income-security-master-v1",
                "template-fixed-income-security-master-v2");
            templates.Should().Contain(template =>
                template.ManifestId == "template-manual-csv-upload-v1" &&
                template.IntegrationType == IntegrationTypeDto.ManualUpload &&
                template.Capabilities.Contains(ProviderCapabilityKindDto.Positions) &&
                template.Capabilities.Contains(ProviderCapabilityKindDto.Transactions));
            templates.Should().ContainSingle(template =>
                template.ManifestId == "template-fixed-income-security-master-v2" &&
                template.IntegrationType == IntegrationTypeDto.ManualUpload &&
                template.Capabilities.Contains(ProviderCapabilityKindDto.SecurityReferenceData) &&
                template.Capabilities.Contains(ProviderCapabilityKindDto.Holdings));
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationTemplate_ReturnsManifestDetail()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var manifest = await client.GetFromJsonAsync<ProviderIntegrationManifestDto>(
                ProviderIntegrationTemplateRoute("template-custodian-positions-v1"),
                ServerJsonOptions);

            manifest.Should().NotBeNull();
            manifest!.ManifestId.Should().Be("template-custodian-positions-v1");
            manifest.IntegrationType.Should().Be(IntegrationTypeDto.Rest);
            manifest.Endpoints.Should().Contain(endpoint => endpoint.EndpointKey == "accounts");
            manifest.Endpoints.Should().Contain(endpoint => endpoint.EndpointKey == "positions");
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationOpenApiImport_SavesDraftInTenantPartition()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationOpenApiImportRequest();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationOpenApiImport,
                request,
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationOpenApiImportResultDto>(ServerJsonOptions);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.Imported.Should().BeTrue();
            result.Manifest.IntegrationType.Should().Be(IntegrationTypeDto.OpenApiRest);
            // The request names another importer; the manifest records the session actor.
            result.Manifest.CreatedBy.Should().Be("ops-user");
            result.Manifest.Endpoints.Should().Contain(endpoint =>
                endpoint.Capability == ProviderCapabilityKindDto.Positions &&
                endpoint.Response.RecordsPath == "$.positions");
            (await tenantStore.GetManifestAsync(request.ManifestId)).Should().BeEquivalentTo(result.Manifest);
            (await store.GetManifestAsync(request.ManifestId)).Should().BeNull();
            var originalManifest = result.Manifest;
            var reimportRequest = request with
            {
                DisplayName = "Updated OpenAPI import",
                ExpectedManifestReference = result.ManifestReference
            };
            var reimportResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationOpenApiImport, reimportRequest, ServerJsonOptions);
            reimportResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var reimport = await reimportResponse.Content.ReadFromJsonAsync<ProviderIntegrationOpenApiImportResultDto>(ServerJsonOptions);
            reimport!.Manifest.ManifestVersion.Should().Be(originalManifest.ManifestVersion + 1);
            reimport.Manifest.DisplayName.Should().Be(reimportRequest.DisplayName);
            (await tenantStore.GetManifestVersionAsync(request.ManifestId, originalManifest.ManifestVersion))
                .Should().BeEquivalentTo(originalManifest);

            var staleResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationOpenApiImport, reimportRequest, ServerJsonOptions);
            staleResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await tenantStore.GetManifestAsync(request.ManifestId)).Should().BeEquivalentTo(reimport.Manifest);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationOpenApiImport_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationOpenApiImportRequest();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationOpenApiImport,
                request,
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await DefaultProviderIntegrationTenantStore(store).GetManifestAsync(request.ManifestId)).Should().BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSetupSave_PersistsDraftInTenantPartition()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationSetupSaveRequest();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave,
                request,
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationSetupSaveResultDto>(ServerJsonOptions);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.Saved.Should().BeTrue();
            result.Readiness.Issues.Should().Contain(issue => issue.Code == "provider-manifest.endpoint-test-required");
            (await tenantStore.GetManifestAsync(request.Manifest.ManifestId))!.ChangeReason.Should()
                .Be("Saved from workstation endpoint.");
            (await tenantStore.GetConnectionAsync(request.Connection.ConnectionId))!.UpdatedAt.Should()
                .Be(DateTimeOffset.Parse("2026-06-16T15:00:00Z"));
            (await store.GetManifestAsync(request.Manifest.ManifestId)).Should().BeNull();
            // The request names another owner; the connection records the session actor.
            (await tenantStore.GetConnectionAsync(request.Connection.ConnectionId))!.OwnerUserId.Should().Be("ops-user");
            var originalManifest = (await tenantStore.GetManifestAsync(request.Manifest.ManifestId))!;
            var editRequest = request with
            {
                Manifest = originalManifest with { DisplayName = "Edited provider integration" },
                ExpectedManifestReference = result.ManifestReference,
                ChangeReason = "Edited from workstation endpoint."
            };
            var editResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave, editRequest, ServerJsonOptions);
            editResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var edit = await editResponse.Content.ReadFromJsonAsync<ProviderIntegrationSetupSaveResultDto>(ServerJsonOptions);
            edit!.ManifestReference!.ManifestVersion.Should().Be(originalManifest.ManifestVersion + 1);
            var updatedManifest = (await tenantStore.GetManifestAsync(request.Manifest.ManifestId))!;
            updatedManifest.DisplayName.Should().Be(editRequest.Manifest.DisplayName);
            ProviderIntegrationManifestIdentity.Create(updatedManifest).Should().Be(edit.ManifestReference);
            (await tenantStore.GetManifestVersionAsync(originalManifest.ManifestId, originalManifest.ManifestVersion))
                .Should().BeEquivalentTo(originalManifest);

            var staleResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave, editRequest, ServerJsonOptions);
            staleResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await tenantStore.GetManifestAsync(originalManifest.ManifestId)).Should().BeEquivalentTo(updatedManifest);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSetupSave_ReturnsBadRequestForMismatchedConnection()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationSetupSaveRequest(connectionManifestId: "manifest-other");

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave,
                request,
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await DefaultProviderIntegrationTenantStore(store).GetManifestAsync(request.Manifest.ManifestId)).Should().BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSetupSave_ReturnsValidationProblemWithFieldErrors_AndIgnoresClientSavedBy()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationSetupSaveRequest() with { SavedBy = " " };
            request = request with
            {
                Connection = request.Connection with { CredentialSecretRef = " " }
            };

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave,
                request,
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("title").GetString().Should()
                .Be("Provider integration setup draft failed validation.");
            var errors = problem.RootElement.GetProperty("errors");
            // SavedBy comes from the authenticated session, so a blank body value is not an error.
            errors.TryGetProperty("savedBy", out _).Should().BeFalse();
            errors.TryGetProperty("connection.credentialSecretRef", out _).Should().BeTrue();
            (await DefaultProviderIntegrationTenantStore(store).GetManifestAsync(request.Manifest.ManifestId)).Should().BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSetupSave_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();
            var request = CreateProviderIntegrationSetupSaveRequest();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSetupSave,
                request,
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await DefaultProviderIntegrationTenantStore(store).GetManifestAsync(request.Manifest.ManifestId)).Should().BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationMonitor_ReturnsLatestDurableEvidence()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var monitor = await client.GetFromJsonAsync<ProviderIntegrationConnectionMonitorDto>(
                $"{ProviderIntegrationMonitorRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            monitor.Should().NotBeNull();
            monitor!.ConnectionId.Should().Be("connection-alpha");
            monitor.DisplayName.Should().Be("Custodian ABC");
            monitor.RecentSyncRuns.Should().ContainSingle();
            monitor.LastSyncRun.Should().NotBeNull();
            monitor.LastSyncRun!.SyncRunId.Should().Be("sync-run-new");
            monitor.LastSyncRun.DurableStagingRecordCount.Should().Be(1);
            monitor.LastSyncRun.DurableQuarantinedRecordCount.Should().Be(2);
            monitor.LastSyncRun.CriticalIssueCount.Should().Be(1);
            monitor.RecentRecordsReceived.Should().Be(3);
            monitor.RecentRecordsAccepted.Should().Be(1);
            monitor.RecentRecordsQuarantined.Should().Be(2);
            monitor.HasCriticalIssues.Should().BeTrue();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSyncRuns_ReturnsRunHistory()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var history = await client.GetFromJsonAsync<ProviderIntegrationSyncRunHistoryDto>(
                $"{ProviderIntegrationSyncRunsRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            history.Should().NotBeNull();
            history!.ConnectionId.Should().Be("connection-alpha");
            history.TotalSyncRuns.Should().Be(2);
            history.ReturnedSyncRuns.Should().Be(1);
            history.LatestStartedAt.Should().Be(DateTimeOffset.Parse("2026-06-16T12:00:00Z"));
            history.SyncRuns.Should().ContainSingle(run =>
                run.SyncRunId == "sync-run-new" &&
                run.DurableStagingRecordCount == 1 &&
                run.DurableQuarantinedRecordCount == 2 &&
                run.CriticalIssueCount == 1);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSyncPlan_ReturnsDueCapabilities()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")! with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovedBy = "approver@example.com",
                ApprovedAt = DateTimeOffset.Parse("2026-06-16T09:00:00Z")
            };
            var connection = CreateProviderIntegrationRestConnection(manifest) with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovalEvidenceId = "approval-evidence-sync-plan"
            };
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var plan = await client.GetFromJsonAsync<ProviderIntegrationSyncPlanDto>(
                $"{ProviderIntegrationSyncPlanRoute(connection.ConnectionId)}?evaluatedAt=2026-06-16T12:00:00Z",
                ServerJsonOptions);

            plan.Should().NotBeNull();
            plan!.ConnectionId.Should().Be(connection.ConnectionId);
            plan.DueCount.Should().Be(1);
            plan.BlockedCount.Should().Be(0);
            plan.Items.Should().ContainSingle(item =>
                item.Capability == ProviderCapabilityKindDto.Positions &&
                item.EndpointKey == "positions" &&
                item.IsDue &&
                item.Reason == "due");
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSyncPlan_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationSyncPlanRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationRunDueSync_RetainsAndStagesDueRestCapability()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")! with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovedBy = "approver@example.com",
                ApprovedAt = DateTimeOffset.Parse("2026-06-16T09:00:00Z")
            };
            var connection = CreateProviderIntegrationRestConnection(manifest) with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovalEvidenceId = "approval-evidence-run-due"
            };
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            var transport = new ProviderIntegrationEndpointTransport(
                new ProviderIntegrationHttpResponse(
                    200,
                    new Dictionary<string, string>(),
                    """
                    {
                      "positions": [
                        {
                          "account_id": "A-100",
                          "cusip": "9128285M8",
                          "quantity": "100",
                          "currency": "usd",
                          "as_of_date": "2026-06-16",
                          "position_id": "POS-1"
                        }
                      ]
                    }
                    """));
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store, transport),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                ProviderIntegrationRunDueSyncRoute(connection.ConnectionId),
                CreateRunDueSyncRequest(connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationRunDueSyncResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.StartedCount.Should().Be(1);
            result.SkippedCount.Should().Be(0);
            var item = result.Items.Should().ContainSingle().Subject;
            item.SyncRunId.Should().StartWith("run-due-");
            item.DryRunResult.Should().NotBeNull();
            item.DryRunResult!.RecordsAccepted.Should().Be(1);
            transport.Requests.Should().ContainSingle()
                .Which.Path.Should().Be("/v1/accounts/A-100/positions");
            (await tenantStore.ListStagingRecordsAsync(item.SyncRunId!)).Should().ContainSingle();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationRunDueSync_ResolvesDependencyOutputs()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")! with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovedBy = "approver@example.com",
                ApprovedAt = DateTimeOffset.Parse("2026-06-16T09:00:00Z")
            };
            var connection = CreateProviderIntegrationRestConnection(manifest) with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                EnabledCapabilities = [ProviderCapabilityKindDto.Accounts, ProviderCapabilityKindDto.Positions],
                ApprovalEvidenceId = "approval-evidence-run-due"
            };
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            var transport = new ProviderIntegrationEndpointTransport(
                new ProviderIntegrationHttpResponse(
                    200,
                    new Dictionary<string, string>(),
                    """
                    {
                      "accounts": [
                        {
                          "id": "A-200",
                          "name": "General Account",
                          "currency": "usd",
                          "type": "general"
                        }
                      ]
                    }
                    """),
                new ProviderIntegrationHttpResponse(
                    200,
                    new Dictionary<string, string>(),
                    """
                    {
                      "positions": [
                        {
                          "account_id": "A-200",
                          "cusip": "3133EP3T5",
                          "quantity": "250",
                          "currency": "usd",
                          "as_of_date": "2026-06-16",
                          "position_id": "POS-2"
                        }
                      ]
                    }
                    """));
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store, transport),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                ProviderIntegrationRunDueSyncRoute(connection.ConnectionId),
                CreateRunDueSyncRequest(connection, includePathParameters: false),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationRunDueSyncResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.StartedCount.Should().Be(2);
            result.SkippedCount.Should().Be(0);
            transport.Requests.Select(request => request.Path).Should().Equal(
                "/v1/accounts",
                "/v1/accounts/A-200/positions");
            result.Items.Should().Contain(item =>
                item.Capability == ProviderCapabilityKindDto.Positions &&
                item.Reason == "started-with-dependency" &&
                item.DryRunResult!.RecordsAccepted == 1);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationRunDueSync_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
            var connection = CreateProviderIntegrationRestConnection(manifest);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                ProviderIntegrationRunDueSyncRoute(connection.ConnectionId),
                CreateRunDueSyncRequest(connection),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSchemaDriftCheck_ReturnsPauseRecommendation()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
            var connection = CreateProviderIntegrationRestConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await SaveProviderIntegrationRawPayloadAsync(
                tenantStore,
                manifest,
                connection,
                "sync-run-schema-endpoint-1",
                "payload-schema-endpoint-1",
                """
                {
                  "positions": [
                    {
                      "account_id": "A-100",
                      "quantity": "100",
                      "as_of_date": "2026-06-16"
                    }
                  ]
                }
                """);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSchemaDriftCheck,
                CreateProviderIntegrationSchemaDriftRequest(manifest, connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationSchemaDriftCheckResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.DriftDetected.Should().BeTrue();
            result.ShouldPauseCapability.Should().BeTrue();
            result.Issues.Should().ContainSingle(issue =>
                issue.Code == "schema.mapping-source.missing" &&
                issue.JsonPath == "$.cusip");
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSchemaDriftCheck_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
            var connection = CreateProviderIntegrationRestConnection(manifest);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationSchemaDriftCheck,
                CreateProviderIntegrationSchemaDriftRequest(manifest, connection),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationStagingReview_ReturnsAcceptedRecords()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var review = await client.GetFromJsonAsync<ProviderIntegrationStagingReviewDto>(
                $"{ProviderIntegrationStagingReviewRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            review.Should().NotBeNull();
            review!.ConnectionId.Should().Be("connection-alpha");
            review.SyncRunIds.Should().ContainSingle().Which.Should().Be("sync-run-new");
            review.TotalStagedRecords.Should().Be(1);
            review.ReadyForReconciliationCount.Should().Be(0);
            review.WarningRecordCount.Should().Be(1);
            review.WarningGroups.Should().Contain(issue => issue.IssueCode == "source.run.incomplete" &&
                issue.Severity == ProviderIntegrationIssueSeverityDto.Critical);
            review.CapabilitySummaries.Should().ContainSingle(summary =>
                summary.Capability == ProviderCapabilityKindDto.Positions &&
                summary.RecordCount == 1);
            review.Records.Should().ContainSingle(record =>
                record.DedupeKey == "connection-alpha:Positions:source-0");
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationStagingReview_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationStagingReviewRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationIdentityResolution_ReturnsStagedMatchPosture()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var preview = await client.GetFromJsonAsync<ProviderIntegrationStagingIdentityResolutionPreviewDto>(
                $"{ProviderIntegrationIdentityResolutionRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            preview.Should().NotBeNull();
            preview!.ConnectionId.Should().Be("connection-alpha");
            preview.TotalRows.Should().Be(1);
            preview.AccountReviewRequiredCount.Should().Be(1);
            preview.MissingSecurityIdentifierCount.Should().Be(1);
            preview.Rows.Should().ContainSingle(row =>
                row.StagingRecordId == "staging-sync-run-new-0" &&
                row.ProviderAccountId == "A-100" &&
                row.SecurityStatus == ProviderIntegrationIdentityResolutionStatusDto.MissingIdentifier);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationIdentityResolution_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationIdentityResolutionRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationPromotionReadiness_ReturnsBlockedRows()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var preview = await client.GetFromJsonAsync<ProviderIntegrationPromotionReadinessPreviewDto>(
                $"{ProviderIntegrationPromotionReadinessRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            preview.Should().NotBeNull();
            preview!.ConnectionId.Should().Be("connection-alpha");
            preview.TotalRows.Should().Be(1);
            preview.BlockedCount.Should().Be(1);
            preview.ReadyForReconciliationCount.Should().Be(0);
            preview.Rows.Should().ContainSingle(row =>
                row.StagingRecordId == "staging-sync-run-new-0" &&
                row.PromotionTarget == "reconciliation-staging" &&
                row.Status == ProviderIntegrationPromotionReadinessStatusDto.Blocked &&
                row.Issues.Any(issue => issue.Code == "promotion.security.blocked"));
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationPromotionReadiness_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationPromotionReadinessRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationReconciliationHandoff_PersistsReadyRows()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreatePromotionReadyProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = new ProviderIntegrationReconciliationHandoffRequestDto(
                "connection-alpha",
                ["staging-ready"],
                "operator@example.com",
                DateTimeOffset.Parse("2026-06-16T13:00:00Z"),
                "approval-provider-handoff-1",
                "Approved for reconciliation staging handoff.",
                RecentRunLimit: 10);

            var result = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationReconciliationHandoff,
                request,
                ServerJsonOptions);
            var handoff = await result.Content.ReadFromJsonAsync<ProviderIntegrationReconciliationHandoffResultDto>(ServerJsonOptions);
            var history = await client.GetFromJsonAsync<ProviderIntegrationReconciliationHandoffHistoryDto>(
                ProviderIntegrationReconciliationHandoffHistoryRoute("connection-alpha"),
                ServerJsonOptions);

            result.StatusCode.Should().Be(HttpStatusCode.OK);
            handoff.Should().NotBeNull();
            handoff!.Accepted.Should().BeTrue();
            handoff.AcceptedRecordCount.Should().Be(1);
            handoff.DuplicateRecordCount.Should().Be(0);
            handoff.Records.Should().ContainSingle(record =>
                record.StagingRecordId == "staging-ready" &&
                record.PromotionTarget == "reconciliation-staging");
            // The request names another requester; the handoff records the session actor.
            handoff.Records.Should().OnlyContain(record => record.RequestedBy == "ops-user");
            history.Should().NotBeNull();
            history!.TotalRecords.Should().Be(1);
            history.HandoffCount.Should().Be(1);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationReconciliationHandoff_RequiresProviderConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreatePromotionReadyProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();
            var request = new ProviderIntegrationReconciliationHandoffRequestDto(
                "connection-alpha",
                ["staging-ready"],
                "operator@example.com",
                DateTimeOffset.Parse("2026-06-16T13:00:00Z"),
                "approval-provider-handoff-1",
                "Approved for reconciliation staging handoff.",
                RecentRunLimit: 10);

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationReconciliationHandoff,
                request,
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationQuarantineReview_ReturnsIssueGroups()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var review = await client.GetFromJsonAsync<ProviderIntegrationQuarantineReviewDto>(
                $"{ProviderIntegrationQuarantineReviewRoute("connection-alpha")}?recentRunLimit=1",
                ServerJsonOptions);

            review.Should().NotBeNull();
            review!.ConnectionId.Should().Be("connection-alpha");
            review.SyncRunIds.Should().ContainSingle().Which.Should().Be("sync-run-new");
            review.TotalQuarantinedRecords.Should().Be(2);
            review.CriticalIssueCount.Should().Be(2);
            review.IssueGroups.Should().ContainSingle(group =>
                group.IssueCode == "required.missing" &&
                group.RecordCount == 2);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationQuarantineResolve_PersistsDecision()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var request = new ProviderIntegrationQuarantineResolutionRequestDto(
                "connection-alpha",
                "sync-run-new",
                "quarantine-sync-run-new-0",
                ProviderIntegrationQuarantineResolutionActionDto.ReplayAfterMappingChange,
                "operator@example.com",
                DateTimeOffset.Parse("2026-06-16T12:10:00Z"),
                "CUSIP mapping was updated.");

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationQuarantineResolve,
                request,
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationQuarantineResolutionResultDto>(ServerJsonOptions);
            var decisions = await DefaultProviderIntegrationTenantStore(store)
                .ListQuarantineDecisionsAsync(request.SyncRunId);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.Resolved.Should().BeTrue();
            result.Decision.Action.Should().Be(ProviderIntegrationQuarantineResolutionActionDto.ReplayAfterMappingChange);
            decisions.Should().ContainSingle()
                .Which.QuarantineRecordId.Should().Be(request.QuarantineRecordId);
            // The request names another reviewer; the decision records the session actor.
            decisions.Single().ReviewedBy.Should().Be("ops-user");
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationQuarantineResolve_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationQuarantineResolve,
                new ProviderIntegrationQuarantineResolutionRequestDto(
                    "connection-alpha",
                    "sync-run-new",
                    "quarantine-sync-run-new-0",
                    ProviderIntegrationQuarantineResolutionActionDto.IgnoreProviderRecord,
                    "operator@example.com",
                    DateTimeOffset.Parse("2026-06-16T12:10:00Z"),
                    "Provider duplicate."),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await DefaultProviderIntegrationTenantStore(store).ListQuarantineDecisionsAsync("sync-run-new"))
                .Should()
                .BeEmpty();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Theory]
    [InlineData(ProviderIntegrationReplayModeDto.Original, 0, 1)]
    [InlineData(ProviderIntegrationReplayModeDto.Remediation, 1, 0)]
    public async Task MapWorkstationEndpoints_ProviderIntegrationQuarantineReplay_PreservesSelectedMappingProvenance(
        ProviderIntegrationReplayModeDto mode,
        int expectedAccepted,
        int expectedQuarantined)
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var originalManifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")! with
            {
                ManifestId = "manifest-custodian-abc-v1",
                ProviderId = "custodian-abc"
            };
            var connection = CreateProviderIntegrationEndpointConnection(originalManifest);
            await tenantStore.SaveManifestAsync(originalManifest);
            await tenantStore.SaveConnectionAsync(connection);
            var transport = new ProviderIntegrationEndpointTransport(new ProviderIntegrationHttpResponse(
                200, new Dictionary<string, string>(), """{"positions":[{"account_id":"A-100"}]}"""));
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store, transport),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();
            var ingestionResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationRestDryRun,
                CreateRestDryRunRequest(originalManifest, connection) with { SyncRunId = "sync-run-new" },
                ServerJsonOptions);
            ingestionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var sourceRecord = (await tenantStore.ListQuarantinedRecordsAsync("sync-run-new"))
                .Should().ContainSingle().Subject;
            var originalReference = ProviderIntegrationManifestIdentity.Create(originalManifest);
            var selectedManifest = CreateProviderIntegrationReplayManifest();
            var selectedReference = ProviderIntegrationManifestIdentity.Create(selectedManifest);
            await tenantStore.SaveManifestVersionAsync(selectedManifest);
            (await tenantStore.CompareExchangeCurrentManifestAsync(
                originalManifest.ManifestId, originalReference, selectedReference)).Should().BeTrue();
            await tenantStore.SaveQuarantineDecisionAsync(new ProviderIntegrationQuarantineDecisionDto(
                "decision-sync-run-new-0",
                "sync-run-new",
                sourceRecord.QuarantineRecordId,
                connection.ConnectionId,
                ProviderIntegrationQuarantineResolutionActionDto.ReplayAfterMappingChange,
                "operator@example.com",
                DateTimeOffset.Parse("2026-06-16T12:10:00Z"),
                "Reviewed mapping for replay."));
            var request = new ProviderIntegrationQuarantineReplayRequestDto(
                "sync-run-replay-endpoint-1",
                "sync-run-new",
                originalManifest.ManifestId,
                connection.ConnectionId,
                ProviderCapabilityKindDto.Positions,
                [sourceRecord.QuarantineRecordId],
                "operator@example.com",
                DateTimeOffset.Parse("2026-06-16T12:20:00Z"));
            if (mode == ProviderIntegrationReplayModeDto.Remediation)
            {
                request = request with
                {
                    Mode = mode,
                    TargetManifestVersion = selectedReference.ManifestVersion,
                    TargetManifestDigest = selectedReference.ContentDigest
                };
            }

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationQuarantineReplay,
                request,
                ServerJsonOptions);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationQuarantineReplayResultDto>(ServerJsonOptions);

            result.Should().NotBeNull();
            result!.RecordsAccepted.Should().Be(expectedAccepted);
            result.RecordsRequarantined.Should().Be(expectedQuarantined);
            (await tenantStore.ListStagingRecordsAsync(request.ReplaySyncRunId)).Should().HaveCount(expectedAccepted);
            var replayRun = await tenantStore.GetSyncRunAsync(request.ReplaySyncRunId);
            var replayPayload = await tenantStore.GetRawPayloadAsync(request.ReplaySyncRunId, result.RawPayloadId);
            var appliedReference = mode == ProviderIntegrationReplayModeDto.Original ? originalReference : selectedReference;
            replayRun!.ManifestReference.Should().Be(appliedReference);
            replayRun.OriginalManifestReference.Should().Be(originalReference);
            replayRun.ReplayMode.Should().Be(mode);
            replayRun.SourceSyncRunId.Should().Be(request.SourceSyncRunId);
            replayPayload!.ManifestReference.Should().Be(appliedReference);
            replayPayload.OriginalManifestReference.Should().Be(originalReference);
            (await tenantStore.GetSyncRunAsync(request.SourceSyncRunId))!.ManifestReference.Should().Be(originalReference);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationQuarantineReplay_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationQuarantineReplay,
                new ProviderIntegrationQuarantineReplayRequestDto(
                    "sync-run-replay-endpoint-1",
                    "sync-run-new",
                    "manifest-custodian-abc-v1",
                    "connection-alpha",
                    ProviderCapabilityKindDto.Positions,
                    ["quarantine-sync-run-new-0"],
                    "operator@example.com",
                    DateTimeOffset.Parse("2026-06-16T12:20:00Z")),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await DefaultProviderIntegrationTenantStore(store).GetSyncRunAsync("sync-run-replay-endpoint-1"))
                .Should()
                .BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationReadiness_ReturnsActivationBlockers()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var readiness = await client.GetFromJsonAsync<ProviderIntegrationActivationReadinessDto>(
                $"{ProviderIntegrationReadinessRoute("manifest-custodian-abc-v1")}?connectionId=connection-alpha",
                ServerJsonOptions);

            readiness.Should().NotBeNull();
            readiness!.IsReady.Should().BeFalse();
            readiness.RequiredEvidence.Should().Contain("activation-approval");
            readiness.Issues.Should().Contain(issue =>
                issue.Code == "provider-manifest.required-mapping-missing" &&
                issue.Severity == ProviderIntegrationIssueSeverityDto.Critical);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationReadiness_UsesRequestTenantPartition()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var alphaStore = ((IProviderIntegrationTenantManifestStoreFactory)store).ForTenant("tenant-alpha");
            var manifest = CreateProviderIntegrationEndpointManifest();
            var connection = CreateProviderIntegrationEndpointConnection(manifest);
            await alphaStore.SaveManifestAsync(manifest);
            await alphaStore.SaveConnectionAsync(connection);
            await using var alphaApp = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig,
                currentUserCompanyId: "tenant-alpha");
            await using var betaApp = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig,
                currentUserCompanyId: "tenant-beta");
            var alphaClient = alphaApp.GetTestClient();
            var betaClient = betaApp.GetTestClient();
            var route = $"{ProviderIntegrationReadinessRoute(manifest.ManifestId)}?connectionId={Uri.EscapeDataString(connection.ConnectionId)}";

            var alphaResponse = await alphaClient.GetAsync(route);
            var betaResponse = await betaClient.GetAsync(route);

            alphaResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            betaResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationReadiness_ReturnsNotFoundForMissingManifest()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationReadinessRoute("missing-manifest"));

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationManualCsvDryRun_RetainsAndStagesAcceptedRows()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-manual-csv-upload-v1")!;
            var connection = CreateProviderIntegrationManualCsvConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationManualCsvDryRun,
                CreateManualCsvDryRunRequest(manifest, connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationDryRunResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.RecordsReceived.Should().Be(1);
            result.RecordsAccepted.Should().Be(1);
            result.RecordsQuarantined.Should().Be(0);
            result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Validated);
            (await tenantStore.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId)).Should().NotBeNull();
            (await tenantStore.ListStagingRecordsAsync(result.SyncRunId)).Should().ContainSingle();
            (await tenantStore.ListQuarantinedRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationManualCsvDryRun_ReturnsNotFoundForMissingManifest()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-manual-csv-upload-v1")!;
            var connection = CreateProviderIntegrationManualCsvConnection(manifest);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationManualCsvDryRun,
                CreateManualCsvDryRunRequest(manifest, connection),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationManualCsvDryRun_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-manual-csv-upload-v1")!;
            var connection = CreateProviderIntegrationManualCsvConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationManualCsvDryRun,
                CreateManualCsvDryRunRequest(manifest, connection),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await tenantStore.GetSyncRunAsync("sync-run-manual-endpoint-1")).Should().BeNull();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationRestDryRun_RetainsAndStagesAcceptedRows()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
            var connection = CreateProviderIntegrationRestConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            var transport = new ProviderIntegrationEndpointTransport(
                new ProviderIntegrationHttpResponse(
                    200,
                    new Dictionary<string, string>(),
                    """
                    {
                      "positions": [
                        {
                          "account_id": "A-100",
                          "cusip": "9128285M8",
                          "quantity": "100",
                          "currency": "usd",
                          "as_of_date": "2026-06-16",
                          "position_id": "POS-1"
                        }
                      ]
                    }
                    """));
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store, transport),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationRestDryRun,
                CreateRestDryRunRequest(manifest, connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationDryRunResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.RecordsReceived.Should().Be(1);
            result.RecordsAccepted.Should().Be(1);
            result.RecordsQuarantined.Should().Be(0);
            transport.Requests.Should().ContainSingle()
                .Which.Path.Should().Be("/v1/accounts/A-100/positions");
            (await tenantStore.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId)).Should().NotBeNull();
            (await tenantStore.ListStagingRecordsAsync(result.SyncRunId)).Should().ContainSingle();
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationActivate_PersistsActiveState()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = CreateProviderIntegrationActivationManifest();
            var connection = CreateProviderIntegrationActivationConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await ProviderIntegrationCompletionFixture.RetainEmptySourceAsync(tenantStore, manifest, connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationActivate,
                CreateProviderIntegrationActivationRequest(manifest, connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationActivationResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.Activated.Should().BeTrue();
            result.ManifestState.Should().Be(ProviderIntegrationActivationStateDto.Active);
            result.ConnectionState.Should().Be(ProviderIntegrationActivationStateDto.Active);
            (await tenantStore.GetManifestAsync(manifest.ManifestId))!.State.Should().Be(ProviderIntegrationActivationStateDto.Active);
            // The request names another approver; the active manifest records the session actor.
            (await tenantStore.GetManifestAsync(manifest.ManifestId))!.ApprovedBy.Should().Be("ops-user");
            (await tenantStore.GetConnectionAsync(connection.ConnectionId))!.ApprovalEvidenceId.Should().Be("approval-evidence-endpoint-1");
            var activeManifest = (await tenantStore.GetManifestAsync(manifest.ManifestId))!;
            activeManifest.ManifestVersion.Should().Be(manifest.ManifestVersion + 1);
            activeManifest.ApprovedBy.Should().Be("ops-user",
                "the approver is the authenticated operator, not the approvedBy the client sent (approver@example.com)");
            result.ManifestReference.Should().Be(ProviderIntegrationManifestIdentity.Create(activeManifest));
            (await tenantStore.GetManifestVersionAsync(manifest.ManifestId, manifest.ManifestVersion))
                .Should().BeEquivalentTo(manifest);

            var staleResponse = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationActivate,
                CreateProviderIntegrationActivationRequest(manifest, connection),
                ServerJsonOptions);
            staleResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await tenantStore.GetManifestAsync(manifest.ManifestId)).Should().BeEquivalentTo(activeManifest);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationActivate_ReturnsBlockedResultWhenReadinessFails()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = CreateProviderIntegrationActivationManifest(missingQuantityMapping: true);
            var connection = CreateProviderIntegrationActivationConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationActivate,
                CreateProviderIntegrationActivationRequest(manifest, connection),
                ServerJsonOptions);
            var result = await response.Content.ReadFromJsonAsync<ProviderIntegrationActivationResultDto>(ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Should().NotBeNull();
            result!.Activated.Should().BeFalse();
            result.Readiness.Issues.Should().Contain(issue =>
                issue.Code == "provider-manifest.required-mapping-missing" &&
                issue.Severity == ProviderIntegrationIssueSeverityDto.Critical);
            (await tenantStore.GetManifestAsync(manifest.ManifestId))!.State.Should().Be(ProviderIntegrationActivationStateDto.DryRunPassed);
            (await tenantStore.GetConnectionAsync(connection.ConnectionId))!.State.Should().Be(ProviderIntegrationActivationStateDto.DryRunPassed);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationActivate_RequiresConfigurePermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            var tenantStore = DefaultProviderIntegrationTenantStore(store);
            var manifest = CreateProviderIntegrationActivationManifest();
            var connection = CreateProviderIntegrationActivationConnection(manifest);
            await tenantStore.SaveManifestAsync(manifest);
            await tenantStore.SaveConnectionAsync(connection);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(
                UiApiRoutes.WorkstationProviderIntegrationActivate,
                CreateProviderIntegrationActivationRequest(manifest, connection),
                ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await tenantStore.GetManifestAsync(manifest.ManifestId))!.State.Should().Be(ProviderIntegrationActivationStateDto.DryRunPassed);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Theory]
    [InlineData("/api/workstation/provider-integrations/import/openapi")]
    [InlineData("/api/workstation/provider-integrations/setup")]
    [InlineData("/api/workstation/provider-integrations/dry-runs/manual-csv")]
    [InlineData("/api/workstation/provider-integrations/dry-runs/rest")]
    [InlineData("/api/workstation/provider-integrations/activate")]
    [InlineData("/api/workstation/provider-integrations/connections/connection-alpha/sync/run-due")]
    [InlineData("/api/workstation/provider-integrations/schema-drift/check")]
    [InlineData("/api/workstation/provider-integrations/reconciliation/handoff")]
    [InlineData("/api/workstation/provider-integrations/quarantine/resolve")]
    [InlineData("/api/workstation/provider-integrations/quarantine/replay")]
    public async Task MapWorkstationEndpoints_ProviderIntegrationActorRoutes_RejectBodyActorWithoutSessionActor(string route)
    {
        // These routes record an importer, saver, owner, requester, checker, reviewer or approver.
        // With permissions but no authenticated actor, a body-supplied actor must not be accepted.
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ManageProviders,
                currentUserName: string.Empty);

            var response = await app.GetTestClient().PostAsync(
                route,
                new StringContent(
                    """{"connectionId":"connection-alpha","requestedBy":"Meridian Operator","importedBy":"Meridian Operator","savedBy":"Meridian Operator","checkedBy":"Meridian Operator","reviewedBy":"Meridian Operator","approvedBy":"Meridian Operator"}""",
                    System.Text.Encoding.UTF8,
                    "application/json"));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationTemplates_RequireProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(UiApiRoutes.WorkstationProviderIntegrationTemplates);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationMonitor_ReturnsNotFoundForMissingConnection()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = new FileProviderIntegrationManifestStore(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewConfig);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationMonitorRoute("missing-connection"));

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationMonitor_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationMonitorRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_ProviderIntegrationSyncRuns_RequiresProviderReadPermission()
    {
        var testRoot = CreateProviderIntegrationTestRoot();
        try
        {
            var store = await CreateSeededProviderIntegrationStoreAsync(testRoot);
            await using var app = await CreateAppAsync(
                services => RegisterProviderIntegrationEndpointServices(services, store),
                currentUserPermissions: UserPermission.ViewMarketData);
            var client = app.GetTestClient();

            var response = await client.GetAsync(ProviderIntegrationSyncRunsRoute("connection-alpha"));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            DeleteProviderIntegrationTestRoot(testRoot);
        }
    }

    private static void RegisterProviderIntegrationEndpointServices(
        IServiceCollection services,
        IProviderIntegrationManifestStore store,
        IProviderIntegrationHttpTransport? transport = null)
    {
        services.AddSingleton<IProviderIntegrationManifestStore>(store);
        services.AddSingleton<ProviderIntegrationTemplateCatalog>();
        services.AddSingleton<ProviderIntegrationDryRunService>();
        services.AddSingleton<IProviderIntegrationHttpTransport>(transport ?? new ProviderIntegrationEndpointTransport());
        services.AddSingleton<ProviderIntegrationRestDryRunService>();
        services.AddSingleton<ProviderIntegrationOpenApiImportService>();
        services.AddSingleton<ProviderIntegrationSetupService>();
        services.AddSingleton<ProviderIntegrationActivationReadinessService>();
        services.AddSingleton<ProviderIntegrationActivationService>();
        services.AddSingleton<ProviderIntegrationMonitoringService>();
        services.AddSingleton<ProviderIntegrationSyncPlanningService>();
        services.AddSingleton<ProviderIntegrationSyncOrchestrationService>();
        services.AddSingleton<ProviderIntegrationSchemaDriftService>();
        services.AddSingleton<ProviderIntegrationStagingReviewService>();
        services.AddSingleton<ProviderIntegrationIdentityResolutionPreviewService>();
        services.AddSingleton<ProviderIntegrationPromotionReadinessService>();
        services.AddSingleton<ProviderIntegrationReconciliationHandoffService>();
        services.AddSingleton<ProviderIntegrationQuarantineReviewService>();
        services.AddSingleton<ProviderIntegrationQuarantineReplayService>();
        services.AddSingleton<ProviderIntegrationActorFlagService>();
    }

    private static async Task<FileProviderIntegrationManifestStore> CreateSeededProviderIntegrationStoreAsync(string testRoot)
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var tenantStore = DefaultProviderIntegrationTenantStore(store);
        var manifest = CreateProviderIntegrationEndpointManifest();
        var connection = CreateProviderIntegrationEndpointConnection(manifest);
        await tenantStore.SaveManifestAsync(manifest).ConfigureAwait(false);
        await tenantStore.SaveConnectionAsync(connection).ConfigureAwait(false);
        await SaveProviderIntegrationEndpointRunAsync(
            tenantStore,
            CreateProviderIntegrationEndpointSyncRun(
                "sync-run-old",
                manifest,
                connection,
                DateTimeOffset.Parse("2026-06-16T10:00:00Z"),
                ProviderIntegrationProcessingStatusDto.Validated,
                received: 2,
                accepted: 2,
                quarantined: 0,
                issues: []),
            stagingCount: 2,
            quarantineCount: 0).ConfigureAwait(false);
        await SaveProviderIntegrationEndpointRunAsync(
            tenantStore,
            CreateProviderIntegrationEndpointSyncRun(
                "sync-run-new",
                manifest,
                connection,
                DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
                ProviderIntegrationProcessingStatusDto.Quarantined,
                received: 3,
                accepted: 1,
                quarantined: 2,
                issues:
                [
                    new ValidationIssueDto(
                        "required.missing",
                        ProviderIntegrationIssueSeverityDto.Critical,
                        "Security identifier is required.",
                        "security.cusip",
                        "Map CUSIP before activation.")
                ]),
            stagingCount: 1,
            quarantineCount: 2).ConfigureAwait(false);
        return store;
    }

    private static async Task<FileProviderIntegrationManifestStore> CreatePromotionReadyProviderIntegrationStoreAsync(string testRoot)
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var tenantStore = DefaultProviderIntegrationTenantStore(store);
        var manifest = CreateProviderIntegrationEndpointManifest();
        var connection = CreateProviderIntegrationEndpointConnection(manifest);
        await tenantStore.SaveManifestAsync(manifest).ConfigureAwait(false);
        await tenantStore.SaveConnectionAsync(connection).ConfigureAwait(false);
        var run = CreateProviderIntegrationEndpointSyncRun(
            "sync-run-ready",
            manifest,
            connection,
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            ProviderIntegrationProcessingStatusDto.Validated,
            received: 1,
            accepted: 1,
            quarantined: 0,
            issues: []);
        await tenantStore.SaveSyncRunAsync(run).ConfigureAwait(false);
        await SaveProviderIntegrationEndpointRawAsync(tenantStore, run).ConfigureAwait(false);
        await tenantStore.SaveStagingRecordAsync(new IntegrationStagingRecordDto(
            "staging-ready",
            "sync-run-ready",
            connection.ConnectionId,
            ProviderCapabilityKindDto.Positions,
            run.RawPayloadId!,
            "source-ready",
            $"{connection.ConnectionId}:Positions:source-ready",
            ProviderIntegrationEndpointJson("""{"providerAccountId":"A-100","internalAccountId":"internal-account-100","security":{"internalSecurityId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"},"quantity":100,"asOf":"2026-06-16"}"""),
            [],
            ProviderIntegrationProcessingStatusDto.Validated,
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"))).ConfigureAwait(false);
        return store;
    }

    private static async Task SaveProviderIntegrationEndpointRunAsync(
        IProviderIntegrationManifestStore store,
        ProviderIntegrationSyncRunDto syncRun,
        int stagingCount,
        int quarantineCount)
    {
        await store.SaveSyncRunAsync(syncRun).ConfigureAwait(false);
        await SaveProviderIntegrationEndpointRawAsync(store, syncRun).ConfigureAwait(false);
        for (var index = 0; index < stagingCount; index++)
        {
            await store.SaveStagingRecordAsync(
                new IntegrationStagingRecordDto(
                    $"staging-{syncRun.SyncRunId}-{index}",
                    syncRun.SyncRunId,
                    syncRun.ConnectionId,
                    syncRun.Capability,
                    syncRun.RawPayloadId ?? "payload-missing",
                    $"source-{index}",
                    $"{syncRun.ConnectionId}:{syncRun.Capability}:source-{index}",
                    ProviderIntegrationEndpointJson("""{"providerAccountId":"A-100","quantity":100,"asOf":"2026-06-16"}"""),
                    [],
                    ProviderIntegrationProcessingStatusDto.Validated,
                    syncRun.StartedAt)).ConfigureAwait(false);
        }

        for (var index = 0; index < quarantineCount; index++)
        {
            await store.SaveQuarantinedRecordAsync(
                new QuarantinedRecordDto(
                    $"quarantine-{syncRun.SyncRunId}-{index}",
                    syncRun.SyncRunId,
                    syncRun.ConnectionId,
                    syncRun.Capability,
                    ProviderIntegrationEndpointJson("""{"account_id":"A-100"}"""),
                    ProviderIntegrationEndpointJson("""{"providerAccountId":"A-100"}"""),
                    syncRun.Issues,
                    ProviderIntegrationProcessingStatusDto.Quarantined,
                    syncRun.StartedAt)).ConfigureAwait(false);
        }
    }

    private static Task SaveProviderIntegrationEndpointRawAsync(IProviderIntegrationManifestStore store, ProviderIntegrationSyncRunDto run)
        => store.SaveRawPayloadAsync(new(run.RawPayloadId!, run.ProviderId, run.ConnectionId, run.Capability,
            run.EndpointKey, run.SyncRunId, run.StartedAt, new Dictionary<string, string> { ["statusCode"] = "200" },
            JsonSerializer.SerializeToElement(new { positions = Enumerable.Range(0, run.RecordsReceived).Select(index => new { source_id = $"source-{index}", account_id = "A-100", quantity = 100, as_of = "2026-06-16" }).ToArray() }),
            $"{run.ManifestId}:v{run.ManifestReference!.ManifestVersion}", ProviderIntegrationProcessingStatusDto.Received)
        {
            ManifestReference = run.ManifestReference,
            OriginalManifestReference = run.OriginalManifestReference
        });

    private static ProviderIntegrationSyncRunDto CreateProviderIntegrationEndpointSyncRun(
        string syncRunId,
        ProviderIntegrationManifestDto manifest,
        IntegrationProviderConnectionDto connection,
        DateTimeOffset startedAt,
        ProviderIntegrationProcessingStatusDto status,
        int received,
        int accepted,
        int quarantined,
        IReadOnlyList<ValidationIssueDto> issues)
        => new(
            syncRunId,
            manifest.ManifestId,
            connection.ConnectionId,
            manifest.ProviderId,
            ProviderCapabilityKindDto.Positions,
            "positions",
            startedAt,
            startedAt.AddMinutes(2),
            status,
            received,
            accepted,
            quarantined,
            $"payload-{syncRunId}",
            issues)
        {
            ManifestReference = ProviderIntegrationManifestIdentity.Create(manifest),
            OriginalManifestReference = ProviderIntegrationManifestIdentity.Create(manifest)
        };

    private static ProviderIntegrationManifestDto CreateProviderIntegrationEndpointManifest()
        => new(
            "manifest-custodian-abc-v1",
            1,
            "custodian-abc",
            "Custodian ABC",
            IntegrationTypeDto.Rest,
            "production",
            new ProviderIntegrationAuthConfigDto(
                ProviderIntegrationAuthTypeDto.OAuth2,
                "https://api.example.com/oauth/token",
                ["positions.read"],
                new Dictionary<string, string>()),
            [
                new ProviderCapabilityDto(
                    ProviderCapabilityKindDto.Positions,
                    Enabled: true,
                    RequiresCertifiedAdapter: false,
                    RequiredCanonicalFields: ["providerAccountId", "quantity", "asOf"])
            ],
            [],
            [],
            new SyncScheduleDto(
                "incremental",
                "daily",
                "06:00",
                "America/New_York",
                ProviderIntegrationCursorTypeDto.Timestamp,
                "updated_at",
                "monthly"),
            [],
            new ProviderIntegrationActivationPolicyDto(
                RequiresAuthenticationTest: true,
                RequiresEndpointTest: true,
                RequiresDryRun: true,
                RequiresApproval: true,
                ProductionWriteCapabilitiesAllowed: false,
                RequiredIssueCodes: []),
            ProviderIntegrationActivationStateDto.DryRunPassed,
            "ops@example.com",
            DateTimeOffset.Parse("2026-06-16T09:00:00Z"),
            ApprovedBy: null,
            ApprovedAt: null,
            ChangeReason: "Workstation monitor endpoint test manifest");

    private static ProviderIntegrationManifestDto CreateProviderIntegrationReplayManifest()
        => CreateProviderIntegrationEndpointManifest() with
        {
            ManifestVersion = 2,
            FieldMappings = new[]
            {
                ProviderIntegrationReplayMapping("$.account_id", "providerAccountId", "trim", required: true),
                ProviderIntegrationReplayMapping("$.quantity", "quantity", "decimal", required: true, constantValue: "100"),
                ProviderIntegrationReplayMapping("$.as_of_date", "asOf", "date", required: true, constantValue: "2026-06-16"),
                ProviderIntegrationReplayMapping("$.cusip", "security.cusip", "uppercase", required: true, constantValue: "9128285M8")
            },
            ChangeReason = "Replay mapping update"
        };

    private static FieldMappingDto ProviderIntegrationReplayMapping(
        string sourcePath,
        string targetField,
        string transform,
        bool required,
        string? constantValue = null)
        => new(
            ProviderCapabilityKindDto.Positions,
            sourcePath,
            targetField,
            new TransformRuleDto(transform, new Dictionary<string, string>()),
            required,
            ProviderMappingConfidenceDto.Approved,
            DefaultValue: null,
            constantValue);

    private static IntegrationProviderConnectionDto CreateProviderIntegrationEndpointConnection(ProviderIntegrationManifestDto manifest)
        => new(
            "connection-alpha",
            manifest.ProviderId,
            manifest.ManifestId,
            "General Account",
            manifest.Environment,
            ProviderIntegrationActivationStateDto.DryRunPassed,
            "vault://provider-credentials/custodian-abc/general-account",
            [ProviderCapabilityKindDto.Positions],
            "ops@example.com",
            DateTimeOffset.Parse("2026-06-16T09:00:00Z"),
            DateTimeOffset.Parse("2026-06-16T09:05:00Z"),
            ApprovalEvidenceId: null);

    private static string ProviderIntegrationMonitorRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationConnectionMonitor.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationSyncRunsRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationConnectionSyncRuns.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationSyncPlanRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationConnectionSyncPlan.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationRunDueSyncRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationConnectionRunDueSync.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationStagingReviewRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationStagingReview.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationIdentityResolutionRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationIdentityResolution.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationPromotionReadinessRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationPromotionReadiness.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationReconciliationHandoffHistoryRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationReconciliationHandoffHistory.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationQuarantineReviewRoute(string connectionId)
        => UiApiRoutes.WorkstationProviderIntegrationQuarantineReview.Replace(
            "{connectionId}",
            Uri.EscapeDataString(connectionId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationTemplateRoute(string manifestId)
        => UiApiRoutes.WorkstationProviderIntegrationTemplateById.Replace(
            "{manifestId}",
            Uri.EscapeDataString(manifestId),
            StringComparison.Ordinal);

    private static string ProviderIntegrationReadinessRoute(string manifestId)
        => UiApiRoutes.WorkstationProviderIntegrationManifestReadiness.Replace(
            "{manifestId}",
            Uri.EscapeDataString(manifestId),
            StringComparison.Ordinal);

    private static ManualCsvProviderIntegrationDryRunRequestDto CreateManualCsvDryRunRequest(
        ProviderIntegrationManifestDto manifest,
        IntegrationProviderConnectionDto connection)
        => new(
            "sync-run-manual-endpoint-1",
            manifest.ManifestId,
            connection.ConnectionId,
            ProviderCapabilityKindDto.Positions,
            "positions.csv",
            """
            account_id,cusip,quantity,as_of,source_id
            A-100,9128285M8,100,2026-06-16,POS-1
            """,
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"));

    private static ProviderIntegrationRestDryRunRequestDto CreateRestDryRunRequest(
        ProviderIntegrationManifestDto manifest,
        IntegrationProviderConnectionDto connection)
        => new(
            "sync-run-rest-endpoint-1",
            manifest.ManifestId,
            connection.ConnectionId,
            ProviderCapabilityKindDto.Positions,
            "positions",
            new Dictionary<string, string> { ["accountId"] = "A-100" },
            new Dictionary<string, string>(),
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            MaxPages: 1);

    private static ProviderIntegrationRunDueSyncRequestDto CreateRunDueSyncRequest(
        IntegrationProviderConnectionDto connection,
        bool includePathParameters = true)
        => new(
            connection.ConnectionId,
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            "operator@example.com",
            MaxPages: 1,
            includePathParameters
                ? new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    [ProviderCapabilityKindDto.Positions.ToString()] = new Dictionary<string, string>
                    {
                        ["accountId"] = "A-100"
                    }
                }
                : new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>());

    private static ProviderIntegrationSchemaDriftCheckRequestDto CreateProviderIntegrationSchemaDriftRequest(
        ProviderIntegrationManifestDto manifest,
        IntegrationProviderConnectionDto connection)
        => new(
            manifest.ManifestId,
            connection.ConnectionId,
            ProviderCapabilityKindDto.Positions,
            "positions",
            "sync-run-schema-endpoint-1",
            "payload-schema-endpoint-1",
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:05:00Z"));

    private static Task SaveProviderIntegrationRawPayloadAsync(
        IProviderIntegrationManifestStore store,
        ProviderIntegrationManifestDto manifest,
        IntegrationProviderConnectionDto connection,
        string syncRunId,
        string payloadId,
        string rawPayload)
        => store.SaveRawPayloadAsync(
            new RawIngestionPayloadDto(
                payloadId,
                manifest.ProviderId,
                connection.ConnectionId,
                ProviderCapabilityKindDto.Positions,
                "positions",
                syncRunId,
                DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
                new Dictionary<string, string> { ["source"] = "workstation-endpoint-test" },
                ProviderIntegrationEndpointJson(rawPayload),
                $"{manifest.ManifestId}:v{manifest.ManifestVersion}",
                ProviderIntegrationProcessingStatusDto.Received)
            {
                ManifestReference = ProviderIntegrationManifestIdentity.Create(manifest),
                OriginalManifestReference = ProviderIntegrationManifestIdentity.Create(manifest)
            });

    private static IntegrationProviderConnectionDto CreateProviderIntegrationManualCsvConnection(
        ProviderIntegrationManifestDto manifest)
        => new(
            "connection-manual-csv",
            manifest.ProviderId,
            manifest.ManifestId,
            "Manual CSV Test",
            "test",
            ProviderIntegrationActivationStateDto.Draft,
            "vault://provider-credentials/manual-csv/test",
            [ProviderCapabilityKindDto.Positions],
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            ApprovalEvidenceId: null);

    private static IntegrationProviderConnectionDto CreateProviderIntegrationRestConnection(
        ProviderIntegrationManifestDto manifest)
        => new(
            "connection-rest-custodian",
            manifest.ProviderId,
            manifest.ManifestId,
            "Custodian REST Test",
            "test",
            ProviderIntegrationActivationStateDto.Draft,
            "vault://provider-credentials/custodian-rest/test",
            [ProviderCapabilityKindDto.Positions],
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            ApprovalEvidenceId: null);

    private static ProviderIntegrationSetupSaveRequestDto CreateProviderIntegrationSetupSaveRequest(
        string connectionManifestId = "manifest-setup-endpoint-v1")
    {
        var manifest = new ProviderIntegrationManifestDto(
            "manifest-setup-endpoint-v1",
            1,
            "provider-setup",
            "Provider Setup",
            IntegrationTypeDto.Rest,
            "test",
            new ProviderIntegrationAuthConfigDto(
                ProviderIntegrationAuthTypeDto.OAuth2,
                "https://api.example.com/oauth/token",
                ["positions.read"],
                new Dictionary<string, string>()),
            [
                new ProviderCapabilityDto(
                    ProviderCapabilityKindDto.Positions,
                    Enabled: true,
                    RequiresCertifiedAdapter: false,
                    RequiredCanonicalFields: ["providerAccountId", "quantity", "asOf"])
            ],
            [],
            [
                ProviderIntegrationActivationMapping("providerAccountId"),
                ProviderIntegrationActivationMapping("quantity")
            ],
            new SyncScheduleDto(
                "incremental",
                "daily",
                "06:00",
                "America/New_York",
                ProviderIntegrationCursorTypeDto.Timestamp,
                "updated_at",
                "monthly"),
            [],
            new ProviderIntegrationActivationPolicyDto(
                RequiresAuthenticationTest: true,
                RequiresEndpointTest: true,
                RequiresDryRun: true,
                RequiresApproval: true,
                ProductionWriteCapabilitiesAllowed: false,
                RequiredIssueCodes: []),
            ProviderIntegrationActivationStateDto.Draft,
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T14:30:00Z"),
            ApprovedBy: null,
            ApprovedAt: null,
            ChangeReason: "Endpoint setup draft");
        var connection = new IntegrationProviderConnectionDto(
            "connection-setup-endpoint",
            manifest.ProviderId,
            connectionManifestId,
            "Provider Setup Test",
            manifest.Environment,
            ProviderIntegrationActivationStateDto.Draft,
            "vault://provider-credentials/provider-setup/test",
            [ProviderCapabilityKindDto.Positions],
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T14:30:00Z"),
            DateTimeOffset.Parse("2026-06-16T14:30:00Z"),
            ApprovalEvidenceId: null);
        return new ProviderIntegrationSetupSaveRequestDto(
            manifest,
            connection,
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T15:00:00Z"),
            "Saved from workstation endpoint.");
    }

    private static ProviderIntegrationOpenApiImportRequestDto CreateProviderIntegrationOpenApiImportRequest()
        => new(
            "manifest-openapi-endpoint-v1",
            "openapi-custodian",
            "OpenAPI Custodian",
            "test",
            ProviderIntegrationAuthTypeDto.OAuth2,
            "https://api.example.com/oauth/token",
            ["positions.read"],
            [ProviderCapabilityKindDto.Positions],
            """
            {
              "openapi": "3.0.0",
              "info": { "title": "Custodian API", "version": "1.0" },
              "servers": [{ "url": "https://api.example.com" }],
              "paths": {
                "/v1/accounts/{accountId}/positions": {
                  "get": {
                    "operationId": "listPositions",
                    "summary": "List account positions",
                    "parameters": [
                      { "name": "accountId", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "updated_since", "in": "query", "schema": { "type": "string" } }
                    ],
                    "responses": {
                      "200": {
                        "content": {
                          "application/json": {
                            "schema": {
                              "type": "object",
                              "properties": {
                                "positions": {
                                  "type": "array",
                                  "items": { "$ref": "#/components/schemas/Position" }
                                },
                                "nextCursor": { "type": "string" }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
                  "Position": {
                    "type": "object",
                    "properties": {
                      "account_id": { "type": "string" },
                      "cusip": { "type": "string" },
                      "quantity": { "type": "number" },
                      "as_of_date": { "type": "string", "format": "date" },
                      "currency": { "type": "string" }
                    }
                  }
                }
              }
            }
            """,
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            "Imported from workstation endpoint test.");

    private static ProviderIntegrationActivationRequestDto CreateProviderIntegrationActivationRequest(
        ProviderIntegrationManifestDto manifest,
        Meridian.Contracts.Integrations.ProviderConnectionDto connection)
        => new(
            manifest.ManifestId,
            connection.ConnectionId,
            "approver@example.com",
            DateTimeOffset.Parse("2026-06-16T14:00:00Z"),
            "approval-evidence-endpoint-1",
            "Approved from workstation endpoint test.")
        {
            ExpectedManifestReference = ProviderIntegrationManifestIdentity.Create(manifest)
        };

    private static ProviderIntegrationManifestDto CreateProviderIntegrationActivationManifest(
        bool missingQuantityMapping = false)
        => new(
            "manifest-activation-endpoint-v1",
            1,
            "provider-alpha",
            "Provider Alpha",
            IntegrationTypeDto.Rest,
            "production",
            new ProviderIntegrationAuthConfigDto(
                ProviderIntegrationAuthTypeDto.OAuth2,
                "https://api.example.com/oauth/token",
                ["positions.read"],
                new Dictionary<string, string>()),
            [
                new ProviderCapabilityDto(
                    ProviderCapabilityKindDto.Positions,
                    Enabled: true,
                    RequiresCertifiedAdapter: false,
                    RequiredCanonicalFields: ["providerAccountId", "quantity", "asOf"])
            ],
            [],
            missingQuantityMapping
                ?
                [
                    ProviderIntegrationActivationMapping("providerAccountId"),
                    ProviderIntegrationActivationMapping("asOf")
                ]
                :
                [
                    ProviderIntegrationActivationMapping("providerAccountId"),
                    ProviderIntegrationActivationMapping("quantity"),
                    ProviderIntegrationActivationMapping("asOf")
                ],
            new SyncScheduleDto(
                "incremental",
                "daily",
                "06:00",
                "America/New_York",
                ProviderIntegrationCursorTypeDto.Timestamp,
                "updated_at",
                "monthly"),
            [],
            new ProviderIntegrationActivationPolicyDto(
                RequiresAuthenticationTest: true,
                RequiresEndpointTest: true,
                RequiresDryRun: true,
                RequiresApproval: true,
                ProductionWriteCapabilitiesAllowed: false,
                RequiredIssueCodes: []),
            ProviderIntegrationActivationStateDto.DryRunPassed,
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            ApprovedBy: null,
            ApprovedAt: null,
            ChangeReason: "Endpoint activation test manifest");

    private static FieldMappingDto ProviderIntegrationActivationMapping(string targetField)
        => new(
            ProviderCapabilityKindDto.Positions,
            $"$.{targetField.Replace('.', '_')}",
            targetField,
            null,
            Required: true,
            ProviderMappingConfidenceDto.Approved,
            DefaultValue: null,
            ConstantValue: null);

    private static Meridian.Contracts.Integrations.ProviderConnectionDto CreateProviderIntegrationActivationConnection(
        ProviderIntegrationManifestDto manifest)
        => new(
            "connection-activation-endpoint",
            manifest.ProviderId,
            manifest.ManifestId,
            "Provider Alpha Production",
            manifest.Environment,
            ProviderIntegrationActivationStateDto.DryRunPassed,
            "vault://provider-credentials/provider-alpha/production",
            [ProviderCapabilityKindDto.Positions],
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            DateTimeOffset.Parse("2026-06-16T12:05:00Z"),
            ApprovalEvidenceId: null);

    private sealed class ProviderIntegrationEndpointTransport : IProviderIntegrationHttpTransport
    {
        private readonly Queue<ProviderIntegrationHttpResponse> responses;

        public ProviderIntegrationEndpointTransport(params ProviderIntegrationHttpResponse[] responses)
        {
            this.responses = new Queue<ProviderIntegrationHttpResponse>(responses);
        }

        public List<ProviderIntegrationHttpRequest> Requests { get; } = [];

        public Task<ProviderIntegrationHttpResponse> SendAsync(
            ProviderIntegrationHttpRequest request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(responses.Count == 0
                ? new ProviderIntegrationHttpResponse(500, new Dictionary<string, string>(), "{}")
                : responses.Dequeue());
        }
    }

    private static IProviderIntegrationManifestStore DefaultProviderIntegrationTenantStore(
        FileProviderIntegrationManifestStore store)
        => ((IProviderIntegrationTenantManifestStoreFactory)store).ForTenant(DefaultProviderIntegrationTenantId);

    private static string CreateProviderIntegrationTestRoot()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), $"mdc_provider_integration_endpoint_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
        return testRoot;
    }

    private static void DeleteProviderIntegrationTestRoot(string testRoot)
    {
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private static JsonElement ProviderIntegrationEndpointJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
