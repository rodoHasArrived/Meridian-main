using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Identity;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static async Task<IResult?> RequireStatementRunAccountAccessAsync(
        StatementRunCreateDto request,
        IAccountQueryService? accounts,
        HttpContext context)
    {
        // The retained-book provider treats FundAccountId as an authority to load internal positions
        // and cash. Resolve it server-side before importing so a reconciliation mutator cannot select
        // another account and receive its unmatched internal records as breaks.
        if (accounts is null || !Guid.TryParse(request.FundAccountId, out var accountId))
        {
            return EndpointHelpers.Forbidden();
        }

        var account = await accounts.GetAccountAsync(accountId, context.RequestAborted).ConfigureAwait(false);
        if (account is null || !account.IsActive || !IsStatementSourceBoundToAccount(request, account))
        {
            return EndpointHelpers.Forbidden();
        }

        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            return null;
        }

        // Do not fall back to a broad role permission when scoped authorization is unavailable.
        // This route returns account-level reconciliation evidence, so the absence of the scoped
        // authorizer must fail closed rather than silently grant every reconciliation mutator access.
        if (context.RequestServices.GetService<IScopedAuthorizationService>() is null)
        {
            return EndpointHelpers.Forbidden();
        }

        var allowed = await EndpointAuthorization.HasScopedPermissionAsync(
            context,
            UserPermission.ManageDirectLending,
            AccessScopeKindDto.Account,
            accountId,
            context.RequestAborted).ConfigureAwait(false);
        return allowed ? null : EndpointHelpers.Forbidden();
    }

    private static async Task<IResult> CreateStatementRunAsync(
        StatementRunCreateDto request,
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        IReconciliationApiService? service,
        IAccountQueryService? accounts,
        IStatementReconciliationIntakeAuthority? intakeAuthority)
    {
        if (!HasReconciliationMutationPermission(context))
        {
            return EndpointHelpers.Forbidden();
        }

        if (!TryResolveCurrentUser(context, out var currentUser))
        {
            return Results.Unauthorized();
        }

        if (service is null)
        {
            return Results.Problem(
                "Reconciliation API service is not registered.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        var accountGuard = await RequireStatementRunAccountAccessAsync(request, accounts, context).ConfigureAwait(false);
        if (accountGuard is not null)
        {
            return accountGuard;
        }

        if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
        {
            return EndpointHelpers.Forbidden();
        }

        // A run reconciles against one ledger book and period. Resolve them through the same intake
        // authority the statement-import routes use; never accept a client-supplied scope, and never
        // create a run without one.
        if (intakeAuthority is null)
        {
            return Results.Problem(
                "Statement runs require the statement intake authority to resolve their ledger book and period.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        Meridian.Domain.Reconciliation.StatementAccountingScope accountingScope;
        try
        {
            accountingScope = await intakeAuthority.ResolveAccountingScopeAsync(
                    new StatementReconciliationIntakeScopeRequest(
                        accessScope.TenantId,
                        accessScope.CompanyId,
                        request.FundAccountId,
                        request.ExternalAccountId,
                        request.SourceInstitution,
                        request.StatementPeriodStart,
                        request.StatementPeriodEnd),
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (StatementReconciliationIntakeAuthorityException ex)
        {
            return Results.Conflict(new { error = ex.Message, code = ex.Code });
        }

        var trustedRequest = request with
        {
            ImportedBy = currentUser,
            ResolvedAccountingScope = new StatementReconciliationAccountingScopeDto(
                accountingScope.FundProfileId,
                accountingScope.LedgerBookId,
                accountingScope.AccountingPeriodId,
                accountingScope.AsOfDate)
        };

        StatementRunDto? detail;
        try
        {
            detail = await service
                .CreateStatementRunAsync(trustedRequest, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Meridian.FinancialOperations.Reconciliation.StatementSecurityMasterUnavailableException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return detail is null
            ? Results.NotFound()
            : Results.Json(detail, jsonOptions, statusCode: StatusCodes.Status201Created);
    }

    private static bool IsStatementSourceBoundToAccount(StatementRunCreateDto request, AccountSummaryDto account)
    {
        var externalAccountId = request.ExternalAccountId?.Trim();
        var sourceInstitution = request.SourceInstitution?.Trim();
        if (string.IsNullOrWhiteSpace(externalAccountId) || string.IsNullOrWhiteSpace(sourceInstitution))
        {
            return false;
        }

        var externalAccountMatches = new[]
        {
            account.AccountCode,
            account.CustodianDetails?.SubAccountNumber,
            account.BankDetails?.AccountNumber,
            account.BankDetails?.Iban
        }.Any(candidate => string.Equals(candidate?.Trim(), externalAccountId, StringComparison.OrdinalIgnoreCase));
        var institutionMatches = new[]
        {
            account.Institution,
            account.BankDetails?.BankName
        }.Any(candidate => string.Equals(candidate?.Trim(), sourceInstitution, StringComparison.OrdinalIgnoreCase));

        return externalAccountMatches && institutionMatches;
    }
}
