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

        // Compares two retained policy versions visible to the fund. Read-only: nothing is activated,
        // selected for posting or re-evaluated for journals already posted.
        app.MapGet(UiApiRoutes.LedgerAccountingPolicyComparison, async (
            string? fundProfileId,
            AccountingBasisKindDto? accountingBasis,
            string? baselinePolicyId,
            string? baselineVersion,
            string? candidatePolicyId,
            string? candidateVersion,
            AccountingBasisKindDto? candidateAccountingBasis,
            string? sourceEventTypes,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(fundProfileId))
                return Results.BadRequest(new { error = "fundProfileId is required." });
            if (string.IsNullOrWhiteSpace(baselinePolicyId) || string.IsNullOrWhiteSpace(baselineVersion) || string.IsNullOrWhiteSpace(candidateVersion))
                return Results.BadRequest(new { error = "baselinePolicyId, baselineVersion and candidateVersion are required." });
            if (context.RequestServices.GetService<IAccountingPolicyService>() is not { } policies)
                return ServiceUnavailable();

            var fund = fundProfileId.Trim();
            var basis = accountingBasis ?? AccountingBasisKindDto.Primary;
            var retained = await policies.ListPoliciesAsync(null, context.RequestAborted).ConfigureAwait(false);
            var baseline = FindVisiblePolicy(retained, fund, basis, baselinePolicyId, baselineVersion);
            var candidate = FindVisiblePolicy(retained, fund, candidateAccountingBasis ?? basis,
                string.IsNullOrWhiteSpace(candidatePolicyId) ? baselinePolicyId : candidatePolicyId, candidateVersion);
            if (baseline is null || candidate is null)
                return Results.NotFound(new { error = "The baseline or candidate policy version is not retained for this fund." });

            var extraSources = (sourceEventTypes ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return Results.Json(AccountingPolicyVersionComparer.Compare(baseline, candidate, extraSources), jsonOptions);
        })
        .WithName("CompareAccountingPolicyVersions")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<AccountingPolicyComparisonDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented);
    }

    /// <summary>
    /// Finds one retained version visible to the fund. A version scoped to another fund is reported as
    /// absent, so the comparison route cannot confirm that another fund's policy exists.
    /// </summary>
    private static AccountingPolicyDto? FindVisiblePolicy(
        IReadOnlyList<AccountingPolicyDto> retained,
        string fundProfileId,
        AccountingBasisKindDto basis,
        string policyId,
        string version)
        => retained.SingleOrDefault(policy =>
            policy.AccountingBasis == basis
            && string.Equals(policy.PolicyId, policyId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(policy.Version, version.Trim(), StringComparison.OrdinalIgnoreCase)
            && IsVisibleToFund(policy.FundProfileId, fundProfileId));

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
        var report = await policies.ExplainSelectionAsync(query, ruleRequest, ct).ConfigureAwait(false);
        return report with
        {
            Resolution = report.Resolution with
            {
                Candidates = report.Resolution.Candidates.Where(candidate => IsVisibleToFund(candidate.FundProfileId, fund)).ToArray()
            }
        };
    }

    private static bool IsVisibleToFund(string? policyFundProfileId, string fundProfileId)
        => string.IsNullOrWhiteSpace(policyFundProfileId)
           || string.Equals(policyFundProfileId.Trim(), fundProfileId, StringComparison.OrdinalIgnoreCase);
}
