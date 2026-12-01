using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Configuration for the read-only agreement overview.</summary>
public sealed class IntercompanyAgreementOverviewOptions
{
    public const string SectionName = "IntercompanyAgreementOverview";
    public int DefaultItemLimit { get; init; } = 25;
    public int MaxBooks { get; init; } = 8;
    public int ExpiryHorizonDays { get; init; } = 60;
    public TimeSpan OverviewTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// One loaded source for one section. Denied carries NotPermitted, Unavailable or NotApplicable
/// when the source could not be read; otherwise Rows holds every row the source returned to this
/// caller, before the agreement filter.
/// </summary>
public readonly record struct IntercompanyOverviewSectionInput<T>(
    IntercompanyOverviewSectionStateDto? Denied, IReadOnlyList<T> Rows, string? Reason, string SourceRoute)
{
    public static IntercompanyOverviewSectionInput<T> Loaded(IReadOnlyList<T> rows, string route) => new(null, rows, null, route);
    public static IntercompanyOverviewSectionInput<T> Refused(IntercompanyOverviewSectionStateDto state, string reason, string route)
        => new(state, [], reason, route);
}

/// <summary>
/// Pure assembly of the agreement overview from sources the endpoint has already authorized.
/// It filters each source to one agreement, orders newest first, bounds and counts. It never
/// infers a row it could not read: a section that depends on an unreadable source is NotApplicable.
/// </summary>
public static class IntercompanyAgreementOverviewComposer
{
    internal const string ProfilesRequiredReason = "Requires access to this book's accounting profiles.";

    public static IntercompanyAgreementOverviewHeaderDto Header(IntercompanyAgreementDetailDto detail)
    {
        var pending = detail.Proposals.LastOrDefault(p => p.State is IntercompanyAgreementProposalStateDto.Draft
            or IntercompanyAgreementProposalStateDto.Submitted);
        var terms = detail.ApplicableRevision?.Terms ?? detail.Revisions.LastOrDefault()?.Terms;
        var end = EarliestEnd(terms);
        int? daysToExpiry = end is { } date && date >= detail.AsOf ? date.DayNumber - detail.AsOf.DayNumber : null;
        return new(detail.AgreementId, detail.AggregateVersion, detail.Code, detail.Name,
            detail.PartyOneId, detail.PartyOneRole, detail.PartyTwoId, detail.PartyTwoRole,
            detail.AgreementType, detail.Currency, detail.AsOf, detail.EffectiveStatus,
            detail.ApplicableRevision?.AgreementVersion, detail.LatestApprovedVersion,
            pending?.State, pending?.Action, terms?.EffectiveTo, terms?.TerminationEffectiveDate, daysToExpiry,
            detail.MigrationWarnings ?? []);
    }

    /// <summary>Expiry, termination and contractual payment dates from the as-of date through the horizon.</summary>
    public static IReadOnlyList<IntercompanyOverviewUpcomingDateDto> UpcomingDates(
        IntercompanyAgreementDetailDto detail, IntercompanyStructuredTermsPreviewDto? preview, int horizonDays, int maxPayments = 5)
    {
        var from = detail.AsOf;
        var to = from.AddDays(Math.Max(0, horizonDays));
        bool InWindow(DateOnly date) => date >= from && date <= to;
        var terms = detail.ApplicableRevision?.Terms ?? detail.Revisions.LastOrDefault()?.Terms;
        var dates = new List<IntercompanyOverviewUpcomingDateDto>();
        if (terms?.EffectiveTo is { } expiry && InWindow(expiry))
            dates.Add(new(expiry, "Expiry", "Approved terms end (exclusive end date)."));
        if (terms?.TerminationEffectiveDate is { } termination && InWindow(termination))
            dates.Add(new(termination, "Termination", "Approved termination takes effect."));
        if (preview is not null)
        {
            dates.AddRange(preview.Periods.Where(p => InWindow(p.PaymentDate)).OrderBy(p => p.PaymentDate).Take(maxPayments)
                .Select(p => new IntercompanyOverviewUpcomingDateDto(p.PaymentDate, "Payment",
                    $"Contractual payment date for period {p.Sequence} ({p.AccrualStart:yyyy-MM-dd} to {p.AccrualEnd:yyyy-MM-dd}).")));
        }
        return dates.OrderBy(d => d.Date).ThenBy(d => d.Kind, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Accounting profiles linked to this agreement. Empty when the profiles section was not readable.</summary>
    public static IReadOnlySet<Guid> ArrangementIds(Guid agreementId,
        IntercompanyOverviewSectionInput<ResolvedIntercompanyAccountingArrangementDto> profiles)
        => profiles.Denied is null
            ? profiles.Rows.Where(p => p.Arrangement.CanonicalAgreementId == agreementId).Select(p => p.ArrangementId).ToHashSet()
            : new HashSet<Guid>();

    public static IntercompanyOverviewProfilesSectionDto Profiles(Guid agreementId,
        IntercompanyOverviewSectionInput<ResolvedIntercompanyAccountingArrangementDto> input, int limit)
    {
        var (status, items) = Bound(input, rows => rows.Where(p => p.Arrangement.CanonicalAgreementId == agreementId)
            .OrderByDescending(p => p.Arrangement.UpdatedAt).ThenBy(p => p.ArrangementId), limit);
        return new(status, items);
    }

    public static IntercompanyOverviewAccrualSchedulesSectionDto AccrualSchedules(IReadOnlySet<Guid> arrangementIds,
        bool profilesReadable, IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto> input, int limit)
    {
        if (!profilesReadable && input.Denied is null)
            return new(NotApplicable(input.SourceRoute), []);
        var (status, items) = Bound(input, rows => rows
            .Where(s => arrangementIds.Contains(s.ProfileArrangementId)
                || s.PrincipalArrangementId is { } principal && arrangementIds.Contains(principal))
            .OrderByDescending(s => s.Events.Count == 0 ? DateTimeOffset.MinValue : s.Events.Max(e => e.RecordedAt))
            .ThenBy(s => s.ScheduleId), limit);
        return new(status, items);
    }

    public static IntercompanyOverviewProposalsSectionDto Proposals(Guid agreementId,
        IntercompanyOverviewSectionInput<IntercompanyProposalDto> input, int limit)
    {
        var (status, items) = Bound(input, rows => rows.Where(p => p.Source.IntercompanyAgreementId == agreementId)
            .OrderByDescending(p => p.RecordedAt).ThenBy(p => p.Source.ProposalId), limit);
        return new(status, items);
    }

    public static IntercompanyOverviewBreaksSectionDto Breaks(Guid agreementId,
        IntercompanyOverviewSectionInput<IntercompanyBreakDto> input, int limit)
    {
        var (status, items) = Bound(input, rows => rows.Where(b => b.IntercompanyAgreementId == agreementId)
            .OrderByDescending(b => b.AgeDays).ThenBy(b => b.ProposalId), limit);
        return new(status, items);
    }

    /// <summary>
    /// Confirmations carry the agreement ID. Findings carry only the profile ID, so they need a
    /// readable profiles section; without it the findings list stays empty and says why.
    /// </summary>
    public static IntercompanyOverviewConfirmationsSectionDto Confirmations(Guid agreementId,
        IReadOnlySet<Guid> arrangementIds, bool profilesReadable,
        IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationSummaryDto> input, int limit)
    {
        var summaries = input.Rows;
        var confirmations = new IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationDto>(input.Denied,
            summaries.SelectMany(s => s.Confirmations).ToArray(), input.Reason, input.SourceRoute);
        var (status, items) = Bound(confirmations, rows => rows.Where(c => c.IntercompanyAgreementId == agreementId)
            .OrderByDescending(c => c.AsOf).ThenByDescending(c => c.Version).ThenBy(c => c.ConfirmationId), limit);
        var findings = input.Denied is null && profilesReadable
            ? summaries.SelectMany(s => s.Findings).Where(f => arrangementIds.Contains(f.AccountingArrangementId)).ToArray()
            : [];
        if (input.Denied is null && !profilesReadable && status.Reason is null)
            status = status with { Reason = "Findings need access to this book's accounting profiles." };
        if (findings.Length > 0 && status.State == IntercompanyOverviewSectionStateDto.Empty)
            status = status with { State = IntercompanyOverviewSectionStateDto.Available };
        return new(status, items, findings);
    }

    public static IntercompanyOverviewWorkItemsSectionDto WorkItems(Guid agreementId,
        IntercompanyOverviewSectionInput<IntercompanyAgreementWorkItemDto> input, int limit)
    {
        var (status, items) = Bound(input, rows => rows.Where(w => w.AgreementId == agreementId)
            .OrderBy(w => w.State == IntercompanyAgreementWorkItemStateDto.Resolved)
            .ThenByDescending(w => w.DaysOverdue ?? -1).ThenByDescending(w => w.LastObservedAtUtc).ThenBy(w => w.CaseId, StringComparer.Ordinal),
            limit);
        return new(status, items);
    }

    public static IntercompanyOverviewJournalCoverageSectionDto JournalCoverage(
        IntercompanyOverviewSectionStateDto? denied, string? reason, int citedLines, bool truncated, string? coverageState, string route)
        => denied is { } state
            ? new(new(state, 0, false, reason, route), 0, null)
            : new(new(citedLines == 0 ? IntercompanyOverviewSectionStateDto.Empty : IntercompanyOverviewSectionStateDto.Available,
                citedLines, truncated, null, route), citedLines, coverageState);

    private static (IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<T> Items) Bound<T>(
        IntercompanyOverviewSectionInput<T> input, Func<IEnumerable<T>, IEnumerable<T>> select, int limit)
    {
        if (input.Denied is { } denied)
            return (new(denied, 0, false, input.Reason, input.SourceRoute), []);
        var matched = select(input.Rows).ToArray();
        var items = matched.Take(limit).ToArray();
        var state = matched.Length == 0 ? IntercompanyOverviewSectionStateDto.Empty : IntercompanyOverviewSectionStateDto.Available;
        return (new(state, matched.Length, matched.Length > items.Length, null, input.SourceRoute), items);
    }

    private static IntercompanyOverviewSectionStatusDto NotApplicable(string route)
        => new(IntercompanyOverviewSectionStateDto.NotApplicable, 0, false, ProfilesRequiredReason, route);

    private static DateOnly? EarliestEnd(IntercompanyAgreementDraftDto? terms)
    {
        if (terms is null)
            return null;
        if (terms.EffectiveTo is { } to && terms.TerminationEffectiveDate is { } termination)
            return to < termination ? to : termination;
        return terms.EffectiveTo ?? terms.TerminationEffectiveDate;
    }
}
