using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// "What changed in your books" on Today: breaks and workbench corrections since the visit the caller
/// already holds. It records no visit. Each part has its own permission and its own failure, so one
/// refused or failed part never reads as "nothing changed".
/// </summary>
public static partial class WorkstationEndpoints
{
    /// <summary>The most rows listed for one part. The counts still cover all of them.</summary>
    internal const int BooksBriefRowLimit = 5;

    private const string InstantWithOffset = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK";

    private static void MapOperatorBooksBriefEndpoint(RouteGroupBuilder group)
        => group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationOperatorBooksBrief), async (string? since, Guid? fundAccountId, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var asOf = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            if (!TryReadInstantWithOffset(since, out var baseline) || baseline > asOf)
                return Results.BadRequest(new { error = "Give 'since' as a past time with its UTC offset." });
            if (!await CanReadInboxAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            return Results.Json(new OperatorBooksBriefDto(baseline, asOf,
                await ReadBooksBriefBreaksAsync(baseline, fundAccountId, context).ConfigureAwait(false),
                await ReadBooksBriefCorrectionsAsync(baseline, fundAccountId, context).ConfigureAwait(false)),
                OperatorBooksBriefJsonContext.Default.OperatorBooksBriefDto);
        })
        .WithName("GetWorkstationOperatorBooksBrief")
        .RequireAuthenticatedSession()
        .RequireWorkstationTenantCompanyScope()
        .Produces<OperatorBooksBriefDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden);

    // A time without an offset would be read in the server's own zone, so it is refused.
    private static bool TryReadInstantWithOffset(string? value, out DateTimeOffset instant)
    {
        instant = default;
        return DateTime.TryParseExact(value, InstantWithOffset, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            && parsed.Kind != DateTimeKind.Unspecified
            && DateTimeOffset.TryParseExact(value, InstantWithOffset, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
    }

    private static async Task<BooksBriefBreakSectionDto> ReadBooksBriefBreaksAsync(DateTimeOffset since, Guid? fundAccountId, HttpContext context)
    {
        if (!CanViewReconciliationBreakQueue(context) || !TryResolveReconciliationBreakQueueScope(context, out var scope))
            return new(BooksBriefSectionState.NotPermitted, null, null, [], false);
        try
        {
            var items = (await GetBreakQueueItemsAsync(context.RequestServices, scope, status: null, fundAccountId: null,
                    ledgerBookId: null, context.RequestAborted).ConfigureAwait(false))
                .Where(item => !fundAccountId.HasValue || string.IsNullOrWhiteSpace(item.FundAccountId)
                    || (Guid.TryParse(item.FundAccountId, out var owner) && owner == fundAccountId))
                .ToArray();
            var rows = items.Select(item => ToBooksBriefBreak(item, since)).OfType<BooksBriefBreakDto>()
                .OrderByDescending(static row => row.At).ThenBy(static row => row.BreakId, StringComparer.Ordinal).ToArray();
            // A closed break with no closing time may have closed after the visit. Only an untouched one is known not to have.
            var undated = items.Any(item => IsClosedBreak(item) && BreakClosedAt(item) is null && item.LastUpdatedAt > since);
            int Count(BooksBriefBreakChange change) => rows.Count(row => row.Change == change);
            return new(
                undated ? BooksBriefSectionState.Partial : BooksBriefSectionState.Read,
                undated ? "Some closed breaks record no closing time, so they are not listed." : null,
                undated ? null : new BooksBriefBreakCountsDto(
                    Count(BooksBriefBreakChange.Opened), Count(BooksBriefBreakChange.Reopened), Count(BooksBriefBreakChange.Resolved),
                    Count(BooksBriefBreakChange.Waived), Count(BooksBriefBreakChange.Superseded), Count(BooksBriefBreakChange.Dismissed)),
                rows.Take(BooksBriefRowLimit).ToArray(),
                rows.Length > BooksBriefRowLimit);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogBooksBriefFailure(context, ex, "reconciliation breaks");
            return new(BooksBriefSectionState.Unavailable, null, null, [], false);
        }
    }

    /// <summary>
    /// The change to a break after <paramref name="since"/>, or null. One break gives one row, by what it is now.
    /// Comments, assignment and a sign-off after an earlier resolution do not change the books, so they give none.
    /// </summary>
    internal static BooksBriefBreakDto? ToBooksBriefBreak(ReconciliationBreakQueueItem item, DateTimeOffset since)
    {
        var opened = item.DetectedAt > since;
        (BooksBriefBreakChange Change, DateTimeOffset At)? change =
            IsClosedBreak(item) ? BreakClosedAt(item) is { } closedAt && closedAt > since ? (BreakClosing(item), closedAt) : null
            : opened ? (BooksBriefBreakChange.Opened, item.DetectedAt)
            : item.ReopenedAt is { } reopenedAt && reopenedAt > since ? (BooksBriefBreakChange.Reopened, reopenedAt)
            : null;
        return change is not { } found ? null : new BooksBriefBreakDto(
            item.BreakId, item.RunId, item.FundAccountId, item.LedgerBookId, item.AccountingPeriodId,
            ReconciliationBreakHeadline.Title(item), found.Change, AlsoOpened: opened && found.Change != BooksBriefBreakChange.Opened,
            found.At, ReconciliationBreakHeadline.KnownDifference(item));
    }

    private static bool IsClosedBreak(ReconciliationBreakQueueItem item)
        => item.Status is ReconciliationBreakQueueStatus.Resolved or ReconciliationBreakQueueStatus.Dismissed or ReconciliationBreakQueueStatus.SignedOff;

    private static DateTimeOffset? BreakClosedAt(ReconciliationBreakQueueItem item)
        => (item.ResolvedAt, item.DisposedAt) switch
        {
            ({ } resolved, { } disposed) => resolved > disposed ? resolved : disposed,
            _ => item.ResolvedAt ?? item.DisposedAt ?? item.SignedOffAt
        };

    // The queue stores a superseded case as dismissed, a waived one as resolved, and a false positive
    // as resolved with a sign-off code. None of those says the difference was fixed.
    private static BooksBriefBreakChange BreakClosing(ReconciliationBreakQueueItem item) => item switch
    {
        { Disposition: ReconciliationBreakDispositionDto.Superseded } or { LifecycleState: ReconciliationCaseLifecycleState.Superseded } => BooksBriefBreakChange.Superseded,
        { Disposition: ReconciliationBreakDispositionDto.Waived } => BooksBriefBreakChange.Waived,
        { Status: ReconciliationBreakQueueStatus.Dismissed } or { ResolutionCode: "DismissedFalsePositive" } => BooksBriefBreakChange.Dismissed,
        _ => BooksBriefBreakChange.Resolved
    };

    private static async Task<BooksBriefCorrectionSectionDto> ReadBooksBriefCorrectionsAsync(DateTimeOffset since, Guid? fundAccountId, HttpContext context)
    {
        // The permissions of the workbench read these rows come from and open.
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports))
            return new(BooksBriefSectionState.NotPermitted, null, null, [], false);
        var caller = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (string.IsNullOrWhiteSpace(caller.TenantId) || string.IsNullOrWhiteSpace(caller.CompanyId))
            return new(BooksBriefSectionState.NotPermitted, null, null, [], false);
        try
        {
            var store = context.RequestServices.GetRequiredService<IManualJournalEntryDraftStore>();
            var tenancy = context.RequestServices.GetRequiredService<IFundProfileTenancyRegistry>();
            var rows = new List<BooksBriefCorrectionDto>();
            var unconfirmed = false;
            foreach (var fund in await store.ListFundProfileIdsAsync(context.RequestAborted).ConfigureAwait(false))
            {
                var drafts = (await store.ListAsync(fund, null, context.RequestAborted, caller.TenantId, caller.CompanyId).ConfigureAwait(false))
                    .Where(draft => SameScopeId(draft.TenantId, caller.TenantId) && SameScopeId(draft.CompanyId, caller.CompanyId))
                    .ToArray();
                var closing = drafts.Where(static draft => draft.EntryType == ManualJournalEntryTypeDto.ClosingEntry)
                    .Select(static draft => draft.JournalEntryId).ToHashSet();
                var corrections = drafts.Select(draft => ToBooksBriefCorrection(draft, since, closing)).OfType<BooksBriefCorrectionDto>().ToArray();
                if (corrections.Length == 0)
                    continue;
                var owner = await tenancy.ResolveAsync(fund, context.RequestAborted).ConfigureAwait(false);
                if (owner?.IsHeldBy(caller.TenantId) == true && SameScopeId(owner.CompanyId, caller.CompanyId))
                    rows.AddRange(corrections);
                else
                    unconfirmed = true;
            }

            var reason = string.Join(' ', new[]
            {
                fundAccountId.HasValue ? "Journals are kept by fund, not by account, so this list covers the whole company." : null,
                unconfirmed ? "Some corrections are not listed, because their fund is not recorded as your company's." : null
            }.OfType<string>());
            var complete = reason.Length == 0;
            return new(
                complete ? BooksBriefSectionState.Read : BooksBriefSectionState.Partial,
                complete ? null : reason,
                complete ? rows.Count : null,
                rows.OrderByDescending(static row => row.PostedAt).ThenBy(static row => row.JournalEntryId).Take(BooksBriefRowLimit).ToArray(),
                rows.Count > BooksBriefRowLimit);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogBooksBriefFailure(context, ex, "posted corrections");
            return new(BooksBriefSectionState.Unavailable, null, null, [], false);
        }
    }

    /// <summary>
    /// A correction posted after <paramref name="since"/>, or null. Closing journals, their reversals and
    /// the routine next-period reversal of a period-end mark correct nothing.
    /// </summary>
    internal static BooksBriefCorrectionDto? ToBooksBriefCorrection(ManualJournalEntryDraftDto draft, DateTimeOffset since, IReadOnlySet<Guid> closingJournals)
    {
        if (draft.PostedAtUtc is not { } postedAt || postedAt <= since
            || draft.EntryType == ManualJournalEntryTypeDto.ClosingEntry
            || (draft.ReversalOfJournalEntryId is { } reversed && closingJournals.Contains(reversed))
            || draft.PriorPeriodAdjustmentSource is { ReversePeriodEndMark: true, Correction: null })
        {
            return null;
        }

        BooksBriefCorrectionKind? kind = draft.PriorPeriodAdjustmentSource is not null ? BooksBriefCorrectionKind.PriorPeriodAdjustment
            : draft.RebookedFromJournalEntryId is not null ? BooksBriefCorrectionKind.Rebook
            : draft.ReversalOfJournalEntryId is not null ? BooksBriefCorrectionKind.Reversal
            : null;
        var oneCurrency = !string.IsNullOrWhiteSpace(draft.Currency) && draft.Lines.Count > 0
            && draft.Lines.All(line => SameScopeId(line.Currency, draft.Currency));
        return kind is not { } known ? null : new BooksBriefCorrectionDto(draft.JournalEntryId, draft.FundProfileId, draft.LedgerBookId, known, postedAt,
            oneCurrency ? new OperatorWorkItemAmountDto(draft.TotalDebits, draft.Currency.Trim().ToUpperInvariant()) : null);
    }

    private static bool SameScopeId(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void LogBooksBriefFailure(HttpContext context, Exception exception, string part)
        => context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorBooksBrief")
            .LogWarning(exception, "Unable to read the {Part} for the books brief", part);
}
