using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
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
            var companyItems = await GetBreakQueueItemsAsync(context.RequestServices, scope, status: null, fundAccountId: null,
                ledgerBookId: null, context.RequestAborted).ConfigureAwait(false);
            var items = companyItems
                .Where(item => !fundAccountId.HasValue || string.IsNullOrWhiteSpace(item.FundAccountId)
                    || (Guid.TryParse(item.FundAccountId, out var owner) && owner == fundAccountId))
                .ToArray();
            var rows = items.Select(item => ToBooksBriefBreak(item, since)).OfType<BooksBriefBreakDto>()
                .OrderByDescending(static row => row.At).ThenBy(static row => row.BreakId, StringComparer.Ordinal).ToArray();
            // A closed break with no closing time may have closed after the visit. Only an untouched one is known not to have.
            var undated = items.Any(item => IsClosedBreak(item) && BreakClosedAt(item) is null && (item.LastUpdatedAt > since || item.RecordedAt > since));
            // The queue stamps every new case, so a case with no stamp is older than any stamped one. With no
            // case stamped before the visit, an unstamped open case may have been added after it.
            var unknownOpening = !companyItems.Any(item => item.RecordedAt <= since)
                && items.Any(item => !IsClosedBreak(item) && item.RecordedAt is null && !ContinuesEarlierCase(item) && ToBooksBriefBreak(item, since) is null);
            var reason = string.Join(' ', new[]
            {
                undated ? "Some closed breaks record no closing time, so they are not listed." : null,
                unknownOpening ? "Some open breaks do not record when they were added, so they are not listed." : null
            }.OfType<string>());
            var complete = reason.Length == 0;
            int Count(BooksBriefBreakChange change) => rows.Count(row => row.Change == change);
            return new(
                complete ? BooksBriefSectionState.Read : BooksBriefSectionState.Partial,
                complete ? null : reason,
                !complete ? null : new BooksBriefBreakCountsDto(
                    Count(BooksBriefBreakChange.Opened), Count(BooksBriefBreakChange.Reopened), Count(BooksBriefBreakChange.Resolved),
                    Count(BooksBriefBreakChange.Waived), Count(BooksBriefBreakChange.Superseded), Count(BooksBriefBreakChange.Dismissed),
                    CountFoundAgain(items, since)),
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
        var openedAt = BreakOpenedAt(item);
        var opened = openedAt > since;
        (BooksBriefBreakChange Change, DateTimeOffset At)? change =
            IsClosedBreak(item) ? BreakClosedAt(item) is { } closedAt && closedAt > since ? (BreakClosing(item), closedAt) : null
            : opened ? (BooksBriefBreakChange.Opened, openedAt!.Value)
            : item.ReopenedAt is { } reopenedAt && reopenedAt > since ? (BooksBriefBreakChange.Reopened, reopenedAt)
            : null;
        return change is not { } found ? null : new BooksBriefBreakDto(
            item.BreakId, item.RunId, item.FundAccountId, item.LedgerBookId, item.AccountingPeriodId,
            ReconciliationBreakHeadline.Title(item), found.Change, AlsoOpened: opened && found.Change != BooksBriefBreakChange.Opened,
            found.At, ReconciliationBreakHeadline.KnownDifference(item));
    }

    /// <summary>
    /// When the break opened, or null when an earlier case already opened it. The source's own time is used only
    /// for a case with no stored time, because it can be a business date long before the case existed.
    /// </summary>
    private static DateTimeOffset? BreakOpenedAt(ReconciliationBreakQueueItem item)
    {
        if (ContinuesEarlierCase(item))
            return null;
        var recordedAt = item.RecordedAt ?? item.DetectedAt;
        // A three-way case is kept when its difference clears and later comes back.
        return item.Lineage is { OccurrenceNumber: > 1 } lineage && lineage.OccurrenceFirstObservedAt > recordedAt
            ? lineage.OccurrenceFirstObservedAt : recordedAt;
    }

    // Each statement run opens its own case for a difference that is still there. The occurrence keeps the
    // identity of the case that opened it. ObservationState cannot tell them apart: both become "Aging".
    private static bool ContinuesEarlierCase(ReconciliationBreakQueueItem item)
        => item.Lineage is { } lineage && !string.Equals(lineage.OccurrenceId, item.BreakId, StringComparison.OrdinalIgnoreCase);

    // Counted by difference, not by case, and never when the difference itself opened after the visit.
    private static int CountFoundAgain(IReadOnlyList<ReconciliationBreakQueueItem> items, DateTimeOffset since)
    {
        var openedSince = items.Where(item => item.Lineage is not null && BreakOpenedAt(item) > since)
            .Select(static item => item.Lineage!.OccurrenceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Where(item => ContinuesEarlierCase(item) && !IsClosedBreak(item) && (item.RecordedAt ?? item.DetectedAt) > since
                && ToBooksBriefBreak(item, since) is null && !openedSince.Contains(item.Lineage!.OccurrenceId))
            .Select(static item => item.Lineage!.OccurrenceId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    }

    private static bool IsClosedBreak(ReconciliationBreakQueueItem item)
        => item.Status is ReconciliationBreakQueueStatus.Resolved or ReconciliationBreakQueueStatus.Dismissed or ReconciliationBreakQueueStatus.SignedOff;

    private static DateTimeOffset? BreakClosedAt(ReconciliationBreakQueueItem item)
    {
        var closedAt = (item.ResolvedAt, item.DisposedAt) switch
        {
            ({ } resolved, { } disposed) => resolved > disposed ? resolved : disposed,
            _ => item.ResolvedAt ?? item.DisposedAt ?? item.SignedOffAt
        };
        // A source can deliver a case already closed. It reached the queue only when it was stored.
        return closedAt < item.RecordedAt ? item.RecordedAt : closedAt;
    }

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
    /// the routine next-period reversal of a period-end mark correct nothing. A consolidation elimination
    /// names the last posted one as its source even in a routine later period, so none is listed.
    /// </summary>
    internal static BooksBriefCorrectionDto? ToBooksBriefCorrection(ManualJournalEntryDraftDto draft, DateTimeOffset since, IReadOnlySet<Guid> closingJournals)
    {
        if (draft.PostedAtUtc is not { } postedAt || postedAt <= since
            || draft.EntryType == ManualJournalEntryTypeDto.ClosingEntry
            || ManualJournalEntryWorkbenchService.IsConsolidationDraft(draft)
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
