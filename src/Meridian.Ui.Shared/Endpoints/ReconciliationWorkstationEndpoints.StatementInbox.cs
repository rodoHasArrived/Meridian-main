using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private sealed record InboxSelection(StatementInbox Inbox, string Scope, string Id);

    private static void MapStatementInbox(RouteGroupBuilder group, JsonSerializerOptions options)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementInbox), async (HttpContext context, Guid accountId) =>
        {
            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var account = await InboxAccountAsync(context, accountId).ConfigureAwait(false);
            if (account is null)
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<StatementInbox>() is not { } inbox)
                return StatementConnectorsNotRegistered();
            return Results.Json(await inbox.ListAsync(account, owner.TenantId!, owner.CompanyId!, context.RequestAborted)
                .ConfigureAwait(false), options);
        })
        .WithName("ListStatementInbox")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StatementInboxView>(200).Produces(403).Produces(501);
    }

    internal static async Task<StatementDeliveryAccount?> AuthorizeCashDeliveryAsync(HttpContext context, Guid id)
    {
        var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var account = await InboxAccountAsync(context, id).ConfigureAwait(false);
        if (account?.AccountType != AccountTypeDto.Bank ||
            context.RequestServices.GetService<IStatementReconciliationIntakeAuthority>() is null ||
            context.RequestServices.GetService<StatementReconciliationReportWorkflowService>() is null ||
            context.RequestServices.GetService<StatementImportService>() is null ||
            context.RequestServices.GetService<StatementInbox>() is null)
            return null;
        return StatementInbox.Binding(account, owner.TenantId!, owner.CompanyId!);
    }

    private static bool EligibleForInbox(HttpContext context, AccountSummaryDto account) =>
        HasFundAccountEvidenceMutationPermission(context) &&
        account is { IsActive: true, OperationalStatus: AccountOperationalStatusDto.Active } &&
        (account.AccountType == AccountTypeDto.Custody || (account.AccountType == AccountTypeDto.Bank &&
            context.RequestServices.GetService<StatementPublicationCoordinator>() is not null));

    private static async Task<AccountSummaryDto?> InboxAccountAsync(HttpContext context, Guid id)
    {
        var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!HasReconciliationMutationPermission(context) ||
            string.IsNullOrWhiteSpace(owner.TenantId) || string.IsNullOrWhiteSpace(owner.CompanyId) ||
            context.RequestServices.GetService<IAccountQueryService>() is not { } accounts ||
            await accounts.GetAccountAsync(id, context.RequestAborted).ConfigureAwait(false) is not { } account ||
            !EligibleForInbox(context, account) ||
            await RequireStatementReconciliationReportAccountOwnershipAsync(id.ToString("D"), StatementInbox.Institution(account),
                account.AccountCode, owner, context, account).ConfigureAwait(false) is not null)
            return null;
        return account;
    }

    private static async Task<(StatementSourceDocument? Document, string? ConnectorId, IResult? Problem)> OpenStatementDeliveryAsync(
        HttpContext context, StatementReconciliationReportScope scope, IFormCollection form)
    {
        var ids = form["deliveryId"];
        if (ids.Count != 1 || ids[0] is not { Length: > 0 and <= 128 } id || form.Files.Count != 0 ||
            form.ContainsKey("statementSelector") || form.ContainsKey("mappingProfileId") || form.ContainsKey("connectorId") ||
            form.ContainsKey("retryReviewId") || form.ContainsKey("quarantineToken"))
            return (null, null, MissingDataUploadPayload("deliveryId", "Choose exactly one retained statement with its original mapping."));
        if (context.RequestServices.GetService<StatementInbox>() is not { } inbox ||
            context.RequestServices.GetService<IStatementReconciliationIntakeAuthority>() is null)
            return (null, null, StatementConnectorsNotRegistered());
        if (!Guid.TryParse(scope.FundAccountId, out var accountId) ||
            await InboxAccountAsync(context, accountId).ConfigureAwait(false) is not { } account ||
            scope.ExternalAccountId != account.AccountCode || scope.SourceInstitution != StatementInbox.Institution(account) ||
            !string.Equals(scope.SourceKind, "custodian", StringComparison.OrdinalIgnoreCase))
            return (null, null, EndpointHelpers.Forbidden());

        var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        try
        {
            var document = await inbox.OpenAsync(account, owner.TenantId!, owner.CompanyId!, id, context.RequestAborted)
                .ConfigureAwait(false);
            var parser = new CsvStatementConnector(context.RequestServices.GetRequiredService<StatementMappingProfileCatalog>());
            var preview = await parser.ParseAsync(document, context.RequestAborted).ConfigureAwait(false);
            if (preview.HasErrors || preview.Records.Count == 0 || preview.Records.Any(r => r.TradeDate < scope.PeriodStart ||
                r.TradeDate > scope.PeriodEnd || r.Account != account.AccountCode))
                return (null, null, MissingDataUploadPayload("deliveryId", "Check the statement currency, account and full reporting period."));
            context.Items[typeof(InboxSelection)] = new InboxSelection(inbox, StatementInbox.Scope(account, owner.TenantId!, owner.CompanyId!), id);
            return (document, CsvStatementConnector.ConnectorId, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or InvalidOperationException)
        {
            return (null, null, Results.Conflict(new { error = "The retained statement is unavailable or changed. Refresh the inbox." }));
        }
    }
}
