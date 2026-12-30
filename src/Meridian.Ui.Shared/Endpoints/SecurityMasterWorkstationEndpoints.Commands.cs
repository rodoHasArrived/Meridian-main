using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class SecurityMasterWorkstationEndpoints
{
    private const string SecurityMasterApiRoutePrefix = "/api/security-master";

    /// <summary>
    /// Maps the Security Master Passport Workbench governed-write surface (Phase 4). Each route requires
    /// <see cref="UserPermission.ModifySecurityMaster"/>, is tenant-scoped, and routes the request through
    /// <see cref="ISecurityMasterWorkbenchCommandService"/>. The path <c>securityId</c> is authoritative —
    /// the request body's id is overwritten so a mismatched body can never target another security.
    ///
    /// <para>Domain failures map to stable status codes via <see cref="ExecuteWorkbenchAsync{T}"/>:
    /// stale expected version → <b>409</b> with the current version; an invalid lifecycle transition
    /// (e.g. publishing a revision that is not Approved, or an unknown revision) → <b>409</b>; a rejected
    /// invariant (missing justification, unacknowledged policy deviation, non-candidate winner) → <b>422</b>;
    /// a publish whose side-effect fan-out failed → <b>500</b> (the append is durable and handlers are
    /// idempotent, so the caller may retry).</para>
    /// </summary>
    internal static void MapSecurityMasterWorkbenchEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapSecurityMasterImpactEndpoints(app, jsonOptions);
        MapPublishedSecurityImpacts(app, jsonOptions);
        var group = app.MapGroup(SecurityMasterApiRoutePrefix)
            .WithTags("SecurityMasterWorkbench")
            .RequireWorkstationTenantScope();

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchField), async (
            Guid securityId,
            UpdateSecurityFieldRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("An UpdateSecurityFieldRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);

            // Defense-in-depth tenant guard: a body-supplied fund profile is persisted on the draft and
            // later scopes downstream restatement impact, so refuse one that demonstrably belongs to a
            // different company before it is stored. The guard never denies an own/unknown fund (no
            // false-deny); the single-company-per-deployment boundary remains the primary control. See
            // docs/security/security-remediation-backlog.md (SEC-005).
            if (fundGuard is not null && !string.IsNullOrWhiteSpace(request.FundProfileId))
            {
                var fundDecision = await fundGuard
                    .EvaluateAsync(tenantContext, request.FundProfileId, context.RequestAborted)
                    .ConfigureAwait(false);
                if (!fundDecision.IsAllowed)
                {
                    return EndpointHelpers.Forbidden();
                }
            }

            // SEC-005 slice 4b: reserve fund ownership BEFORE the governed write commits, as a write
            // precondition. The registry claim is atomic and first-owner-wins, so concurrent first-use is
            // serialized — if another tenant has already won the fund this caller is rejected here, before
            // it can commit fund-scoped data under a fund it does not own. (The earlier post-commit claim
            // left a window where two tenants both passed the unbound read check and both committed before
            // either bound.) A reservation that succeeds but is followed by a failed write leaves the fund
            // bound to this caller's OWN tenant — a benign self-binding: a caller can only ever claim a fund
            // for its own resolved tenant, and under single-company-per-deployment that is the only tenant.
            if (!await ReserveFundOwnershipAsync(
                    fundRegistry, tenantContext, request.FundProfileId, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            // The acting principal is server-derived from the session, never trusted from the body.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.UpdateSecurityFieldAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchField").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        // Governed historical identifier window proposal (review F1). Imports cannot backdate an
        // identifier, so a window before the ingest date is staged here as a Draft revision with its
        // evidence and justification, then follows the submit → approve → publish routes below.
        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchHistoricalIdentifierWindow), async (
            Guid securityId,
            ProposeHistoricalIdentifierWindowRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A ProposeHistoricalIdentifierWindowRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // The proposal persists its fund profile on the draft revision, which later scopes publish
            // impact, so it gets the same tenant guard and ownership reservation as the field-edit route.
            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (fundGuard is not null && !string.IsNullOrWhiteSpace(request.FundProfileId))
            {
                var fundDecision = await fundGuard
                    .EvaluateAsync(tenantContext, request.FundProfileId, context.RequestAborted)
                    .ConfigureAwait(false);
                if (!fundDecision.IsAllowed)
                {
                    return EndpointHelpers.Forbidden();
                }
            }

            if (!await ReserveFundOwnershipAsync(
                    fundRegistry, tenantContext, request.FundProfileId, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            // The proposer is server-derived from the session; it is recorded on the window and
            // excluded from reviewing or approving it.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ProposeHistoricalIdentifierWindowAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchHistoricalIdentifierWindow").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        // Governed identifier change (review Priority 2): a ticker rename or CUSIP change is staged
        // here as a Draft revision citing evidence or the announcing corporate action, then follows the
        // submit → approve → publish routes below; publish rotates the identifier and keeps the SecurityId.
        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchIdentifierChange), async (
            Guid securityId,
            ProposeSecurityIdentifierChangeRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A ProposeSecurityIdentifierChangeRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // The proposal persists its fund profile on the draft revision, which later scopes publish
            // impact, so it gets the same tenant guard and ownership reservation as the field-edit route.
            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (fundGuard is not null && !string.IsNullOrWhiteSpace(request.FundProfileId))
            {
                var fundDecision = await fundGuard
                    .EvaluateAsync(tenantContext, request.FundProfileId, context.RequestAborted)
                    .ConfigureAwait(false);
                if (!fundDecision.IsAllowed)
                {
                    return EndpointHelpers.Forbidden();
                }
            }

            if (!await ReserveFundOwnershipAsync(
                    fundRegistry, tenantContext, request.FundProfileId, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            // The proposer is server-derived from the session; it is recorded on the proposal and
            // excluded from reviewing or approving it.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ProposeIdentifierChangeAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchIdentifierChange").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchLifecycle), async (
            Guid securityId,
            SecurityLifecycleProposal? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A SecurityLifecycleProposal body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // The proposal persists its fund profile on the draft revision, which later scopes publish
            // impact, so it gets the same tenant guard and ownership reservation as the field-edit route.
            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (fundGuard is not null && !string.IsNullOrWhiteSpace(request.FundProfileId))
            {
                var fundDecision = await fundGuard
                    .EvaluateAsync(tenantContext, request.FundProfileId, context.RequestAborted)
                    .ConfigureAwait(false);
                if (!fundDecision.IsAllowed)
                {
                    return EndpointHelpers.Forbidden();
                }
            }

            if (!await ReserveFundOwnershipAsync(
                    fundRegistry, tenantContext, request.FundProfileId, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            // The proposer is server-derived from the session; it is recorded on the proposal and
            // excluded from reviewing or approving it.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ProposeLifecycleAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchLifecycle").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        // Security Master review Priority 3: a new security is staged here as a governed creation draft,
        // validated as the create would be, then follows the submit → approve → publish routes; publish
        // creates it. Under the Institutional profile this is the only operator create path.
        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchCreate), async (
            ProposeSecurityCreationRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request?.Security is null)
            {
                return WorkbenchMissingPayload("A ProposeSecurityCreationRequest body with a Security is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (fundGuard is not null && !string.IsNullOrWhiteSpace(request.FundProfileId))
            {
                var fundDecision = await fundGuard
                    .EvaluateAsync(tenantContext, request.FundProfileId, context.RequestAborted)
                    .ConfigureAwait(false);
                if (!fundDecision.IsAllowed)
                {
                    return EndpointHelpers.Forbidden();
                }
            }

            if (!await ReserveFundOwnershipAsync(
                    fundRegistry, tenantContext, request.FundProfileId, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            // The proposer is server-derived from the session and recorded on the draft.
            var bound = request with { Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ProposeSecurityCreationAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchCreate").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchResolveConflict), async (
            Guid securityId,
            ResolveSourceConflictRequest? request,
            HttpContext context,
            [FromServices] IFundProfileTenantGuard? fundGuard,
            [FromServices] IFundProfileTenancyRegistry? fundRegistry,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A ResolveSourceConflictRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            if (!string.IsNullOrWhiteSpace(request.FundProfileId)
                && await GuardReviewFundAsync(context, request.FundProfileId.Trim(), fundGuard, fundRegistry) is { } denied)
                return denied;
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ResolveSourceConflictAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchResolveConflict").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterConflictResolutionDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchSubmit), async (
            Guid securityId,
            SubmitSecurityMasterRevisionRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A SubmitSecurityMasterRevisionRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // The governed surface must submit through the approval workflow: a workflow-less submit
            // advances the revision to Submitted without binding a workflow, but the only approval path
            // requires one, leaving the revision stuck and unpublishable. Require the workflow context here.
            if (request.WorkflowId is not { } workflowId || workflowId == Guid.Empty)
            {
                return WorkbenchUnprocessable(
                    "workflow-required",
                    "A workflowId is required to submit a Security Master revision through the governed approval gate.");
            }

            // Actor is the server-derived submitter; Reviewer stays as the body-supplied assignment (who
            // must later approve) — the command service enforces that the two differ.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.SubmitForApprovalAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchSubmit").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchApprove), async (
            Guid securityId,
            ApproveSecurityMasterRevisionRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("An ApproveSecurityMasterRevisionRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // The caller IS the reviewer: both Actor and Reviewer are server-derived from the session, so a
            // caller cannot post the assigned reviewer's name and record/bypass approval as that person.
            var bound = request with { SecurityId = securityId, Actor = actor, Reviewer = actor };
            return await ExecuteWorkbenchAsync(
                () => service.ApproveRevisionAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchApprove").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        // How long the correction would govern (ADR-034), so its end date is seen before approval.
        group.MapGet(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchCorrectionWindow), async (
            Guid securityId,
            Guid revisionId,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
            service is null
                ? WorkbenchServiceUnavailable()
                : await ExecuteWorkbenchAsync(
                    () => service.GetCorrectionWindowAsync(securityId, revisionId, context.RequestAborted), jsonOptions).ConfigureAwait(false))
        .WithName("SecurityMasterWorkbenchCorrectionWindow").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityCorrectionWindowDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict);

        // Review inbox (review P5/D1): revisions awaiting action across every security, oldest first,
        // so a reviewer who is not the drafter can find and act on a colleague's submitted draft. With
        // securityId the list narrows to that security (the passport editor uses it to show which open
        // conflicts already wait on a "Use B" draft).
        group.MapGet(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchPendingRevisions), async (
            string? state,
            int? limit,
            Guid? securityId,
            HttpContext context,
            [FromServices] ISecurityMasterRevisionStore? revisions,
            [FromServices] IFundProfileTenancyRegistry? ownership) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ViewSecurityMaster)
                && !EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (revisions is null)
            {
                return WorkbenchServiceUnavailable();
            }

            var states = new List<SecurityMasterRevisionStateDto>();
            foreach (var token in (string.IsNullOrWhiteSpace(state) ? "Submitted,Approved" : state)
                         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<SecurityMasterRevisionStateDto>(token, ignoreCase: true, out var parsed))
                {
                    return Results.BadRequest(new { error = $"Unknown revision state '{token}'." });
                }

                states.Add(parsed);
            }

            var now = DateTimeOffset.UtcNow;
            var take = Math.Clamp(limit ?? 200, 1, 1000);
            IReadOnlyList<SecurityMasterRevisionRecord> rows;
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var scope = tenant.HasTenantScope ? new SecurityMasterImpactScope(tenant.TenantId!, tenant.CompanyId) : null;
            if (revisions is PostgresSecurityMasterRevisionStore durable)
            {
                rows = await durable.ListForReviewAsync(states, take, securityId == Guid.Empty ? null : securityId,
                    scope, ownership, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                rows = securityId is { } scopedSecurityId && scopedSecurityId != Guid.Empty
                    ? (await revisions.ListBySecurityAsync(scopedSecurityId, context.RequestAborted).ConfigureAwait(false))
                        .Where(row => states.Contains(row.State))
                        .OrderBy(static row => row.UpdatedAt)
                        .Take(take)
                        .ToArray()
                    : await revisions.ListByStatesAsync(states, take, context.RequestAborted).ConfigureAwait(false);
                var visible = new List<SecurityMasterRevisionRecord>();
                foreach (var row in rows.Where(row => row.ImportMember is null))
                {
                    if (string.IsNullOrWhiteSpace(row.FundProfileId) || ownership is null
                        || await SecurityMasterReviewOwnership.AllowsAsync(ownership, scope, row.FundProfileId, context.RequestAborted).ConfigureAwait(false))
                        visible.Add(row);
                }
                rows = visible;
            }
            return Results.Json(
                rows.Select(row => ToPendingRevisionDto(row, now))
                    .ToArray(),
                jsonOptions);
        })
        .WithName("SecurityMasterWorkbenchPendingRevisions").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<IReadOnlyList<SecurityMasterPendingRevisionDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden);

        static SecurityMasterPendingRevisionDto ToPendingRevisionDto(SecurityMasterRevisionRecord row, DateTimeOffset now)
        {
            var isCandidateDraft = SecurityMasterWorkbenchCommandService.TryReadConflictCandidate(
                row.FieldJustification, out var conflictId, out var candidateSource);
            return new SecurityMasterPendingRevisionDto(
                row.RevisionId,
                row.SecurityId,
                row.State,
                row.Actor,
                row.CreatedAt,
                row.UpdatedAt,
                row.FieldPath,
                row.FieldValueRecorded ? row.FieldValue : null,
                row.FieldJustification,
                row.FundProfileId,
                row.BaseVersion,
                Math.Round((now - row.UpdatedAt).TotalHours, 1))
            {
                ConflictId = row.CandidateDecision?.ConflictId ?? (isCandidateDraft ? conflictId : null),
                ConflictCandidateSource = row.CandidateDecision?.Source ?? (isCandidateDraft ? candidateSource : null),
                ProposedSummary = SecurityMasterSecurityCreation.Describe(row) ?? SecurityLifecycleProposal.DescribeIdentityChange(row),
                EffectiveFrom = row.FieldEffectiveFrom,
                WorkflowId = row.WorkflowId,
                DraftedBy = row.DraftedBy,
                ImpactReceiptId = row.ReviewedImpactReceiptId
            };
        }

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchDiscard), async (
            Guid securityId,
            DiscardSecurityMasterRevisionRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A DiscardSecurityMasterRevisionRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            // Discard is the terminal path for an abandoned Draft or gate-rejected Submitted
            // revision; without it a staged sibling defers the security-level override decision
            // forever. Actor is the server-derived principal, matching the other governed writes.
            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.DiscardRevisionAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchDiscard").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterEditResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost(SecurityMasterSubroute(UiApiRoutes.SecurityMasterWorkbenchPublish), async (
            Guid securityId,
            PublishSecurityMasterRevisionRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchCommandService? service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return WorkbenchServiceUnavailable();
            }

            if (request is null)
            {
                return WorkbenchMissingPayload("A PublishSecurityMasterRevisionRequest body is required.");
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }

            var bound = request with { SecurityId = securityId, Actor = actor };
            return await ExecuteWorkbenchAsync(
                () => service.PublishRevisionAsync(bound, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        })
        .WithName("SecurityMasterWorkbenchPublish").RequirePermission(UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterPublishResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity)
        .Produces(StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// An atomic first claim prevents two tenants from staging against the same unowned fund.
    /// Institutional approval needs the same verified fund, tenant and company at every step.
    /// Standard hosts retain the deployment boundary fallback on a transient registry outage.
    /// </summary>
    private static async Task<bool> ReserveFundOwnershipAsync(
        IFundProfileTenancyRegistry? registry,
        WorkstationTenantContext tenant,
        string? fundProfileId,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(fundProfileId))
            return true;
        var requireOwner = context.RequestServices.GetService<ISecurityMasterGovernanceRequirements>()?.Current.Profile
            == SecurityMasterGovernanceProfile.Institutional;
        if (registry is null || !tenant.HasTenantScope)
            return !requireOwner;

        try
        {
            var owner = await registry
                .BindAsync(fundProfileId, tenant.TenantId!, tenant.CompanyId, context.RequestAborted)
                .ConfigureAwait(false);
            return SecurityMasterReviewOwnership.Matches(
                new SecurityMasterImpactScope(tenant.TenantId!, tenant.CompanyId), fundProfileId, owner);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.RequestServices.GetService<ILoggerFactory>()?
                .CreateLogger("Meridian.Ui.Shared.Endpoints.WorkstationEndpoints.SecurityMasterWorkbench")
                .LogWarning(
                    ex,
                    "Unable to verify fund {FundProfileId} for staging. Verified ownership required {RequireOwner}.",
                    fundProfileId.Replace('\n', ' ').Replace('\r', ' '), requireOwner);
            return !requireOwner;
        }
    }

    /// <summary>
    /// Executes a governed-write command and maps its domain failures to stable status codes. Unmapped
    /// exceptions are allowed to propagate to the framework's 500 handler rather than being masked.
    /// </summary>
    private static async Task<IResult> ExecuteWorkbenchAsync<T>(
        Func<Task<T>> action, JsonSerializerOptions jsonOptions)
    {
        try
        {
            var result = await action().ConfigureAwait(false);
            return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status200OK);
        }
        catch (SecurityMasterImpactPreviewException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Code, detail: ex.Message);
        }
        catch (SecurityCorrectionWindowException ex)
        {
            // The correction ends on a date the caller has not acknowledged; nothing was decided.
            return Results.Json(
                new { error = SecurityCorrectionWindowException.Code, message = ex.Message, window = ex.Window },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (SecurityMasterConcurrencyException ex)
        {
            // Stale expected version: the passport advanced since load. Surface the current version so
            // the client can refetch and replay without losing the operator's edit.
            return Results.Json(
                new { error = "version-conflict", currentVersion = ex.CurrentVersion },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (SecurityMasterPublishFailedException ex)
        {
            // The durable append already happened but a side-effect handler failed. Handlers are
            // idempotent and the revision stays Approved, so the caller may retry the publish.
            return Results.Json(
                new { error = "publish-side-effect-failed", message = ex.Message },
                jsonOptions,
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (StaleFieldProposalException ex)
        {
            // The approved proposal was drafted against a value that has since changed. The revision
            // stays Approved but cannot publish; the operator discards it and stages the edit again.
            return Results.Json(
                new { error = "stale-field-proposal", message = ex.Message, baseVersion = ex.BaseVersion, currentVersion = ex.CurrentVersion },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (FieldAlreadyStagedException ex)
        {
            return Results.Json(
                new
                {
                    error = "field-already-staged",
                    message = ex.Message,
                    fieldPath = ex.FieldPath,
                    revisionId = ex.RevisionId,
                    stagedBy = ex.StagedBy,
                    state = ex.State.ToString()
                },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (SecurityMasterRevisionStateException ex)
        {
            // The revision is not in a state that permits this transition (e.g. publishing one that was
            // never approved, or an unknown/foreign revision) — a lifecycle conflict the client resolves
            // by refetching the revision.
            return Results.Json(
                new { error = "revision-state-conflict", message = ex.Message },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (SecurityCreationRefusedException ex)
        {
            // Same envelope as any other refusal, plus each reason with the field it concerns.
            return Results.Json(
                new { error = "unprocessable", message = ex.Message, issues = ex.Issues },
                jsonOptions,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (ArgumentException ex)
        {
            // A rejected governed invariant: missing justification, unacknowledged policy deviation, or a
            // chosen winner that is not a conflict candidate. The request was understood but cannot be
            // processed as-is.
            return Results.Json(
                new { error = "unprocessable", message = ex.Message },
                jsonOptions,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        // A terms capability floor refusal is the shared handler's 503, never this route's 409 (ADR-025).
        catch (InvalidOperationException ex) when (ex is not SecurityMasterTermsCapabilityRefusedException)
        {
            // A domain-state precondition failed (security not found for edit, missing trust snapshot, or
            // an approval gate that blocked the transition).
            return Results.Json(
                new { error = "conflict", message = ex.Message },
                jsonOptions,
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static IResult WorkbenchServiceUnavailable()
        => Results.Problem(
            "The Security Master workbench command service is not registered.",
            statusCode: StatusCodes.Status501NotImplemented);

    private static IResult WorkbenchMissingPayload(string detail)
        => Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [detail] });

    private static IResult WorkbenchUnprocessable(string error, string message)
        => Results.Json(new { error, message }, statusCode: StatusCodes.Status422UnprocessableEntity);

    private static string SecurityMasterSubroute(string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);

        // Only strip the prefix when the route is exactly the prefix or the prefix is followed by a path
        // separator, so a similarly-named sibling (e.g. "/api/security-master-templates") is never mangled.
        if (route.Equals(SecurityMasterApiRoutePrefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return route.StartsWith(SecurityMasterApiRoutePrefix + "/", StringComparison.Ordinal)
            ? route[SecurityMasterApiRoutePrefix.Length..]
            : route;
    }
}
