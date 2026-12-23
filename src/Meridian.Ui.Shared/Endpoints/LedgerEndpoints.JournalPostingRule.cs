using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Read-only account of the posting rule behind one posted journal. Reading it needs ledger read
/// permission and gives no authority to edit, activate or post.
/// </summary>
public static partial class LedgerEndpoints
{
    private static void MapJournalPostingRuleEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerJournalEntryPostingRule, async (
            Guid periodId, Guid journalEntryId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var store = ResolveJournalStore(context);
            var reader = context.RequestServices.GetService<IPostedJournalRuleLineageReader>();
            if (store is null || reader is null)
                return ServiceUnavailable();
            var ct = context.RequestAborted;
            var period = await store.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
            if (period?.LedgerBookId is not { } bookId
                || await store.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false) is not { } book)
                return Results.NotFound();

            // The rule definition is configuration content, so the caller must also reach the book's fund.
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await IsBodyFundScopeAccessibleAsync(context, tenant, book.FundProfileId).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var entries = await store.QueryAsync(new LedgerJournalEntryQuery(
                    LedgerBookId: bookId, PeriodId: periodId, JournalEntryId: journalEntryId), ct)
                .ConfigureAwait(false);
            var journal = entries.SingleOrDefault(record => record.Entry.JournalEntryId == journalEntryId && record.PeriodId == periodId);
            if (journal is null)
                return Results.NotFound();
            var lineage = await reader.ReadAsync(journal, book, tenant.TenantId, tenant.CompanyId, ct).ConfigureAwait(false);
            return Results.Json(lineage, jsonOptions);
        })
        .WithName("GetLedgerJournalEntryPostingRule")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<PostedJournalRuleLineageDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented);
    }
}
