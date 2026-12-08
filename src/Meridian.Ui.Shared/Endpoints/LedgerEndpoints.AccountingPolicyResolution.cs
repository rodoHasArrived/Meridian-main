using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Read-only inspection of accounting policies and of the decision that picks a policy, and a rule
/// from its rule pack, for a posting scope. The explanation comes from the same evaluation the
/// posting services call, so it cannot disagree with them. These routes need ledger read permission
/// only: they never create, activate or select a policy for posting, and confer no posting authority.
/// </summary>
/// <remarks>
/// A fund profile is required, and only global policies and policies scoped to that fund are
/// returned, so one fund's methodology is not disclosed through another fund's query.
/// </remarks>
public static partial class LedgerEndpoints
{
    private static void MapAccountingPolicyResolutionEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerAccountingPolicies, async (
            string? fundProfileId,
            AccountingBasisKindDto? accountingBasis,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(fundProfileId))
                return Results.BadRequest(new { error = "fundProfileId is required." });
            if (context.RequestServices.GetService<IAccountingPolicyService>() is not { } policies)
                return ServiceUnavailable();

            var fund = fundProfileId.Trim();
            var visible = (await policies.ListPoliciesAsync(accountingBasis, context.RequestAborted).ConfigureAwait(false))
                .Where(policy => IsVisibleToFund(policy.FundProfileId, fund))
                .ToArray();
            return Results.Json(visible, jsonOptions);
        })
        .WithName("ListAccountingPolicies")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<IReadOnlyList<AccountingPolicyDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet(UiApiRoutes.LedgerAccountingPolicyResolution, async (
            string? fundProfileId,
            AccountingBasisKindDto? accountingBasis,
            DateOnly? effectiveDate,
            string? policyId,
            string? policyVersion,
            Guid? fundStructureNodeId,
            string? instrumentId,
            Guid? sourceEventId,
            string? ruleId,
            AccountingTreatmentKindDto? treatmentKind,
            string? sourceEventType,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(fundProfileId))
                return Results.BadRequest(new { error = "fundProfileId is required." });
            if (context.RequestServices.GetService<IAccountingPolicyService>() is not { } policies)
                return ServiceUnavailable();

            var fund = fundProfileId.Trim();
            var query = new AccountingPolicyQuery(
                accountingBasis ?? AccountingBasisKindDto.Primary,
                effectiveDate,
                policyId,
                fund,
                fundStructureNodeId,
                instrumentId,
                sourceEventId,
                policyVersion);
            try
            {
                var report = await BuildAccountingPolicySelectionReportAsync(
                        policies,
                        query,
                        new AccountingPolicyRuleSelectionRequestDto(ruleId, treatmentKind, sourceEventType),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(report, jsonOptions);
            }
            catch (NotSupportedException)
            {
                return ServiceUnavailable();
            }
        })
        .WithName("ExplainAccountingPolicyResolution")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<AccountingPolicySelectionReportDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);
    }

    /// <summary>
    /// Builds the read-only selection report for a fund-scoped query. Candidates scoped to other funds
    /// are removed from the trace; they can never apply to this query, so removing them does not
    /// change the outcome.
    /// </summary>
    internal static async Task<AccountingPolicySelectionReportDto> BuildAccountingPolicySelectionReportAsync(
        IAccountingPolicyService policies,
        AccountingPolicyQuery query,
        AccountingPolicyRuleSelectionRequestDto ruleRequest,
        CancellationToken ct)
    {
        var fund = query.FundProfileId?.Trim() ?? string.Empty;
        var explanation = await policies.ExplainResolutionAsync(query, ct).ConfigureAwait(false);
        explanation = explanation with
        {
            Candidates = explanation.Candidates.Where(candidate => IsVisibleToFund(candidate.FundProfileId, fund)).ToArray()
        };

        AccountingPolicyRuleSelectionDto? ruleSelection = null;
        if (explanation.Outcome == AccountingPolicyResolutionOutcomeDto.Selected)
        {
            // Pinned to the explained policy version: retained versions are immutable, so this reads
            // exactly the policy the explanation selected even if another version is added meanwhile.
            var selected = await policies.ResolvePolicyAsync(query with
            {
                EffectiveDate = explanation.EffectiveDate,
                PolicyId = explanation.SelectedPolicyId,
                PolicyVersion = explanation.SelectedVersion
            }, ct).ConfigureAwait(false);
            ruleSelection = AccountingPolicyRuleSelector.Select(selected, ruleRequest);
        }

        return new AccountingPolicySelectionReportDto(explanation, ruleSelection);
    }

    private static bool IsVisibleToFund(string? policyFundProfileId, string fundProfileId)
        => string.IsNullOrWhiteSpace(policyFundProfileId)
           || string.Equals(policyFundProfileId.Trim(), fundProfileId, StringComparison.OrdinalIgnoreCase);
}
