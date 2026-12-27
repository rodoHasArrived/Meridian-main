using System.Globalization;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Trading;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

/// <summary>
/// The facts beside the promotion policy that a reviewer needs before deciding, and the check that
/// an approval which carries acknowledgements acknowledged the ones that matter.
/// </summary>
public sealed partial class PromotionService
{
    private const int MinimumSelectionObservations = 30;

    // Native backtest snapshots and their headline ratio are both per calendar day.
    private const double BacktestPeriodsPerYear = 365d;

    // Provenance of the launch, not a choice about the strategy: repeating a run on a new build or
    // citing another document is not another trial.
    private static readonly HashSet<string> NonTrialParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifestHashes", "engineVersion", CostAndFillPresetParameterKeys.PresetName
    };

    /// <summary>
    /// Why a run selected from several variants is held back, or null. Only a computed deflated
    /// Sharpe probability below <paramref name="floor"/> holds it; a single variant or a probability
    /// that could not be computed leaves the decision to the other rules and the disclosure.
    /// </summary>
    internal static string? SelectionHold(PromotionSelectionAssessment? selection, double? floor)
    {
        if (floor is not { } minimum || selection is not { TrialCount: > 1, DeflatedSharpeProbability: { } probability }
            || probability >= minimum)
            return null;

        return string.Create(CultureInfo.InvariantCulture,
            $"The run was chosen from {selection.TrialCount} recorded variants. The probability that its true Sharpe ratio beats the best that many variants would show by chance is {probability * 100d:0}% (deflated Sharpe), below the {minimum * 100d:0}% the promotion criteria require.");
    }

    private async Task<(IReadOnlyList<PromotionDisclosure> Disclosures, PromotionSelectionAssessment? Selection)> BuildDisclosuresAsync(
        StrategyRunEntry run, StrategyRunReadScope? scope, CancellationToken ct)
    {
        // A sweep can record its variants under different strategy ids.
        var backtests = await ReadCompletedBacktestsAsync(
            run.RunType == RunType.Backtest && run.SweepId is not null ? null : run.StrategyId, run.RunId, scope, ct).ConfigureAwait(false);

        if (run.RunType != RunType.Backtest)
        {
            PromotionDisclosure[] paper = run.RunType == RunType.Paper
                ? [DescribeFillParity(run, backtests), DescribePaperFillPricing(run)]
                : [DescribeFillParity(run, backtests)];
            var source = backtests?.FirstOrDefault(candidate => candidate.RunId == run.ParentRunId);
            if (source is null)
                return ([.. paper, DescribeMissingSource(run)], null);
            if (source.SweepId is not null)
                backtests = await ReadCompletedBacktestsAsync(null, run.RunId, scope, ct).ConfigureAwait(false);

            // The decision to go live still rests on the backtest that was chosen, so its caveats
            // travel with the paper run.
            var note = $" Source backtest: {source.RunId}.";
            var (sourceSelection, sourceDisclosure) = AssessSelection(
                source, backtests, note, await DescribeUncountedTrialsAsync(source, ct).ConfigureAwait(false));
            return ([.. paper, .. DescribeSimulation(source, note), sourceDisclosure], sourceSelection);
        }

        var (selection, disclosure) = AssessSelection(
            run, backtests, uncounted: await DescribeUncountedTrialsAsync(run, ct).ConfigureAwait(false));
        return ([DescribeDataQuality(run), .. DescribeSimulation(run), disclosure], selection);
    }

    private static PromotionDisclosure[] DescribeSimulation(StrategyRunEntry run, string source = "") =>
        DescribeLedgerIntegrity(run, source) is { } ledger
            ? [ledger, DescribeAssumptions(run, source)]
            : [DescribeAssumptions(run, source)];

    private async Task<IReadOnlyList<StrategyRunEntry>?> ReadCompletedBacktestsAsync(
        string? strategyId, string evaluatedRunId, StrategyRunReadScope? scope, CancellationToken ct)
    {
        try
        {
            var visible = await _repository.QueryVisibleRunsAsync(
                new StrategyRunRepositoryQuery(StrategyId: strategyId, RunTypes: [RunType.Backtest]), scope, ct).ConfigureAwait(false);
            return visible.Where(static candidate => candidate.Metrics is not null && candidate.EndedAt.HasValue).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Earlier backtests could not be read for the promotion evaluation of run {RunId}.", evaluatedRunId);
            return null;
        }
    }

    /// <summary>
    /// Whether the paper fills a live decision rests on could have been priced on stale quotes, or
    /// at a placeholder price that came from no market at all.
    /// In-process matching with no observation age limit fills against the feed cache however old,
    /// so its fills need acknowledging, as does a run that never recorded how it was priced.
    /// </summary>
    private static PromotionDisclosure DescribePaperFillPricing(StrategyRunEntry run)
    {
        const string code = PromotionDisclosureCodes.PaperFillPricing;
        return run.ReadPaperFillPricing() switch
        {
            null => PromotionDisclosure.Create(code, true, "How paper fills were priced is not recorded",
                "This paper run did not record whether its fills came from a broker's paper venue or from Meridian's in-process " +
                "matcher, or what prices that matcher allowed, for at least some of the time it was active. Its fills may have " +
                "been priced on stale quotes."),
            { Source: PaperFillPricingSources.BrokerPaper } => PromotionDisclosure.Create(code, false,
                "Paper fills came from the broker's paper venue",
                "The broker's paper venue priced and filled these orders. Meridian did not set the quote age they could use."),
            { AllowedScaffoldFills: true, MaxObservationAgeSeconds: var limit } => PromotionDisclosure.Create(code, true,
                "Paper market orders could fill at a placeholder price",
                "Meridian's in-process matcher ran with PaperTrading:Gateway:AllowScaffoldMarketFills on, so a market order " +
                "with no market price could fill at a fixed placeholder price, which makes its profit and loss meaningless. " +
                (limit is { } age
                    ? $"Quotes and trades that priced other fills were at most {age} seconds old. "
                    : "Other fills had no observation age limit, so they could use a quote or trade of any age. ") +
                "Turn that setting off" +
                (limit is null ? ", set PaperTrading:Gateway:MaxObservationAgeSeconds" : string.Empty) +
                " and run paper again for fills that only use recent market prices."),
            { IsUnbounded: true } => PromotionDisclosure.Create(code, true, "Paper fills could use quotes of any age",
                "Meridian's in-process matcher priced this run with no observation age limit, so an order could fill against " +
                "a quote or trade the market had left long before. Set PaperTrading:Gateway:MaxObservationAgeSeconds and run " +
                "paper again for fills that only use recent quotes."),
            { MaxObservationAgeSeconds: var seconds } => PromotionDisclosure.Create(code, false,
                "Paper fills used recent quotes only",
                $"Meridian's in-process matcher priced this run only from quotes and trades at most {seconds} seconds old " +
                "when the order met them.")
        };
    }

    private static PromotionDisclosure DescribeMissingSource(StrategyRunEntry run) => PromotionDisclosure.Create(
        PromotionDisclosureCodes.Selection, true, "The backtest behind this paper run is not available",
        (string.IsNullOrWhiteSpace(run.ParentRunId)
            ? "This paper run does not name the backtest it was promoted from"
            : $"Backtest {run.ParentRunId} could not be read") +
        ", so its fill and cost assumptions and how many variants it was chosen from are unknown.");

    /// <summary>
    /// How the backtest filled and charged its orders. Only choices that can flatter the result need
    /// acknowledging. Corporate-action caveats are listed without it because every replay carries one.
    /// </summary>
    private static PromotionDisclosure DescribeAssumptions(StrategyRunEntry run, string source = "")
    {
        const string code = PromotionDisclosureCodes.SimulationAssumptions;
        // Other engines keep a placeholder request, which would misstate what they simulated. Only the
        // native engine writes a bias disclosure, whichever surface recorded the run.
        if ((!StrategyRunReadService.IsMeridianNative(run) && run.Metrics?.BiasDisclosure is null) ||
            run.Metrics?.CoveredCallPerformance is not null || run.Metrics?.Request is not { } request)
        {
            return PromotionDisclosure.Create(code, true, "Simulation assumptions are unknown",
                $"This run did not retain how its orders were filled or what they cost, so same-bar fills and zero costs cannot be ruled out.{source}");
        }

        var sameBar = request.FillTiming == FillTiming.SameBar;
        var noCommission = request.CommissionKind == BacktestCommissionKind.Free ||
            (request.CommissionKind is BacktestCommissionKind.PerShare or BacktestCommissionKind.Percentage &&
                request.CommissionRate == 0m && request.CommissionMinimum == 0m) ||
            // Some broker schedules charge nothing for some instruments, so what the run paid decides.
            (request.CommissionKind == BacktestCommissionKind.BrokerSchedule &&
                run.ObservedFillCount > 0 && run.Metrics.Metrics.TotalCommissions == 0m);
        // An order-book replay pays the recorded spread, so it needs no slippage assumption.
        var noSlippage = request.SlippageBasisPoints == 0m && request.DefaultExecutionModel != ExecutionModel.OrderBook;
        // Ledger differences have a disclosure of their own whenever the run retained them.
        var ledgerDisclosed = run.Metrics.LedgerIntegrityBreaks is { Count: > 0 };
        var warnings = (run.Metrics.BiasDisclosure?.Items ?? [])
            .Where(item => item.Severity == BiasSeverity.Warning && item.Code != "fill-timing" &&
                !(ledgerDisclosed && item.Code == "ledger-integrity-break"))
            .ToArray();
        var flattering = sameBar || noCommission || noSlippage ||
            request.FillConservatism == FillConservatism.Optimistic ||
            warnings.Any(static item => item.Code != "corporate-actions");

        // Bar fills scale the stated slippage by each bar's range, so say what was really charged.
        var charged = !noSlippage && run.Metrics.TcaReport?.EffectiveSlippage?.AverageBasisPoints is { } average
            ? string.Create(CultureInfo.InvariantCulture, $" stated, {average:0.##} bp charged on average")
            : string.Empty;
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"Same-bar fills: {(sameBar ? "yes, so orders could trade inside the bar that triggered them" : "no")}. Commission: {(noCommission ? "none charged" : "charged")}. Slippage: {(noSlippage ? "none" : request.SlippageBasisPoints == 0m ? "from the order book" : $"{request.SlippageBasisPoints:0.##} bp{charged}")}.");
        if (warnings.Length > 0)
            detail += $" Also disclosed by the run: {string.Join("; ", warnings.Select(static item => item.Title))}.";
        else if (run.Metrics.BiasDisclosure is null)
            detail += " The run retained no further bias disclosure.";
        return PromotionDisclosure.Create(code, flattering,
            flattering ? "Simulation assumptions may flatter this result" : "Simulation assumptions", detail + source);
    }

    /// <summary>
    /// The run's recorded ledger differences, or null when it recorded none. A run can record none
    /// because nothing checked it, so their absence is not reported as a reconciled ledger.
    /// </summary>
    private static PromotionDisclosure? DescribeLedgerIntegrity(StrategyRunEntry run, string source = "")
    {
        if (run.Metrics?.LedgerIntegrityBreaks is not { Count: > 0 } breaks)
            return null;

        var first = breaks[0];
        var days = breaks.Select(static item => item.AsOf.Date).Distinct().Count();
        var checks = string.Join(", ", breaks.Select(static item => item.Check).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return PromotionDisclosure.Create(PromotionDisclosureCodes.LedgerIntegrity, true, "The ledger did not reconcile",
            string.Create(CultureInfo.InvariantCulture,
                $"At day end the run's ledger differed from its portfolio: {breaks.Count} {(breaks.Count == 1 ? "difference" : "differences")} on {days} {(days == 1 ? "day" : "days")} ({checks}). First on {first.AsOf:yyyy-MM-dd}: {first.Message.TrimEnd('.')} (expected {first.Expected}, ledger {first.Actual}). Reported cash, cost basis and P&L are unverified until this is explained.{source}"));
    }

    private static PromotionDisclosure DescribeDataQuality(StrategyRunEntry run)
    {
        const string code = PromotionDisclosureCodes.DataQuality;
        var warnings = StrategyRunReadService.ReadMarketDataWarnings(run, run.Metrics?.Ledger?.Journal ?? []);
        if (warnings is null)
        {
            return run.ObservedFillCount == 0
                ? PromotionDisclosure.Create(code, false, "Market data quality", "This run filled no orders, so no result depends on a market price.")
                : PromotionDisclosure.Create(code, true, "Market data quality is unknown",
                    "This run did not retain which market data its fills used. Repaired, gap-filled or low-quality prices cannot be ruled out.");
        }

        return warnings.Count == 0
            ? PromotionDisclosure.Create(code, false, "Market data quality",
                "No fill in this run is recorded as using repaired, gap-filled or low-quality market data.")
            : PromotionDisclosure.Create(code, true, "Some fills used questionable market data",
                string.Join(" ", warnings.Select(static warning => string.Create(CultureInfo.InvariantCulture,
                    $"{warning.Message.TrimEnd('.')}: {warning.AffectedFillCount} {(warning.AffectedFillCount == 1 ? "fill" : "fills")}."))));
    }

    private static (PromotionSelectionAssessment?, PromotionDisclosure) AssessSelection(
        StrategyRunEntry run, IReadOnlyList<StrategyRunEntry>? backtests, string source = "", UncountedTrials? uncounted = null)
    {
        const string code = PromotionDisclosureCodes.Selection;
        // What Strategy Builder tried is not among the recorded runs the Sharpe ratio is adjusted for.
        var searched = uncounted is { MoreThanOne: true };
        var scopeNote = (uncounted?.Note ?? UnlinkedTrialsNote) + source;
        if (backtests is null)
        {
            return (null, PromotionDisclosure.Create(code, true, "Number of variants tried is unknown",
                "Earlier backtests could not be read, so the Sharpe ratio is not adjusted for how many variants were tried." + (uncounted is null ? string.Empty : $" {uncounted.Note}") + source));
        }

        var trials = backtests
            .Append(run)
            .Where(candidate => candidate.RunId == run.RunId ||
                string.Equals(candidate.StrategyId, run.StrategyId, StringComparison.OrdinalIgnoreCase) ||
                (run.SweepId is not null && candidate.SweepId == run.SweepId && candidate.SweepDefinitionHash == run.SweepDefinitionHash))
            .GroupBy(BuildTrialKey, StringComparer.Ordinal)
            .SelectMany(group => DistinctStrategies(group, run))
            .ToArray();
        var assessment = Deflate(run, trials);
        var raw = run.Metrics!.Metrics.SharpeRatio.ToString("0.00", CultureInfo.InvariantCulture);
        if (trials.Length == 1)
        {
            return (assessment, PromotionDisclosure.Create(code, searched, searched ? "More variants were tried in Strategy Builder" : "One variant recorded",
                $"This is the only recorded backtest variant of the strategy, so its Sharpe ratio of {raw} is not adjusted for selection.{DescribeProbability(assessment)} {scopeNote}"));
        }

        var detail = assessment.NotComputedReason is { } missing
            ? $"The Sharpe ratio of {raw} is not adjusted for that: {missing}"
            : string.Create(CultureInfo.InvariantCulture,
                $"With no skill, the best of {trials.Length} variants would be expected to show a Sharpe ratio of about {assessment.ExpectedMaximumSharpeRatio:0.00}. This run shows {raw}, and the probability that its true ratio is above that level is {assessment.DeflatedSharpeProbability!.Value * 100d:0}% (deflated Sharpe).")
                + (assessment.ReturnsRetained ? string.Empty : " Daily returns were not retained, so this assumes they are normally distributed.");
        return (assessment, PromotionDisclosure.Create(code, true,
            string.Create(CultureInfo.InvariantCulture, $"Chosen from {trials.Length} recorded variants"), $"{detail}{DescribeProbability(assessment)} {scopeNote}"));
    }

    private static string DescribeProbability(PromotionSelectionAssessment assessment) =>
        assessment.ProbabilisticSharpeRatio is { } probability
            ? string.Create(CultureInfo.InvariantCulture,
                $" Judged alone, for the length of this run, the probability that its true ratio is above zero is {probability * 100d:0}%{(assessment.NotComputedReason is null || assessment.ReturnsRetained ? string.Empty : ", assuming normally distributed daily returns")}.")
            : string.Empty;

    /// <summary>
    /// Runs with the same settings are repeats of one variant, unless they came from different saved
    /// strategy artifacts that produced different results: then the rules were edited between them.
    /// A rebuild that changes the artifact but not the result is still a repeat.
    /// </summary>
    private static IEnumerable<StrategyRunEntry> DistinctStrategies(IEnumerable<StrategyRunEntry> repeats, StrategyRunEntry run)
    {
        var byArtifact = repeats
            .GroupBy(static candidate => candidate.StrategyArtifactId, StringComparer.Ordinal)
            // The run under review stands for its own variant; otherwise the latest repeat does.
            .Select(group => group.FirstOrDefault(candidate => candidate.RunId == run.RunId) ?? group.MaxBy(static candidate => candidate.StartedAt)!)
            .OrderByDescending(candidate => candidate.RunId == run.RunId)
            .ThenByDescending(static candidate => candidate.StartedAt)
            .ToArray();
        // A run recorded before artifacts existed cannot show whether its rules differed.
        return byArtifact
            .Where(candidate => candidate.StrategyArtifactId is not null || candidate.RunId == run.RunId ||
                byArtifact.All(static other => other.StrategyArtifactId is null))
            .DistinctBy(static candidate => (candidate.Metrics!.Metrics.SharpeRatio, candidate.Metrics.Metrics.FinalEquity,
                candidate.Metrics.Metrics.TotalTrades));
    }

    private static PromotionSelectionAssessment Deflate(StrategyRunEntry run, StrategyRunEntry[] trials)
    {
        var raw = run.Metrics!.Metrics.SharpeRatio;
        var observations = run.OutputMetadata.TryGetValue("snapshotCount", out var retained) &&
            int.TryParse(retained, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                ? count : run.Metrics.Snapshots.Count;
        var periodRoot = Math.Sqrt(BacktestPeriodsPerYear);
        var shape = run.Metrics.Snapshots.Count == observations ? ResearchStatistics.Describe(ReadDailyExcessReturns(run)) : null;
        double? Probability(double level) => ResearchStatistics.ProbabilisticSharpe(
            raw / periodRoot, level, observations, shape?.Skewness ?? 0d, shape?.Kurtosis ?? 3d);
        var alone = HasNativeSharpe(run) && observations >= MinimumSelectionObservations ? Probability(0d) : null;
        PromotionSelectionAssessment NotComputed(string reason) =>
            new(trials.Length, raw, null, null, alone is not null && shape is not null, reason) { ProbabilisticSharpeRatio = alone };

        if (trials.Length < 2)
            return NotComputed("Only one variant is recorded.");
        if (trials.Any(static trial => !HasNativeSharpe(trial)))
            return NotComputed("some variants report a Sharpe ratio calculated by a different method.");
        if (observations < MinimumSelectionObservations)
            return NotComputed($"it needs at least {MinimumSelectionObservations} daily returns.");

        var level = ResearchStatistics.SampleVariance(trials.Select(trial => trial.Metrics!.Metrics.SharpeRatio / periodRoot).ToArray())
            is { } variance ? ResearchStatistics.ExpectedMaximumSharpe(trials.Length, variance) : null;
        if (level is null)
            return NotComputed("the variants' Sharpe ratios do not differ.");

        var probability = Probability(level.Value);
        return probability is null
            ? NotComputed("this run's returns are too irregular for the calculation.")
            : new(trials.Length, raw, level.Value * periodRoot, probability, shape is not null, null) { ProbabilisticSharpeRatio = alone };
    }

    private static bool HasNativeSharpe(StrategyRunEntry run) =>
        double.IsFinite(run.Metrics!.Metrics.SharpeRatio) && run.Metrics.CoveredCallPerformance is null &&
        !run.HasSummaryOnlyResult && StrategyRunReadService.IsMeridianNative(run);

    private static double[] ReadDailyExcessReturns(StrategyRunEntry run)
    {
        var request = run.Metrics!.Request;
        return run.Metrics.Snapshots.Select(snapshot => (double)snapshot.DailyReturn -
            (request.RiskFreeRateSeries?.GetValueOrDefault(snapshot.Date, request.RiskFreeRate) ?? request.RiskFreeRate) / BacktestPeriodsPerYear)
            .ToArray();
    }

    private static string BuildTrialKey(StrategyRunEntry run)
    {
        var request = run.Metrics!.Request;
        var parts = (run.ParameterSet ?? new Dictionary<string, string>())
            .Where(static pair => !NonTrialParameters.Contains(pair.Key))
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{pair.Key}={pair.Value}")
            .Prepend(string.Create(CultureInfo.InvariantCulture,
                $"{run.StrategyId}|{run.DatasetReference}|{run.FeedReference}|{request?.From:O}|{request?.To:O}|{string.Join(",", request?.Symbols ?? [])}|{run.ExecutionRealism?.ToCanonicalString()}"));
        return string.Join("\n", parts.Select(static part => string.Create(CultureInfo.InvariantCulture, $"{part.Length}:{part}")));
    }

    private static PromotionDisclosure DescribeFillParity(StrategyRunEntry run, IReadOnlyList<StrategyRunEntry>? backtests)
    {
        const string code = PromotionDisclosureCodes.FillParity;
        // The promoted backtest usually ends before paper trading starts, so a later backtest of the
        // same parameters over the paper dates is the better comparison when one was recorded.
        var baseline = backtests?
            .Where(candidate => HasSameParameters(candidate, run))
            .Select(candidate => (Run: candidate, Period: StrategyRunFillAttribution.SharedPeriod(candidate, run),
                Usable: StrategyRunFillAttribution.RetainsFills(candidate)))
            .OrderByDescending(static candidate => candidate.Usable && candidate.Period is not null)
            .ThenByDescending(static candidate => candidate.Period is { } period ? period.To.DayNumber - period.From.DayNumber + 1 : 0)
            .ThenByDescending(candidate => candidate.Run.RunId == run.ParentRunId)
            .ThenByDescending(static candidate => candidate.Run.StartedAt)
            .Select(static candidate => candidate.Run)
            .FirstOrDefault();
        var comparison = StrategyRunFillAttribution.Compare(baseline, run);
        var source = comparison.BacktestRunId is null ? string.Empty : $" Backtest: {comparison.BacktestRunId}.";
        return comparison.Status switch
        {
            StrategyRunFillComparisonStatus.Agrees => PromotionDisclosure.Create(code, false,
                "Paper fills match the backtest", comparison.Detail + source),
            StrategyRunFillComparisonStatus.Differences => PromotionDisclosure.Create(code, true,
                "Paper fills differ from the backtest", comparison.Detail + source),
            _ => PromotionDisclosure.Create(code, true,
                "Paper fills are not compared with a backtest", comparison.Detail + source)
        };
    }

    private static bool HasSameParameters(StrategyRunEntry left, StrategyRunEntry right)
    {
        static Dictionary<string, string> Read(StrategyRunEntry run) => (run.ParameterSet ?? new Dictionary<string, string>())
            .Where(static pair => !NonTrialParameters.Contains(pair.Key) &&
                // The dates of a backtest are its window, not part of the strategy that traded.
                pair.Key is not ("from" or "to"))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        var expected = Read(left);
        var actual = Read(right);
        return expected.Count == actual.Count &&
            expected.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    /// <summary>
    /// References the review step can cite for a paper promotion: canonical Evidence Vault
    /// references recorded with the run. Empty for a live promotion, whose items each name their own source.
    /// </summary>
    private static string[] ReadCitableEvidence(StrategyRunEntry run, RunType targetMode) =>
        targetMode != RunType.Paper ? [] : run.RetainedEvidenceReferences
            .Select(static reference => reference.Trim())
            .Where(static reference => EvidenceVaultReference.TryParseCanonical(reference, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static PromotionApprovalBlocker[] ReadApprovalBlockers(StrategyRunEntry run, RunType targetMode, string[] citableEvidence)
    {
        var blockers = new List<PromotionApprovalBlocker>();
        if (DescribeSimulatedProvenance(run) is { } simulated)
            blockers.Add(new(PromotionApprovalBlockerCodes.SimulatedData, simulated));
        if (targetMode == RunType.Paper && citableEvidence.Length == 0)
        {
            blockers.Add(new(PromotionApprovalBlockerCodes.EvidenceReferenceMissing,
                "This run was recorded without an Evidence Vault reference, so its approval checks have nothing to cite. " +
                "Evidence is fixed when a run is recorded and cannot be added later. Retain the source document in Evidence Workbench, " +
                "run the backtest again with that reference selected, and promote the new run."));
        }
        return [.. blockers];
    }

    private static string? DescribeSimulatedProvenance(StrategyRunEntry run) =>
        !string.IsNullOrWhiteSpace(run.DataProvenanceToken)
            && !string.Equals(run.DataProvenanceToken.Trim(), "real", StringComparison.OrdinalIgnoreCase)
                ? $"Source run {run.RunId} is marked '{run.DataProvenanceToken.Trim().ToLowerInvariant()}': " +
                  "figures derived from simulated or seeded data cannot enter promotion evidence."
                : null;

    private static PromotionChecklistReview[]? NormalizeChecklistReviews(PromotionChecklistReview[]? reviews) =>
        reviews?.Select(static review => new PromotionChecklistReview(
            PromotionApprovalChecklist.NormalizeItem(review?.Item),
            string.IsNullOrWhiteSpace(review?.EvidenceReference) ? null : review.EvidenceReference.Trim(),
            string.IsNullOrWhiteSpace(review?.Note) ? null : review.Note.Trim())).ToArray();

    /// <summary>
    /// Refuses item-by-item reviews that do not cover the checklist or disagree with the evidence
    /// filed under it. Null reviews come from a caller that sent only the checklist; the record then
    /// shows that no item-level review was given.
    /// </summary>
    private static string? ValidateChecklistReviews(
        RunType targetRunType, PromotionChecklistReview[]? reviews, string[] evidenceReferences)
    {
        if (reviews is null)
            return null;
        var required = PromotionApprovalChecklist.CreateRequiredFor(targetRunType);
        var missing = required.Where(item => reviews.All(review => review.Item != item)).ToArray();
        if (missing.Length > 0)
            return $"Confirm each checklist item separately. Not confirmed: {string.Join(", ", missing)}.";
        if (reviews.GroupBy(static review => review.Item).FirstOrDefault(static group => group.Count() > 1) is { } repeated)
            return $"Checklist item {repeated.Key} was reviewed more than once.";
        foreach (var review in reviews)
        {
            if (!required.Contains(review.Item))
                return $"'{review.Item}' is not a checklist item for this promotion.";
            var filed = evidenceReferences
                .Where(reference => PromotionEvidenceReference.GetRequirementKey(reference) == review.Item)
                .Select(PromotionEvidenceReference.GetValue)
                .ToArray();
            if (review.EvidenceReference is null || !filed.Contains(review.EvidenceReference, StringComparer.OrdinalIgnoreCase))
                return $"The review of {review.Item} must name the evidence filed under that item.";
        }
        return null;
    }

    /// <summary>
    /// Refuses acknowledgements that leave out a warning, including one whose facts changed since it
    /// was read. Null acknowledgements come from a caller that did not show the disclosures; the
    /// record then keeps them without any acknowledgement.
    /// </summary>
    private static string? ValidateAcknowledgements(string[]? acknowledged, PromotionEvaluationResult evaluation)
    {
        if (acknowledged is null)
            return null;
        var outstanding = evaluation.Disclosures
            .Where(disclosure => disclosure.RequiresAcknowledgement && !acknowledged.Contains(disclosure.Id, StringComparer.Ordinal))
            .ToArray();
        return outstanding.Length == 0 ? null
            : $"Acknowledge before approving: {string.Join("; ", outstanding.Select(static disclosure => disclosure.Title))}. " +
              "Evaluate the run again if these changed since you read them.";
    }
}
