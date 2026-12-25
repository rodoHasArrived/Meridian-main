using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.FundStructure;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

[Trait("Category", "Integration")]
public sealed class FundStructureEndpointTests : IClassFixture<FundStructureEndpointTestFixture>
{
    private const string TestPassHash = "pbkdf2-sha256$210000$DdocJLRlUqhBZlBR8YAatA==$MpNJJHhFb6+it6jMKuIzwHtg9Lq/WehIjKrC1m6TRQU=";

    private readonly FundStructureEndpointTestFixture _fixture;
    private readonly HttpClient _client;

    public FundStructureEndpointTests(FundStructureEndpointTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    [Fact]
    public async Task SetupDraftValidate_WithMissingFields_ReturnsSharedValidationSummary()
    {
        var draft = CreateSetupDraft() with
        {
            AccountHandoff = new FundStructureSetupAccountHandoffDraftDto(string.Empty, string.Empty, AccountTypeDto.Brokerage, "US")
        };

        // Draft validation now declares the same permission set as draft creation, so the
        // validation behaviour under test sits behind an authorized client.
        using var client = _fixture.CreatePermittedClient(UserPermission.ManageDirectLending);
        var response = await client.PostAsJsonAsync("/api/fund-structure/setup-drafts/validate", draft);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundStructureSetupPreviewDto>();
        payload.Should().NotBeNull();
        payload!.ValidationSummary.IsValid.Should().BeFalse();
        payload.ValidationSummary.Issues.Should().Contain(issue => issue.FieldPath == "accountHandoff.accountCode");
    }

    [Fact]
    public async Task SetupDraftCreate_WithValidAccountingSession_CreatesStructureThroughSharedEndpointWorkflow()
    {
        var originalUsers = _fixture.Configuration["MDC_USERS"];
        _fixture.Configuration["MDC_USERS"] = $$"""[{"username":"fund-ops","passwordHash":"{{TestPassHash}}","role":"Accounting"}]""";

        try
        {
            var session = await LoginAndGetAuthenticatedSessionAsync("fund-ops", "test-pass");
            session.Role.Should().Be(nameof(UserRole.Accounting));
            session.PermissionNames.Should().Contain(nameof(UserPermission.ManageDirectLending));
            var draft = CreateSetupDraft();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/fund-structure/setup-drafts/create")
            {
                Content = JsonContent.Create(draft)
            };
            request.Headers.Add("Cookie", session.CookieHeader);
            request.Headers.Add("X-CSRF-Token", session.CsrfToken);

            var response = await _client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var payload = await response.Content.ReadFromJsonAsync<FundStructureSetupResultDto>();
            payload.Should().NotBeNull();
            payload!.Organization.Code.Should().Be("ORG-SETUP");
            payload.BusinessLane.Code.Should().Be("BUS-SETUP");
            payload.Fund.Should().NotBeNull();
            payload.InvestmentPortfolio.Code.Should().Be("PORT-SETUP");
            payload.AccountHandoffAssignment.AssignmentType.Should().Be(FundStructureSetupWorkflowService.AccountHandoffAssignmentType);
            payload.AccountHandoffAssignment.NodeId.Should().Be(payload.InvestmentPortfolio.InvestmentPortfolioId);
        }
        finally
        {
            _fixture.Configuration["MDC_USERS"] = originalUsers;
        }
    }

    [Fact]
    public async Task SetupDraftCreate_WithReadOnlySession_ReturnsForbidden()
    {
        var originalUsers = _fixture.Configuration["MDC_USERS"];
        _fixture.Configuration["MDC_USERS"] = $$"""[{"username":"read-only","passwordHash":"{{TestPassHash}}","role":"ReadOnly"}]""";

        try
        {
            var session = await LoginAndGetAuthenticatedSessionAsync("read-only", "test-pass");
            session.Role.Should().Be(nameof(UserRole.ReadOnly));
            session.PermissionNames.Should().NotContain(nameof(UserPermission.ManageDirectLending));
            var draft = CreateSetupDraft() with { RequestedBy = "spoofed-admin" };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/fund-structure/setup-drafts/create")
            {
                Content = JsonContent.Create(draft)
            };
            request.Headers.Add("Cookie", session.CookieHeader);
            request.Headers.Add("X-CSRF-Token", session.CsrfToken);

            var response = await _client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            _fixture.Configuration["MDC_USERS"] = originalUsers;
        }
    }

    [Fact]
    public async Task SetupDraftCreate_WithoutSession_ReturnsUnauthorizedInsteadOfTrustingRequestedBy()
    {
        var draft = CreateSetupDraft() with { RequestedBy = "client-supplied-actor" };

        var response = await _client.PostAsJsonAsync("/api/fund-structure/setup-drafts/create", draft);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task LegalEntityProfileEndpoint_WithManagePermission_UpdatesLifecycleAndBeneficialOwners()
    {
        await using var app = await CreateFundStructureAuthorizationAppAsync(UserPermission.ManageFundStructure);
        var client = app.GetTestClient();
        var structureService = app.Services.GetRequiredService<IFundStructureService>();
        var entityId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 04, 12, 0, 0, 0, TimeSpan.Zero);

        await structureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            entityId,
            LegalEntityTypeDto.Vehicle,
            "SPV-ENDPOINT",
            "Endpoint SPV LLC",
            "US-DE",
            "USD",
            now,
            "endpoint-test",
            LegalForm: LegalEntityFormDto.LimitedLiabilityCompany,
            RegistrationNumber: "DE-SPV-ENDPOINT"));

        var response = await client.PutAsJsonAsync(
            $"/api/fund-structure/entities/{entityId}",
            new UpdateLegalEntityProfileRequest(
                Guid.Empty,
                "fund-ops",
                LifecycleStatus: LegalEntityLifecycleStatusDto.Restructuring,
                BeneficialOwners:
                [
                    new BeneficialOwnerSummaryDto("Sponsor GP", 80m, IsControlPerson: true),
                    new BeneficialOwnerSummaryDto("Co-investor LLC", 20m)
                ],
                LifecycleEvent: new LegalEntityLifecycleEventDto(
                    Guid.NewGuid(),
                    LegalEntityLifecycleEventKindDto.SpvRollup,
                    now.AddDays(1),
                    "fund-ops",
                    "Rolled feeder SPV into master structure.")));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<LegalEntitySummaryDto>();
        payload.Should().NotBeNull();
        payload!.LegalForm.Should().Be(LegalEntityFormDto.LimitedLiabilityCompany);
        payload.LifecycleStatus.Should().Be(LegalEntityLifecycleStatusDto.Restructuring);
        payload.BeneficialOwners.Should().Contain(owner => owner.OwnerName == "Co-investor LLC" && owner.OwnershipPercent == 20m);
        payload.LifecycleEvents.Should().Contain(lifecycleEvent => lifecycleEvent.EventKind == LegalEntityLifecycleEventKindDto.SpvRollup);
    }

    [Fact]
    public async Task LegalEntityProfileEndpoint_ReadOnlyAuthenticatedOperator_ReturnsForbidden()
    {
        await using var app = await CreateFundStructureAuthorizationAppAsync(UserPermission.ViewAnalytics);
        var client = app.GetTestClient();
        var structureService = app.Services.GetRequiredService<IFundStructureService>();
        var entityId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 04, 12, 0, 0, 0, TimeSpan.Zero);

        await structureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            entityId,
            LegalEntityTypeDto.Vehicle,
            "SPV-READONLY",
            "Readonly SPV LLC",
            "US-DE",
            "USD",
            now,
            "endpoint-test"));

        var response = await client.PutAsJsonAsync(
            $"/api/fund-structure/entities/{entityId}",
            new UpdateLegalEntityProfileRequest(
                Guid.Empty,
                "read-only",
                LifecycleStatus: LegalEntityLifecycleStatusDto.Restructuring));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OwnershipLifecycleEndpoints_UpdateExpireAndValidateGraph()
    {
        await using var app = await CreateFundStructureAuthorizationAppAsync(UserPermission.ManageFundStructure);
        var client = app.GetTestClient();
        var structureService = app.Services.GetRequiredService<IFundStructureService>();
        var organizationId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 04, 12, 0, 0, 0, TimeSpan.Zero);

        await structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            $"ORG-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Organization",
            "USD",
            now,
            "endpoint-test"));
        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            businessId,
            organizationId,
            BusinessKindDto.FundManager,
            $"BUS-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Business",
            "USD",
            now,
            "endpoint-test"));
        await structureService.CreateFundAsync(new CreateFundRequest(
            fundId,
            $"FND-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Fund",
            "USD",
            now,
            "endpoint-test",
            BusinessId: businessId));
        await structureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            entityId,
            LegalEntityTypeDto.Fund,
            $"ENT-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Entity",
            "US-DE",
            "USD",
            now,
            "endpoint-test"));
        await structureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            linkId,
            fundId,
            entityId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "endpoint-test",
            OwnershipPercent: 100m,
            IsPrimary: true,
            Notes: "endpoint-test"));

        var updateResponse = await client.PutAsJsonAsync(
            $"/api/fund-structure/links/{linkId}",
            new UpdateOwnershipLinkRequest(
                Guid.Empty,
                OwnershipRelationshipTypeDto.Owns,
                now,
                "endpoint-test",
                OwnershipPercent: 60m,
                IsPrimary: true,
                Notes: "endpoint update"));
        var validateResponse = await client.PostAsJsonAsync(
            "/api/fund-structure/links/validate",
            new ValidateOwnershipGraphRequest(AsOf: now.AddHours(1)));
        var expireResponse = await client.PostAsJsonAsync(
            $"/api/fund-structure/links/{linkId}/expire",
            new ExpireOwnershipLinkRequest(
                Guid.Empty,
                now.AddDays(1),
                "endpoint-test",
                "endpoint expiration"));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        validateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        expireResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<OwnershipLinkDto>();
        var validation = await validateResponse.Content.ReadFromJsonAsync<OwnershipGraphValidationResultDto>();
        var expired = await expireResponse.Content.ReadFromJsonAsync<OwnershipLinkDto>();

        updated.Should().NotBeNull();
        updated!.OwnershipLinkId.Should().Be(linkId);
        updated.RelationshipType.Should().Be(OwnershipRelationshipTypeDto.Owns);
        updated.OwnershipPercent.Should().Be(60m);
        validation.Should().NotBeNull();
        validation!.IsValid.Should().BeTrue();
        expired.Should().NotBeNull();
        expired!.EffectiveTo.Should().Be(now.AddDays(1));
        expired.Notes.Should().Be("endpoint expiration");
    }


    [Fact]
    public async Task OwnershipLifecycleEndpoints_ReadOnlyAuthenticatedOperator_ReturnsForbiddenAndDoesNotMutate()
    {
        // Scenario: fund-governance tampering attempt during an accounting close.
        await using var app = await CreateFundStructureAuthorizationAppAsync(UserPermission.ViewAnalytics);
        var client = app.GetTestClient();
        var structureService = app.Services.GetRequiredService<IFundStructureService>();
        var seed = await SeedOwnershipLinkAsync(structureService);

        var updateResponse = await client.PutAsJsonAsync(
            $"/api/fund-structure/links/{seed.LinkId}",
            new UpdateOwnershipLinkRequest(
                Guid.Empty,
                OwnershipRelationshipTypeDto.Owns,
                seed.EffectiveFrom,
                "readonly-operator",
                OwnershipPercent: 60m,
                IsPrimary: true,
                Notes: "unauthorized update"));
        var expireResponse = await client.PostAsJsonAsync(
            $"/api/fund-structure/links/{seed.LinkId}/expire",
            new ExpireOwnershipLinkRequest(
                Guid.Empty,
                seed.EffectiveFrom.AddDays(1),
                "readonly-operator",
                "unauthorized expiration"));
        var replaceResponse = await client.PostAsJsonAsync(
            $"/api/fund-structure/links/{seed.LinkId}/replace",
            new ReplaceOwnershipLinkRequest(
                Guid.Empty,
                Guid.NewGuid(),
                seed.FundId,
                seed.ChildNodeId,
                OwnershipRelationshipTypeDto.Owns,
                seed.EffectiveFrom.AddDays(2),
                "readonly-operator",
                OwnershipPercent: 100m,
                IsPrimary: true,
                Notes: "unauthorized replacement"));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        expireResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        replaceResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var graph = await structureService.GetFundStructureGraphAsync(
            new FundStructureQuery(AsOf: seed.EffectiveFrom.AddDays(3)));
        graph.OwnershipLinks.Should().HaveCount(1);
        var unchanged = graph.OwnershipLinks.Single(link => link.OwnershipLinkId == seed.LinkId);
        unchanged.RelationshipType.Should().Be(OwnershipRelationshipTypeDto.Owns);
        unchanged.OwnershipPercent.Should().Be(100m);
        unchanged.IsPrimary.Should().BeTrue();
        unchanged.EffectiveTo.Should().BeNull();
        unchanged.Notes.Should().Be("endpoint-test");
    }

    [Fact]
    public async Task GetWorkspaceView_WithSeededFundProfile_ReturnsWorkspaceProjection()
    {
        var seed = await SeedFundWorkspaceAsync();

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/workspace-view?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&currency=USD");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundOperationsWorkspaceDto>();

        payload.Should().NotBeNull();
        payload!.FundProfileId.Should().Be(seed.FundProfileId);
        payload.DisplayName.Should().Be(seed.DisplayName);
        payload.RecordedRunCount.Should().BeGreaterThan(0);
        payload.Accounts.Should().Contain(account => account.AccountId == seed.BankAccountId);
        payload.BankSnapshots.Should().Contain(snapshot => snapshot.AccountId == seed.BankAccountId);
        payload.Ledger.JournalEntryCount.Should().BeGreaterThan(0);
        payload.Nav.TotalNav.Should().NotBe(0m);
        payload.Reporting.ProfileCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task GetNavComparison_WithSeededFundProfile_ReturnsAPeriodComparison()
    {
        var seed = await SeedFundWorkspaceAsync();

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/nav-comparison?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&currency=USD");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<PeriodComparisonDto>();
        payload.Should().NotBeNull();
        payload!.Subject.Should().Be(seed.DisplayName);
        payload.Status.Should().BeOneOf(PeriodComparisonStatus.Ready, PeriodComparisonStatus.Unavailable);
        payload.Notes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetNavTrend_WithSeededFundProfile_ReturnsMonthEndPointsEndingNow()
    {
        var seed = await SeedFundWorkspaceAsync();

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/nav-trend?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&months=3");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundNavTrendDto>();
        payload.Should().NotBeNull();
        payload!.FundProfileId.Should().Be(seed.FundProfileId);
        payload.Points.Count.Should().BeLessThanOrEqualTo(3);
        payload.Points.Select(static point => point.AsOf).Should().BeInAscendingOrder();
        payload.Points.Should().OnlyContain(static point =>
            point.GrossExposure == point.LongExposure + point.ShortExposure
            && point.NetExposure == point.LongExposure - point.ShortExposure);
        var json = await response.Content.ReadAsStringAsync();
        if (payload.Points.Count > 0)
        {
            json.Should().Contain("\"grossExposure\"").And.Contain("\"longExposure\"").And.Contain("\"shortExposure\"").And.Contain("\"netExposure\"");
        }
    }

    [Theory]
    [InlineData("/api/fund-structure/nav-comparison")]
    [InlineData("/api/fund-structure/nav-trend")]
    [InlineData("/api/fund-structure/nav-known-on?navDate=2026-11-30&knownOn=2026-12-05")]
    public async Task NavReads_WithoutFundProfile_ReturnBadRequest(string route)
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/fund-structure/nav-comparison?fundProfileId=fund-x")]
    [InlineData("/api/fund-structure/nav-trend?fundProfileId=fund-x")]
    [InlineData("/api/fund-structure/nav-known-on?fundProfileId=fund-x&navDate=2026-11-30&knownOn=2026-12-05")]
    public async Task NavReads_WithoutFundStructurePermission_AreForbidden(string route)
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.ViewTrades);

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetWorkspaceView_WithScopeQueryParameters_ParsesSelectionAndReturnsScopedLedgerDto()
    {
        var seed = await SeedFundWorkspaceAsync();

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/workspace-view?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&scopeKind=Entity&scopeId=entity-alpha");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundOperationsWorkspaceDto>();

        payload.Should().NotBeNull();
        payload!.Ledger.ScopeKind.Should().Be(FundLedgerScope.Entity);
        payload.Ledger.ScopeId.Should().Be("entity-alpha");
        payload.Ledger.TrialBalance.Should().NotBeNull();
        payload.Ledger.Journal.Should().NotBeNull();
    }

    [Fact]
    public async Task GetWorkspaceView_WithInvalidScopeKind_FallsBackToConsolidatedScope()
    {
        var seed = await SeedFundWorkspaceAsync();

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/workspace-view?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&scopeKind=invalid-value&scopeId=entity-alpha");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundOperationsWorkspaceDto>();

        payload.Should().NotBeNull();
        payload!.Ledger.ScopeKind.Should().Be(FundLedgerScope.Consolidated);
        payload.Ledger.ScopeId.Should().Be("entity-alpha");
    }

    [Fact]
    public async Task GetWorkspaceView_WithoutFundProfileId_ReturnsBadRequest()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync("/api/fund-structure/workspace-view");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetWorkspaceView_WithSelectedLedgerIds_ConstrainsWorkspaceProjection()
    {
        var seed = await SeedFundWorkspaceAsync(["run-selected-001", "run-selected-002", "run-selected-003"]);

        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            $"/api/fund-structure/workspace-view?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&selectedLedgerIds=run-selected-001&selectedLedgerIds=run-selected-003");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundOperationsWorkspaceDto>();

        payload.Should().NotBeNull();
        payload!.RecordedRunCount.Should().Be(2);
        payload.RelatedRunIds.Should().BeEquivalentTo(["run-selected-001", "run-selected-003"]);
        payload.Ledger.JournalEntryCount.Should().Be(4);
    }

    [Fact]
    public async Task PreviewReportPack_LegacyEndpoint_ReturnsGoneWithCanonicalReadinessRoute()
    {
        const string callerFund = "caller-controlled-fund";

        var response = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-pack-preview",
            new FundReportPackPreviewRequestDto(
                FundProfileId: callerFund,
                ReportKind: GovernanceReportKindDto.TrialBalance));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        body.Should().Contain("/api/fund-structure/reporting/runs/readiness");
        body.Should().NotContain(callerFund);
    }


    [Fact]
    public async Task GenerateReportPack_LegacyEndpoint_ReturnsGoneWithoutBindingClientActor()
    {
        const string clientActor = "client-must-not-own-audit-actor";

        var response = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-packs",
            new FundReportPackGenerateRequestDto(
                FundProfileId: "fund-legacy",
                AuditActor: clientActor,
                CorrelationId: "client-correlation",
                ExpectedSchemaVersion: GovernanceReportPackContract.CurrentSchemaVersion));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        body.Should().Contain("/api/fund-structure/reporting/runs");
        body.Should().NotContain(clientActor);
        body.Should().NotContain("client-correlation");
    }


    [Fact]
    public async Task GetReportPacks_WithSeededFundProfile_ReturnsHistory()
    {
        var seed = await SeedFundWorkspaceAsync();
        var generated = await SeedLegacyReportPackAsync(seed);
        using var client = _fixture.CreatePermittedClient(UserPermission.ViewReporting);

        var response = await client.GetAsync(
            $"/api/fund-structure/report-packs?fundProfileId={Uri.EscapeDataString(seed.FundProfileId)}&limit=5");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FundReportPackHistoryItemDto[]>();

        payload.Should().NotBeNull();
        payload!.Should().Contain(item => item.ReportId == generated.ReportId);
        payload.Single(item => item.ReportId == generated.ReportId).RelativeManifestPath.Should().EndWith("manifest.json");
        payload.Single(item => item.ReportId == generated.ReportId).SchemaVersion.Should().Be(GovernanceReportPackContract.CurrentSchemaVersion);
        payload.Single(item => item.ReportId == generated.ReportId).Status.Should().Be(GovernanceReportPackStatusDto.ReviewRequired);
        payload.Single(item => item.ReportId == generated.ReportId).ValidationIssueCount.Should().BeGreaterThan(0);
        payload.Single(item => item.ReportId == generated.ReportId).LifecycleEventCount.Should().Be(2);
    }

    [Fact]
    public async Task GetReportPack_ReturnsDetailOrNotFound()
    {
        var seed = await SeedFundWorkspaceAsync();
        var generated = await SeedLegacyReportPackAsync(seed);
        using var client = _fixture.CreatePermittedClient(UserPermission.ViewReporting);

        var detailResponse = await client.GetAsync($"/api/fund-structure/report-packs/{generated.ReportId}");
        detailResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await detailResponse.Content.ReadFromJsonAsync<FundReportPackSnapshotDto>();
        detail.Should().NotBeNull();
        detail!.ReportId.Should().Be(generated.ReportId);
        detail.SchemaVersion.Should().Be(GovernanceReportPackContract.CurrentSchemaVersion);

        var missingResponse = await client.GetAsync($"/api/fund-structure/report-packs/{Guid.NewGuid()}");
        missingResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("", "endpoint-test")]
    [InlineData("fund-bad", "")]
    public async Task GenerateReportPack_LegacyEndpoint_WithMissingFundOrActor_StillReturnsGone(
        string fundProfileId,
        string auditActor)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-packs",
            new FundReportPackGenerateRequestDto(
                FundProfileId: fundProfileId,
                AuditActor: auditActor));

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task GenerateReportPack_LegacyEndpoint_WithInvalidFormats_StillReturnsGone()
    {
        var emptyFormatsResponse = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-packs",
            new FundReportPackGenerateRequestDto(
                FundProfileId: "fund-bad-formats",
                AuditActor: "endpoint-test",
                Formats: []));
        var unsupportedFormatResponse = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-packs",
            new
            {
                fundProfileId = "fund-bad-formats",
                auditActor = "endpoint-test",
                formats = new[] { 999 }
            });
        var unsupportedSchemaResponse = await _client.PostAsJsonAsync(
            "/api/fund-structure/report-packs",
            new
            {
                fundProfileId = "fund-bad-formats",
                auditActor = "endpoint-test",
                expectedSchemaVersion = GovernanceReportPackContract.CurrentSchemaVersion + 1
            });

        emptyFormatsResponse.StatusCode.Should().Be(HttpStatusCode.Gone);
        unsupportedFormatResponse.StatusCode.Should().Be(HttpStatusCode.Gone);
        unsupportedSchemaResponse.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task GetCashFlowView_WithBlankLedgerGroupId_ReturnsBadRequest()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync("/api/fund-structure/cash-flow-view?scopeKind=LedgerGroup&ledgerGroupId=%20%20%20");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCashFlowView_WithInvalidLedgerGroupId_ReturnsBadRequest()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync("/api/fund-structure/cash-flow-view?scopeKind=LedgerGroup&ledgerGroupId=BAD/GROUP");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCashFlowView_WithCanonicalizedUnassignedLedgerGroupId_ReturnsNormalizedScope()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync("/api/fund-structure/cash-flow-view?scopeKind=LedgerGroup&ledgerGroupId=%20UNASSIGNED%20");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<GovernanceCashFlowViewDto>();

        payload.Should().NotBeNull();
        payload!.Scope.LedgerGroupId.Should().NotBeNull();
        payload.Scope.LedgerGroupId.GetValueOrDefault().Should().Be(LedgerGroupId.Unassigned);
        payload.Scope.DisplayName.Should().Be(LedgerGroupId.UnassignedValue);
    }

    [Fact]
    public async Task GetCashFlowView_WithUnassignedLedgerGroupAndNoScope_ReturnsEmptyWindowedView()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.AdminMaintenance);
        var response = await client.GetAsync(
            "/api/fund-structure/cash-flow-view?scopeKind=LedgerGroup&ledgerGroupId=unassigned&asOf=2026-04-12T15%3A45%3A00Z&currency=EUR&historicalDays=3&forecastDays=5&bucketDays=2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<GovernanceCashFlowViewDto>();

        payload.Should().NotBeNull();
        payload!.Scope.ScopeKind.Should().Be(GovernanceCashFlowScopeKindDto.LedgerGroup);
        payload.Scope.LedgerGroupId.Should().Be(LedgerGroupId.Unassigned);
        payload.Scope.AccountIds.Should().BeEmpty();
        payload.AccountCount.Should().Be(0);
        payload.Accounts.Should().BeEmpty();
        payload.RealizedEntries.Should().BeEmpty();
        payload.ProjectedEntries.Should().BeEmpty();
        payload.Currency.Should().Be("EUR");
        payload.HistoricalDays.Should().Be(3);
        payload.ForecastDays.Should().Be(5);
        payload.BucketDays.Should().Be(2);
        payload.HistoricalWindowStart.Should().Be(new DateTimeOffset(2026, 4, 10, 0, 0, 0, TimeSpan.Zero));
        payload.ProjectionWindowEnd.Should().Be(new DateTimeOffset(2026, 4, 18, 0, 0, 0, TimeSpan.Zero));
        payload.RealizedLadder.AsOf.Should().Be(payload.HistoricalWindowStart);
        payload.RealizedLadder.WindowEnd.Should().Be(new DateTimeOffset(2026, 4, 13, 0, 0, 0, TimeSpan.Zero));
        payload.ProjectedLadder.AsOf.Should().Be(new DateTimeOffset(2026, 4, 13, 0, 0, 0, TimeSpan.Zero));
        payload.ProjectedLadder.WindowEnd.Should().Be(payload.ProjectionWindowEnd);
        payload.RealizedLadder.Buckets.Should().HaveCount(2);
        payload.ProjectedLadder.Buckets.Should().HaveCount(3);
        payload.ProjectedLadder.Buckets.Should().OnlyContain(bucket =>
            bucket.ProjectedInflows == 0m &&
            bucket.ProjectedOutflows == 0m &&
            bucket.NetFlow == 0m &&
            bucket.Currency == "EUR" &&
            bucket.EventCount == 0);
        payload.VarianceSummary.ComparisonBasis.Should().Be("No accounts in scope.");
    }

    [Fact]
    public async Task AssignLedgerMapping_WithSyntheticAccountingPermissionContext_UpdatesWorkbenchMappingAndUsesInjectedActor()
    {
        var seed = await SeedFundWorkspaceAsync();
        using var client = _fixture.CreatePermittedClient(UserPermission.ManageFundStructure);
        client.DefaultRequestHeaders.Add("X-Test-Auth", "fund-accounting");
        var request = new LedgerMappingAssignmentRequestDto(
            AccountId: seed.BankAccountId,
            LedgerGroupId: "ENDPOINT-ALT",
            RequestedBy: "spoofed-client-actor",
            Rationale: "Move the operating cash account to the reviewed close ledger.",
            EffectiveFrom: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            CorrelationId: "ledger-map-endpoint-test",
            AssignmentId: Guid.NewGuid());

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "/api/fund-structure/ledger-mapping-assignments")
        {
            Content = JsonContent.Create(request)
        };
        var response = await client.SendAsync(httpRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<LedgerMappingAssignmentResultDto>();

        result.Should().NotBeNull();
        result!.Assignment.NodeId.Should().Be(seed.BankAccountId);
        result.Assignment.AssignmentType.Should().Be("LedgerGroup");
        result.Assignment.AssignmentReference.Should().Be("ENDPOINT-ALT");
        result.Account.Mapping.LedgerGroupId.Value.Should().Be("ENDPOINT-ALT");
        result.Account.Mapping.Source.Should().Be(LedgerMappingSourceDto.AccountAssignment);
        result.AuditEvent.Should().Match<LedgerMappingAssignmentAuditEventDto>(audit =>
            audit.EventType == "ledger-mapping-assigned" &&
            audit.Actor == "fund-ops" &&
            audit.Rationale == "Move the operating cash account to the reviewed close ledger." &&
            audit.CorrelationId == "ledger-map-endpoint-test" &&
            audit.FromLedgerGroupId == "ENDPOINT-TB" &&
            audit.ToLedgerGroupId == "ENDPOINT-ALT");
        result.Workbench.Accounts.Should().Contain(account =>
            account.AccountId == seed.BankAccountId &&
            account.Mapping.LedgerGroupId.Value == "ENDPOINT-ALT");
    }

    [Fact]
    public async Task AssignLedgerMapping_WithSyntheticReadOnlyPermissionContext_ReturnsForbidden()
    {
        var seed = await SeedFundWorkspaceAsync();
        using var client = _fixture.CreatePermittedClient(UserPermission.ViewAnalytics);
        client.DefaultRequestHeaders.Add("X-Test-Auth", "fund-accounting");
        var request = new LedgerMappingAssignmentRequestDto(
            AccountId: seed.BankAccountId,
            LedgerGroupId: "ENDPOINT-ALT",
            RequestedBy: "read-only",
            Rationale: "Attempt to alter ledger mapping without fund accounting authority.",
            EffectiveFrom: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            CorrelationId: "ledger-map-readonly-test",
            AssignmentId: Guid.NewGuid());

        var response = await client.PostAsJsonAsync(
            "/api/fund-structure/ledger-mapping-assignments",
            request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AssignLedgerMapping_WithoutSession_ReturnsUnauthorizedInsteadOfTrustingRequestedBy()
    {
        var seed = await SeedFundWorkspaceAsync();
        var request = new LedgerMappingAssignmentRequestDto(
            AccountId: seed.BankAccountId,
            LedgerGroupId: "ENDPOINT-ALT",
            RequestedBy: "client-supplied-actor",
            Rationale: "Attempt to alter ledger mapping without an authenticated session.",
            EffectiveFrom: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            CorrelationId: "ledger-map-unauthenticated-test",
            AssignmentId: Guid.NewGuid());

        var response = await _client.PostAsJsonAsync(
            "/api/fund-structure/ledger-mapping-assignments",
            request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AssignLedgerMapping_WithoutRationale_ReturnsBadRequest()
    {
        // The declarative guard now rejects before the handler, so the rationale validation under
        // test needs an authorized caller; the 401/403 contracts are pinned by the two tests above.
        using var client = _fixture.CreatePermittedClient(UserPermission.ManageFundStructure);
        var response = await client.PostAsJsonAsync(
            "/api/fund-structure/ledger-mapping-assignments",
            new LedgerMappingAssignmentRequestDto(
                AccountId: Guid.NewGuid(),
                LedgerGroupId: "ENDPOINT-ALT",
                RequestedBy: "fund-ops",
                Rationale: ""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AccountReadinessAndSyncHistoryEndpoints_WithScopedAccountingAccess_ReturnSharedAccountSyncState()
    {
        using var client = _fixture.CreatePermittedClient(UserPermission.ManageDirectLending);
        client.DefaultRequestHeaders.Add("X-Test-Auth", "fund-accounting");
        var accountService = _fixture.Services.GetRequiredService<IFundAccountService>();
        var account = await accountService.CreateAccountAsync(new CreateAccountRequest(
                AccountId: Guid.NewGuid(),
                AccountType: AccountTypeDto.Bank,
                AccountCode: $"BANK-{Guid.NewGuid():N}"[..13].ToUpperInvariant(),
                DisplayName: "Endpoint Sync Bank",
                BaseCurrency: "USD",
                EffectiveFrom: new DateTimeOffset(2026, 4, 10, 0, 0, 0, TimeSpan.Zero),
                CreatedBy: "endpoint-test",
                LedgerReference: "ENDPOINT-CASH",
                BankDetails: new BankAccountDetailsDto(
                    AccountNumber: "99887766",
                    BankName: "Meridian Bank",
                    BranchName: null,
                    Iban: null,
                    BicSwift: null,
                    RoutingNumber: null,
                    SortCode: null,
                    IntermediaryBankBic: null,
                    IntermediaryBankName: null,
                    BeneficiaryName: null,
                    BeneficiaryAddress: null)));
        await accountService.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
                AccountId: account.AccountId,
                Capability: "bank-balances",
                Status: AccountSyncStatusDto.Succeeded,
                ProviderLinkStatus: AccountProviderLinkStatusDto.Verified,
                ProviderId: "meridian-bank",
                ExternalAccountId: "99887766",
                FreshUntil: DateTimeOffset.UtcNow.AddHours(1),
                RawEvidencePath: "artifacts/account-sync/bank/raw.json",
                CorrelationId: "endpoint-sync-history"));
        var scopedAccess = _fixture.Services.GetRequiredService<IScopedAccessAssignmentService>();
        var accessGrant = await scopedAccess.CreateAsync(
            new UserAccessAssignmentCreateRequestDto(
                PrincipalId: "fund-ops",
                PrincipalKind: AccessPrincipalKindDto.User,
                ScopeKind: AccessScopeKindDto.Account,
                ScopeId: account.AccountId,
                Role: nameof(UserRole.Accounting),
                RoleProfileName: null,
                PermissionNames: [nameof(UserPermission.ManageDirectLending)],
                EffectiveFrom: DateTimeOffset.UtcNow.AddMinutes(-1),
                EffectiveTo: null,
                RequestedBy: "endpoint-test",
                Rationale: "Exercise account readiness through the least-privilege accounting scope.",
                CorrelationId: $"endpoint-account-access-{account.AccountId:N}"),
            actor: "endpoint-test");

        accessGrant.Assignment.PrincipalId.Should().Be("fund-ops");
        accessGrant.Assignment.ScopeKind.Should().Be(AccessScopeKindDto.Account);
        accessGrant.Assignment.ScopeId.Should().Be(account.AccountId);
        accessGrant.Assignment.PermissionNames.Should().ContainSingle()
            .Which.Should().Be(nameof(UserPermission.ManageDirectLending));

        var historyResponse = await client.GetAsync(
            $"/api/fund-accounts/{account.AccountId}/sync-history?capability=bank-balances");
        var readinessResponse = await client.GetAsync(
            $"/api/fund-accounts/{account.AccountId}/readiness");

        historyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        readinessResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var history = await historyResponse.Content.ReadFromJsonAsync<AccountSyncHistoryEntryDto[]>();
        var readiness = await readinessResponse.Content.ReadFromJsonAsync<AccountReadinessSnapshotDto>();

        history.Should().NotBeNull();
        history!.Should().ContainSingle(entry =>
            entry.AccountId == account.AccountId
            && entry.Status == AccountSyncStatusDto.Succeeded
            && entry.ProviderId == "meridian-bank");
        readiness.Should().NotBeNull();
        readiness!.IsReady.Should().BeTrue();
        readiness.ProviderLinkStatus.Should().Be(AccountProviderLinkStatusDto.Verified);
        readiness.Issues.Should().BeEmpty();
    }


    private static FundStructureSetupDraftDto CreateSetupDraft()
        => new(
            new FundStructureSetupOrganizationDraftDto(null, "ORG-SETUP", "Setup Organization", "USD"),
            new FundStructureSetupBusinessDraftDto(null, BusinessKindDto.FundManager, "BUS-SETUP", "Setup Business", "USD"),
            new FundStructureSetupClientOrFundDraftDto(null, null, CreateClient: false, "FUND-SETUP", "Setup Fund", "USD"),
            new FundStructureSetupLegalEntityDraftDto(null, LegalEntityTypeDto.Fund, "LE-SETUP", "Setup LP", "US-DE", "USD"),
            new FundStructureSetupVehicleDraftDto(null, "VEH-SETUP", "Setup Vehicle", "USD"),
            new FundStructureSetupInvestmentPortfolioDraftDto(null, "PORT-SETUP", "Setup Portfolio", "USD"),
            new FundStructureSetupAccountHandoffDraftDto("ACCT-SETUP", "Setup brokerage handoff", AccountTypeDto.Brokerage, "USD", "Broker", "4000"),
            InitialOwnershipLinks: Array.Empty<FundStructureSetupOwnershipLinkDraftDto>(),
            EffectiveFrom: new DateTimeOffset(2026, 5, 29, 0, 0, 0, TimeSpan.Zero),
            RequestedBy: "endpoint-test");

    private async Task<SeededFundWorkspace> SeedFundWorkspaceAsync(IReadOnlyList<string>? runIds = null)
    {
        var fundProfileId = $"fund-endpoint-{Guid.NewGuid():N}";
        var displayName = $"Endpoint Fund {Guid.NewGuid():N}"[..22];
        var fundId = TranslateFundProfileId(fundProfileId);

        var accountService = _fixture.Services.GetRequiredService<IFundAccountService>();
        var structureService = _fixture.Services.GetRequiredService<IFundStructureService>();
        var repository = _fixture.Services.GetRequiredService<IStrategyRepository>();
        var organizationId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var effectiveFrom = new DateTimeOffset(2026, 4, 10, 0, 0, 0, TimeSpan.Zero);

        await structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            $"ORG-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Endpoint Organization",
            "USD",
            effectiveFrom,
            "endpoint-test"));

        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            businessId,
            organizationId,
            BusinessKindDto.FundManager,
            $"BUS-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Endpoint Business",
            "USD",
            effectiveFrom,
            "endpoint-test"));

        await structureService.CreateFundAsync(new CreateFundRequest(
            fundId,
            $"FND-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            displayName,
            "USD",
            effectiveFrom,
            "endpoint-test",
            BusinessId: businessId));

        var bankAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: $"BANK-{Guid.NewGuid():N}"[..13].ToUpperInvariant(),
            DisplayName: "Endpoint Operating Cash",
            BaseCurrency: "USD",
            EffectiveFrom: effectiveFrom,
            CreatedBy: "endpoint-test",
            FundId: fundId,
            LedgerReference: "ENDPOINT-TB",
            BankDetails: new BankAccountDetailsDto(
                AccountNumber: "1234567890",
                BankName: "Meridian Bank",
                BranchName: null,
                Iban: null,
                BicSwift: null,
                RoutingNumber: null,
                SortCode: null,
                IntermediaryBankBic: null,
                IntermediaryBankName: null,
                BeneficiaryName: null,
                BeneficiaryAddress: null)))
            ;

        await accountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            AccountId: bankAccount.AccountId,
            AsOfDate: new DateOnly(2026, 4, 11),
            Currency: "USD",
            CashBalance: 2_500m,
            Source: "endpoint-test",
            RecordedBy: "endpoint-test",
            PendingSettlement: 125m))
            ;

        var bankStatementBatchId = Guid.NewGuid();
        await accountService.IngestBankStatementAsync(new IngestBankStatementRequest(
            BatchId: bankStatementBatchId,
            AccountId: bankAccount.AccountId,
            StatementDate: new DateOnly(2026, 4, 11),
            BankName: "Meridian Bank",
            Notes: "endpoint test",
            Lines:
            [
                new BankStatementLineDto(
                    LineId: Guid.NewGuid(),
                    BatchId: bankStatementBatchId,
                    AccountId: bankAccount.AccountId,
                    TransactionDate: new DateOnly(2026, 4, 11),
                    ValueDate: new DateOnly(2026, 4, 11),
                    Amount: 250m,
                    Currency: "USD",
                    TransactionType: "Contribution",
                    Description: "Capital contribution",
                    Reference: "BANK-ENDPOINT-001",
                    ClosingBalance: 2_500m)
            ],
            LoadedBy: "endpoint-test"));

        foreach (var runId in runIds ?? [$"run-endpoint-{Guid.NewGuid():N}"])
        {
            await repository.RecordRunAsync(BuildRun(
                runId: runId,
                strategyId: $"carry-{Guid.NewGuid():N}"[..12],
                strategyName: "Carry Strategy",
                fundProfileId: fundProfileId,
                fundDisplayName: displayName));
        }

        return new SeededFundWorkspace(fundProfileId, displayName, bankAccount.AccountId);
    }

    private async Task<FundReportPackSnapshotDto> SeedLegacyReportPackAsync(SeededFundWorkspace seed)
    {
        var repository = _fixture.Services.GetRequiredService<IGovernanceReportPackRepository>();
        var reportId = Guid.NewGuid();
        var generatedAt = new DateTimeOffset(2026, 4, 11, 16, 0, 0, TimeSpan.Zero);
        var snapshot = new FundReportPackSnapshotDto(
            ReportId: reportId,
            FundProfileId: seed.FundProfileId,
            DisplayName: seed.DisplayName,
            ReportKind: GovernanceReportKindDto.TrialBalance,
            Currency: "USD",
            AsOf: generatedAt,
            GeneratedAt: generatedAt,
            TotalNetAssets: 2_500m,
            AuditActor: "integration-seed",
            CorrelationId: $"endpoint-report-pack-{reportId:N}",
            DecisionRationale: "Seeded legacy compatibility-read evidence.",
            Provenance: new FundReportPackProvenanceDto(
                RelatedRunIds: [],
                JournalEntryCount: 0,
                LedgerEntryCount: 0,
                TrialBalanceLineCount: 1,
                ReconciliationRunCount: 0,
                OpenReconciliationBreakCount: 0,
                SecurityResolvedCount: 0,
                SecurityMissingCount: 1,
                LineagePointers: [],
                SourceSnapshotHash: new string('a', 64)),
            Artifacts: [],
            Warnings: ["Security Master coverage requires review."])
        {
            Status = GovernanceReportPackStatusDto.ReviewRequired,
            ValidationIssues =
            [
                new FundReportPackValidationIssueDto(
                    Code: "security-coverage",
                    Severity: GovernanceReportValidationSeverityDto.Warning,
                    Title: "Security Master coverage requires review",
                    Message: "The compatibility fixture retains one unresolved security line.",
                    AffectedReportId: reportId)
            ],
            LifecycleEvents =
            [
                new FundReportPackLifecycleEventDto(
                    FromStatus: GovernanceReportPackStatusDto.Draft,
                    ToStatus: GovernanceReportPackStatusDto.Generated,
                    ChangedAt: generatedAt,
                    Actor: "integration-seed",
                    Reason: "Compatibility report pack seeded.",
                    CorrelationId: $"endpoint-report-pack-{reportId:N}"),
                new FundReportPackLifecycleEventDto(
                    FromStatus: GovernanceReportPackStatusDto.Generated,
                    ToStatus: GovernanceReportPackStatusDto.ReviewRequired,
                    ChangedAt: generatedAt,
                    Actor: "integration-seed",
                    Reason: "Validation requires operator review.",
                    CorrelationId: $"endpoint-report-pack-{reportId:N}")
            ]
        };

        return await repository.SaveAsync(
            snapshot,
            [
                new GovernanceReportPackArtifactContent(
                    "trial-balance",
                    GovernanceReportArtifactFormatDto.Json,
                    "trial-balance.json",
                    Encoding.UTF8.GetBytes("""{"status":"review-required"}"""))
            ]);
    }

    private static StrategyRunEntry BuildRun(
        string runId,
        string strategyId,
        string strategyName,
        string fundProfileId,
        string fundDisplayName)
    {
        var startedAt = new DateTimeOffset(2026, 4, 11, 14, 0, 0, TimeSpan.Zero);
        var completedAt = startedAt.AddMinutes(30);
        var ledger = CreateLedger();
        var positions = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase)
        {
            ["AAPL"] = new("AAPL", 10, 40m, 0m, 0m)
        };
        var accountSnapshot = new FinancialAccountSnapshot(
            AccountId: BacktestDefaults.DefaultBrokerageAccountId,
            DisplayName: "Primary Brokerage",
            Kind: FinancialAccountKind.Brokerage,
            Institution: "Simulated Broker",
            Cash: 750m,
            MarginBalance: 0m,
            LongMarketValue: 400m,
            ShortMarketValue: 0m,
            Equity: 1_150m,
            Positions: positions,
            Rules: new FinancialAccountRules());
        var snapshot = new PortfolioSnapshot(
            Timestamp: completedAt,
            Date: DateOnly.FromDateTime(completedAt.UtcDateTime),
            Cash: 750m,
            MarginBalance: 0m,
            LongMarketValue: 400m,
            ShortMarketValue: 0m,
            TotalEquity: 1_150m,
            DailyReturn: 0m,
            Positions: positions,
            Accounts: new Dictionary<string, FinancialAccountSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                [accountSnapshot.AccountId] = accountSnapshot
            },
            DayCashFlows: []);

        var request = new BacktestRequest(
            From: new DateOnly(2026, 4, 10),
            To: new DateOnly(2026, 4, 11),
            Symbols: ["AAPL"],
            InitialCash: 1_000m,
            DataRoot: "./data");
        var metrics = new BacktestMetrics(
            InitialCapital: 1_000m,
            FinalEquity: 1_150m,
            GrossPnl: 150m,
            NetPnl: 150m,
            TotalReturn: 0.15m,
            AnnualizedReturn: 0.15m,
            SharpeRatio: 1.2,
            SortinoRatio: 1.2,
            CalmarRatio: 1.2,
            MaxDrawdown: 0m,
            MaxDrawdownPercent: 0m,
            MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 1.0,
            WinRate: 1.0,
            TotalTrades: 1,
            WinningTrades: 1,
            LosingTrades: 0,
            TotalCommissions: 1m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0.15,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>
            {
                ["AAPL"] = new("AAPL", 150m, 0m, 1, 1m, 0m)
            });
        var result = new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AAPL" },
            Snapshots: [snapshot],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: ledger,
            ElapsedTime: TimeSpan.FromSeconds(5),
            TotalEventsProcessed: 10);

        return StrategyRunEntry.Start(strategyId, strategyName, RunType.Paper) with
        {
            RunId = runId,
            StartedAt = startedAt,
            EndedAt = completedAt,
            Metrics = result,
            PortfolioId = $"{strategyId}-paper-portfolio",
            LedgerReference = $"{strategyId}-paper-ledger",
            AuditReference = $"audit-{runId}",
            FundProfileId = fundProfileId,
            FundDisplayName = fundDisplayName,
            InputHashSha256 = null
        };
    }

    private static Meridian.Ledger.Ledger CreateLedger()
    {
        var ledger = new Meridian.Ledger.Ledger();
        PostBalancedEntry(ledger, new DateTimeOffset(2026, 4, 11, 14, 0, 0, TimeSpan.Zero), "Initial capital",
        [
            (LedgerAccounts.Cash, 1_000m, 0m),
            (LedgerAccounts.CapitalAccount, 0m, 1_000m)
        ]);
        PostBalancedEntry(ledger, new DateTimeOffset(2026, 4, 11, 14, 10, 0, 0, TimeSpan.Zero), "Buy AAPL",
        [
            (LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL")), 400m, 0m),
            (LedgerAccounts.Cash, 0m, 400m)
        ]);
        return ledger;
    }

    private static void PostBalancedEntry(
        Meridian.Ledger.Ledger ledger,
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> lines)
    {
        var journalId = Guid.NewGuid();
        var ledgerLines = lines
            .Select(line => new LedgerEntry(
                Guid.NewGuid(),
                journalId,
                timestamp,
                line.Account,
                line.Debit,
                line.Credit,
                description))
            .ToArray();
        ledger.Post(new JournalEntry(journalId, timestamp, description, ledgerLines));
    }


    private static async Task<WebApplication> CreateFundStructureAuthorizationAppAsync(UserPermission currentUserPermissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        builder.Services.AddSingleton<IFundStructureService>(sp =>
            new InMemoryFundStructureService(
                sp.GetRequiredService<IFundAccountService>(),
                persistencePath: null));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "readonly-fund-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = currentUserPermissions;
            await next(context);
        });
        app.MapFundStructureEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    private static async Task<SeededOwnershipLink> SeedOwnershipLinkAsync(IFundStructureService structureService)
    {
        var organizationId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 04, 12, 0, 0, 0, TimeSpan.Zero);

        await structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            $"ORG-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Organization",
            "USD",
            now,
            "endpoint-test"));
        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            businessId,
            organizationId,
            BusinessKindDto.FundManager,
            $"BUS-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Business",
            "USD",
            now,
            "endpoint-test"));
        await structureService.CreateFundAsync(new CreateFundRequest(
            fundId,
            $"FND-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Fund",
            "USD",
            now,
            "endpoint-test",
            BusinessId: businessId));
        await structureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            entityId,
            LegalEntityTypeDto.Fund,
            $"ENT-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            "Ownership Endpoint Entity",
            "US-DE",
            "USD",
            now,
            "endpoint-test"));
        await structureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            linkId,
            fundId,
            entityId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "endpoint-test",
            OwnershipPercent: 100m,
            IsPrimary: true,
            Notes: "endpoint-test"));

        return new SeededOwnershipLink(fundId, entityId, linkId, now);
    }

    private async Task<AuthenticatedSession> LoginAndGetAuthenticatedSessionAsync(string username, string password)
    {
        using var loginResponse = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new { Username = username, Password = password });

        loginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
        var role = payload.GetProperty("role").GetString();
        var permissionNames = payload.GetProperty("permissionNames")
            .EnumerateArray()
            .Select(permission => permission.GetString())
            .Where(permission => !string.IsNullOrWhiteSpace(permission))
            .Select(permission => permission!)
            .ToArray();
        var setCookies = loginResponse.Headers
            .Where(header => header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            .SelectMany(header => header.Value)
            .ToArray();
        var sessionCookie = ExtractCookieValue(setCookies, "mdc-session");
        var csrfCookie = ExtractCookieValue(setCookies, "mdc-csrf");

        role.Should().NotBeNullOrWhiteSpace("the login response must expose the built-in role mapping");
        sessionCookie.Should().NotBeNullOrWhiteSpace("authenticated endpoint requests require a session cookie");
        csrfCookie.Should().NotBeNullOrWhiteSpace("cookie-authenticated writes require a CSRF cookie");

        return new AuthenticatedSession(
            $"mdc-session={sessionCookie}; mdc-csrf={csrfCookie}",
            csrfCookie!,
            role!,
            permissionNames);
    }

    private static string? ExtractCookieValue(IEnumerable<string> setCookies, string cookieName)
    {
        var prefix = cookieName + "=";
        foreach (var setCookie in setCookies)
        {
            var segment = setCookie
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(part => part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (segment is not null)
            {
                return segment[prefix.Length..];
            }
        }

        return null;
    }

    private static Guid TranslateFundProfileId(string fundProfileId)
        => new(MD5.HashData(Encoding.UTF8.GetBytes(fundProfileId.Trim())));

    private sealed record AuthenticatedSession(
        string CookieHeader,
        string CsrfToken,
        string Role,
        IReadOnlyList<string> PermissionNames);

    private sealed record SeededFundWorkspace(
        string FundProfileId,
        string DisplayName,
        Guid BankAccountId);

    private sealed record SeededOwnershipLink(
        Guid FundId,
        Guid ChildNodeId,
        Guid LinkId,
        DateTimeOffset EffectiveFrom);
}
