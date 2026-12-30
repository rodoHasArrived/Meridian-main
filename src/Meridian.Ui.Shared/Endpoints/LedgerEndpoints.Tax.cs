using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private static void MapDisposalTaxEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerJournalEntryTaxResults, async (
            Guid periodId, Guid journalEntryId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var store = ResolveJournalStore(context);
            if (store is null)
                return ServiceUnavailable();
            var ct = context.RequestAborted;
            var period = await store.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
            if (period?.LedgerBookId is not { } bookId)
                return Results.NotFound();
            var book = await store.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false);
            if (book is null)
                return Results.NotFound();
            var entries = await store.QueryAsync(new LedgerJournalEntryQuery(
                    LedgerBookId: bookId, PeriodId: periodId, JournalEntryId: journalEntryId), ct)
                .ConfigureAwait(false);
            var journal = entries.SingleOrDefault(record => record.Entry.JournalEntryId == journalEntryId && record.PeriodId == periodId);
            if (journal is null)
                return Results.NotFound();
            var history = context.RequestServices.GetService<ILedgerTaxLotDisposalHistory>() ?? store as ILedgerTaxLotDisposalHistory;
            var result = await new LedgerDisposalTaxReadService(history).ReadAsync(bookId, periodId,
                journal.Entry, book.BaseCurrency, ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetLedgerJournalEntryTaxResults")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<LedgerJournalTaxResultsDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet(UiApiRoutes.LedgerYearTaxRecord, async (
            Guid ledgerBookId, int year, DateOnly? through, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (year < 1900 || year > today.Year)
                return Results.BadRequest(new { error = $"Tax year must be between 1900 and {today.Year}." });
            var yearEnd = new DateOnly(year, 12, 31);
            var last = yearEnd < today ? yearEnd : today;
            if (through is { } requested && (requested.Year != year || requested > last))
                return Results.BadRequest(new { error = $"The last date must fall in {year} and cannot be in the future." });
            last = through ?? last;
            if (ResolveJournalStore(context) is not { } store || store is not ILedgerReportingSnapshotSource source
                || ResolveService(context) is null)
                return ServiceUnavailable("A consistent ledger reporting snapshot is required.");
            var ct = context.RequestAborted;
            var book = await ResolveAccessiblePreparationBookAsync(context, ledgerBookId).ConfigureAwait(false);
            if (book is null)
                return Results.NotFound();
            try
            {
                var periods = await store.ListPeriodsAsync(ledgerBookId, ct: ct).ConfigureAwait(false);
                var query = new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId,
                    EffectiveFrom: new DateOnly(year, 1, 1), EffectiveTo: last);
                // The query's last date sets the open-lot date. The period only proves the book's scope.
                var anchor = periods.OrderByDescending(period => period.StartDate <= last).ThenByDescending(period => period.StartDate)
                    .FirstOrDefault();
                var snapshot = anchor is not null && source is ILedgerOpenPositionReportingSnapshotSource positions
                    ? await positions.CaptureOpenPositionReportingSnapshotAsync(query, anchor.PeriodId, ct).ConfigureAwait(false)
                    : await source.CaptureReportingSnapshotAsync(query, ct: ct).ConfigureAwait(false);
                return Results.Json(LedgerYearTaxRecordBuilder.Build(book, year, last, snapshot, periods, now), jsonOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or LedgerValidationException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("GetLedgerYearTaxRecord")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<LedgerYearTaxRecordDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented);
    }
}
