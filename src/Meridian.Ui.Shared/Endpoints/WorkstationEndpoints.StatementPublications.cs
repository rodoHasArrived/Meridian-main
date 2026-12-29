using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapStatementPublicationEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationBankStatementPublications),
            async (Guid accountId, int? offset, int? limit, HttpContext context) =>
            {
                if (offset is < 0 || limit is < 1 or > 100)
                    return Results.BadRequest("Use a nonnegative offset and a page size of 1 to 100.");
                return await WithStatementAuthorityAsync(accountId, context, async (service, scope, _, ct) =>
                    Results.Json(await service.ListAsync(scope, offset ?? 0, limit ?? 25, ct).ConfigureAwait(false),
                        jsonOptions)).ConfigureAwait(false);
            })
            .WithName("GetWorkstationBankStatementPublications")
            .RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<IReadOnlyList<StatementPublicationRun>>(200).Produces(403).Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationBankStatementRetry),
            async (Guid accountId, Guid runId, RetryStatementPublicationRequest retry, HttpContext context) =>
            {
                return await WithStatementAuthorityAsync(accountId, context, async (service, scope, actor, ct) =>
                {
                    var result = await service.RetryAsync(scope, runId, retry, actor, ct).ConfigureAwait(false);
                    return Results.Json(result, jsonOptions);
                }).ConfigureAwait(false);
            })
            .WithName("RetryWorkstationBankStatementPublication")
            .RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<StatementPublicationRun>(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(501);
    }

    private static async Task<IResult> WithStatementAuthorityAsync(Guid accountId, HttpContext context,
        Func<StatementPublicationCoordinator, StatementAccountScope, string, CancellationToken, Task<IResult>> action)
    {
        if (!HasFundAccountEvidenceMutationPermission(context) || !TryResolveCurrentUser(context, out var actor))
            return EndpointHelpers.Forbidden();
        var service = context.RequestServices.GetService<StatementPublicationCoordinator>();
        var accounts = context.RequestServices.GetService<IFundAccountService>();
        if (service is null || accounts is null)
            return Results.Problem("Bank statement publication history requires PostgreSQL.", statusCode: 501);
        try
        {
            var account = await accounts.GetAccountAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (account is null || account.AccountId != accountId ||
                !await MayPublishStatementAsync(context, owner, account, account.BankDetails?.BankName ?? account.Institution)
                    .ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var scope = StatementPublicationCoordinator.Resolve(account, owner.TenantId, owner.CompanyId);
            return await action(service, scope, actor, context.RequestAborted).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest("Supply a current version and a reason up to 500 characters.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            return Results.Problem("Statement recovery is blocked. Refresh the account history and verify the retained evidence.",
                statusCode: 409);
        }
    }

    private static async Task<bool> MayPublishStatementAsync(HttpContext context, WorkstationTenantContext owner,
        AccountSummaryDto account, string? bankName)
    {
        if (account.AccountType != AccountTypeDto.Bank || !account.IsActive ||
            account.OperationalStatus != AccountOperationalStatusDto.Active ||
            string.IsNullOrWhiteSpace(owner.TenantId) || string.IsNullOrWhiteSpace(owner.CompanyId) ||
            string.IsNullOrWhiteSpace(bankName) || !ReconciliationWorkstationEndpoints.IsStatementSourceBoundToAccount(bankName, account.AccountCode, account))
            return false;
        if (account.FundId.HasValue)
            return await ReconciliationWorkstationEndpoints.RequireStatementReconciliationReportAccountOwnershipAsync(account.AccountId.ToString("D"), bankName,
                account.AccountCode, owner, context, account).ConfigureAwait(false) is null;
        return EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance) ||
            await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageDirectLending,
                AccessScopeKindDto.Account, account.AccountId, context.RequestAborted).ConfigureAwait(false);
    }
}
