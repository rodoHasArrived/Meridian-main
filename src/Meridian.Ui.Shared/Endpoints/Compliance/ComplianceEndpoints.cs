using System.Text.Json;
using Meridian.Audit.Compliance;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps compliance approval requests and decisions with authenticated actor context.
/// </summary>
public static class ComplianceEndpoints
{
    private const int MaxAuditExtractPageSize = 1000;

    public static WebApplication MapComplianceEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapPost("/api/compliance/approval-requests", (
            HttpContext http,
            ComplianceApprovalRequestCommand request,
            [FromServices] IComplianceApprovalStore approvals) =>
        {
            var actor = BuildActorContext(http);
            var result = approvals.CreateRequest(actor, request);
            return Results.Json(result, statusCode: StatusCodes.Status201Created, options: jsonOptions);
        })
        .RequirePermission(UserPermission.ManageCompliance);

        app.MapPost("/api/compliance/approval-requests/{approvalRequestId}/decisions", (
            HttpContext http,
            string approvalRequestId,
            ComplianceApprovalDecisionCommand request,
            [FromServices] IComplianceApprovalStore approvals) =>
        {
            try
            {
                var actor = BuildActorContext(http);
                return Results.Ok(approvals.RecordDecision(approvalRequestId, actor, request.Approved));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "Compliance approval request was not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .RequirePermission(UserPermission.ManageCompliance);

        app.MapPost("/api/compliance/actions/evaluate", (
            HttpContext http,
            ComplianceActionRequest request,
            [FromServices] ICompliancePolicyEngine policy,
            [FromServices] ImmutableAuditLogService auditLog) =>
        {
            var actor = BuildActorContext(http);
            var decision = policy.Evaluate(actor, request);
            if (!decision.Allowed)
            {
                return Results.Json(new { allowed = false, reason = decision.Reason }, statusCode: StatusCodes.Status403Forbidden, options: jsonOptions);
            }

            var evt = auditLog.Append(actor, request);
            return Results.Json(new { allowed = true, reason = decision.Reason, auditEventId = evt.EventId, hash = evt.Hash }, options: jsonOptions);
        })
        .RequirePermission(UserPermission.ManageCompliance);

        // Without paging parameters the whole chain is returned, as before. integrityValid always
        // covers the whole chain, not only the returned page.
        app.MapGet("/api/compliance/audit/extract", (
            int? after,
            int? limit,
            [FromServices] ImmutableAuditLogService auditLog) =>
        {
            if (after is < 0 || limit is < 1 or > MaxAuditExtractPageSize)
            {
                return Results.BadRequest(new
                {
                    error = $"'after' must be zero or greater and 'limit' must be between 1 and {MaxAuditExtractPageSize}."
                });
            }

            var page = auditLog.GetPage(after ?? 0, limit ?? (after is null ? int.MaxValue : MaxAuditExtractPageSize));
            return Results.Ok(new
            {
                integrityValid = auditLog.VerifyIntegrity(),
                events = page.Events,
                totalCount = page.TotalCount,
                nextAfter = page.NextAfter
            });
        })
            .RequirePermission(UserPermission.ManageCompliance);

        app.MapGet("/api/compliance/controls/attestation", ([FromServices] ImmutableAuditLogService auditLog) =>
            Results.Ok(new
            {
                generatedAtUtc = DateTimeOffset.UtcNow,
                controls = new[]
                {
                    "RBAC matrix for sensitive actions",
                    "Step-up controls with privileged role, dual approval, and MFA hook",
                    "Immutable append-only audit chain",
                    "Segregation-of-duties policy checks"
                },
                integrityValid = auditLog.VerifyIntegrity()
            }))
            .RequirePermission(UserPermission.ManageCompliance);

        app.MapPost("/api/compliance/access-reviews/assess", async (
            HttpContext http,
            AccessReviewRunRequest request,
            [FromServices] AccessReviewService reviews,
            CancellationToken ct) =>
        {
            var reviewer = BuildActorContext(http).ActorId;
            var result = await reviews.AssessDormantPermissionsAsync(
                request.ActorId,
                reviewer,
                request.LastUsedAtUtc,
                ct).ConfigureAwait(false);
            return Results.Ok(result);
        })
        .RequirePermission(UserPermission.ManageCompliance);

        app.MapPost("/api/compliance/access-reviews/run", async (
            HttpContext http,
            AccessReviewRunRequest request,
            [FromServices] AccessReviewService reviews,
            CancellationToken ct) =>
        {
            var reviewer = BuildActorContext(http).ActorId;
            var result = await reviews.ApplyDormantPermissionRemediationAsync(
                request.ActorId,
                reviewer,
                request.LastUsedAtUtc,
                ct).ConfigureAwait(false);
            return Results.Ok(result);
        })
        // Deliberately NOT ManageCompliance, unlike every other route on this surface. This one
        // removes roles from the account named in the body, and it decides dormancy from the
        // caller's own LastUsedAtUtc rather than from authoritative activity data, so a caller can
        // strip every role from any account -- an administrator included -- by supplying an old
        // date. That is user administration however it is labelled, so it keeps the gate it had
        // before the compliance surface was split out.
        .RequirePermission(UserPermission.ManageUsers);

        app.MapGet("/api/compliance/access-reviews", ([FromServices] AccessReviewService reviews) => Results.Ok(reviews.GetReviews()))
            .RequirePermission(UserPermission.ManageCompliance);

        return app;
    }

    private static ActorContext BuildActorContext(HttpContext http)
    {
        var actorId = EndpointAuthorization.TryResolveActor(http, out var currentActor)
            ? currentActor
            : "anonymous";

        var roles = http.Items.TryGetValue(LoginSessionMiddleware.CurrentUserRoleKey, out var currentRole) && currentRole is UserRole role
            ? new[] { role.ToString() }
            : Array.Empty<string>();

        var team = http.Request.Headers["X-Actor-Team"].FirstOrDefault();
        var mfa = http.User.Claims.Any(claim =>
            (claim.Type.Equals("amr", StringComparison.OrdinalIgnoreCase) ||
             claim.Type.Equals("acr", StringComparison.OrdinalIgnoreCase) ||
             claim.Type.Equals("mfa", StringComparison.OrdinalIgnoreCase)) &&
            claim.Value.Contains("mfa", StringComparison.OrdinalIgnoreCase));

        return new ActorContext(actorId, roles, team, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers["X-Device-Id"].FirstOrDefault(), mfa);
    }
}

public sealed record ComplianceApprovalDecisionCommand(bool Approved);

public sealed record AccessReviewRunRequest(string ActorId, DateTimeOffset LastUsedAtUtc);
