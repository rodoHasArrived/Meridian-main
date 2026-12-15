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
        SecurityTermsValidTimeSegment? atEnd = null;
        for (var index = 0; index < timeline.Count; index++)
        {
            var segment = timeline[index];
            if (segment.ValidFrom >= end)
                continue;

            atEnd = segment;
            var economicChange = index > 0 &&
                !SecurityTermsValidTime.EconomicallyEqual(timeline[index - 1].Definition, segment.Definition);
            if (economicChange && segment.ValidFrom > start)
                changedAt = segment.ValidFrom;
            if (segment.ValidTo <= start)
                continue;

            var from = segment.ValidFrom < start ? start : segment.ValidFrom;
            var to = segment.ValidTo is { } until && until < end ? until : end;
            incomplete |= from != cursor || to <= from || segment.SecurityId != securityId ||
                segment.Definition.SecurityId != securityId || segment.StreamVersion <= 0 ||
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
                    (economicChange || (index == 0 && segment.StreamVersion > 1));
                intervals.Add(new(from, to, [segment]));
            }

            cursor = to;
            previous = segment;
        }

        var validity = atEnd is null ? null : new SecurityAccountingTermsValidity(
            atEnd.StreamVersion, atEnd.ValidFrom, atEnd.ValidTo, changedAt);
        var change = incomplete || cursor != end ? AccrualChangeKind.IncompleteCoverage
            : correction ? AccrualChangeKind.RetroactiveCorrection
            : changedAt.HasValue ? AccrualChangeKind.ProspectiveAmendment
            : AccrualChangeKind.Unchanged;
        return new(validity, change, intervals);
    }
}
