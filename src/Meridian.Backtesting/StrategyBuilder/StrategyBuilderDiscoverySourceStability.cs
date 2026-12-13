using System.Globalization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>How a candidate's standing holds up when the same screen reads each stored source in turn.</summary>
public enum StrategyBuilderDiscoveryStability
{
    /// <summary>Two or more sources store its bars, and it is shortlisted under every one of them.</summary>
    ShortlistedUnderEverySource,

    /// <summary>Two or more sources store its bars, and it is shortlisted under none of them.</summary>
    ShortlistedUnderNoSource,

    /// <summary>Shortlisted under some sources and not under others: its standing depends on which source is read.</summary>
    DependsOnSource,

    /// <summary>Only one of the compared sources stores its bars, so its standing cannot be cross-checked.</summary>
    OneSourceOnly,

    /// <summary>None of the compared sources stores its bars up to the screen date.</summary>
    NotCovered
}

/// <summary>Asks whether a screen's shortlist depends on which provider's bars it reads.</summary>
/// <param name="Screen">The screen. Its bar source is ignored: every compared source is read in turn.</param>
/// <param name="Sources">Two to four sources to compare; every source storing the candidates' bars when omitted.</param>
public sealed record StrategyBuilderDiscoveryStabilityRequest(
    StrategyBuilderDiscoveryRequest? Screen,
    IReadOnlyList<string>? Sources = null);

/// <summary>A candidate's standing when the screen read one source.</summary>
/// <param name="Source">The source read.</param>
/// <param name="Covered">True when the source stores bars for the candidate up to the screen date.</param>
/// <param name="Status">Where it stood against the criteria under this source.</param>
/// <param name="Shortlisted">Whether it was shortlisted under this source.</param>
/// <param name="RankPosition">Its rank under this source, when shortlisted and ranked.</param>
public sealed record StrategyBuilderDiscoverySourceStanding(
    string Source,
    bool Covered,
    StrategyBuilderDiscoveryStatus Status,
    bool Shortlisted,
    int? RankPosition);

/// <summary>One candidate across the compared sources.</summary>
/// <param name="Symbol">Symbol screened.</param>
/// <param name="IdentityKey">Canonical identity, as in the screen.</param>
/// <param name="Stability">How its standing holds up across sources.</param>
/// <param name="Standings">Its standing under each compared source, in source order.</param>
/// <param name="Differences">Each criterion or rank that came out differently between covering sources, with the values read from each.</param>
public sealed record StrategyBuilderDiscoveryStabilityRow(
    string Symbol,
    string IdentityKey,
    StrategyBuilderDiscoveryStability Stability,
    IReadOnlyList<StrategyBuilderDiscoverySourceStanding> Standings,
    IReadOnlyList<string> Differences);

/// <summary>Result of checking a screen against every compared source.</summary>
/// <param name="AsOf">Date screened as of.</param>
/// <param name="CriteriaHash">Hash of the effective screen with no source chosen, so the check names exactly what it screened.</param>
/// <param name="Sources">Sources compared, in the order they were read.</param>
/// <param name="Rows">Candidates: source-dependent first, then the rest by symbol.</param>
/// <param name="StableShortlist">Identity keys shortlisted under every source that stores their bars, where at least two do.</param>
/// <param name="Complete">False when some candidate could not be read under some source.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the check could not run.</param>
public sealed record StrategyBuilderDiscoveryStabilityResponse(
    DateOnly AsOf,
    string CriteriaHash,
    IReadOnlyList<string> Sources,
    IReadOnlyList<StrategyBuilderDiscoveryStabilityRow>? Rows = null,
    IReadOnlyList<string>? StableShortlist = null,
    bool Complete = false,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);

/// <summary>
/// Cross-provider shortlist stability: runs one screen once per stored source and reports which
/// candidates' standing depends on the source read, with the criterion values behind each
/// difference.
/// </summary>
/// <remarks>
/// It never chooses a source. A candidate that qualifies under one provider and fails under another
/// is shown as source-dependent with both values, not resolved in either's favour; a candidate only
/// one source stores is shown as unchecked, not as stable.
/// </remarks>
public static class StrategyBuilderDiscoverySourceStability
{
    /// <summary>Most sources one check may compare: each is a full screen.</summary>
    public const int MaxSources = 4;

    /// <summary>
    /// The part of a complete check a research population keeps: each shortlisted member's
    /// standing across the sources, in rank order. A member the check did not list is recorded as
    /// not covered, never as stable.
    /// </summary>
    public static StrategyBuilderPopulationSourceCheck ForPopulation(StrategyBuilderDiscoveryStabilityResponse check, StrategyBuilderDiscoveryResponse screened)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(screened);
        var rows = (check.Rows ?? []).ToDictionary(row => (row.IdentityKey, row.Symbol));
        var members = (screened.Rows ?? []).Where(row => row.Shortlisted)
            .Select(row => rows.TryGetValue((row.IdentityKey, row.Symbol), out var found)
                ? new StrategyBuilderPopulationMemberStability(row.IdentityKey, row.Symbol, found.Stability, found.Differences)
                : new StrategyBuilderPopulationMemberStability(row.IdentityKey, row.Symbol, StrategyBuilderDiscoveryStability.NotCovered,
                    ["The cross-check did not screen this security, so its standing across sources is unknown."]))
            .ToArray();
        return new StrategyBuilderPopulationSourceCheck(check.AsOf, check.CriteriaHash, check.Sources, members, check.Warnings ?? []);
    }

    /// <summary>Screens <paramref name="request"/> once per source and compares the outcomes.</summary>
    /// <exception cref="OperationCanceledException">The check was cancelled; no partial result is returned.</exception>
    public static async Task<StrategyBuilderDiscoveryStabilityResponse> CheckAsync(
        StrategyBuilderDiscoveryService discovery, StrategyBuilderDiscoveryStabilityRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Screen is null)
            return new StrategyBuilderDiscoveryStabilityResponse(default, "", [], Error: "A screen is required.");

        var unsourced = request.Screen with { BarSource = null };
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Screen.BarSource))
            warnings.Add($"The screen's bar source ({request.Screen.BarSource.Trim()}) was set aside: every compared source is read in turn.");

        // The unsourced run fixes the universe and the date, and its rows say which sources store each candidate.
        var survey = await discovery.ScreenAsync(unsourced, ct).ConfigureAwait(false);
        if (survey.Rows is null)
            return new StrategyBuilderDiscoveryStabilityResponse(survey.AsOf, "", [], Error: survey.Error ?? "The screen could not run.");

        var asOf = survey.AsOf;
        var symbols = survey.Rows.Select(row => row.Symbol).ToArray();
        var effective = StrategyBuilderDiscoveryService.Effective(unsourced, asOf, symbols);
        var hash = StrategyBuilderDiscoveryService.Hash(effective);
        StrategyBuilderDiscoveryStabilityResponse Refuse(string error, IReadOnlyList<string>? found = null) =>
            new(asOf, hash, found ?? [], Error: error);

        var stored = survey.Rows.SelectMany(row => row.Quality.Sources)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        IReadOnlyList<string> sources;
        if (request.Sources is { Count: > 0 } listed)
        {
            sources = [.. listed.Where(source => !string.IsNullOrWhiteSpace(source)).Select(source => source.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (sources.Count is < 2 or > MaxSources)
                return Refuse($"Compare between 2 and {MaxSources} distinct sources.");
            var unknown = sources.Where(source => !stored.Contains(source, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (unknown.Length > 0)
                warnings.Add($"No candidate has bars from {string.Join(", ", unknown)} up to {asOf:yyyy-MM-dd}.");
        }
        else
        {
            if (stored.Length < 2)
                return Refuse(stored.Length == 0
                    ? "No candidate has stored bars up to the screen date, so there are no sources to compare."
                    : $"Every candidate's bars come from one source ({stored[0]}), so there is nothing to compare.", stored);
            if (stored.Length > MaxSources)
                return Refuse($"The candidates' bars come from {stored.Length} sources ({string.Join(", ", stored)}). Choose between 2 and {MaxSources} to compare.", stored);
            sources = stored;
        }

        var bySource = new List<(string Source, StrategyBuilderDiscoveryResponse Result)>(sources.Count);
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var result = await discovery.ScreenAsync(effective with { BarSource = source }, ct).ConfigureAwait(false);
            if (result.Rows is null)
                return Refuse(result.Error ?? $"The screen could not run on {source}.");
            bySource.Add((source, result));
        }

        ct.ThrowIfCancellationRequested();
        var rows = survey.Rows.Select(seed => Assess(seed, bySource)).ToArray();
        var ordered = rows
            .OrderBy(row => row.Stability == StrategyBuilderDiscoveryStability.DependsOnSource ? 0 : 1)
            .ThenBy(row => row.Symbol, StringComparer.Ordinal)
            .ThenBy(row => row.IdentityKey, StringComparer.Ordinal)
            .ToArray();

        var dependent = ordered.Count(row => row.Stability == StrategyBuilderDiscoveryStability.DependsOnSource);
        if (dependent > 0)
            warnings.Add($"{dependent} candidates are shortlisted under some sources and not others. Meridian does not choose between them: check the differing values before relying on either source.");
        var singleSource = ordered.Count(row => row.Stability == StrategyBuilderDiscoveryStability.OneSourceOnly);
        if (singleSource > 0)
            warnings.Add($"{singleSource} candidates are stored by only one of the compared sources, so their standing is not cross-checked.");
        var complete = bySource.All(item => item.Result.Complete) && survey.Complete;
        if (!complete)
            warnings.Add("Some candidates could not be read under some source, so the check is incomplete.");

        return new StrategyBuilderDiscoveryStabilityResponse(
            asOf, hash, sources, ordered,
            [.. ordered.Where(row => row.Stability == StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource).Select(row => row.IdentityKey)],
            complete, warnings);
    }

    private static StrategyBuilderDiscoveryStabilityRow Assess(
        StrategyBuilderDiscoveryRow seed, IReadOnlyList<(string Source, StrategyBuilderDiscoveryResponse Result)> bySource)
    {
        var readings = bySource
            .Select(item => (item.Source, Row: item.Result.Rows!.FirstOrDefault(row => row.Symbol == seed.Symbol)))
            .ToArray();
        var standings = readings.Select(item => item.Row is { } row
                ? new StrategyBuilderDiscoverySourceStanding(item.Source, row.Quality.Bars > 0, row.Status, row.Shortlisted, row.Rank.Position)
                : new StrategyBuilderDiscoverySourceStanding(item.Source, false, StrategyBuilderDiscoveryStatus.NoData, false, null))
            .ToArray();

        var covering = readings.Where(item => item.Row is { Quality.Bars: > 0 }).Select(item => (item.Source, Row: item.Row!)).ToArray();
        var stability = covering.Length switch
        {
            0 => StrategyBuilderDiscoveryStability.NotCovered,
            1 => StrategyBuilderDiscoveryStability.OneSourceOnly,
            _ when covering.All(item => item.Row.Shortlisted) => StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource,
            _ when covering.All(item => !item.Row.Shortlisted) => StrategyBuilderDiscoveryStability.ShortlistedUnderNoSource,
            _ => StrategyBuilderDiscoveryStability.DependsOnSource
        };

        var differences = new List<string>();
        if (covering.Length >= 2)
        {
            foreach (var criterion in covering[0].Row.Criteria)
            {
                var outcomes = covering
                    .Select(item => (item.Source, Result: item.Row.Criteria.FirstOrDefault(c => c.Criterion == criterion.Criterion)))
                    .Where(item => item.Result is not null)
                    .Select(item => (item.Source, Result: item.Result!))
                    .ToArray();
                var outcomeDiffers = outcomes.Select(item => item.Result.Outcome).Distinct().Count() > 1;
                var valueDiffers = outcomes.Select(item => item.Result.Value).Distinct().Count() > 1;
                if (outcomeDiffers || valueDiffers)
                {
                    differences.Add($"{criterion.Description}: {string.Join("; ", outcomes.Select(item => $"{item.Source} {Describe(item.Result)}"))}"
                        + (outcomeDiffers ? "." : " (same outcome, different values)."));
                }
            }

            var ranked = covering.Where(item => item.Row.Rank.Position is not null).ToArray();
            if (ranked.Length >= 2 && ranked.Select(item => item.Row.Rank.Position).Distinct().Count() > 1)
                differences.Add($"Rank: {string.Join("; ", ranked.Select(item => $"{item.Source} #{item.Row.Rank.Position}"))}.");
        }

        return new StrategyBuilderDiscoveryStabilityRow(seed.Symbol, seed.IdentityKey, stability, standings, differences);
    }

    private static string Describe(StrategyBuilderDiscoveryCriterionResult result) => result.Outcome switch
    {
        StrategyBuilderDiscoveryOutcome.Met => $"met ({Number(result.Value)})",
        StrategyBuilderDiscoveryOutcome.NotMet => $"not met ({Number(result.Value)})",
        _ => $"unknown ({result.Reason ?? "no value"})"
    };

    private static string Number(double? value) =>
        value is { } number ? number.ToString("0.######", CultureInfo.InvariantCulture) : "no value";
}
