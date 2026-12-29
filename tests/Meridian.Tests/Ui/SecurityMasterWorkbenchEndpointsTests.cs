using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

/// <summary>
/// Phase 4 governed-write surface: the workbench endpoints route through
/// <see cref="ISecurityMasterWorkbenchCommandService"/> behind <see cref="UserPermission.ModifySecurityMaster"/>
/// and a tenant scope, and map domain failures to stable status codes (409 stale version / lifecycle
/// conflict, 422 rejected invariant, 500 publish side-effect failure).
/// </summary>
public sealed class SecurityMasterWorkbenchEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const string SessionActor = "session.actor";

    [Fact]
    public async Task Create_Refused_KeepsTheErrorEnvelope_AndAddsStructuredIssues()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.ProposeSecurityCreationAsync(Arg.Any<ProposeSecurityCreationRequest>(), Arg.Any<CancellationToken>())
            .Throws(new SecurityCreationRefusedException(
                [new SecurityValidationIssueDto(SecurityValidationSeverityDto.Error, "bond_coupon_invalid", "Create refused",
                    "Bond coupon rate must be zero or greater when present.", ["assetSpecificTerms.couponRate"], "Correct the named value and try again.", [])],
                "request"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var body = new ProposeSecurityCreationRequest(
            new CreateSecurityRequest(Guid.NewGuid(), "Bond", JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }),
                [], DateTimeOffset.UtcNow, "workbench", "", null, null),
            null, "New issue.", "");

        using var response = await app.GetTestClient().PostAsJsonAsync("/api/security-master/workbench/create", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("error").GetString().Should().Be("unprocessable");
        payload.GetProperty("message").GetString().Should().Contain("[bond_coupon_invalid]");
        var issue = payload.GetProperty("issues").EnumerateArray().Single();
        issue.GetProperty("code").GetString().Should().Be("bond_coupon_invalid");
        issue.GetProperty("affectedFields")[0].GetString().Should().Be("assetSpecificTerms.couponRate");
        issue.GetProperty("suggestedAction").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Field_WithoutModifyPermission_Returns403()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        await using var app = await CreateAppAsync(service, UserPermission.ViewSecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", FieldRequest(Guid.NewGuid()), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceive().UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_WithPermission_Returns200_AndServerOverridesPathIdAndActor()
    {
        var pathId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        UpdateSecurityFieldRequest? captured = null;
        service.UpdateSecurityFieldAsync(Arg.Do<UpdateSecurityFieldRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        // Body carries a DIFFERENT security id than the path AND a spoofed actor; both must be overridden.
        var spoofed = FieldRequest(Guid.NewGuid()) with { Actor = "spoofed.actor" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{pathId:D}/workbench/field", spoofed, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        captured.Should().NotBeNull();
        captured!.SecurityId.Should().Be(pathId, "the route id is authoritative over the request body");
        captured.Actor.Should().Be(SessionActor, "the acting principal is derived from the session, not the body");
    }

    [Fact]
    public async Task Field_WithForeignFundProfile_Returns403_WithoutPersisting()
    {
        // The tenant guard reports the body-supplied fund profile as belonging to another company; the
        // endpoint must reject before the draft (which would later scope restatement impact) is persisted.
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Deny("foreign"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster, fundGuard: guard);
        var client = app.GetTestClient();

        var body = FieldRequest(Guid.NewGuid()) with { FundProfileId = "fund-other-company" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceive().UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_WithAllowedFundProfile_Returns200()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Allow("own fund"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster, fundGuard: guard);
        var client = app.GetTestClient();

        var body = FieldRequest(Guid.NewGuid()) with { FundProfileId = "fund-caller" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await service.Received(1).UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_WithBlankFundProfile_SkipsGuard_Returns200()
    {
        // A blank fund scope is the existing unscoped semantics and never persists a foreign fund, so the
        // guard must not even be consulted (and a deny-everything guard must not block the edit).
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Deny("should not be called"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster, fundGuard: guard);
        var client = app.GetTestClient();

        // FieldRequest carries no FundProfileId (null) → guard is skipped.
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", FieldRequest(Guid.NewGuid()), Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await guard.DidNotReceive().EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await service.Received(1).UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_ReservesFundOwnershipBeforeWrite_ForCallerTenant()
    {
        // Trust-on-first-use as a write PRECONDITION (SEC-005 slice 4b): before the governed write commits,
        // the body-supplied fund is atomically claimed for the caller's resolved session tenant. The
        // first-owner-wins claim returns the caller as the holder, so the write proceeds.
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync("fund-caller", "tenant-test", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("fund-caller", "tenant-test", null));
        await using var app = await CreateAppAsync(
            service, UserPermission.ModifySecurityMaster, fundRegistry: registry);
        var client = app.GetTestClient();

        var body = FieldRequest(Guid.NewGuid()) with { FundProfileId = "fund-caller" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // The reservation is taken before the write, and only after it confirms the caller holds the fund
        // is the write attempted.
        Received.InOrder(() =>
        {
            registry.BindAsync("fund-caller", "tenant-test", Arg.Any<string?>(), Arg.Any<CancellationToken>());
            service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task Field_WhenFundOwnedByAnotherTenant_Returns403_WithoutWriting()
    {
        // The race the precondition closes (SEC-005 slice 4b): the atomic first-owner-wins claim reports the
        // fund is already held by a DIFFERENT tenant, so this caller is rejected before it can commit
        // fund-scoped data under a fund it does not own.
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync("fund-caller", "tenant-test", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("fund-caller", "tenant-rival", null));
        await using var app = await CreateAppAsync(
            service, UserPermission.ModifySecurityMaster, fundRegistry: registry);
        var client = app.GetTestClient();

        var body = FieldRequest(Guid.NewGuid()) with { FundProfileId = "fund-caller" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceive().UpdateSecurityFieldAsync(
            Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("fund", "other-company")]
    [InlineData("fund", null)]
    [InlineData("wrong-fund", "company")]
    public async Task Lifecycle_DoesNotStageADraftOutsideItsReviewScope(string returnedFund, string? ownerCompany)
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync("fund", "tenant-test", "company", Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(returnedFund, "tenant-test", ownerCompany));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster,
            fundRegistry: registry, company: "company");
        var id = Guid.NewGuid();
        using var response = await app.GetTestClient().PostAsJsonAsync($"/api/security-master/{id:D}/workbench/lifecycle",
            new SecurityLifecycleProposal(id, 2, "Retire", "Delisted", FundProfileId: "fund"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await registry.Received(1).BindAsync("fund", "tenant-test", "company", Arg.Any<CancellationToken>());
        await service.DidNotReceiveWithAnyArgs().ProposeLifecycleAsync(default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstitutionalStaging_RequiresAnAvailableFundOwner(bool configured)
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Registry unavailable"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster,
            fundRegistry: configured ? registry : null, company: "company", institutional: true);
        var id = Guid.NewGuid();
        using var response = await app.GetTestClient().PostAsJsonAsync($"/api/security-master/{id:D}/workbench/lifecycle",
            new SecurityLifecycleProposal(id, 2, "Retire", "Delisted", FundProfileId: "fund"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceiveWithAnyArgs().ProposeLifecycleAsync(default!, default);
    }

    [Fact]
    public async Task Field_OnRegistryFailure_FailsOpen_AndStillWrites()
    {
        // The deployment boundary remains the control: a transient registry failure during the reservation
        // must not block a legitimate edit (mirrors the read-side guard's fail-open posture).
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("registry unavailable"));
        await using var app = await CreateAppAsync(
            service, UserPermission.ModifySecurityMaster, fundRegistry: registry);
        var client = app.GetTestClient();

        var body = FieldRequest(Guid.NewGuid()) with { FundProfileId = "fund-caller" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await service.Received(1).UpdateSecurityFieldAsync(
            Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_WithBlankFundProfile_DoesNotReserveOwnership()
    {
        // No fund scope to reserve: a blank fund must not bind (and the unscoped edit path the platform has
        // always supported must keep working without ever touching the registry).
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((UpdateSecurityFieldRequest)ci[0]).SecurityId));
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        await using var app = await CreateAppAsync(
            service, UserPermission.ModifySecurityMaster, fundRegistry: registry);
        var client = app.GetTestClient();

        // FieldRequest carries no FundProfileId (null) → nothing to bind.
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", FieldRequest(Guid.NewGuid()), Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await registry.DidNotReceive().BindAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_DerivesActorAndReviewerFromSession_IgnoringBody()
    {
        // The impersonation vector: a caller posts the assigned reviewer's name to approve as that
        // person. The endpoint must override both Actor and Reviewer with the authenticated session id.
        var securityId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        ApproveSecurityMasterRevisionRequest? captured = null;
        service.ApproveRevisionAsync(Arg.Do<ApproveSecurityMasterRevisionRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((ApproveSecurityMasterRevisionRequest)ci[0]).SecurityId));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        var body = new ApproveSecurityMasterRevisionRequest(
            SecurityId: securityId,
            RevisionId: Guid.NewGuid(),
            WorkflowId: Guid.NewGuid(),
            ExpectedWorkflowVersion: 1,
            Actor: "attacker",
            Reviewer: "victim.assigned.reviewer",
            Rationale: "looks good",
            ReportPackId: "rp-1");

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/approve", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        captured.Should().NotBeNull();
        captured!.Actor.Should().Be(SessionActor);
        captured.Reviewer.Should().Be(SessionActor, "the caller is the reviewer; a body-supplied reviewer name must not impersonate");
    }

    [Fact]
    public async Task Submit_WithoutWorkflowId_Returns422_WithoutAdvancingRevision()
    {
        // A workflow-less submit would advance the revision to Submitted with no bound workflow, which the
        // approve route can never satisfy — so the governed endpoint must reject it up front.
        var securityId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        var body = new SubmitSecurityMasterRevisionRequest(
            SecurityId: securityId,
            RevisionId: Guid.NewGuid(),
            Actor: "ops.analyst",
            Note: "ready",
            WorkflowId: null);

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/submit", body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("error").GetString().Should().Be("workflow-required");
        await service.DidNotReceive().SubmitForApprovalAsync(Arg.Any<SubmitSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnauthenticatedActor_Returns401_WithoutTouchingService()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        // Permission present but no resolvable session actor.
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster, sessionActor: null);
        var client = app.GetTestClient();

        var securityId = Guid.NewGuid();
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/field", FieldRequest(securityId), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await service.DidNotReceive().UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Field_StaleExpectedVersion_Returns409_WithCurrentVersion()
    {
        var securityId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Throws(new SecurityMasterConcurrencyException(securityId, expectedVersion: 3, currentVersion: 7));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/field", FieldRequest(securityId), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be("version-conflict");
        body.GetProperty("currentVersion").GetInt64().Should().Be(7);
    }

    [Fact]
    public async Task Field_RejectedInvariant_Returns422()
    {
        var securityId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Throws(new ArgumentException("An operator-origin edit requires a non-empty justification."));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/field", FieldRequest(securityId), Json);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Publish_NotApproved_Returns409_RevisionStateConflict()
    {
        var securityId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.PublishRevisionAsync(Arg.Any<PublishSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Throws(new SecurityMasterRevisionStateException(revisionId, "expected state Approved but the revision is Submitted."));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/publish",
            new PublishSecurityMasterRevisionRequest(securityId, revisionId, "ops.analyst", "ops.approver"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be("revision-state-conflict");
    }

    [Fact]
    public async Task Publish_SideEffectFailure_Returns500()
    {
        var securityId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.PublishRevisionAsync(Arg.Any<PublishSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Throws(new SecurityMasterPublishFailedException(securityId, revisionId, ["SecurityProjectionRebuildHandler"]));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{securityId:D}/workbench/publish",
            new PublishSecurityMasterRevisionRequest(securityId, revisionId, "ops.analyst", "ops.approver"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be("publish-side-effect-failed");
    }

    [Fact]
    public async Task MissingBody_RejectsWithClientError_WithoutTouchingService()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        // No JSON body → the endpoint rejects (4xx) before touching the command service.
        using var response = await client.PostAsync(
            $"/api/security-master/{Guid.NewGuid():D}/workbench/field", content: null);

        ((int)response.StatusCode).Should().BeInRange(400, 499);
        await service.DidNotReceive().UpdateSecurityFieldAsync(Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>());
    }

    private const string WindowRoute = "workbench/historical-identifier-window";

    [Fact]
    public async Task HistoricalWindow_WithoutModifyPermission_Returns403()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        await using var app = await CreateAppAsync(service, UserPermission.ViewSecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/{WindowRoute}", WindowRequest(Guid.NewGuid()), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceive().ProposeHistoricalIdentifierWindowAsync(
            Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HistoricalWindow_WithPermission_Returns200_AndServerOverridesPathIdAndProposer()
    {
        var pathId = Guid.NewGuid();
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        ProposeHistoricalIdentifierWindowRequest? captured = null;
        service.ProposeHistoricalIdentifierWindowAsync(
                Arg.Do<ProposeHistoricalIdentifierWindowRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ci => EditResult(((ProposeHistoricalIdentifierWindowRequest)ci[0]).SecurityId));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        // A spoofed proposer would let the real maker escape the proposer-cannot-approve rule.
        var spoofed = WindowRequest(Guid.NewGuid()) with { Actor = "spoofed.actor" };
        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{pathId:D}/{WindowRoute}", spoofed, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        captured.Should().NotBeNull();
        captured!.SecurityId.Should().Be(pathId);
        captured.Actor.Should().Be(SessionActor);
        captured.Kind.Should().Be(Meridian.Contracts.SecurityMaster.SecurityIdentifierKind.Ticker);
        captured.ValidFrom.Should().Be(new DateTimeOffset(2012, 5, 18, 0, 0, 0, TimeSpan.Zero));
        captured.EvidenceReference.Should().Be("evidence-vault://security-master/meta-ticker-change");
    }

    [Fact]
    public async Task HistoricalWindow_RefusedProposal_Returns422()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.ProposeHistoricalIdentifierWindowAsync(Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArgumentException("Historical identifier window refused: an Evidence Vault reference is required."));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/{WindowRoute}", WindowRequest(Guid.NewGuid()) with { EvidenceReference = "" }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task HistoricalWindow_StaleVersion_Returns409()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        service.ProposeHistoricalIdentifierWindowAsync(Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SecurityMasterConcurrencyException(Guid.NewGuid(), 3, 4));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/{WindowRoute}", WindowRequest(Guid.NewGuid()), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task HistoricalWindow_WithForeignFundProfile_Returns403_WithoutPersisting()
    {
        var service = Substitute.For<ISecurityMasterWorkbenchCommandService>();
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Deny("foreign"));
        await using var app = await CreateAppAsync(service, UserPermission.ModifySecurityMaster, fundGuard: guard);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/security-master/{Guid.NewGuid():D}/{WindowRoute}",
            WindowRequest(Guid.NewGuid()) with { FundProfileId = "fund-other-company" }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await service.DidNotReceive().ProposeHistoricalIdentifierWindowAsync(
            Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PendingRevisions_ForOneSecurity_LinkUseBDraftsToTheirConflict()
    {
        var securityId = Guid.NewGuid();
        var otherSecurityId = Guid.NewGuid();
        var conflictId = Guid.NewGuid();
        var revisions = new InMemorySecurityMasterRevisionStore();
        var useB = await revisions.CreateDraftAsync(securityId, "alice.ops", "EconomicDefinition.Coupon", DateTimeOffset.UtcNow,
            $"[adopt-conflict-candidate {conflictId:D} vendor-b] Adopt vendor-b's value for Coupon. Vendor confirmed.");
        var ordinary = await revisions.CreateDraftAsync(securityId, "bob.ops", "EconomicDefinition.Maturity", DateTimeOffset.UtcNow, "Term sheet.");
        await revisions.CreateDraftAsync(otherSecurityId, "carol.ops", "EconomicDefinition.Coupon", DateTimeOffset.UtcNow, "Elsewhere.");
        await using var app = await CreateAppAsync(Substitute.For<ISecurityMasterWorkbenchCommandService>(), UserPermission.ViewSecurityMaster,
            revisions: revisions);

        var rows = await app.GetTestClient().GetFromJsonAsync<SecurityMasterPendingRevisionDto[]>(
            $"/api/security-master/workbench/revisions?state=Draft,Submitted,Approved&securityId={securityId:D}", Json);

        rows.Should().NotBeNull();
        rows!.Select(row => row.RevisionId).Should().BeEquivalentTo([useB.RevisionId, ordinary.RevisionId], "only this security's revisions are listed");
        var candidate = rows.Single(row => row.RevisionId == useB.RevisionId);
        candidate.ConflictId.Should().Be(conflictId);
        candidate.ConflictCandidateSource.Should().Be("vendor-b");
        var plain = rows.Single(row => row.RevisionId == ordinary.RevisionId);
        plain.ConflictId.Should().BeNull();
        plain.ConflictCandidateSource.Should().BeNull();
    }

    [Fact]
    public async Task PendingRevisions_WithoutSecurity_StillListsEverySecurity()
    {
        var revisions = new InMemorySecurityMasterRevisionStore();
        await revisions.CreateDraftAsync(Guid.NewGuid(), "alice.ops", "EconomicDefinition.Coupon", DateTimeOffset.UtcNow, "One.");
        await revisions.CreateDraftAsync(Guid.NewGuid(), "bob.ops", "EconomicDefinition.Coupon", DateTimeOffset.UtcNow, "Two.");
        await using var app = await CreateAppAsync(Substitute.For<ISecurityMasterWorkbenchCommandService>(), UserPermission.ViewSecurityMaster,
            revisions: revisions);

        var rows = await app.GetTestClient().GetFromJsonAsync<SecurityMasterPendingRevisionDto[]>(
            "/api/security-master/workbench/revisions?state=Draft", Json);

        rows.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("[adopt-conflict-candidate 3f2504e0-4f89-11d3-9a0c-0305e82c3301 vendor-b] Adopt it.", true, "vendor-b")]
    [InlineData("Ordinary justification.", false, "")]
    [InlineData(null, false, "")]
    [InlineData("[adopt-conflict-candidate not-a-guid vendor-b]", false, "")]
    public void TryReadConflictCandidate_ReadsOnlyTheUseBMarker(string? justification, bool expected, string expectedSource)
    {
        SecurityMasterWorkbenchCommandService.TryReadConflictCandidate(justification, out var conflictId, out var source).Should().Be(expected);
        source.Should().Be(expectedSource);
        if (expected)
        {
            conflictId.Should().Be(Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301"));
        }
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static ProposeHistoricalIdentifierWindowRequest WindowRequest(Guid securityId)
        => new(
            SecurityId: securityId,
            ExpectedVersion: 3,
            Kind: Meridian.Contracts.SecurityMaster.SecurityIdentifierKind.Ticker,
            Value: "FB",
            Provider: null,
            ValidFrom: new DateTimeOffset(2012, 5, 18, 0, 0, 0, TimeSpan.Zero),
            ValidTo: new DateTimeOffset(2022, 6, 9, 0, 0, 0, TimeSpan.Zero),
            EvidenceReference: "evidence-vault://security-master/meta-ticker-change",
            Justification: "Listed as FB until the 2022 ticker change.",
            Actor: "ops.analyst");

    private static UpdateSecurityFieldRequest FieldRequest(Guid securityId)
        => new(
            SecurityId: securityId,
            ExpectedVersion: 3,
            FieldPath: "EconomicDefinition.Coupon",
            NewValue: "5.125",
            EffectiveFrom: new DateTimeOffset(2026, 03, 15, 0, 0, 0, TimeSpan.Zero),
            Actor: "ops.analyst",
            Justification: "Vendor confirmation #4821 corrects the coupon.");

    private static SecurityMasterEditResultDto EditResult(Guid securityId)
        => new(
            SecurityId: securityId,
            RevisionId: Guid.NewGuid(),
            NewVersion: 4,
            State: SecurityMasterRevisionStateDto.Draft,
            ChangeEntry: new SecurityMasterChangeHistoryItemDto(
                ChangeId: Guid.NewGuid().ToString("N"),
                StreamVersion: 4,
                EventType: "OperatorFieldAnnotation",
                ChangedAtUtc: new DateTimeOffset(2026, 03, 15, 0, 0, 0, TimeSpan.Zero),
                EffectiveAtUtc: new DateTimeOffset(2026, 03, 15, 0, 0, 0, TimeSpan.Zero),
                Actor: "ops.analyst",
                Origin: "Operator",
                SourceSystem: "operator",
                SourceRecordId: null,
                Reason: "Vendor confirmation #4821 corrects the coupon.",
                Summary: "Coupon corrected to 5.125.",
                ChangedFields: ["EconomicDefinition.Coupon"],
                ChangedFieldsSummary: "EconomicDefinition.Coupon"));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("other", "company", false)]
    [InlineData("tenant", "unrelated-company", false)]
    [InlineData("tenant", null, false)]
    [InlineData("TENANT", " COMPANY ", true)]
    [InlineData("tenant", "company", true)]
    public async Task ImportOwnership_RequiresExistingAuthority_WithoutBindingOnReadsOrFailedStage(
        string? owner, string? company, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
        context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), "fund", Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Allow("permissive guard"));
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.ResolveAsync("fund", Arg.Any<CancellationToken>())
            .Returns(owner is null ? null : new FundProfileOwnership("fund", owner, company));
        foreach (var method in new[] { "GET", "POST" })
        {
            context.Request.Method = method;
            var refusal = await SecurityMasterWorkstationEndpoints.GuardReviewFundAsync(context, "fund", guard, registry);
            (refusal is null).Should().Be(allowed);
        }
        await registry.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    private static async Task<WebApplication> CreateAppAsync(
        ISecurityMasterWorkbenchCommandService service,
        UserPermission permissions,
        string? sessionActor = SessionActor,
        IFundProfileTenantGuard? fundGuard = null,
        IFundProfileTenancyRegistry? fundRegistry = null,
        ISecurityMasterRevisionStore? revisions = null,
        string? company = null,
        bool institutional = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);
        if (institutional)
            builder.Services.AddSingleton<ISecurityMasterGovernanceRequirements>(
                Meridian.Tests.SecurityMaster.GovernanceRequirementsFor.Institutional(byProductionComposition: true));
        if (fundGuard is not null)
        {
            builder.Services.AddSingleton(fundGuard);
        }

        if (fundRegistry is not null)
        {
            builder.Services.AddSingleton(fundRegistry);
        }

        if (revisions is not null)
        {
            builder.Services.AddSingleton(revisions);
        }

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            if (company is not null)
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            if (sessionActor is not null)
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = sessionActor;
            }
            await next();
        });
        app.MapSecurityMasterWorkbenchEndpoints(Json);

        await app.StartAsync();
        return app;
    }
}
