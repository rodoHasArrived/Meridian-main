using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Storage.FundStructure;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// The accounting half of the amendment and renewal workflow (ADR-036). It reads where approved accounting profiles stop
/// covering an active legal agreement, and drafts profile revisions re-pinned to an approved legal version. It never
/// authors legal terms, never submits or approves a profile revision, and never posts.
/// </summary>
public sealed class IntercompanyAmendmentService(
    IIntercompanyAccountingArrangementStore arrangements,
    IIntercompanyAgreementService agreements,
    IntercompanyAccountingArrangementService profiles) : IIntercompanyProfileCoverageSource
{
    /// <summary>Longest window a coverage read evaluates, matching the monitor's horizon limit.</summary>
    public const int MaximumWindowDays = IntercompanyObligationHorizonDefaults.MaximumDays + 1;

    public async Task<IntercompanyProfileCoverageDto> GetAsync(IntercompanyAgreementCallContext context, Guid ledgerBookId,
        DateOnly from, DateOnly through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ledgerBookId == Guid.Empty || from == default || through < from || through.DayNumber - from.DayNumber + 1 > MaximumWindowDays)
            throw new ArgumentException($"Select a ledger book and a window of 1 to {MaximumWindowDays} days.");
        var tenant = Tenant(context);
        var gaps = new List<IntercompanyProfileCoverageGapDto>();
        var versions = new List<IntercompanyObligationSourceVersionDto>();
        var legal = new Dictionary<Guid, LegalTimeline?>();
        foreach (var current in (await arrangements.ListAsync(tenant, ct: ct).ConfigureAwait(false)).OrderBy(item => item.ArrangementId))
        {
            var history = await arrangements.GetAsync(tenant, current.ArrangementId, ct).ConfigureAwait(false);
            if (history is null || !history.Events.Any(item => item.AffectedRevision.PartyMappings.Any(map => map.LedgerBookId == ledgerBookId)))
                continue;
            versions.Add(new("accounting-profile", current.ArrangementId.ToString("D"), history.Current.Version.ToString(CultureInfo.InvariantCulture),
                Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(history,
                    IntercompanyAccountingArrangementsJsonContext.Default.IntercompanyAccountingArrangementHistoryDto))));
            var approved = history.Events.Where(item => item.Action == IntercompanyAccountingArrangementActionDto.Approve)
                .Select(item => item.AffectedRevision).ToArray();
            // Coverage is owed only once the profile has been approved, and a retired lineage ends it on purpose.
            if (approved.Length == 0 || history.Current.Status == IntercompanyAccountingArrangementStatusDto.Retired)
                continue;
            if (!legal.TryGetValue(current.CanonicalAgreementId, out var timeline))
                legal[current.CanonicalAgreementId] = timeline = await ReadLegalAsync(context, current.CanonicalAgreementId, from, through, ct).ConfigureAwait(false);
            if (timeline is null)
                continue;
            var start = DateOnly.FromDateTime(approved.Min(item => item.EffectiveFrom).UtcDateTime);
            gaps.AddRange(Gaps(history, approved, timeline, start > from ? start : from, through));
        }
        foreach (var (agreementId, timeline) in legal.OrderBy(item => item.Key))
            versions.Add(new("legal-agreement-timeline", agreementId.ToString("D"), timeline?.AggregateVersion.ToString(CultureInfo.InvariantCulture) ?? "unavailable",
                timeline?.Hash ?? Sha256Digest.ComputeUtf8("unavailable")));
        return new(ledgerBookId, from, through, gaps.OrderBy(item => item.From).ThenBy(item => item.ArrangementReference, StringComparer.Ordinal)
            .ThenBy(item => item.ArrangementId).ToArray(), versions.OrderBy(item => item.SourceKind, StringComparer.Ordinal)
            .ThenBy(item => item.SourceId, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Drafts re-pinned successor revisions for every profile of the agreement. Each profile succeeds or is skipped on its
    /// own; <paramref name="canAccess"/> must allow every dependent profile before anything is drafted.
    /// </summary>
    public async Task<IntercompanyProfileRepinResultDto> DraftRepinsAsync(IntercompanyAgreementCallContext context, Guid agreementId,
        DraftIntercompanyProfileRepinsRequest request,
        Func<IntercompanyAccountingArrangementDto, IntercompanyAgreementRevisionDto, CancellationToken, Task<bool>> canAccess,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(canAccess);
        if (agreementId == Guid.Empty || request.RequestId == Guid.Empty || request.AgreementVersion < 1)
            throw new ArgumentException("Select an agreement, an approved version and a request identity.");
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > 500)
            throw new ArgumentException("A reason of 1 to 500 characters is required.");
        var tenant = Tenant(context);
        var detail = await agreements.GetAsync(context, agreementId, ct: ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The agreement was not found.");
        var revision = detail.Revisions.SingleOrDefault(item => item.AgreementVersion == request.AgreementVersion)
            ?? throw new KeyNotFoundException("That agreement version has not been approved.");
        if (revision.Action == IntercompanyAgreementActionDto.Terminate)
            throw new ArgumentException("A termination ends coverage; retire the dependent profiles instead of re-pinning them.");
        var effectiveFrom = revision.Terms.EffectiveFrom;
        var cutoff = Cutoff(detail.Revisions, revision);
        if (cutoff is { } end && end <= effectiveFrom)
            throw new ArgumentException("A later approved revision supersedes this version before it takes effect; re-pin to the later version.");
        var dependents = new List<IntercompanyAccountingArrangementHistoryDto>();
        foreach (var item in (await arrangements.ListAsync(tenant, ct: ct).ConfigureAwait(false))
            .Where(item => item.CanonicalAgreementId == agreementId).OrderBy(item => item.ArrangementReference, StringComparer.Ordinal)
            .ThenBy(item => item.ArrangementId))
        {
            var history = await arrangements.GetAsync(tenant, item.ArrangementId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("An accounting profile changed while it was read; refresh and try again.");
            if (!await canAccess(history.Current, revision, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("A dependent accounting profile is outside the operator's scope.");
            dependents.Add(history);
        }
        var outcomes = new List<IntercompanyProfileRepinOutcomeDto>();
        foreach (var history in dependents)
            outcomes.Add(await RepinAsync(tenant, context.Actor, history, revision, effectiveFrom, cutoff, request, reason, ct).ConfigureAwait(false));
        return new(agreementId, revision.AgreementVersion, revision.PayloadHash, effectiveFrom, cutoff, outcomes);
    }

    /// <summary>Field-level changes of a pending proposal against the approved version it was based on.</summary>
    public async Task<IntercompanyAgreementProposalChangesDto> GetProposalChangesAsync(IntercompanyAgreementCallContext context,
        Guid agreementId, Guid proposalId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var detail = await agreements.GetAsync(context, agreementId, ct: ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The agreement was not found.");
        var proposal = detail.Proposals.SingleOrDefault(item => item.ProposalId == proposalId)
            ?? throw new KeyNotFoundException("The proposal was not found.");
        var baseline = proposal.BaseAgreementVersion is { } version
            ? detail.Revisions.SingleOrDefault(item => item.AgreementVersion == version)?.Terms
            : null;
        return new(agreementId, proposalId, proposal.BaseAgreementVersion, IntercompanyAgreementTermsComparer.Compare(baseline, proposal.Draft));
    }

    private async Task<IntercompanyProfileRepinOutcomeDto> RepinAsync(string tenant, string actor,
        IntercompanyAccountingArrangementHistoryDto history, IntercompanyAgreementRevisionDto revision, DateOnly legalFrom,
        DateOnly? cutoff, DraftIntercompanyProfileRepinsRequest request, string reason, CancellationToken ct)
    {
        var current = history.Current;
        IntercompanyProfileRepinOutcomeDto Outcome(string outcome, string? detail = null, IntercompanyAccountingArrangementDto? revised = null) =>
            new(current.ArrangementId, current.ArrangementReference, current.TemplateKind, outcome, detail,
                revised?.RevisionId ?? current.RevisionId, revised?.Version ?? current.Version, current.CanonicalAgreementVersion);
        if (current.CanonicalAgreementVersion == revision.AgreementVersion && current.CanonicalPayloadHash == revision.PayloadHash)
            return Outcome("AlreadyPinned", current.Status == IntercompanyAccountingArrangementStatusDto.Approved
                ? "The approved profile already pins this version."
                : $"A {current.Status.ToString().ToLowerInvariant()} revision already pins this version; finish its review.");
        if (current.Status is IntercompanyAccountingArrangementStatusDto.Submitted or IntercompanyAccountingArrangementStatusDto.Draft)
            return Outcome("Skipped", $"A {current.Status.ToString().ToLowerInvariant()} revision pinned to version {current.CanonicalAgreementVersion} is open; finish or replace it first.");
        if (current.Status == IntercompanyAccountingArrangementStatusDto.Retired)
            return Outcome("Skipped", "The profile is retired.");
        if (current.CanonicalAgreementVersion > revision.AgreementVersion)
            return Outcome("Skipped", $"The profile already pins later version {current.CanonicalAgreementVersion}.");
        var from = Instant(legalFrom) > current.EffectiveFrom ? Instant(legalFrom) : current.EffectiveFrom;
        DateTimeOffset? to = cutoff is { } end ? Instant(end) : null;
        if (current.EffectiveTo is { } profileEnd && (to is null || profileEnd < to))
            to = profileEnd;
        if (to is { } last && last <= from)
            return Outcome("Skipped", "The profile's own validity ends before the amended terms take effect.");
        try
        {
            var revised = await profiles.ReviseAsync(tenant, actor, current.ArrangementId, new(
                StableId(request.RequestId, current.ArrangementId), current.Version, current.ArrangementReference, current.TemplateKind,
                revision.AgreementVersion, revision.PayloadHash, from, to, current.PartyMappings,
                $"Re-pin to agreement version {revision.AgreementVersion}: {reason}"), ct).ConfigureAwait(false);
            return Outcome("Drafted", $"Draft revision {revised.RevisionNumber} pins version {revision.AgreementVersion} from {from:yyyy-MM-dd}; submit it for review.", revised);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            return Outcome("Skipped", error.Message);
        }
    }

    private async Task<LegalTimeline?> ReadLegalAsync(IntercompanyAgreementCallContext context, Guid agreementId,
        DateOnly from, DateOnly through, CancellationToken ct)
    {
        var first = await agreements.GetAsync(context, agreementId, from, ct: ct).ConfigureAwait(false);
        if (first is null)
            return null;
        // Ask the native legal projection at each retained boundary, as the obligation monitor does; never re-derive it.
        var points = new List<(DateOnly Date, IntercompanyAgreementStatusDto Status, int? Version)>
        { (from, first.EffectiveStatus, first.ApplicableRevision?.AgreementVersion) };
        foreach (var boundary in first.Revisions.SelectMany(item => item.Action == IntercompanyAgreementActionDto.Terminate
                ? new DateOnly?[] { item.Terms.TerminationEffectiveDate } : [item.Terms.EffectiveFrom, item.Terms.EffectiveTo])
            .Where(date => date.HasValue && date.Value > from && date.Value <= through).Select(date => date!.Value).Distinct().Order())
        {
            var projected = await agreements.GetAsync(context, agreementId, boundary, ct: ct).ConfigureAwait(false);
            if (projected is null || projected.AggregateVersion != first.AggregateVersion)
                throw new InvalidOperationException("The legal registry changed while its timeline was read; refresh and try again.");
            points.Add((boundary, projected.EffectiveStatus, projected.ApplicableRevision?.AgreementVersion));
        }
        var hash = Sha256Digest.ComputeUtf8(string.Join("\n", points.Select(point =>
            $"{point.Date:yyyy-MM-dd}|{point.Status}|{point.Version?.ToString(CultureInfo.InvariantCulture)}")));
        return new(first.AggregateVersion, hash, points);
    }

    private static IEnumerable<IntercompanyProfileCoverageGapDto> Gaps(IntercompanyAccountingArrangementHistoryDto history,
        IReadOnlyList<IntercompanyAccountingArrangementDto> approved, LegalTimeline timeline, DateOnly from, DateOnly through)
    {
        var current = history.Current;
        (DateOnly From, DateOnly Through, string Reason, int? Legal, int? Pinned)? open = null;
        for (var day = from; day <= through; day = day.AddDays(1))
        {
            var (_, status, legalVersion) = timeline.Points.Last(point => point.Date <= day);
            (string Reason, int? Pinned)? gap = null;
            if (status == IntercompanyAgreementStatusDto.Active)
            {
                var instant = new DateTimeOffset(day.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
                var effective = approved.Where(revision =>
                {
                    try
                    { IntercompanyAccountingArrangementRevisionResolver.ResolveApprovedRevision(history, revision.RevisionId, instant); return true; }
                    catch (InvalidOperationException) { return false; }
                }).ToArray();
                gap = effective.Length switch
                {
                    0 => ("no-approved-profile", null),
                    > 1 => ("ambiguous-profile", null),
                    _ when effective[0].CanonicalAgreementVersion != legalVersion => ("repin-required", effective[0].CanonicalAgreementVersion),
                    _ => null
                };
            }
            if (open is { } run && (gap is null || run.Reason != gap.Value.Reason || run.Legal != legalVersion || run.Pinned != gap.Value.Pinned))
            {
                yield return new(current.ArrangementId, current.ArrangementReference, current.TemplateKind, current.CanonicalAgreementId,
                    run.Legal, run.Pinned, run.From, run.Through, run.Reason);
                open = null;
            }
            if (gap is { } found)
                open = open is { } extend ? extend with { Through = day } : (day, day, found.Reason, legalVersion, found.Pinned);
        }
        if (open is { } last)
            yield return new(current.ArrangementId, current.ArrangementReference, current.TemplateKind, current.CanonicalAgreementId,
                last.Legal, last.Pinned, last.From, last.Through, last.Reason);
    }

    /// <summary>The day a later approved revision, termination or the revision's own end stops it (exclusive).</summary>
    private static DateOnly? Cutoff(IReadOnlyList<IntercompanyAgreementRevisionDto> revisions, IntercompanyAgreementRevisionDto revision)
    {
        var ends = revisions.Where(item => item.AgreementVersion > revision.AgreementVersion)
            .Select(item => item.Action == IntercompanyAgreementActionDto.Terminate ? item.Terms.TerminationEffectiveDate : item.Terms.EffectiveFrom)
            .Append(revision.Terms.EffectiveTo).Where(date => date.HasValue).Select(date => date!.Value).ToArray();
        return ends.Length == 0 ? null : ends.Min();
    }

    private static DateTimeOffset Instant(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>One deterministic revision request per profile, so a retried batch returns the same drafts.</summary>
    private static Guid StableId(Guid requestId, Guid arrangementId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"intercompany-profile-repin:{requestId:D}:{arrangementId:D}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static string Tenant(IntercompanyAgreementCallContext context) =>
        string.IsNullOrWhiteSpace(context.TenantId) || context.TenantId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(context.Actor)
            ? throw new UnauthorizedAccessException("A concrete tenant and operator are required.")
            : context.TenantId;

    private sealed record LegalTimeline(long AggregateVersion, string Hash,
        IReadOnlyList<(DateOnly Date, IntercompanyAgreementStatusDto Status, int? Version)> Points);
}
