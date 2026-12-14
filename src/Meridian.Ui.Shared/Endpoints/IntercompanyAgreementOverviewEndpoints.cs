using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Identity.Auth;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Read-only overview of one intercompany agreement across both parties' ledger books.
/// Each book section applies exactly the check its source endpoint applies (see
/// <see cref="IntercompanyReadGates"/>), so the overview never shows a row the source would refuse.
/// Sections run one after another: some checks set request-scoped state on the HttpContext,
/// which is not safe to share between concurrent tasks.
/// </summary>
internal static class IntercompanyAgreementOverviewEndpoints
{
    internal const string ProfilesRoute = "/api/ledger/intercompany-accounting-arrangements";
    internal const string AccrualSchedulesRoute = "/api/ledger/intercompany/accrual-schedules";
    internal const string ProposalsRoute = "/api/ledger/intercompany/proposals";
    internal const string BreaksRoute = "/api/ledger/intercompany/breaks";
    internal const string ConfirmationsRoute = "/api/ledger/intercompany/confirmations";
    internal const string WorkQueueRoute = "/api/ledger/intercompany/work-queue";
    private const int JournalPageSize = 500;
    private const int JournalMaxPages = 10;

    private static readonly UserPermission[] LedgerRead =
        [UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance];
    private static readonly UserPermission[] JournalAgreementRead =
        [UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance];

    /// <summary>Maps the overview inside the agreement route group so it shares the group's tenant filter.</summary>
    internal static void MapIntercompanyAgreementOverview(this RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var transport = new JsonSerializerOptions(jsonOptions);
        transport.Converters.Insert(0, new IntercompanyDecimalJsonConverter());
        var json = new IntercompanyAgreementOverviewJsonContext(transport);

        group.MapGet("/{id:guid}/overview", async (Guid id, HttpContext http, DateOnly? asOf, DateTimeOffset? knownAtUtc,
            Guid? ledgerBookId, int? itemLimit) =>
        {
            var options = http.RequestServices.GetService<IOptions<IntercompanyAgreementOverviewOptions>>()?.Value ?? new();
            var limit = itemLimit ?? options.DefaultItemLimit;
            if (knownAtUtc.HasValue)
                return Results.BadRequest(new { error = "The overview has no point-in-time view; omit knownAtUtc." });
            if (limit is < 1 or > 100)
                return Results.BadRequest(new { error = "itemLimit must be between 1 and 100." });

            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(http);
            var context = new IntercompanyAgreementCallContext(scope.TenantId!, scope.Actor!);
            var agreements = http.RequestServices.GetRequiredService<IIntercompanyAgreementService>();
            var date = asOf ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var detail = await agreements.GetAsync(context, id, date, ct: http.RequestAborted).ConfigureAwait(false);
            if (detail is null)
                return Results.NotFound();

            var books = await PartyBooksAsync(http, detail, options.MaxBooks).ConfigureAwait(false);
            if (ledgerBookId is { } selected)
            {
                var match = books.All.SingleOrDefault(b => b.Book.LedgerBookId == selected);
                if (match.Book is null)
                    return Results.NotFound();
                books = new([match], [match], false);
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(options.OverviewTimeout);
            var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(IntercompanyAgreementOverviewEndpoints).FullName!);
            var reader = new SectionReader(http, detail, scope, context, limit, budget.Token, logger);

            var results = new List<IntercompanyAgreementOverviewBookDto>(books.Selected.Count);
            foreach (var partyBook in books.Selected)
                results.Add(await reader.ReadBookAsync(partyBook.Book, partyBook.Role, date).ConfigureAwait(false));

            var preview = Preview(http, detail);
            var overview = new IntercompanyAgreementOverviewDto(
                IntercompanyAgreementOverviewComposer.Header(detail),
                IntercompanyAgreementOverviewComposer.UpcomingDates(detail, preview, options.ExpiryHorizonDays),
                results, books.Truncated, DateTimeOffset.UtcNow, reader.Diagnostics);
            return Results.Json(overview, json.IntercompanyAgreementOverviewDto);
        }).WithName("GetIntercompanyAgreementOverview")
            .RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.ManageCompliance,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance);
    }

    private readonly record struct PartyBook(LedgerBookRecord Book, string Role);

    private sealed record PartyBooks(IReadOnlyList<PartyBook> All, IReadOnlyList<PartyBook> Selected, bool Truncated);

    /// <summary>Entity books of either party that the tenant holds. Books the tenant does not hold are left out entirely.</summary>
    private static async Task<PartyBooks> PartyBooksAsync(HttpContext http, IntercompanyAgreementDetailDto detail, int maxBooks)
    {
        var journals = http.RequestServices.GetService<ILedgerJournalStore>();
        if (journals is null)
            return new([], [], false);
        var held = new List<PartyBook>();
        foreach (var (party, role) in new[] { (detail.PartyOneId, detail.PartyOneRole), (detail.PartyTwoId, detail.PartyTwoRole) }.Distinct())
        {
            var books = await journals.ListLedgerBooksAsync(fundStructureNodeId: party,
                fundStructureNodeKind: FundStructureNodeKindDto.Entity, ct: http.RequestAborted).ConfigureAwait(false);
            foreach (var book in books.Where(b => b.FundStructureNodeId == party).OrderBy(b => b.LedgerBookId))
            {
                if (await IntercompanyReadGates.TenantHeldBookAsync(http, book.LedgerBookId).ConfigureAwait(false))
                    held.Add(new(book, role));
            }
        }
        var selected = held.Take(Math.Max(1, maxBooks)).ToArray();
        return new(held, selected, held.Count > selected.Length);
    }

    private static IntercompanyStructuredTermsPreviewDto? Preview(HttpContext http, IntercompanyAgreementDetailDto detail)
    {
        var service = http.RequestServices.GetService<IIntercompanyStructuredTermsPreviewService>();
        var revision = detail.ApplicableRevision;
        if (service is null || revision is null)
            return null;
        try
        { return service.Preview(revision.Terms, revision.PayloadHash); }
        catch (IntercompanyAgreementValidationException)
        { return null; }
    }

    /// <summary>Loads each section for one book with the source endpoint's own check and exception mapping.</summary>
    private sealed class SectionReader(HttpContext http, IntercompanyAgreementDetailDto detail, WorkstationTenantContext scope,
        IntercompanyAgreementCallContext context, int limit, CancellationToken budget, ILogger? logger)
    {
        private readonly List<string> _diagnostics = [];
        public IReadOnlyList<string> Diagnostics => _diagnostics;

        public async Task<IntercompanyAgreementOverviewBookDto> ReadBookAsync(LedgerBookRecord book, string role, DateOnly asOf)
        {
            var bookId = book.LedgerBookId;
            var profiles = await LoadAsync("Profiles", bookId, ProfilesRoute, false, () => ProfilesAsync(book, asOf)).ConfigureAwait(false);
            var arrangementIds = IntercompanyAgreementOverviewComposer.ArrangementIds(detail.AgreementId, profiles);
            var profilesReadable = profiles.Denied is null;
            var schedules = await LoadAsync("AccrualSchedules", bookId, AccrualSchedulesRoute, true, () => AccrualSchedulesAsync(bookId)).ConfigureAwait(false);
            var proposals = await LoadAsync("Proposals", bookId, ProposalsRoute, false, () => ProposalsAsync(bookId)).ConfigureAwait(false);
            var breaks = await LoadAsync("Breaks", bookId, BreaksRoute, false, () => BreaksAsync(bookId, asOf)).ConfigureAwait(false);
            var confirmations = await LoadAsync("Confirmations", bookId, ConfirmationsRoute, true, () => ConfirmationsAsync(bookId, asOf)).ConfigureAwait(false);
            var work = await LoadAsync("WorkItems", bookId, WorkQueueRoute, true, () => WorkItemsAsync(book, asOf)).ConfigureAwait(false);
            var journal = await JournalCoverageAsync(book, asOf).ConfigureAwait(false);

            return new(bookId, book.FundProfileId, book.FundStructureNodeId, role, book.DisplayName,
                IntercompanyAgreementOverviewComposer.Profiles(detail.AgreementId, profiles, limit),
                IntercompanyAgreementOverviewComposer.AccrualSchedules(arrangementIds, profilesReadable, schedules, limit),
                IntercompanyAgreementOverviewComposer.Proposals(detail.AgreementId, proposals, limit),
                IntercompanyAgreementOverviewComposer.Breaks(detail.AgreementId, breaks, limit),
                IntercompanyAgreementOverviewComposer.Confirmations(detail.AgreementId, arrangementIds, profilesReadable, confirmations, limit),
                IntercompanyAgreementOverviewComposer.WorkItems(detail.AgreementId, work, limit),
                journal);
        }

        // Same order as the source: service availability, then the book check.
        private async Task<IntercompanyOverviewSectionInput<ResolvedIntercompanyAccountingArrangementDto>> ProfilesAsync(LedgerBookRecord book, DateOnly asOf)
        {
            var service = http.RequestServices.GetService<IntercompanyAccountingArrangementService>();
            if (service is null)
                return Unavailable<ResolvedIntercompanyAccountingArrangementDto>("Intercompany accounting arrangement authority is unavailable.", ProfilesRoute);
            var authorized = await IntercompanyReadGates.EntityScopedManageBookAsync(http, book.LedgerBookId).ConfigureAwait(false);
            if (authorized is null)
                return NotPermitted<ResolvedIntercompanyAccountingArrangementDto>(ProfilesRoute);
            var store = http.RequestServices.GetRequiredService<IIntercompanyAccountingArrangementStore>();
            var rows = await IntercompanyArrangementBookReader.ResolveAsync(store, service, context.TenantId, authorized, asOf, budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<ResolvedIntercompanyAccountingArrangementDto>.Loaded(rows, ProfilesRoute);
        }

        // Same order as the source: service availability, then the book check.
        private async Task<IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto>> AccrualSchedulesAsync(Guid bookId)
        {
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead))
                return NotPermitted<IntercompanyAccrualScheduleDto>(AccrualSchedulesRoute);
            var service = http.RequestServices.GetService<IntercompanyAccrualScheduleService>();
            if (service is null)
                return Unavailable<IntercompanyAccrualScheduleDto>("Intercompany accrual schedules are unavailable.", AccrualSchedulesRoute);
            if (!await IntercompanyReadGates.TenantHeldBookAsync(http, bookId).ConfigureAwait(false))
                return NotPermitted<IntercompanyAccrualScheduleDto>(AccrualSchedulesRoute);
            var rows = await service.ListAsync(context.TenantId, bookId, budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto>.Loaded(rows, AccrualSchedulesRoute);
        }

        // Same order as the source: the book check, then store availability.
        private async Task<IntercompanyOverviewSectionInput<IntercompanyProposalDto>> ProposalsAsync(Guid bookId)
        {
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead)
                || !await IntercompanyReadGates.TenantHeldBookAsync(http, bookId).ConfigureAwait(false))
                return NotPermitted<IntercompanyProposalDto>(ProposalsRoute);
            var store = http.RequestServices.GetService<IIntercompanyProposalStore>();
            if (store is null)
                return Unavailable<IntercompanyProposalDto>("Durable intercompany proposal delivery is unavailable.", ProposalsRoute);
            var rows = await store.ListAsync(context.TenantId, bookId, budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<IntercompanyProposalDto>.Loaded(rows, ProposalsRoute);
        }

        private async Task<IntercompanyOverviewSectionInput<IntercompanyBreakDto>> BreaksAsync(Guid bookId, DateOnly asOf)
        {
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead)
                || !await IntercompanyReadGates.TenantHeldBookAsync(http, bookId).ConfigureAwait(false))
                return NotPermitted<IntercompanyBreakDto>(BreaksRoute);
            var delivery = http.RequestServices.GetService<IntercompanyProposalDeliveryService>();
            if (delivery is null)
                return Unavailable<IntercompanyBreakDto>("Durable intercompany proposal delivery is unavailable.", BreaksRoute);
            var rows = await delivery.BreaksAsync(context.TenantId, scope.CompanyId, bookId, asOf, budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<IntercompanyBreakDto>.Loaded(rows, BreaksRoute);
        }

        // Book access is enforced inside the service, as for the source endpoint.
        private async Task<IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationSummaryDto>> ConfirmationsAsync(Guid bookId, DateOnly asOf)
        {
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead))
                return NotPermitted<IntercompanyBalanceConfirmationSummaryDto>(ConfirmationsRoute);
            var service = http.RequestServices.GetService<IntercompanyBalanceConfirmationService>();
            if (service is null)
                return Unavailable<IntercompanyBalanceConfirmationSummaryDto>("Intercompany balance confirmation is unavailable.", ConfirmationsRoute);
            var summary = await service.SummaryAsync(context.TenantId, scope.CompanyId, bookId, asOf, budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationSummaryDto>.Loaded([summary], ConfirmationsRoute);
        }

        private async Task<IntercompanyOverviewSectionInput<IntercompanyAgreementWorkItemDto>> WorkItemsAsync(LedgerBookRecord book, DateOnly asOf)
        {
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead))
                return NotPermitted<IntercompanyAgreementWorkItemDto>(WorkQueueRoute);
            var service = http.RequestServices.GetService<IIntercompanyAgreementWorkQueueService>();
            var journals = http.RequestServices.GetService<ILedgerJournalStore>();
            var ownership = http.RequestServices.GetService<IFundProfileTenancyRegistry>();
            if (service is null || journals is null || ownership is null)
                return Unavailable<IntercompanyAgreementWorkItemDto>(WorkQueueUnavailable, WorkQueueRoute);
            var checkedBook = await IntercompanyReadGates.WorkQueueBookAsync(http, journals, ownership, book.LedgerBookId, null, null).ConfigureAwait(false);
            if (checkedBook is null)
                return NotPermitted<IntercompanyAgreementWorkItemDto>(WorkQueueRoute);
            using var reportingAccess = IntercompanyLedgerReadPermissionScope.TryEnter(http);
            if (reportingAccess is null)
                return NotPermitted<IntercompanyAgreementWorkItemDto>(WorkQueueRoute);
            var queue = await service.GetAsync(context, scope.CompanyId,
                new IntercompanyObligationMonitorRequestDto(checkedBook.FundProfileId, checkedBook.LedgerBookId, asOf), budget).ConfigureAwait(false);
            return IntercompanyOverviewSectionInput<IntercompanyAgreementWorkItemDto>.Loaded(queue.Cases, WorkQueueRoute);
        }

        private async Task<IntercompanyOverviewJournalCoverageSectionDto> JournalCoverageAsync(LedgerBookRecord book, DateOnly asOf)
        {
            var route = $"{UiApiRoutes.IntercompanyAgreements}/{detail.AgreementId:D}/journal-lines?ledgerBookId={book.LedgerBookId:D}";
            if (!EndpointAuthorization.HasAnyPermission(http, LedgerRead) || !EndpointAuthorization.HasAnyPermission(http, JournalAgreementRead))
                return IntercompanyAgreementOverviewComposer.JournalCoverage(IntercompanyOverviewSectionStateDto.NotPermitted, null, 0, false, null, route);
            try
            {
                var gate = await IntercompanyReadGates.AgreementJournalBookAsync(http, detail, book.LedgerBookId).ConfigureAwait(false);
                switch (gate.Outcome)
                {
                    case IntercompanyBookGateOutcome.Unavailable:
                        return IntercompanyAgreementOverviewComposer.JournalCoverage(IntercompanyOverviewSectionStateDto.Unavailable,
                            "Authoritative ledger coverage is unavailable.", 0, false, null, route);
                    case IntercompanyBookGateOutcome.NotFound:
                    case IntercompanyBookGateOutcome.Forbidden:
                        return IntercompanyAgreementOverviewComposer.JournalCoverage(IntercompanyOverviewSectionStateDto.NotPermitted, null, 0, false, null, route);
                }
                var ledger = http.RequestServices.GetRequiredService<ILedgerJournalStore>();
                var records = await ledger.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, EffectiveTo: asOf), budget).ConfigureAwait(false);
                var count = 0;
                string? cursor = null;
                string? coverage = null;
                for (var page = 0; page < JournalMaxPages; page++)
                {
                    var lines = IntercompanyAgreementJournalProjection.Project(detail, gate.Book!, records, asOf, cursor, JournalPageSize);
                    count += lines.Lines.Count;
                    coverage ??= lines.CoverageState;
                    cursor = lines.NextCursor;
                    if (cursor is null)
                        break;
                }
                return IntercompanyAgreementOverviewComposer.JournalCoverage(null, null, count, cursor is not null, coverage, route);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            { throw; }
            catch (Exception error) when (Classify(error, false) is { } state)
            {
                Log(error, "JournalCoverage", book.LedgerBookId);
                return IntercompanyAgreementOverviewComposer.JournalCoverage(state, Reason(error, state), 0, false, null, route);
            }
        }

        private async Task<IntercompanyOverviewSectionInput<T>> LoadAsync<T>(string section, Guid bookId, string route,
            bool sourceMapsConflicts, Func<Task<IntercompanyOverviewSectionInput<T>>> load)
        {
            if (budget.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
                return Unavailable<T>(TimeoutReason, route);
            try
            { return await load().ConfigureAwait(false); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            { throw; }
            catch (Exception error) when (Classify(error, sourceMapsConflicts) is { } state)
            {
                Log(error, section, bookId);
                return IntercompanyOverviewSectionInput<T>.Refused(state, Reason(error, state), route);
            }
        }

        /// <summary>The exception outcomes the source endpoints map to 403 or 503. Anything else propagates.</summary>
        private IntercompanyOverviewSectionStateDto? Classify(Exception error, bool sourceMapsConflicts) => error switch
        {
            OperationCanceledException when budget.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested
                => IntercompanyOverviewSectionStateDto.Unavailable,
            UnauthorizedAccessException or TenantScopeRejectedException or IntercompanyAgreementForbiddenException
                => IntercompanyOverviewSectionStateDto.NotPermitted,
            Npgsql.NpgsqlException or IntercompanyAgreementWorkQueueUnavailableException or TimeoutException or IOException
                => IntercompanyOverviewSectionStateDto.Unavailable,
            KeyNotFoundException or InvalidOperationException or ArgumentException when sourceMapsConflicts
                => IntercompanyOverviewSectionStateDto.Unavailable,
            _ => null
        };

        private string Reason(Exception error, IntercompanyOverviewSectionStateDto state) => error switch
        {
            OperationCanceledException => TimeoutReason,
            _ when state == IntercompanyOverviewSectionStateDto.NotPermitted => NotPermittedReason,
            InvalidOperationException or ArgumentException => error.Message,
            _ => "The source for this section is unavailable. Refresh to try again."
        };

        private void Log(Exception error, string section, Guid bookId)
        {
            _diagnostics.Add($"{section} for book {bookId:D} could not be read.");
            logger?.LogWarning(error, "Intercompany agreement overview section {Section} could not be read for agreement {AgreementId} and ledger book {LedgerBookId}",
                section, detail.AgreementId, bookId);
        }
    }

    private const string NotPermittedReason = "You do not have access to this section for this book.";
    private const string TimeoutReason = "The overview time limit was reached before this section loaded.";
    private const string WorkQueueUnavailable = "Intercompany case history or source authority is unavailable. Refresh before taking an action.";

    private static IntercompanyOverviewSectionInput<T> NotPermitted<T>(string route)
        => IntercompanyOverviewSectionInput<T>.Refused(IntercompanyOverviewSectionStateDto.NotPermitted, NotPermittedReason, route);

    private static IntercompanyOverviewSectionInput<T> Unavailable<T>(string reason, string route)
        => IntercompanyOverviewSectionInput<T>.Refused(IntercompanyOverviewSectionStateDto.Unavailable, reason, route);
}
