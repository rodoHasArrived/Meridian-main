using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Workstation;

/// <summary>Exact instrument amounts and fractional factors. Decimal strings avoid browser rounding.</summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record SecurityInterestBasis(
    DateOnly Start,
    DateOnly End,
    decimal ReferencePrincipal,
    decimal UnroundedInterestAmount,
    decimal Factor,
    decimal FactorAfter);

/// <summary>Scheduled interest in a retained window. Empty segments provide no earning basis.</summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record SecurityWindowInterest(
    decimal Interest,
    IReadOnlyList<SecurityInterestBasis> Segments,
    bool HasUnsegmentedInterest);

/// <summary>Missing means the window was absent on that side. Never allocate across different windows.</summary>
public sealed record SecurityInterestChange(
    SecurityAccrualWindow Window,
    SecurityWindowInterest? Before,
    SecurityWindowInterest? After);

internal static class SecurityInterestComparison
{
    // Only validated rows enter this comparison. Preserve multiplicity, but ignore storage order.
    internal static SecurityInterestChange[] Compare(
        IReadOnlyList<StructuredCashFlowScheduleEntry>? before,
        IReadOnlyList<StructuredCashFlowScheduleEntry>? after)
    {
        var prior = ByWindow(before);
        var next = ByWindow(after);
        var changes = new List<SecurityInterestChange>();
        foreach (var window in prior.Keys.Union(next.Keys).OrderBy(w => w.Start).ThenBy(w => w.End))
        {
            var old = prior.GetValueOrDefault(window);
            var proposed = next.GetValueOrDefault(window);
            // A standalone principal payment has no interest interval to explain.
            if (window is { Start: null, End: null } && (old ?? proposed)?.Interest == 0m
                && (old is null || proposed is null))
                continue;
            if (old is null || proposed is null || old.Interest != proposed.Interest
                || old.HasUnsegmentedInterest != proposed.HasUnsegmentedInterest
                || !old.Segments.SequenceEqual(proposed.Segments))
                changes.Add(new(window, old, proposed));
        }
        return changes.ToArray();
    }

    internal static SecurityAccrualWindow Window(StructuredCashFlowScheduleEntry row)
        => new(row.InterestAccrualStart, row.InterestAccrualEnd);

    private static Dictionary<SecurityAccrualWindow, SecurityWindowInterest> ByWindow(
        IReadOnlyList<StructuredCashFlowScheduleEntry>? rows)
        => (rows ?? []).GroupBy(Window).ToDictionary(group => group.Key,
            group => new SecurityWindowInterest(
                group.Sum(row => row.InterestAmount),
                group.SelectMany(row => row.InterestSegments ?? [])
                    .OrderBy(s => s.Start).ThenBy(s => s.End).ThenBy(s => s.ReferencePrincipal)
                    .ThenBy(s => s.UnroundedInterestAmount).ThenBy(s => s.Factor).ThenBy(s => s.FactorAfter)
                    .Select(s => new SecurityInterestBasis(s.Start, s.End, s.ReferencePrincipal,
                        s.UnroundedInterestAmount, s.Factor, s.FactorAfter!.Value)).ToArray(),
                group.Any(row => row.InterestAmount != 0m && row.InterestSegments is null)));
}
