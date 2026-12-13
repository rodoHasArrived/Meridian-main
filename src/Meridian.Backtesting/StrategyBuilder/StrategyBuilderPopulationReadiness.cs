using System.Globalization;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Whether a population member's stored history can support research over a chosen window.</summary>
public enum StrategyBuilderReadinessVerdict
{
    /// <summary>Every check passed.</summary>
    Ready,

    /// <summary>Usable, but a check found something that limits what a result over the window can show.</summary>
    Limited,

    /// <summary>The stored history cannot support the window; a backtest of the member would not test what was asked.</summary>
    NotReady
}

/// <summary>What one readiness finding does to the member's verdict.</summary>
public enum StrategyBuilderReadinessEffect
{
    /// <summary>Recorded for the reader; the verdict is unchanged.</summary>
    Note,

    /// <summary>Makes the member at best <see cref="StrategyBuilderReadinessVerdict.Limited"/>.</summary>
    Limits,

    /// <summary>Makes the member <see cref="StrategyBuilderReadinessVerdict.NotReady"/>.</summary>
    Blocks
}

/// <summary>Asks whether each member of a frozen population has stored history for a research window.</summary>
/// <param name="From">First day of the window.</param>
/// <param name="To">Last day of the window; not after today.</param>
/// <param name="WarmupBars">Stored bars needed before <paramref name="From"/>, e.g. 200 for a 200-day average that must be formed on the first day.</param>
/// <param name="PriceBasis">Declared basis the research reads. Strategy Builder backtests replay as-traded bars, so as-traded is the default.</param>
/// <param name="BarSource">The one source the research reads; required when a member's bars come from more than one.</param>
/// <param name="EdgeToleranceDays">Calendar days the first bar may follow <paramref name="From"/>, and the last bar precede <paramref name="To"/>, before the history counts as not covering the window.</param>
/// <param name="MinSessionCoverage">Share of the reference sessions a member must have a bar on, below which it is limited.</param>
/// <param name="MaxGapDays">Calendar days between consecutive bars above which a gap limits the member.</param>
public sealed record StrategyBuilderPopulationReadinessRequest(
    DateOnly From,
    DateOnly To,
    int WarmupBars = 0,
    StrategyBuilderDiscoveryPriceBasis PriceBasis = StrategyBuilderDiscoveryPriceBasis.AsTraded,
    string? BarSource = null,
    int EdgeToleranceDays = 7,
    double MinSessionCoverage = 0.95,
    int MaxGapDays = 10);

/// <summary>One readiness finding for one member.</summary>
/// <param name="Code">Stable code, e.g. <c>StartsLate</c>.</param>
/// <param name="Effect">What it does to the verdict.</param>
/// <param name="Detail">The finding in words, with the dates and counts behind it.</param>
public sealed record StrategyBuilderReadinessFinding(string Code, StrategyBuilderReadinessEffect Effect, string Detail);

/// <summary>One member's readiness for the window.</summary>
/// <param name="IdentityKey">Canonical identity frozen with the population.</param>
/// <param name="Symbol">Symbol frozen with the population.</param>
/// <param name="SecurityId">Security Master id frozen with the population.</param>
/// <param name="Verdict">Ready, limited or not ready.</param>
/// <param name="Findings">Every finding, most severe first.</param>
/// <param name="FirstBar">First stored bar in the window.</param>
/// <param name="LastBar">Last stored bar in the window.</param>
/// <param name="BarsInWindow">Stored bars in the window.</param>
/// <param name="WarmupBarsAvailable">Consecutive stored bars of the requested basis immediately before the window.</param>
/// <param name="SessionCoverage">Share of the reference sessions with a bar; null when it could not be judged.</param>
/// <param name="LongestGapDays">Most calendar days between consecutive bars in the window; null with fewer than two bars.</param>
/// <param name="Sources">Sources of the bars stored up to the end of the window.</param>
/// <param name="PriceBases">Declared bases of the bars read.</param>
public sealed record StrategyBuilderPopulationMemberReadiness(
    string IdentityKey,
    string Symbol,
    Guid? SecurityId,
    StrategyBuilderReadinessVerdict Verdict,
    IReadOnlyList<StrategyBuilderReadinessFinding> Findings,
    DateOnly? FirstBar,
    DateOnly? LastBar,
    int BarsInWindow,
    int WarmupBarsAvailable,
    double? SessionCoverage,
    int? LongestGapDays,
    IReadOnlyList<string> Sources,
    IReadOnlyList<HistoricalPriceBasis> PriceBases);

/// <summary>Result of a readiness check.</summary>
/// <param name="PopulationId">The population checked.</param>
/// <param name="ContentHash">Its content hash, so the check names exactly which population it read.</param>
/// <param name="Request">The effective request.</param>
/// <param name="ReferenceSessions">Dates in the window on which any member has a bar from the chosen basis and source; what coverage is measured against.</param>
/// <param name="Members">One entry per member, in population order.</param>
/// <param name="Ready">Members ready.</param>
/// <param name="Limited">Members limited.</param>
/// <param name="NotReady">Members not ready.</param>
/// <param name="Complete">False when some member's bars could not be read; those members are not ready, not ready-by-default.</param>
/// <param name="Warnings">Things to know about the window as a whole.</param>
/// <param name="Limitations">What the check cannot establish.</param>
/// <param name="Error">Why the check could not run.</param>
public sealed record StrategyBuilderPopulationReadinessResponse(
    string PopulationId,
    string ContentHash,
    StrategyBuilderPopulationReadinessRequest Request,
    int ReferenceSessions = 0,
    IReadOnlyList<StrategyBuilderPopulationMemberReadiness>? Members = null,
    int Ready = 0,
    int Limited = 0,
    int NotReady = 0,
    bool Complete = false,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? Limitations = null,
    string? Error = null);

/// <summary>
/// Checks, member by member, whether a frozen research population's stored history supports a
/// research window before anything is backtested: the frozen security still answers to the symbol
/// across the window, bars of the asked-for basis and source exist, they cover both ends of the
/// window and enough warm-up before it, and they have no long gaps.
/// </summary>
/// <remarks>
/// Read-only. The population is not changed and nothing is substituted: a member without the
/// asked-for basis or source is not ready rather than read from another. A member whose bars cannot
/// be read is not ready and makes the result incomplete, so a failed read never looks like a pass.
/// </remarks>
public static class StrategyBuilderPopulationReadiness
{
    /// <summary>Longest window that can be checked, in calendar years.</summary>
    public const int MaxWindowYears = 30;

    /// <summary>
    /// Checks every member of <paramref name="population"/> against <paramref name="request"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException">The check was cancelled; no partial result is returned.</exception>
    public static async Task<StrategyBuilderPopulationReadinessResponse> CheckAsync(
        StrategyBuilderDiscoveryService discovery,
        StrategyBuilderResearchPopulation population,
        StrategyBuilderPopulationReadinessRequest request,
        DateOnly today,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(population);
        ArgumentNullException.ThrowIfNull(request);
        var effective = request with { BarSource = string.IsNullOrWhiteSpace(request.BarSource) ? null : request.BarSource.Trim() };
        StrategyBuilderPopulationReadinessResponse Refuse(string error) =>
            new(population.PopulationId, population.ContentHash, effective, Error: error);

        if (Validate(effective, today) is { } invalid)
            return Refuse(invalid);

        // Read every member first: coverage is judged against the sessions the members share.
        var loaded = new List<(StrategyBuilderPopulationMember Member, StrategyBuilderDiscoveryService.History History, List<StrategyBuilderReadinessFinding> Identity)>();
        foreach (var member in population.Members)
        {
            ct.ThrowIfCancellationRequested();
            var identity = await IdentityFindingsAsync(discovery, member, effective, ct).ConfigureAwait(false);
            var history = await discovery.LoadAsync(member.Symbol, effective.To, effective.PriceBasis, effective.BarSource, int.MaxValue, ct, replayFrom: effective.From, warmupBars: effective.WarmupBars).ConfigureAwait(false);
            loaded.Add((member, history, identity));
        }

        ct.ThrowIfCancellationRequested();
        var reference = loaded
            .Where(item => item.History.PriceProblem is null)
            .SelectMany(item => item.History.Bars)
            .Select(bar => bar.Date)
            .Where(date => date >= effective.From && date <= effective.To)
            .ToHashSet();
        var usableMembers = loaded.Count(item => item.History.PriceProblem is null && item.History.Bars.Any(bar => bar.Date >= effective.From));

        var members = loaded.Select(item => Assess(item.Member, item.History, item.Identity, effective, reference, usableMembers)).ToArray();
        var unreadable = loaded.Count(item => IsUnreadable(item.History));

        var warnings = new List<string>();
        if (population.Screen.AsOf is { } selectedAsOf && effective.From <= selectedAsOf)
        {
            warnings.Add($"The window starts on or before {selectedAsOf:yyyy-MM-dd}, the date the population was selected as of. " +
                "A backtest over it re-tests the period that chose the members, so its results flatter them; start after that date for an out-of-sample test.");
        }

        if (unreadable > 0)
            warnings.Add($"{unreadable} of {members.Length} members' bars could not be read, so this check is incomplete; those members are not ready.");
        if (usableMembers < 2)
            warnings.Add("Fewer than two members have usable bars in the window, so session coverage could not be compared across members and is not judged.");

        var limitations = new List<string>
        {
            "Coverage is measured against the dates on which any member has a bar, not against an exchange calendar: a session no member has is not counted as missing.",
            "Readiness concerns stored history only. It does not say whether a strategy suits an instrument, and it is not an investment recommendation."
        };
        if (effective.WarmupBars > 0)
            limitations.Add("The warm-up check measures available history only. Replay starts at the requested date with cold indicators and does not feed earlier bars to the strategy.");
        if (effective.PriceBasis == StrategyBuilderDiscoveryPriceBasis.AsTraded)
            limitations.Add("As-traded bars show a split as a price fall unless the backtest applies Security Master corporate actions.");

        return new StrategyBuilderPopulationReadinessResponse(
            population.PopulationId,
            population.ContentHash,
            effective,
            reference.Count,
            members,
            members.Count(m => m.Verdict == StrategyBuilderReadinessVerdict.Ready),
            members.Count(m => m.Verdict == StrategyBuilderReadinessVerdict.Limited),
            members.Count(m => m.Verdict == StrategyBuilderReadinessVerdict.NotReady),
            unreadable == 0,
            warnings,
            limitations);
    }

    private static string? Validate(StrategyBuilderPopulationReadinessRequest request, DateOnly today)
    {
        if (request.To < request.From)
            return "The window must end on or after the day it starts.";
        if (request.To > today)
            return $"The window ends after today ({today:yyyy-MM-dd}); history that does not exist yet cannot be checked.";
        if (request.From.AddYears(MaxWindowYears) < request.To)
            return $"The window may span at most {MaxWindowYears} years.";
        if (request.WarmupBars is < 0 or > StrategyBuilderDiscoveryMetrics.MaxWindow)
            return $"Warm-up bars must be between 0 and {StrategyBuilderDiscoveryMetrics.MaxWindow}.";
        if (!Enum.IsDefined(request.PriceBasis))
            return "Unknown price basis.";
        if (request.EdgeToleranceDays is < 0 or > 31)
            return "Edge tolerance must be between 0 and 31 calendar days.";
        if (double.IsNaN(request.MinSessionCoverage) || request.MinSessionCoverage is < 0d or > 1d)
            return "Minimum session coverage must be a fraction between 0 and 1.";
        if (request.MaxGapDays is < 1 or > 366)
            return "The longest allowed gap must be between 1 and 366 calendar days.";
        return null;
    }

    private static async Task<List<StrategyBuilderReadinessFinding>> IdentityFindingsAsync(
        StrategyBuilderDiscoveryService discovery, StrategyBuilderPopulationMember member, StrategyBuilderPopulationReadinessRequest request, CancellationToken ct)
    {
        var findings = new List<StrategyBuilderReadinessFinding>();
        if (member.SecurityId is not { } selected)
        {
            findings.Add(new("IdentityByTickerOnly", StrategyBuilderReadinessEffect.Limits,
                $"{member.Symbol} was frozen without a Security Master id, so nothing confirms it names the same instrument across the window."));
            return findings;
        }

        foreach (var date in new[] { request.From, request.To }.Distinct())
        {
            var card = await discovery.ResolveAsync(member.Symbol, date, ct).ConfigureAwait(false);
            if (card?.SecurityId == selected)
                continue;
            findings.Add(card is null
                ? new("IdentityUnconfirmed", StrategyBuilderReadinessEffect.Blocks,
                    $"{member.Symbol} does not name a Security Master security on {date:yyyy-MM-dd}, so the selected security cannot be confirmed there.")
                : new("IdentityChanged", StrategyBuilderReadinessEffect.Blocks,
                    $"{member.Symbol} names a different security ({card.DisplayName}) on {date:yyyy-MM-dd} than the one selected; its bars would describe another instrument."));
        }

        return findings;
    }

    private static bool IsUnreadable(StrategyBuilderDiscoveryService.History history) =>
        history.Bars.Count == 0 && history.Quality.Findings.Any(f => f.StartsWith("Could not read", StringComparison.Ordinal));

    private static StrategyBuilderPopulationMemberReadiness Assess(
        StrategyBuilderPopulationMember member,
        StrategyBuilderDiscoveryService.History history,
        List<StrategyBuilderReadinessFinding> identity,
        StrategyBuilderPopulationReadinessRequest request,
        HashSet<DateOnly> reference,
        int usableMembers)
    {
        var findings = new List<StrategyBuilderReadinessFinding>(identity);
        var quality = history.Quality;
        // Bars of another basis are never counted towards the asked-for one.
        var usable = history.PriceProblem is null ? history.Bars : [];
        var inWindow = usable.Where(bar => bar.Date >= request.From && bar.Date <= request.To).ToArray();
        var warmup = history.WarmupBarsAvailable;
        double? coverage = null;
        int? longestGap = null;

        if (history.Bars.Count == 0)
        {
            var finding = quality.Findings.FirstOrDefault() ?? "No daily bars are stored.";
            var code = IsUnreadable(history) ? "Unreadable"
                : finding.StartsWith("Bars come from", StringComparison.Ordinal) ? "SourceNotChosen"
                : finding.StartsWith("No bars from", StringComparison.Ordinal) ? "SourceMissing"
                : "NoBars";
            findings.Add(new(code, StrategyBuilderReadinessEffect.Blocks, finding));
        }
        else if (history.PriceProblem is { } basisProblem)
        {
            findings.Add(new("PriceBasisMismatch", StrategyBuilderReadinessEffect.Blocks, basisProblem));
        }
        else if (inWindow.Length == 0)
        {
            findings.Add(new("NoBarsInWindow", StrategyBuilderReadinessEffect.Blocks,
                $"No bars are stored between {request.From:yyyy-MM-dd} and {request.To:yyyy-MM-dd}; the latest stored bar is {history.Bars[^1].Date:yyyy-MM-dd}."));
        }
        else
        {
            var startGap = inWindow[0].Date.DayNumber - request.From.DayNumber;
            if (startGap > request.EdgeToleranceDays)
            {
                findings.Add(new("StartsLate", StrategyBuilderReadinessEffect.Blocks,
                    $"The first bar in the window is {inWindow[0].Date:yyyy-MM-dd}, {startGap} days after it starts (at most {request.EdgeToleranceDays} allowed). " +
                    "A result would cover a shorter period than the other members' and is not comparable with them."));
            }

            var endGap = request.To.DayNumber - inWindow[^1].Date.DayNumber;
            if (endGap > request.EdgeToleranceDays)
            {
                findings.Add(new("EndsEarly", StrategyBuilderReadinessEffect.Blocks,
                    $"The last bar in the window is {inWindow[^1].Date:yyyy-MM-dd}, {endGap} days before it ends (at most {request.EdgeToleranceDays} allowed). " +
                    "The stored history stops before the window does: it may be stale, or the instrument may have stopped trading."));
            }

            if (warmup < request.WarmupBars)
            {
                findings.Add(new("InsufficientWarmup", StrategyBuilderReadinessEffect.Blocks,
                    $"{warmup.ToString(CultureInfo.InvariantCulture)} bars are stored before {request.From:yyyy-MM-dd}; {request.WarmupBars.ToString(CultureInfo.InvariantCulture)} were requested for the history check."));
            }

            if (inWindow.Length >= 2)
            {
                var gapAt = 0;
                longestGap = 0;
                for (var i = 1; i < inWindow.Length; i++)
                {
                    var gap = inWindow[i].Date.DayNumber - inWindow[i - 1].Date.DayNumber;
                    if (gap > longestGap)
                    {
                        longestGap = gap;
                        gapAt = i;
                    }
                }

                if (longestGap > request.MaxGapDays)
                {
                    findings.Add(new("LongGap", StrategyBuilderReadinessEffect.Limits,
                        $"No bar is stored between {inWindow[gapAt - 1].Date:yyyy-MM-dd} and {inWindow[gapAt].Date:yyyy-MM-dd} ({longestGap} days, more than the {request.MaxGapDays} allowed). " +
                        "A backtest steps over the gap as if nothing happened in it."));
                }
            }

            if (usableMembers >= 2 && reference.Count > 0)
            {
                var spanned = reference.Count(date => date >= inWindow[0].Date && date <= inWindow[^1].Date);
                var covered = inWindow.Count(bar => reference.Contains(bar.Date));
                coverage = (double)covered / reference.Count;
                if (coverage < request.MinSessionCoverage)
                {
                    var missingInside = spanned - covered;
                    findings.Add(new("LowSessionCoverage", StrategyBuilderReadinessEffect.Limits,
                        $"Bars on {covered} of the {reference.Count} sessions on which any member has a bar in the window ({coverage.Value:P1}, below {request.MinSessionCoverage:P0})" +
                        (missingInside > 0 ? $"; {missingInside} of them fall inside its own first and last bar." : ".")));
                }
            }
        }

        if (quality.RevisedSessions > 0)
        {
            findings.Add(new("RevisedSessions", StrategyBuilderReadinessEffect.Note,
                $"{quality.RevisedSessions} sessions were stored more than once by the same source; coverage counts each session once, but replay reads every stored revision in the window."));
        }

        var verdict = findings.Any(f => f.Effect == StrategyBuilderReadinessEffect.Blocks) ? StrategyBuilderReadinessVerdict.NotReady
            : findings.Any(f => f.Effect == StrategyBuilderReadinessEffect.Limits) ? StrategyBuilderReadinessVerdict.Limited
            : StrategyBuilderReadinessVerdict.Ready;

        return new StrategyBuilderPopulationMemberReadiness(
            member.IdentityKey,
            member.Symbol,
            member.SecurityId,
            verdict,
            [.. findings.OrderByDescending(f => f.Effect)],
            inWindow.Length > 0 ? inWindow[0].Date : null,
            inWindow.Length > 0 ? inWindow[^1].Date : null,
            inWindow.Length,
            warmup,
            coverage,
            longestGap,
            quality.Sources,
            quality.PriceBases);
    }
}
