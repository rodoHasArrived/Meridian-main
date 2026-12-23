using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private sealed record PublishedSecurityImpact(Guid RevisionId, string ReceiptId, long CanonicalVersion,
        string? FieldPath, DateTimeOffset PublishedAt);

    private static void MapPublishedSecurityImpacts(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet("/api/security-master/{securityId:guid}/published-impacts", async (Guid securityId, string? beforeReceiptId, HttpContext context) =>
        {
            var revisions = context.RequestServices.GetService<ISecurityMasterRevisionStore>();
            var previews = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scopes = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            if (revisions is null || previews is null || scopes is null)
                return WorkbenchServiceUnavailable();

            var ct = context.RequestAborted;
            var scope = scopes.GetRequired();
            var caller = ResolveStrategyRunReadScope(context);
            if (scope.TenantId != caller.TenantId || scope.CompanyId != caller.CompanyId)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            SecurityMasterRevisionRecord? anchor = null;
            if (beforeReceiptId is not null)
            {
                if (!Sha256Digest.IsCanonical(beforeReceiptId))
                    return WorkbenchUnprocessable("invalid-impact-receipt", "A canonical impact receipt digest is required.");
                var prior = await ReadAuthorizedReceiptAsync(beforeReceiptId).ConfigureAwait(false);
                if (prior is null || prior.Scope != scope || prior.SecurityId != securityId || prior.ContentSha256 != beforeReceiptId)
                    return Results.NotFound();
                anchor = await revisions.GetAsync(prior.RevisionId, ct).ConfigureAwait(false);
                if (anchor is null || anchor.SecurityId != securityId || anchor.State != SecurityMasterRevisionStateDto.Published
                    || anchor.ReviewedImpactReceiptId != beforeReceiptId || anchor.ReviewedCanonicalVersion != prior.CanonicalVersion)
                    return Results.NotFound();
            }

            var rows = new List<PublishedSecurityImpact>();
            var candidates = await revisions.ListBySecurityAsync(securityId, ct).ConfigureAwait(false);
            foreach (var revision in candidates.Where(r => r.SecurityId == securityId && r.State == SecurityMasterRevisionStateDto.Published)
                .OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.RevisionId))
            {
                ct.ThrowIfCancellationRequested();
                if (anchor is not null && (revision.UpdatedAt > anchor.UpdatedAt
                    || (revision.UpdatedAt == anchor.UpdatedAt && revision.RevisionId.CompareTo(anchor.RevisionId) <= 0)))
                    continue;
                if (revision.ReviewedImpactReceiptId is not { } id || !Sha256Digest.IsCanonical(id))
                    continue;
                var receipt = await ReadAuthorizedReceiptAsync(id).ConfigureAwait(false);
                if (receipt is null || receipt.Scope != scope || receipt.SecurityId != securityId || receipt.RevisionId != revision.RevisionId
                    || receipt.ContentSha256 != id || receipt.CanonicalVersion != revision.ReviewedCanonicalVersion)
                    continue;
                rows.Add(new(revision.RevisionId, id, receipt.CanonicalVersion, revision.FieldPath, revision.UpdatedAt));
                if (rows.Count == 20)
                    break;
            }
            return Results.Json(rows, jsonOptions);

            async Task<SecurityMasterImpactPreviewReceipt?> ReadAuthorizedReceiptAsync(string id)
            {
                // Revision storage alone does not authorize disclosure of a correction or its fund/report references.
                try
                {
                    return await previews.GetAsync(scope, id, ct).ConfigureAwait(false);
                }
                catch (SecurityMasterImpactPreviewException ex) when (ex.Code is "ImpactScopeDenied" or "ImpactEvidenceAccessDenied")
                {
                    return null;
                }
            }
        }).WithName("ListPublishedSecurityImpacts").RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster);
    }
}
