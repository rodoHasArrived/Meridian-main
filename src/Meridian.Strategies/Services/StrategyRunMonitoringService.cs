using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Comparison = Meridian.Contracts.Workstation.StrategyRunResearchComparisonTokens;
using Drafts = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Strategies.Services;

/// <summary>
/// Reads a paper or live run while it runs: what its retained observations say it did, beside the
/// backtest it descends from and the loss tolerance it was approved under, and whether the trading
/// engine is still running it.
/// </summary>
/// <remarks>
/// Derived on each read from retained observations; it keeps no state. It pauses, stops, cancels
/// and approves nothing, and no order check or promotion reads it. The pause a deployment draft can
/// ask for is made by <see cref="StrategyLossTolerancePauseWorker"/>, from this reading.
/// </remarks>
public sealed class StrategyRunMonitoringService(
    IStrategyRepository repository,
    IStrategyRunObservationStore store,
    StrategyDeploymentDraftService? drafts = null,
    IStrategyRunActivitySource? activity = null,
    TimeProvider? timeProvider = null)
{
    /// <summary>The most observations a reading lists. The figures always use all of them.</summary>
    public const int MaxListedObservations = 30;

    /// <summary>
    /// Whole weekdays without a sign of the run after which it is reported. One is not enough: a
    /// day is closed by the first event of the next, and an exchange holiday passes one weekday.
    /// </summary>
    public const int SilentWeekdays = 2;

    public const string Method =
        "run-monitoring/2. The trading engine retains an observation when an activation begins, at each day close and " +
        "when the activation ends. Counts and traded amounts are added across activations. Rates divide by the weekdays " +
        "(Monday to Friday, holidays and paused days not removed) on which an activation was open. The measures and ranges are those " +
        "of the comparison of an ended run with research. Drawdown is the largest fall between day closes; a " +
        "fall during a day is not measured. A day is closed, and its equity priced, when " +
        "the first market event of a later date arrives. After a restart the engine continues " +
        "the run's own book from its journal when every earlier activation ended in order with no open order and the journal agrees " +
        "with the last observation. Otherwise it values the run without the holdings it already had, so drawdown is read only while each " +
        "earlier activation ended with no open position either, and none is missing from the record. A return is shown only for a run " +
        "with one activation, or whose later activations all continued its book. Readings do not identify a cause and are not a statistical test.";

    public const string AuthorityStatement =
        "Reading the run pauses, stops and cancels nothing, changes no limit, and is not read by order checks or " +
        "promotions. Only a run whose cited draft asks for a pause is paused when its loss tolerance is passed. The figures are the trading engine's, not reconciled ledger balances.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly StrategyRunResearchComparisonService _comparisons = new(repository);

    /// <summary>
    /// The run as it reads now, or at <paramref name="asOf"/> from the observations retained by
    /// then. Null when the run is not visible or is a backtest.
    /// </summary>
    public async Task<StrategyRunMonitoringDto?> GetAsync(
        string runId, StrategyRunReadScope? scope, DateTimeOffset? asOf = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var run = await repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        return run is null || run.RunType == RunType.Backtest
            ? null
            : await ReadAsync(run, scope, asOf, ct).ConfigureAwait(false);
    }

    /// <summary>The reading of a paper or live run the caller has already been given.</summary>
    internal async Task<StrategyRunMonitoringDto> ReadAsync(
        StrategyRunEntry run, StrategyRunReadScope? scope, DateTimeOffset? asOf, CancellationToken ct)
    {
        var readScope = scope ?? StrategyRunRepositoryVisibility.RetainedScopeOf(run);
        var now = asOf ?? _time.GetUtcNow();
        var load = await store.LoadAsync(run.RunId, ct).ConfigureAwait(false);
        var observations = load.Observations.Where(observation => observation.ObservedAt <= now).ToArray();
        var research = await _comparisons.FindResearchParentAsync(run, readScope, ct).ConfigureAwait(false);
        var deployment = drafts is null ? null : await drafts.GetForRunAsync(run.RunId, readScope, ct).ConfigureAwait(false);
        var cited = deployment?.ApprovedUnder;
        // Only the reading for now may use what the run has accepted since.
        var acceptedFall = asOf is null || run.LifecycleEventAtUtc <= now ? AcceptedFall(run) : null;

        var reading = Evaluate(observations, research, cited, acceptedFall);
        var activityReading = ReadActivity(run, readNow: asOf is null, now);
        var findings = new List<StrategyRunMonitoringFindingDto>();
        // The run record holds only its latest state, so for an earlier moment what was done is not known.
        var handling = DescribeHandling(run, reading.Tolerance, activityReading, asOf is null || run.LifecycleEventAtUtc <= now);
        findings.AddRange(DateFindings(reading.Findings, observations, research, cited, acceptedFall)
            .Select(finding => finding.Code == Tokens.FindingLossToleranceExceeded
                ? finding with { Detail = $"{finding.Detail} {handling}" }
                : finding));
        if (deployment is { ApprovalUnreadable: true } && activityReading.Status != Tokens.ActivityEnded)
        {
            findings.Add(new StrategyRunMonitoringFindingDto(
                Tokens.FindingApprovalUnreadable,
                Tokens.SeverityReview,
                "What the run was approved under cannot be read, so no loss tolerance is applied to it.",
                $"{string.Join(" ", deployment.Notes)} If its draft asked for a pause, the run would not be paused."));
        }

        findings.AddRange(OperationalFindings(run, observations, load.UnreadableLines, activityReading, asOf is null, now));
        findings.AddRange(Notes(reading, observations, research, cited));

        var ordered = findings.OrderBy(static finding => SeverityRank(finding.Severity)).ToArray();
        return new StrategyRunMonitoringDto(
            run.RunId,
            run.RunType.ToString(),
            run.StrategyId,
            run.StrategyName,
            now,
            activityReading,
            Summarize(reading, ordered),
            ordered,
            research?.RunId,
            research?.StrategyArtifactId is null || run.StrategyArtifactId is null
                ? null
                : string.Equals(run.StrategyArtifactId, research.StrategyArtifactId, StringComparison.Ordinal),
            reading.Figures is null ? null : StrategyRunResearchComparisonService.InterimWindow(reading.Figures),
            reading.Comparison?.Research,
            reading.Comparison?.Measures ?? [],
            reading.Tolerance,
            [.. observations.Reverse().Take(MaxListedObservations)],
            observations.Length,
            load.UnreadableLines,
            Method,
            AuthorityStatement);
    }

    /// <summary>Whether a finding asks for a person: an exceeded limit, or something to look at.</summary>
    internal static bool AsksForAttention(StrategyRunMonitoringFindingDto finding) =>
        finding.Severity is Tokens.SeverityAct or Tokens.SeverityReview;

    private static int SeverityRank(string severity) => severity switch
    {
        Tokens.SeverityAct => 0,
        Tokens.SeverityReview => 1,
        _ => 2
    };

    /// <summary>What a set of observations shows. A function of its arguments, so an earlier moment can be read again.</summary>
    private static Reading Evaluate(
        IReadOnlyList<StrategyRunObservationDto> observations,
        StrategyRunEntry? research,
        StrategyRunApprovedDeploymentDto? cited,
        decimal? acceptedFall)
    {
        var findings = new List<StrategyRunMonitoringFindingDto>();
        // Observations are cumulative within an activation, so the last of each carries its totals.
        var activations = observations
            .GroupBy(static observation => observation.ActivationId, StringComparer.Ordinal)
            .Select(static group => group.OrderBy(static observation => observation.Sequence).Last())
            .OrderBy(static observation => observation.ActivationStartedAt)
            .ToArray();
        var worked = activations.Where(static last => last.EventsProcessed > 0 || last.FillCount > 0).ToArray();
        var wholeAccount = activations.Any(static last => last.DescribesWholeAccount);
        var fall = MeasureFall(observations, activations, wholeAccount);

        StrategyRunInterimFigures? figures = null;
        StrategyRunInterimComparison? comparison = null;
        if (worked.Length > 0)
        {
            var researchFall = research is null ? null : StrategyRunResearchComparisonService.ReadRetainedFigures(research)?.MaxDrawdownFraction;
            figures = new StrategyRunInterimFigures(
                worked.Min(static last => DateOnly.FromDateTime(last.ActivationStartedAt.UtcDateTime)),
                worked.Max(static last => last.SessionDate),
                CountActiveWeekdays(worked),
                worked[0].StartingCapital,
                worked.Sum(static last => last.FillCount),
                worked.Sum(static last => last.TradedNotional),
                worked.Sum(static last => last.FillPrincipal),
                worked.Sum(static last => last.Commissions),
                worked.Sum(static last => last.FillsWithReportedCommission),
                activations[0] is { DescribesWholeAccount: false, ResumesRun: false, StartingCapital: > 0m } first && EveryRestartContinued(activations)
                    ? activations.Sum(static last => last.Equity - last.StartingCapital) / first.StartingCapital
                    : null,
                // An incompletely measured fall is a lower bound: it can show that a limit was
                // passed and cannot show that it was not.
                fall is { } measured && (measured.Complete || measured.Fraction > researchFall) ? measured.Fraction : null);
            comparison = research is null ? null : StrategyRunResearchComparisonService.CompareInterim(research, figures);
            if (comparison is not null && !wholeAccount)
                comparison = comparison with { Measures = [.. comparison.Measures.Select(measure => ExplainRestart(measure, activations))] };
        }

        foreach (var measure in comparison?.Measures ?? [])
        {
            if (measure.Reading is Comparison.ReadingAbove or Comparison.ReadingBelow)
            {
                findings.Add(new StrategyRunMonitoringFindingDto(
                    Tokens.FindingOutsideResearchPrefix + measure.Code,
                    Tokens.SeverityReview,
                    $"{measure.Label} is {(measure.Reading == Comparison.ReadingAbove ? "above" : "below")} its range from research.",
                    measure.Detail));
            }
        }

        var tolerance = ReadTolerance(cited, activations, fall);
        if (tolerance.Exceeded == true)
        {
            findings.Add(new StrategyRunMonitoringFindingDto(
                Tokens.FindingLossToleranceExceeded,
                Tokens.SeverityAct,
                "The run has fallen further than the loss tolerance it was approved under.",
                string.Create(CultureInfo.InvariantCulture,
                    $"The largest fall between day closes is {tolerance.MaxDrawdown:0.00} and draft {tolerance.DraftId} revision {tolerance.DraftRevision} states {tolerance.LossTolerance:0.00}{(tolerance.Currency is null ? "" : " " + tolerance.Currency)}.")));
        }

        // A fall already accepted hides behind it any later one that cannot be measured.
        if (tolerance.OnExceeded == Drafts.LossToleranceActionPause && activations.Length > 0 && fall is not { Complete: true } &&
            (tolerance.Exceeded is null || acceptedFall >= tolerance.MaxDrawdown))
        {
            findings.Add(new StrategyRunMonitoringFindingDto(
                Tokens.FindingPauseCannotAct,
                Tokens.SeverityReview,
                "The run would not be paused for a further loss, because its fall cannot be measured.",
                WhyUnmeasured(wholeAccount, activations)));
        }

        if (activations.Length > 0 && activations[^1] is { OrdersPlaced: > 0, FillCount: 0 } latest &&
            latest.OrdersRefused >= latest.OrdersPlaced)
        {
            findings.Add(new StrategyRunMonitoringFindingDto(
                Tokens.FindingOrdersAllRefused,
                Tokens.SeverityReview,
                "Every order of the current activation was refused.",
                string.Create(CultureInfo.InvariantCulture,
                    $"{latest.OrdersPlaced} order(s) were placed since {latest.ActivationStartedAt:yyyy-MM-dd} and none was accepted. The run is evaluating and cannot trade.")));
        }

        return new Reading(activations, figures, comparison, tolerance, wholeAccount, findings);
    }

    /// <summary>The comparison explains a figure an ended run lacks; a restarted run lacks it for another reason.</summary>
    private static StrategyRunBehaviourMeasureDto ExplainRestart(
        StrategyRunBehaviourMeasureDto measure, IReadOnlyList<StrategyRunObservationDto> activations) =>
        measure switch
        {
            { Code: "max-drawdown", Research: not null, Observed: null } => measure with
            {
                Detail = "Observed: the run was restarted with open positions or orders, did not end in order, or has an activation with no observation, so its later equity leaves holdings out and the fall is not measured." + DescribeGap(activations)
            },
            { Code: "return-per-day", Observed: null } => measure with
            {
                Detail = "Observed: a return is shown only for a run with one activation, or whose book was continued at every restart." + DescribeGap(activations)
            },
            _ => measure
        };

    /// <summary>
    /// The run's largest fall between day closes. An activation begins with its own starting
    /// equity, so each later one is read from where the run's result stood when the previous one
    /// ended; losses spread over restarts add up. That holds only while every earlier activation
    /// ended in order with no position and no open order, and none is missing from the record: the engine values a resumed run without
    /// what it already held or had working, unless it continued the run's book. Past that point the fall is a lower bound. Null when
    /// nothing can be measured.
    /// </summary>
    private static Fall? MeasureFall(
        IReadOnlyList<StrategyRunObservationDto> observations,
        IReadOnlyList<StrategyRunObservationDto> activations,
        bool wholeAccount)
    {
        if (wholeAccount || activations.Count == 0 || activations[0].ResumesRun ||
            activations[0].PreviousActivationId is not null)
            return null;

        decimal amount = 0m, fraction = 0m;
        var opening = activations[0].StartingCapital;
        var peak = opening;
        for (var index = 0; index < activations.Count; index++)
        {
            var last = activations[index];
            // An activation the run record names and nothing observed could have lost anything.
            if (index > 0 && !activations.Take(index).Any(earlier =>
                string.Equals(earlier.ActivationId, last.PreviousActivationId, StringComparison.Ordinal)))
                return new Fall(amount, fraction, Complete: false);

            // The session's own figure stands even when a day's observation was not written. One that
            // continued the run's book measured the fall over the whole run, so it stands alone.
            amount = last.ContinuesRunBook ? last.MaxDrawdown : Math.Max(amount, last.MaxDrawdown);
            fraction = last.ContinuesRunBook ? last.MaxDrawdownFraction : Math.Max(fraction, last.MaxDrawdownFraction);
            foreach (var observation in observations
                .Where(observation => string.Equals(observation.ActivationId, last.ActivationId, StringComparison.Ordinal))
                .OrderBy(static observation => observation.Sequence))
            {
                var equity = opening + (observation.Equity - observation.StartingCapital);
                // Neither the opening equity nor that at a stop within a day is a day close. The next
                // activation, which continues the book, counts the latter if the day closes there.
                if (last.ContinuesRunBook && observation.Kind == Tokens.ObservationOpened ||
                    observation.Kind == Tokens.ObservationEnded && index + 1 < activations.Count && activations[index + 1].ContinuesRunBook)
                    continue;
                peak = Math.Max(peak, equity);
                amount = Math.Max(amount, peak - equity);
                if (peak > 0m)
                    fraction = Math.Max(fraction, (peak - equity) / peak);
            }

            opening += last.Equity - last.StartingCapital;
            var hasLater = index < activations.Count - 1;
            if (hasLater && !activations[index + 1].ContinuesRunBook && (last.Kind != Tokens.ObservationEnded || last.OpenPositions > 0 ||
                last.OrdersWorking > 0 || last.OrdersAwaitingApproval > 0))
                return new Fall(amount, fraction, Complete: false);
        }

        return new Fall(amount, fraction, Complete: true);
    }

    private static StrategyRunToleranceReadingDto ReadTolerance(
        StrategyRunApprovedDeploymentDto? cited, IReadOnlyList<StrategyRunObservationDto> activations, Fall? fall)
    {
        var wording = cited?.Revision;
        var limit = wording?.LossTolerance;
        bool? exceeded = limit is null || fall is null
            ? null
            : fall.Amount > limit
                ? true
                : fall.Complete ? false : null;
        return new StrategyRunToleranceReadingDto(
            cited?.DraftId,
            cited?.CitedRevision,
            limit,
            wording?.Currency,
            wording?.PlannedCapital,
            activations.Count == 0 ? null : activations[0].StartingCapital,
            fall is null || (!fall.Complete && exceeded != true) ? null : fall.Amount,
            exceeded,
            limit is null ? null : wording!.LossToleranceAction ?? Drafts.LossToleranceActionWarn);
    }

    /// <summary>
    /// Whether the run is to be paused now: its draft asks for it, the tolerance is passed, and the
    /// fall is larger than the one it was last paused for. Whoever resumed it accepted that one.
    /// </summary>
    internal static bool AsksForPause(StrategyRunToleranceReadingDto tolerance, StrategyRunEntry run) =>
        tolerance is { OnExceeded: Drafts.LossToleranceActionPause, Exceeded: true, MaxDrawdown: { } fall } &&
        !(AcceptedFall(run) >= fall);

    /// <summary>The fall the run was last paused for. One that was only requested has not been accepted.</summary>
    private static decimal? AcceptedFall(StrategyRunEntry run) =>
        run.LastLifecycleEvent == StrategyRunLifecycleEventType.PauseRequested ? null : run.LossTolerancePausedAtFall;

    /// <summary>What was done about a passed tolerance.</summary>
    private static string DescribeHandling(
        StrategyRunEntry run, StrategyRunToleranceReadingDto tolerance, StrategyRunActivityDto running, bool stateKnown)
    {
        if (tolerance.OnExceeded != Drafts.LossToleranceActionPause)
            return "Nothing was stopped: the draft asks for a warning only, and the tolerance is not an order limit.";
        if (!stateKnown)
            return "The draft asks for the run to be paused. Whether it was paused at that moment is not retained.";
        if (running.Status == Tokens.ActivityEnded)
            return "The draft asks for the run to be paused. The run has ended.";
        if (run.TerminalStatus == StrategyRunStatus.Paused || running.Status == Tokens.ActivityPaused)
        {
            return (run.ActorId == StrategyLifecycleManager.LossTolerancePauseActorId
                ? "The run was paused, as the draft asks."
                : "The run is paused.") + " Its open orders and positions stay as they are, and it starts again only when someone resumes it.";
        }

        if (running.Status == Tokens.ActivityNotLoaded)
            return "The draft asks for the run to be paused. The run is not running now.";
        if (AsksForPause(tolerance, run) && running.Status == Tokens.ActivityUnknown)
            return "The draft asks for the run to be paused, and no pause is recorded. Whether it is running cannot be read here.";
        if (AsksForPause(tolerance, run))
            return "The draft asks for the run to be paused, and it is not paused. If this does not change within a few minutes, pause it yourself.";
        return string.Create(CultureInfo.InvariantCulture,
            $"The run was paused at a fall of {run.LossTolerancePausedAtFall:0.00} and resumed since. A larger measured fall pauses it again.");
    }

    private static bool EveryRestartContinued(IEnumerable<StrategyRunObservationDto> activations) =>
        activations.Skip(1).All(static last => last.ContinuesRunBook);

    /// <summary>What the engine said when it could not continue the run's book, for the earliest such restart.</summary>
    private static string DescribeGap(IEnumerable<StrategyRunObservationDto> activations) =>
        activations.FirstOrDefault(static last => last.RunBookGap is not null) is { } first
            ? string.Create(CultureInfo.InvariantCulture,
                $" At the restart on {first.ActivationStartedAt.UtcDateTime:yyyy-MM-dd} the run's own book was not continued: {first.RunBookGap}")
            : string.Empty;

    private static string WhyUnmeasured(bool wholeAccount, IEnumerable<StrategyRunObservationDto> activations) => wholeAccount
        ? "The run's equity is its whole financial account's, so a fall in it is not this run's own."
        : "The run was restarted with open positions or orders, did not end in order, or has an activation with no observation, so the engine's later figures can leave holdings or losses out." + DescribeGap(activations);

    /// <summary>
    /// Dates each finding by the observation that first showed it without a break until now, so a
    /// review recorded since can be told from one recorded before.
    /// </summary>
    private static IEnumerable<StrategyRunMonitoringFindingDto> DateFindings(
        IReadOnlyList<StrategyRunMonitoringFindingDto> findings,
        IReadOnlyList<StrategyRunObservationDto> observations,
        StrategyRunEntry? research,
        StrategyRunApprovedDeploymentDto? cited,
        decimal? acceptedFall)
    {
        if (findings.Count == 0)
            return [];

        var since = findings.ToDictionary(DatingKey, _ => observations[^1].ObservedAt, StringComparer.Ordinal);
        var unbroken = findings.Select(DatingKey).ToHashSet(StringComparer.Ordinal);
        for (var count = observations.Count - 1; count > 0 && unbroken.Count > 0; count--)
        {
            var earlier = Evaluate([.. observations.Take(count)], research, cited, acceptedFall).Findings
                .Select(DatingKey).ToHashSet(StringComparer.Ordinal);
            unbroken.IntersectWith(earlier);
            foreach (var code in unbroken)
                since[code] = observations[count - 1].ObservedAt;
        }

        return findings.Select(finding => finding with { Since = since[DatingKey(finding)] });
    }

    // A measure that moves from above its range to below it is a new condition under the same code.
    private static string DatingKey(StrategyRunMonitoringFindingDto finding) => $"{finding.Code}|{finding.Summary}";

    private StrategyRunActivityDto ReadActivity(StrategyRunEntry run, bool readNow, DateTimeOffset now)
    {
        if (run.EndedAt is { } ended && ended <= now)
        {
            return new StrategyRunActivityDto(Tokens.ActivityEnded,
                string.Create(CultureInfo.InvariantCulture, $"The run ended on {ended:yyyy-MM-dd}."));
        }

        if (!readNow)
            return new StrategyRunActivityDto(Tokens.ActivityUnknown, "What the trading engine was doing at an earlier moment is not retained.");
        if (activity is null)
            return new StrategyRunActivityDto(Tokens.ActivityUnknown, "This host has no trading engine to ask.");

        if (activity.ReadActivity(run.RunId) is not { } running)
        {
            var reason = run.LastLifecycleEvent == StrategyRunLifecycleEventType.ActivationDeferred && !string.IsNullOrWhiteSpace(run.Reason)
                ? $" The engine declined to start it: {run.Reason}"
                : string.Empty;
            return new StrategyRunActivityDto(Tokens.ActivityNotLoaded, $"The run is open and this host's trading engine is not running it.{reason}");
        }

        return new StrategyRunActivityDto(
            running.IsPaused ? Tokens.ActivityPaused : Tokens.ActivityActive,
            running.IsPaused
                ? "The run is paused and evaluates nothing until it is resumed. Its open orders and positions stay as they are." +
                    (run.ActorId == StrategyLifecycleManager.LossTolerancePauseActorId ? $" {run.Reason}" : string.Empty)
                : running.LastMarketEventAt is { } last
                    ? string.Create(CultureInfo.InvariantCulture, $"The run is active. Its last market event was at {last.UtcDateTime:yyyy-MM-dd HH:mm} UTC.")
                    : "The run is active and has processed no market event since it was activated.",
            running.ActivationStartedAt,
            running.LastMarketEventAt,
            running.EventsProcessed);
    }

    /// <summary>
    /// Findings about whether the run is being run and seen. They describe a condition that lasts
    /// until it is put right, so a review does not answer them and they carry no date.
    /// </summary>
    private static IEnumerable<StrategyRunMonitoringFindingDto> OperationalFindings(
        StrategyRunEntry run,
        IReadOnlyList<StrategyRunObservationDto> observations,
        int unreadable,
        StrategyRunActivityDto running,
        bool readNow,
        DateTimeOffset now)
    {
        if (unreadable > 0)
        {
            yield return new StrategyRunMonitoringFindingDto(Tokens.FindingObservationsUnreadable, Tokens.SeverityReview,
                "Some of the run's observations cannot be read.",
                string.Create(CultureInfo.InvariantCulture, $"{unreadable} stored record(s) cannot be read. The figures use the readable ones and can be incomplete."));
        }

        if (running.Status == Tokens.ActivityEnded)
            yield break;

        // A run that was only registered (Started is what a new run carries) is about to be
        // started; one that was active, or that the engine declined to start, is expected to be
        // running and is not.
        if (running.Status == Tokens.ActivityNotLoaded && run.LastLifecycleEvent is not
                (StrategyRunLifecycleEventType.StartRequested or StrategyRunLifecycleEventType.StopRequested) &&
            (observations.Count > 0 || run.LastActivationId is not null || run.TerminalStatus == StrategyRunStatus.Paused ||
             run.LastLifecycleEvent is StrategyRunLifecycleEventType.Activated or StrategyRunLifecycleEventType.Recovered or
                 StrategyRunLifecycleEventType.Resumed or StrategyRunLifecycleEventType.Suspended or
                 StrategyRunLifecycleEventType.ActivationDeferred))
        {
            yield return new StrategyRunMonitoringFindingDto(Tokens.FindingNotLoaded, Tokens.SeverityReview,
                "The run is open and is not running.",
                $"{running.Detail} It evaluates nothing, and orders or positions it left are not being managed by it.");
            yield break;
        }

        // The run record holds only its latest state. For an earlier moment it says something only
        // when nothing has happened to the run since.
        var stateKnown = readNow || run.LifecycleEventAtUtc <= now;
        if (running.Status == Tokens.ActivityPaused || (stateKnown && run.TerminalStatus == StrategyRunStatus.Paused))
            yield break;

        DateTimeOffset?[] signs =
        [
            running.LastMarketEventAt,
            running.ActivationStartedAt,
            // Nothing is processed during a pause, so the silence starts when the run was resumed.
            stateKnown && run.LastLifecycleEvent == StrategyRunLifecycleEventType.Resumed ? run.LifecycleEventAtUtc : null,
            observations.Count == 0 ? null : observations.Max(static observation => observation.LastMarketEventAt ?? observation.ActivationStartedAt)
        ];
        // Without an engine to ask and without an observation there is no sign to date from.
        if (signs.Max() is not { } lastSign)
            yield break;

        var silent = CountWeekdays(DateOnly.FromDateTime(lastSign.UtcDateTime).AddDays(1), DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1));
        if (silent >= SilentWeekdays)
        {
            yield return new StrategyRunMonitoringFindingDto(Tokens.FindingNoRecentActivity, Tokens.SeverityReview,
                "The run is open and has shown no activity for several weekdays.",
                string.Create(CultureInfo.InvariantCulture,
                    $"The last sign of it is from {lastSign.UtcDateTime:yyyy-MM-dd}, and {silent} whole weekdays have passed since. Check its market data feed{(readNow && running.Status == Tokens.ActivityActive ? "" : " and whether its host is running")}. An exchange holiday is counted as a weekday.{(stateKnown ? "" : " Whether the run was paused at that moment is not retained.")}"));
        }
    }

    private static IEnumerable<StrategyRunMonitoringFindingDto> Notes(
        Reading reading,
        IReadOnlyList<StrategyRunObservationDto> observations,
        StrategyRunEntry? research,
        StrategyRunApprovedDeploymentDto? cited)
    {
        if (observations.Count == 0)
        {
            yield return Note(Tokens.FindingNoObservations, "No observation of this run is retained.",
                "Observations are retained when a run is activated, at each day close and when it ends. Runs from before observations were kept have none.");
        }

        if (research is null)
        {
            yield return Note(Tokens.FindingNoResearch, "There is no research to read the run against.",
                "No readable backtest was found among this run's parents.");
        }
        else if (reading.Figures is not null && reading.Comparison is null)
        {
            yield return Note(Tokens.FindingNoResearch, "There is no research to read the run against.",
                $"Backtest {research.RunId} retained no result.");
        }

        if (reading.Tolerance.LossTolerance is null)
        {
            yield return Note(Tokens.FindingToleranceNotStated, "No loss tolerance applies to this run.",
                cited switch
                {
                    null => "The promotion that created the run cited no deployment draft, or it cannot be read here.",
                    { Revision: null } => $"The cited draft {cited.DraftId} can no longer be read.",
                    _ => $"The cited draft {cited.DraftId} states none."
                });
        }
        else if (reading.Tolerance is { Exceeded: null, OnExceeded: not Drafts.LossToleranceActionPause } && observations.Count > 0)
        {
            yield return Note(Tokens.FindingToleranceUnmeasured, "The loss tolerance cannot be read against this run.",
                WhyUnmeasured(reading.WholeAccount, reading.Activations));
        }

        if (reading.Tolerance is { PlannedCapital: { } planned, RunCapital: { } capital } && planned != capital)
        {
            yield return Note(Tokens.FindingCapitalDiffers, "The run did not start with the planned capital.",
                string.Create(CultureInfo.InvariantCulture,
                    $"The draft planned {planned:0.00} and the run started with {capital:0.00}. A promotion does not apply the planned capital. The loss tolerance is read as the amount stated, not scaled."));
        }

        if (reading.Activations.Count > 1)
        {
            yield return Note(Tokens.FindingRestarted, "The run has been activated more than once.",
                EveryRestartContinued(reading.Activations)
                    ? string.Create(CultureInfo.InvariantCulture,
                        $"{reading.Activations.Count} activations are observed. Each restart continued the run's own book, so its fall and return cover the whole run.")
                    : string.Create(CultureInfo.InvariantCulture,
                        $"{reading.Activations.Count} activations are observed. Fills after the last observation of an activation that did not end in order are missing.") + DescribeGap(reading.Activations));
        }
    }

    private static StrategyRunMonitoringFindingDto Note(string code, string summary, string detail) =>
        new(code, Tokens.SeverityInformation, summary, detail);

    private static string Summarize(Reading reading, IReadOnlyList<StrategyRunMonitoringFindingDto> findings)
    {
        var asking = findings.Where(AsksForAttention).Select(static finding => finding.Summary).ToArray();
        if (asking.Length > 0)
            return string.Join(" ", asking);
        if (reading.Figures is null)
            return "Nothing the run did has been observed yet.";

        var read = reading.Comparison?.Measures.Count(static measure => measure.Reading == Comparison.ReadingWithin) ?? 0;
        return read == 0
            ? "Nothing asks for attention. No measure could be read against research yet."
            : string.Create(CultureInfo.InvariantCulture, $"Nothing asks for attention. {read} measure(s) are within their range from research.");
    }

    /// <summary>Weekdays covered by at least one activation, each counted once. At least one.</summary>
    private static int CountActiveWeekdays(IEnumerable<StrategyRunObservationDto> activations)
    {
        var weekdays = 0;
        var next = DateOnly.MinValue;
        foreach (var last in activations.OrderBy(static last => last.ActivationStartedAt))
        {
            var from = DateOnly.FromDateTime(last.ActivationStartedAt.UtcDateTime);
            // Bars can carry an earlier date than the activation; the day itself still counts.
            var to = last.SessionDate < from ? from : last.SessionDate;
            weekdays += CountWeekdays(from < next ? next : from, to);
            if (to >= next)
                next = to.AddDays(1);
        }

        return Math.Max(1, weekdays);
    }

    /// <summary>Mondays to Fridays from <paramref name="from"/> to <paramref name="to"/>, both included; zero when the range is empty.</summary>
    private static int CountWeekdays(DateOnly from, DateOnly to)
    {
        if (to < from)
            return 0;
        var days = to.DayNumber - from.DayNumber + 1;
        var weekdays = days / 7 * 5;
        for (var offset = 0; offset < days % 7; offset++)
        {
            if (from.AddDays(offset).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                weekdays++;
        }

        return weekdays;
    }

    private sealed record Fall(decimal Amount, decimal Fraction, bool Complete);

    private sealed record Reading(
        IReadOnlyList<StrategyRunObservationDto> Activations,
        StrategyRunInterimFigures? Figures,
        StrategyRunInterimComparison? Comparison,
        StrategyRunToleranceReadingDto Tolerance,
        bool WholeAccount,
        IReadOnlyList<StrategyRunMonitoringFindingDto> Findings);
}
