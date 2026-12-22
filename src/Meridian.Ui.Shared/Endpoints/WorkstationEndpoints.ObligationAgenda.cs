using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Agenda = Meridian.Ui.Shared.Services.FinancialObligationAgendaComposer;
using AgendaPart = (Meridian.Contracts.Operations.FinancialObligationAgendaSourceDto Source,
    System.Collections.Generic.IReadOnlyList<Meridian.Contracts.Operations.FinancialObligationAgendaItemDto> Items);

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private const int MaxDividendCalendarPages = 20;

    /// <summary>
    /// Read-only agenda across owning domains. Each source is read only when the caller holds that
    /// source's own read permission, through the same scope checks as its own route; a source the
    /// caller cannot read is reported, not hidden and not counted as zero. Nothing is written.
    /// </summary>
    private static void MapObligationAgendaEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationObligationAgenda), async (
            DateOnly? asOf, int? horizonDays, int? dueSoonDays, Guid? ledgerBookId, HttpContext context) =>
        {
            var horizon = horizonDays ?? LoanObligationFulfillmentReader.DefaultHorizonDays;
            var dueSoon = dueSoonDays ?? LoanObligationAgendaReader.DefaultDueSoonDays;
            var errors = new Dictionary<string, string[]>();
            if (horizon is < 0 or > DirectLendingServicingScheduleSupport.MaxPreviewDays)
                errors["horizonDays"] = ["The horizon must be between 0 and 3660 calendar days."];
            if (dueSoon is < 0 or > LoanObligationAgendaReader.MaxDueSoonDays)
                errors["dueSoonDays"] = [$"The due-soon window must be between 0 and {LoanObligationAgendaReader.MaxDueSoonDays} calendar days."];
            if (ledgerBookId == Guid.Empty)
                errors["ledgerBookId"] = ["Omit the ledger book or name a non-empty one."];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var now = clock.GetUtcNow();
            var date = asOf ?? DateOnly.FromDateTime(now.UtcDateTime);
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.ObligationAgenda");
            var ct = context.RequestAborted;

            var parts = new List<AgendaPart>
            {
                await ReadLoansAsync(context, date, horizon, dueSoon, now, logger, ct).ConfigureAwait(false)
            };
            (BookReceiptScopeDto? Scope, IResult? Error) bookScope = (null, null);
            var bookScopeFailed = false;
            if (ledgerBookId is { } bookId)
            {
                try
                {
                    bookScope = await ResolveBookReceiptScopeAsync(context, bookId).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Obligation agenda could not resolve book scope for {LedgerBookId}", bookId);
                    bookScopeFailed = true;
                }
            }
            parts.Add(bookScopeFailed
                ? (Agenda.SourceStatus(Agenda.BondIncome, "ReadFailed", "Ledger book authority could not be read."), [])
                : await ReadBondIncomeAsync(context, ledgerBookId, bookScope.Scope, bookScope.Error, date, horizon, dueSoon, logger, ct).ConfigureAwait(false));
            parts.Add(await ReadCapitalCallsAsync(context, ledgerBookId, date, horizon, dueSoon, logger, ct).ConfigureAwait(false));
            parts.Add(await ReadDividendsAsync(context, date, horizon, dueSoon, logger, ct).ConfigureAwait(false));
            parts.Add((Agenda.SettlementsWithoutAuthority(), []));
            parts.Add(bookScopeFailed
                ? (Agenda.SourceStatus(Agenda.Intercompany, "ReadFailed", "Ledger book authority could not be read."), [])
                : await ReadIntercompanyAsync(context, ledgerBookId, bookScope.Scope, bookScope.Error, date, horizon, dueSoon, logger, ct).ConfigureAwait(false));

            return Results.Json(Agenda.Compose(date, horizon, dueSoon, ledgerBookId, now, parts), jsonOptions);
        })
        .WithName("GetWorkstationObligationAgenda")
        .RequireAuthenticatedSessionOrScopedLocalOperatorRead().RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending,
            UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports,
            UserPermission.ViewCorporateActions, UserPermission.AdminMaintenance)
        .Produces<FinancialObligationAgendaDto>(200).Produces(400).Produces(403);
    }

    private static async Task<AgendaPart> ReadLoansAsync(HttpContext context, DateOnly asOf, int horizon, int dueSoon,
        DateTimeOffset now, ILogger? logger, CancellationToken ct)
    {
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending))
            return (Agenda.SourceStatus(Agenda.Loans, "NotAuthorized", "Reading loan obligations requires the direct-lending view permission."), []);
        var service = context.RequestServices.GetService<IDirectLendingService>();
        if (service is null)
            return (Agenda.SourceStatus(Agenda.Loans, "NotConfigured", "The direct-lending service is not registered."), []);
        try
        {
            return Agenda.FromLoans(await LoanObligationAgendaReader.ReadAsync(service, asOf, horizon, dueSoon, now, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Obligation agenda could not read {Source}", Agenda.Loans);
            return (Agenda.SourceStatus(Agenda.Loans, "ReadFailed", "Loan obligations could not be read."), []);
        }
    }

    private static async Task<AgendaPart> ReadBondIncomeAsync(HttpContext context, Guid? ledgerBookId, BookReceiptScopeDto? scope,
        IResult? scopeError, DateOnly asOf, int horizon, int dueSoon, ILogger? logger, CancellationToken ct)
    {
        if (ledgerBookId is null)
            return (Agenda.SourceStatus(Agenda.BondIncome, "RequiresLedgerBook", "Choose a ledger book to include its retained receipt expectations."), []);
        if (scope is null)
            return (Agenda.SourceStatus(Agenda.BondIncome, scopeError is IStatusCodeHttpResult { StatusCode: 503 } ? "NotConfigured" : "NotAuthorized",
                "The ledger book's receipt queue cannot be read in this scope."), []);
        var service = context.RequestServices.GetService<IBookReceiptQueueService>();
        if (service is null)
            return (Agenda.SourceStatus(Agenda.BondIncome, "NotConfigured", "The receipt queue is not registered."), []);
        try
        {
            var runs = await service.GetRunsAsync(scope, ct).ConfigureAwait(false);
            return Agenda.FromBookReceipts(Agenda.LatestRun(runs, asOf), ledgerBookId.Value, asOf, horizon, dueSoon);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Obligation agenda could not read {Source}", Agenda.BondIncome);
            return (Agenda.SourceStatus(Agenda.BondIncome, "ReadFailed", "Retained receipt runs could not be read."), []);
        }
    }

    /// <summary>
    /// Investor capital-call funding for the chosen book, read through the private-capital routes' own
    /// scope rules (direct-lending management or administrator, fund owner, legal-entity book). Reading
    /// the workbench never issues, funds or posts anything.
    /// </summary>
    private static async Task<AgendaPart> ReadCapitalCallsAsync(HttpContext context, Guid? ledgerBookId, DateOnly asOf, int horizon,
        int dueSoon, ILogger? logger, CancellationToken ct)
    {
        if (ledgerBookId is null)
            return (Agenda.SourceStatus(Agenda.CapitalCalls, "RequiresLedgerBook", "Choose a ledger book to include its capital calls."), []);
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance))
            return (Agenda.SourceStatus(Agenda.CapitalCalls, "NotAuthorized", "Reading capital calls requires the direct-lending management permission."), []);
        var service = context.RequestServices.GetService<PrivateCapitalLifecycleService>();
        try
        {
            var (scope, _, refusal) = await LedgerEndpoints.ResolvePrivateCapitalScopeAsync(context, ledgerBookId.Value, service is not null).ConfigureAwait(false);
            if (refusal is not null || scope is null)
                return (Agenda.SourceStatus(Agenda.CapitalCalls,
                    refusal is IStatusCodeHttpResult { StatusCode: 503 } ? "NotConfigured" : "NotAuthorized",
                    refusal is IStatusCodeHttpResult { StatusCode: 503 }
                        ? "Durable private-capital authority is not configured."
                        : "The ledger book's capital calls cannot be read in this scope."), []);
            var workbench = await service!.GetWorkbenchAsync(scope, ct).ConfigureAwait(false);
            return Agenda.FromCapitalCalls(workbench, asOf, horizon, dueSoon);
        }
        catch (InvalidOperationException)
        {
            return (Agenda.SourceStatus(Agenda.CapitalCalls, "Unavailable", "Capital calls are kept only for legal-entity ledger books."), []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Obligation agenda could not read {Source}", Agenda.CapitalCalls);
            return (Agenda.SourceStatus(Agenda.CapitalCalls, "ReadFailed", "Capital calls could not be read."), []);
        }
    }

    private static async Task<AgendaPart> ReadDividendsAsync(HttpContext context, DateOnly asOf, int horizon, int dueSoon,
        ILogger? logger, CancellationToken ct)
    {
        if (!EndpointAuthorization.HasPermission(context, UserPermission.ViewCorporateActions))
            return (Agenda.SourceStatus(Agenda.Dividends, "NotAuthorized", "Reading the corporate-action calendar requires the corporate-action view permission."), []);
        var service = context.RequestServices.GetService<CorporateActionCalendarService>();
        if (service is null || !TryResolveReconciliationBreakQueueScope(context, out var scope))
            return (Agenda.SourceStatus(Agenda.Dividends, "NotConfigured", "The corporate-action calendar is not available in this scope."), []);
        var (from, to, truncated) = Agenda.DividendRange(asOf, horizon);
        var rows = new List<CorporateActionCalendarEventDto>();
        try
        {
            string? cursor = null;
            for (var page = 0; page < MaxDividendCalendarPages; page++)
            {
                var result = await service.GetCalendarAsync(scope.TenantId, scope.CompanyId, from, to, cursor: cursor, take: 500, ct: ct).ConfigureAwait(false);
                rows.AddRange(result.Items);
                cursor = result.NextCursor;
                if (cursor is null)
                    break;
            }
            return Agenda.FromDividendCalendar(rows, complete: cursor is null, truncated, asOf, dueSoon);
        }
        catch (CorporateActionPersistenceUnavailableException)
        {
            return (Agenda.SourceStatus(Agenda.Dividends, "NotConfigured", "Corporate-action persistence is not configured."), []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Obligation agenda could not read {Source}", Agenda.Dividends);
            return (Agenda.SourceStatus(Agenda.Dividends, "ReadFailed", "The corporate-action calendar could not be read."), []);
        }
    }

    private static async Task<AgendaPart> ReadIntercompanyAsync(HttpContext context, Guid? ledgerBookId, BookReceiptScopeDto? scope,
        IResult? scopeError, DateOnly asOf, int horizon, int dueSoon, ILogger? logger, CancellationToken ct)
    {
        if (ledgerBookId is null)
            return (Agenda.SourceStatus(Agenda.Intercompany, "RequiresLedgerBook", "Choose a ledger book to include its intercompany deadlines."), []);
        if (scope is null)
            return (Agenda.SourceStatus(Agenda.Intercompany, scopeError is IStatusCodeHttpResult { StatusCode: 503 } ? "NotConfigured" : "NotAuthorized",
                "The ledger book's intercompany monitor cannot be read in this scope."), []);
        var service = context.RequestServices.GetService<IIntercompanyObligationMonitorService>();
        var books = context.RequestServices.GetService<Meridian.Storage.Ledger.ILedgerJournalStore>();
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (service is null || books is null || tenant.Actor is null)
            return (Agenda.SourceStatus(Agenda.Intercompany, "NotConfigured", "Intercompany monitoring is not available."), []);
        using var readAccess = IntercompanyLedgerReadPermissionScope.TryEnter(context);
        if (readAccess is null)
            return (Agenda.SourceStatus(Agenda.Intercompany, "NotAuthorized", "Reading intercompany obligations requires a ledger report permission."), []);
        try
        {
            var book = await books.GetLedgerBookAsync(ledgerBookId.Value, ct).ConfigureAwait(false);
            if (book is null)
                return (Agenda.SourceStatus(Agenda.Intercompany, "NotAuthorized", "The ledger book was not found in this scope."), []);
            var monitor = await service.EvaluateAsync(new(scope.TenantId, tenant.Actor), scope.CompanyId,
                new IntercompanyObligationMonitorRequestDto(book.FundProfileId, ledgerBookId, asOf, horizon), ct).ConfigureAwait(false);
            return Agenda.FromIntercompany(monitor, asOf, horizon, dueSoon);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IntercompanyAgreementForbiddenException)
        {
            return (Agenda.SourceStatus(Agenda.Intercompany, "NotAuthorized", "The intercompany monitor refused this scope."), []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Obligation agenda could not read {Source}", Agenda.Intercompany);
            return (Agenda.SourceStatus(Agenda.Intercompany, "ReadFailed", "The intercompany monitor could not be read."), []);
        }
    }
}
