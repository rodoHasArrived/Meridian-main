using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>One contiguous economic interval, retaining even the versions that only edited identifiers.</summary>
public sealed record AccountingTermsInterval(
    DateTimeOffset Start, DateTimeOffset EndExclusive, IReadOnlyList<SecurityTermsValidTimeSegment> Sources);

public sealed record AccountingTermsHistory(
    SecurityAccountingTermsValidity? Validity,
    AccrualChangeKind Change,
    IReadOnlyList<AccountingTermsInterval> Intervals)
{
    internal static AccountingTermsHistory Build(Guid securityId, IReadOnlyList<SecurityTermsValidTimeSegment> timeline,
        DateTimeOffset start, DateTimeOffset end)
    {
        var intervals = new List<AccountingTermsInterval>();
        var cursor = start;
        var incomplete = false;
        var correction = false;
        DateTimeOffset? changedAt = null;
        SecurityTermsValidTimeSegment? previous = null;
        var versions = new HashSet<long>();
        SecurityTermsValidTimeSegment? preceding = null;
        foreach (var segment in timeline)
        {
            if (segment.SecurityId != securityId || segment.Definition.SecurityId != securityId || segment.ValidFrom >= end)
                continue;
            if (segment.ValidTo <= start)
            {
                preceding = segment;
                continue;
            }

            var prior = previous ?? preceding;
            var economicChange = prior is not null &&
                !SecurityTermsValidTime.EconomicallyEqual(prior.Definition, segment.Definition);
            if (previous is not null && economicChange)
                changedAt = segment.ValidFrom;

            var from = segment.ValidFrom < start ? start : segment.ValidFrom;
            var to = segment.ValidTo is { } until && until < end ? until : end;
            incomplete |= from != cursor || to <= from || segment.StreamVersion <= 0 ||
                !versions.Add(segment.StreamVersion);
            if (previous is not null && !economicChange && cursor == from)
            {
                var last = intervals[^1];
                intervals[^1] = last with { EndExclusive = to, Sources = [.. last.Sources, segment] };
            }
            else
            {
                // ADR-034 supplies only governing assertions. A late replacement can govern
                // the opening day as well, without leaving an in-period boundary.
                correction |= segment.RecordedAt > from &&
                    (economicChange || (prior is null && segment.StreamVersion > 1));
                intervals.Add(new(from, to, [segment]));
            }

            cursor = to;
            previous = segment;
        }

        var validity = previous is not null && previous.Covers(end.AddTicks(-1))
            ? new SecurityAccountingTermsValidity(previous.StreamVersion, previous.ValidFrom, previous.ValidTo, changedAt)
            : null;
        var change = incomplete || cursor != end ? AccrualChangeKind.IncompleteCoverage
            : correction ? AccrualChangeKind.RetroactiveCorrection
            : changedAt.HasValue ? AccrualChangeKind.ProspectiveAmendment
            : AccrualChangeKind.Unchanged;
        return new(validity, change, intervals);
    }
}
