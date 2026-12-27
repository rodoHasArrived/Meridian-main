using System.Text.Json;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Retained account activity as journal drafts: a read-only preview and a fingerprint-bound
    /// acceptance. Both need authority over the activity register and over the ledger. Accepting
    /// creates ordinary workbench drafts; approval and posting stay there.
    /// </summary>
    private static void MapAccountActivityJournalEndpoints(WebApplication app)
    {
        // The handlers are cast because a lambda over HttpContext alone binds as a RequestDelegate, which drops its result.
        app.MapPost(UiApiRoutes.PortfolioActivityExchangeJournalsPreview, (Func<HttpContext, Task<IResult>>)(context => RunActivityJournalAsync(context, HasLedgerReadPermission, async (service, scope) =>
        {
            var request = await JsonSerializer.DeserializeAsync(context.Request.Body, AccountActivityJsonContext.Default.AccountActivityJournalRequest, context.RequestAborted)
                ?? throw new ArgumentException("A preview request is required.");
            if (!await CanUseFundAsync(context, scope, request).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var preview = await service.PreviewAsync(scope.TenantId!, scope.CompanyId!, scope.Actor!, request, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(preview, AccountActivityJsonContext.Default.AccountActivityJournalPreview);
        })))
        .WithName("PreviewAccountActivityJournals")
        .WithTags("Account Activity Exchange")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountActivityJournalPreview>(StatusCodes.Status200OK)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.PortfolioActivityExchangeJournalsAccept, (Func<HttpContext, Task<IResult>>)(context => RunActivityJournalAsync(context, HasLedgerMutationPermission, async (service, scope) =>
        {
            OperationsOriginGuard.RequireHumanOperator(
                EndpointAuthorization.ResolveTrustedActionOrigin(context, OperationsActionOriginDto.HumanOperator), "create journal drafts from imported activity");
            var request = await JsonSerializer.DeserializeAsync(context.Request.Body, AccountActivityJsonContext.Default.AccountActivityJournalAcceptRequest, context.RequestAborted);
            if (request?.Preview is null)
                throw new ArgumentException("The previewed request is required.");
            if (!await CanUseFundAsync(context, scope, request.Preview).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var receipt = await service.AcceptAsync(scope.TenantId!, scope.CompanyId!, scope.Actor!, request,
                EndpointAuthorization.ResolveReportGroupPrincipalIds(context), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(receipt, AccountActivityJsonContext.Default.AccountActivityJournalReceipt);
        })))
        .WithName("AcceptAccountActivityJournals")
        .WithTags("Account Activity Exchange")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountActivityJournalReceipt>(StatusCodes.Status200OK)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static async Task<bool> CanUseFundAsync(HttpContext context, WorkstationTenantContext scope, AccountActivityJournalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            throw new ArgumentException("Select the fund profile the journals belong to.");
        return await IsBodyFundScopeAccessibleAsync(context, scope, request.FundProfileId).ConfigureAwait(false);
    }

    private static async Task<IResult> RunActivityJournalAsync(HttpContext context, Func<HttpContext, bool> permitted,
        Func<AccountActivityJournalService, WorkstationTenantContext, Task<IResult>> run)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!permitted(context) || !scope.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(scope.CompanyId) || string.IsNullOrWhiteSpace(scope.Actor))
            return EndpointHelpers.Forbidden();
        var services = context.RequestServices;
        var journals = ResolveJournalFileImportService(context);
        if (journals is null || services.GetService<AccountActivityExchangeService>() is not { } activity)
            return ServiceUnavailable();
        var service = new AccountActivityJournalService(activity, journals, services.GetRequiredService<IManualJournalEntryDraftStore>(),
            services.GetService<ISecurityResolver>(), services.GetService<ISecurityCorporateActionsQueryService>(), services.GetService<ICorporateActionOperationsStore>());
        try
        { return await run(service, scope).ConfigureAwait(false); }
        catch (HumanOperatorRequiredException) { return EndpointHelpers.Forbidden(); }
        catch (JsonException) { return Results.Problem("The activity-journal request is malformed.", statusCode: 400); }
        catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
        catch (InvalidDataException ex) { return Results.Problem(ex.Message, statusCode: 422); }
        catch (OverflowException) { return Results.Problem("The amounts are too large to be totalled exactly.", statusCode: 422); }
        catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
    }
}
