using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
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

            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var options = new CashTransferTraceOptions(
                asOfDate ?? DateOnly.FromDateTime(now.UtcDateTime),
                windowDays ?? CashTransferTracer.DefaultWindowDays,
                lookbackDays ?? CashTransferTracer.DefaultLookbackDays);
            var trace = await TraceCashTransfersAsync(context, evidence, options, now).ConfigureAwait(false);
            return trace is null ? EndpointHelpers.Forbidden() : Results.Json(trace, jsonOptions);
        })
        .WithName("GetCashTransferTrace").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<CashTransferTraceDto>(200)
        .Produces(400)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        // Raising cases is the trace publishing its own findings, at an operator's request and for
        // the transfers the operator named. The server traces again and builds every case from
        // its own evidence; the request carries keys only.
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationCashTransferCases), async (
            CashTransferCaseRequestDto request,
            HttpContext context,
            [FromServices] StatementEvidenceCashMovementReader? evidence,
            [FromServices] IReconciliationBreakQueueRepository? queue) =>
        {
            if (evidence is null || queue is null)
                return StatementConnectorsNotRegistered();

            var keys = (request.TransferKeys ?? [])
                .Where(static key => !string.IsNullOrWhiteSpace(key))
                .Select(static key => key.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (keys.Length is 0 or > MaxCashTransferCasesPerRequest)
                return Results.BadRequest(new { error = $"Name between 1 and {MaxCashTransferCasesPerRequest} transfers to raise." });
            if (request.AsOfDate < CashTransferTracer.MinAsOfDate || request.AsOfDate > CashTransferTracer.MaxAsOfDate)
                return Results.BadRequest(new { error = "An as-of date in the supported range is required." });
            if (request.WindowDays is < 1 or > CashTransferTracer.MaxWindowDays)
                return Results.BadRequest(new { error = $"The matching window must be between 1 and {CashTransferTracer.MaxWindowDays} days." });
            if (request.LookbackDays is < 1 or > CashTransferTracer.MaxLookbackDays)
                return Results.BadRequest(new { error = $"The lookback must be between 1 and {CashTransferTracer.MaxLookbackDays} days." });
            if (!TryResolveReconciliationBreakQueueScope(context, out var scope) ||
                !EndpointAuthorization.TryResolveActor(context, out var raisedBy) || string.IsNullOrWhiteSpace(raisedBy))
            {
                return EndpointHelpers.Forbidden();
            }

            var ct = context.RequestAborted;
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var options = new CashTransferTraceOptions(
                request.AsOfDate,
                request.WindowDays ?? CashTransferTracer.DefaultWindowDays,
                request.LookbackDays ?? CashTransferTracer.DefaultLookbackDays);
            var trace = await TraceCashTransfersAsync(context, evidence, options, now).ConfigureAwait(false);
            if (trace is null)
                return EndpointHelpers.Forbidden();

            var byKey = trace.Transfers
                .GroupBy(static transfer => transfer.TransferKey, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
            var outcomes = new List<CashTransferCaseResultItemDto>(keys.Length);
            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();
                if (!byKey.TryGetValue(key, out var transfer))
                {
                    outcomes.Add(new CashTransferCaseResultItemDto(key, CashTransferCaseOutcome.NotRaised, null,
                        "This transfer is not in the trace for the requested date. Reload the trace and choose again."));
                    continue;
                }

                var item = CashTransferCaseFactory.Create(
                    transfer, request.AsOfDate, scope.TenantId, scope.CompanyId, now, raisedBy, options.WindowDays);
                if (item is null)
                {
                    outcomes.Add(new CashTransferCaseResultItemDto(key, CashTransferCaseOutcome.NotRaised, null,
                        "Both institutions reported this transfer on or before the date; there is nothing to raise."));
                    continue;
                }

                try
                {
                    // The first request creates the case. A later one finds it, whatever state
                    // casework has since moved it to, and never replays a changed create.
                    if (await queue.GetByIdAsync(scope, item.BreakId, ct).ConfigureAwait(false) is not null)
                    {
                        outcomes.Add(new CashTransferCaseResultItemDto(key, CashTransferCaseOutcome.AlreadyRaised, item.BreakId));
                        continue;
                    }

                    var created = await queue.CreateIfMissingAsync(scope, item, ct).ConfigureAwait(false);
                    outcomes.Add(new CashTransferCaseResultItemDto(
                        key, created ? CashTransferCaseOutcome.Created : CashTransferCaseOutcome.AlreadyRaised, item.BreakId));
                }
                catch (InvalidOperationException exception)
                {
                    // The queue refused the case, for example a create that conflicts with a
                    // retained one. The transfer is reported as not raised, with the queue's reason.
                    outcomes.Add(new CashTransferCaseResultItemDto(key, CashTransferCaseOutcome.NotRaised, null, exception.Message));
                }
            }

            return Results.Json(new CashTransferCaseResultDto(request.AsOfDate, outcomes), jsonOptions);
        })
        .WithName("RaiseCashTransferCases").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<CashTransferCaseResultDto>(200)
        .Produces(400)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();
    }

    private const int MaxCashTransferCasesPerRequest = 50;

    /// <summary>
    /// Traces transfers between the caller's own accounts. Returns <c>null</c> when the caller's
    /// tenant, company or account authority cannot be established, which callers report as
    /// forbidden.
    /// </summary>
    private static async Task<CashTransferTraceDto?> TraceCashTransfersAsync(
        HttpContext context,
        StatementEvidenceCashMovementReader evidence,
        CashTransferTraceOptions options,
        DateTimeOffset now)
    {
        var ownedIdentifiers = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
        var accountQuery = context.RequestServices.GetService<IAccountQueryService>();
        if (ownedIdentifiers is null || accountQuery is null)
            return null;

        var brokerageSync = context.RequestServices.GetService<BrokeragePortfolioSyncService>();
        var ct = context.RequestAborted;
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
            // A plain booking-date filter would lose corrections outside the window and the start of
            // complete statements that supersede feed deliveries. This read keeps both.
            var retainedLines = (await accountQuery.GetBankStatementEvidenceAsync(account.AccountId,
                new BankStatementEvidenceScope.Booked(firstDate, lastDate), ct).ConfigureAwait(false)).Lines;
            if (retainedLines.Any(line => line.AccountId != account.AccountId))
                return null;

            var selection = BankStatementClosingBalanceAuthority.SelectBookedLines(
                retainedLines, firstDate, lastDate, out var conflict, ct);
            if (selection is null)
            {
                ArgumentNullException.ThrowIfNull(conflict);
                accounts.Add(new CashTransferTraceAccount(
                    account.AccountId, fundId, account.DisplayName, account.AccountType.ToString(), account.Institution)
                {
                    BankConflict = new(fundId, account.AccountId, account.DisplayName,
                        conflict.StatementDate, conflict.Revision, conflict.BatchIds)
                });
                continue;
            }

            if (observedThrough is null || selection.ObservedThrough > observedThrough)
                observedThrough = selection.ObservedThrough;
            var feedCount = 0;
            foreach (var line in selection.Lines)
            {
                ct.ThrowIfCancellationRequested();
                movements.Add(CashMovementObservation.FromBankStatementLine(line));
                if (line.IsTransactionFeed == true)
                    feedCount++;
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
                observedThrough)
            {
                BankStatementLineCount = selection.Lines.Count - feedCount,
                BankFeedLineCount = feedCount,
                ExcludedBankLineCount = selection.ExcludedLineCount
            });
        }

        return CashTransferTracer.Trace(accounts, movements, options, now, retained.UnattributedEvents);
    }
}
