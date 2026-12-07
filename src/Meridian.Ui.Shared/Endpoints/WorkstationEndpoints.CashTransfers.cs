using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Transfers between the caller's own external accounts, traced from retained bank lines and
    /// statement evidence. Read-only, and scoped as the margin and financing reads are: only fund
    /// accounts the caller's tenant and company own take part, and a movement is only ever paired
    /// with another account of the same fund.
    /// </summary>
    private static void MapCashTransferTraceEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationCashTransfers), async (
            HttpContext context,
            [FromQuery] string? asOf,
            [FromQuery] int? windowDays,
            [FromQuery] int? lookbackDays,
            [FromServices] StatementEvidenceCashMovementReader? evidence) =>
        {
            if (evidence is null)
                return StatementConnectorsNotRegistered();

            if (!TryParseFinancingDate(asOf, out var asOfDate))
                return Results.BadRequest(new { error = "The as-of date must be written as yyyy-MM-dd." });
            if (asOfDate is { } requested && (requested < CashTransferTracer.MinAsOfDate || requested > CashTransferTracer.MaxAsOfDate))
                return Results.BadRequest(new { error = "The as-of date is outside the supported range." });
            if (windowDays is < 1 or > CashTransferTracer.MaxWindowDays)
                return Results.BadRequest(new { error = $"The matching window must be between 1 and {CashTransferTracer.MaxWindowDays} days." });
            if (lookbackDays is < 1 or > CashTransferTracer.MaxLookbackDays)
                return Results.BadRequest(new { error = $"The lookback must be between 1 and {CashTransferTracer.MaxLookbackDays} days." });

            var ownedIdentifiers = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            var accountQuery = context.RequestServices.GetService<IAccountQueryService>();
            if (ownedIdentifiers is null || accountQuery is null)
                return EndpointHelpers.Forbidden();

            var brokerageSync = context.RequestServices.GetService<BrokeragePortfolioSyncService>();
            var ct = context.RequestAborted;
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var options = new CashTransferTraceOptions(
                asOfDate ?? DateOnly.FromDateTime(now.UtcDateTime),
                windowDays ?? CashTransferTracer.DefaultWindowDays,
                lookbackDays ?? CashTransferTracer.DefaultLookbackDays);

            var retained = await evidence.ReadAsync(
                (fundAccountId, externalAccountId) => externalAccountId is null
                    ? ownedIdentifiers.ContainsKey(fundAccountId)
                    : IsMarginEvidenceVisible(
                        ownedIdentifiers,
                        new MarginEvidenceOwner(fundAccountId.ToString("D"), string.Empty, externalAccountId)),
                ct).ConfigureAwait(false);

            // Ledger control accounts hold no external cash and are not transfer endpoints.
            var listed = await accountQuery.ListAccountsAsync(accountType: null, isActive: true, currency: null, ct).ConfigureAwait(false);
            var accounts = new List<CashTransferTraceAccount>();
            var movements = new List<CashMovementObservation>(retained.Movements);
            var firstDate = options.AsOfDate.AddDays(-options.LookbackDays - options.WindowDays);
            var lastDate = options.AsOfDate.AddDays(options.WindowDays);
            foreach (var account in listed)
            {
                if (!ownedIdentifiers.ContainsKey(account.AccountId) ||
                    account.FundId is not { } fundId ||
                    account.AccountType == AccountTypeDto.LedgerControl)
                {
                    continue;
                }

                DateOnly? observedThrough = retained.ObservedThrough.TryGetValue(account.AccountId, out var seen) ? seen : null;
                var lines = await accountQuery.GetBankStatementLinesAsync(account.AccountId, firstDate, lastDate, ct).ConfigureAwait(false);
                foreach (var line in lines)
                {
                    movements.Add(CashMovementObservation.FromBankStatementLine(line));
                    var spokenFor = line.StatementAsOfDate is { } statementDate && statementDate > line.TransactionDate
                        ? statementDate
                        : line.TransactionDate;
                    if (observedThrough is null || spokenFor > observedThrough)
                        observedThrough = spokenFor;
                }

                // Cash a live brokerage sync retained for the account's current link. Only rows the
                // broker typed as deposits, withdrawals, transfers or journals become movements;
                // every retained row counts towards how far the account has been observed.
                if (brokerageSync is not null)
                {
                    var synced = await brokerageSync.GetCashTransactionHistoryAsync(account.AccountId, ct).ConfigureAwait(false);
                    foreach (var transaction in synced)
                    {
                        var postedOn = DateOnly.FromDateTime(transaction.PostedAt.DateTime);
                        if (observedThrough is null || postedOn > observedThrough)
                            observedThrough = postedOn;
                        if (CashMovementObservation.FromBrokerageSync(account.AccountId, transaction) is { } movement)
                            movements.Add(movement);
                    }
                }

                accounts.Add(new CashTransferTraceAccount(
                    account.AccountId,
                    fundId,
                    account.DisplayName,
                    account.AccountType.ToString(),
                    account.Institution,
                    observedThrough));
            }

            var result = CashTransferTracer.Trace(accounts, movements, options, now, retained.UnattributedEvents);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetCashTransferTrace").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<CashTransferTraceDto>(200)
        .Produces(400)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();
    }
}
