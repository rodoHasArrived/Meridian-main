using System.Globalization;
using System.Text;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Turns strategy builder research into a retained record: the thesis behind a saved definition,
/// research the server ran on exactly that revision, later re-runs of it, and a review of whether
/// the saved revision has the evidence expected before deployment is prepared.
/// </summary>
/// <remarks>
/// Evidence is never taken from the caller. The service loads the saved definition, checks it is
/// the revision the researcher named, runs the research itself and keeps what it found beside a
/// snapshot of the definition. Nothing here approves, promotes or trades; promotion to paper or
/// live remains the governed Strategy Designer path.
/// </remarks>
public sealed class StrategyBuilderEvidenceService(
    StrategyDefinitionStore definitions,
    StrategyBuilderEvidenceStore store,
    StrategyBuilderBacktestService backtests,
    StrategyBuilderResearchService research,
    TimeProvider? clock = null)
{
    /// <summary>Evidence older than this is reported stale unless the caller chooses another age.</summary>
    public const int DefaultMaxEvidenceAgeDays = 90;

    /// <summary>Longest evidence age a caller may ask the review to accept.</summary>
    public const int MaxEvidenceAgeDaysLimit = 3_650;

    /// <summary>Longest thesis field.</summary>
    public const int MaxThesisFieldLength = 4_000;

    /// <summary>Longest note kept with a record.</summary>
    public const int MaxNoteLength = 2_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Returns everything retained about a definition with its readiness review, or <c>null</c>
    /// when the scope has neither the definition nor any research under that identifier.
    /// </summary>
    public async Task<StrategyBuilderResearchFile?> GetFileAsync(
        string tenantId, string companyId, string definitionId, int? maxEvidenceAgeDays = null, CancellationToken ct = default)
    {
        var saved = await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        var records = await store.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        if (saved is null && records.IsEmpty)
            return null;

        var currentFingerprint = saved is null ? null : StrategyDefinitionStore.ComputeEconomicFingerprint(saved.Definition);
        var latestChecks = records.Checks
            .GroupBy(check => check.EvidenceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var entries = records.Evidence
            .Select(record => new StrategyBuilderEvidenceEntry(
                record with { Definition = null },
                Applicability(record, saved, currentFingerprint),
                latestChecks.GetValueOrDefault(record.EvidenceId)))
            .ToArray();

        StrategyBuilderValidation? validation = saved is null
            ? null
            : await backtests.ValidateAsync(saved.Definition, ct: ct).ConfigureAwait(false);
        var review = Review(
            saved, validation, records, entries,
            Math.Clamp(maxEvidenceAgeDays ?? DefaultMaxEvidenceAgeDays, 1, MaxEvidenceAgeDaysLimit),
            _clock.GetUtcNow());

        return new StrategyBuilderResearchFile(
            definitionId, saved?.Revision, records.Theses.LastOrDefault(), records.Theses, entries, review, records.Unreadable);
    }

    /// <summary>Returns one retained record with the definition it was run on, or <c>null</c>.</summary>
    public async Task<StrategyBuilderEvidenceRecord?> GetEvidenceAsync(
        string tenantId, string companyId, string definitionId, string evidenceId, CancellationToken ct = default)
    {
        if (!StrategyBuilderEvidenceStore.IsValidRecordId(evidenceId))
            return null;

        var records = await store.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        return records.Evidence.FirstOrDefault(record => string.Equals(record.EvidenceId, evidenceId, StringComparison.Ordinal));
    }

    /// <summary>Records the thesis behind a saved definition. An earlier thesis is kept, not replaced.</summary>
    public async Task<StrategyBuilderEvidenceResult> SaveThesisAsync(
        string tenantId, string companyId, string actor, string definitionId, StrategyBuilderThesis? thesis, CancellationToken ct = default)
    {
        if (thesis is null)
            return Refused("A thesis is required.");

        var cleaned = new StrategyBuilderThesis(
            (thesis.Rationale ?? "").Trim(),
            (thesis.ExpectedEdge ?? "").Trim(),
            (thesis.FalsificationCriterion ?? "").Trim(),
            string.IsNullOrWhiteSpace(thesis.Benchmark) ? null : thesis.Benchmark.Trim(),
            string.IsNullOrWhiteSpace(thesis.Horizon) ? null : thesis.Horizon.Trim());
        if (cleaned.Rationale.Length == 0)
            return Refused("Say why the strategy should earn a return.");
        if (cleaned.ExpectedEdge.Length == 0)
            return Refused("Say where the return is expected to come from.");
        if (cleaned.FalsificationCriterion.Length == 0)
            return Refused("Say what result would mean the idea is wrong.");
        if (new[] { cleaned.Rationale, cleaned.ExpectedEdge, cleaned.FalsificationCriterion, cleaned.Benchmark, cleaned.Horizon }
            .Any(text => text is { Length: > MaxThesisFieldLength }))
        {
            return Refused($"Each part of the thesis can be at most {MaxThesisFieldLength} characters.");
        }

        if (await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false) is not { } saved)
            return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.NotFound, "The strategy definition was not found. Save it before recording its thesis.");

        var revision = await store.AppendThesisAsync(
            tenantId, companyId, definitionId, cleaned, actor, saved.Revision, _clock.GetUtcNow(), ct).ConfigureAwait(false);
        return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Thesis: revision);
    }

    /// <summary>
    /// Runs the requested research on the saved definition and keeps the result. Refused, with
    /// nothing written, when the saved definition is not the revision named, when the request
    /// carries its own definition, or when the research produces no result.
    /// </summary>
    public async Task<StrategyBuilderEvidenceResult> RecordAsync(
        string tenantId,
        string companyId,
        string actor,
        string definitionId,
        StrategyBuilderRecordEvidenceRequest? request,
        CancellationToken ct = default)
    {
        if (request is null)
            return Refused("A request is required.");
        if (!Enum.IsDefined(request.Kind))
            return Refused("Unknown kind of research.");
        if (request.Backtest is null)
            return Refused("The window, capital and costs of the research are required.");
        if (request.Backtest.Definition is not null)
            return Refused("Evidence is recorded for the saved definition. Save your changes, then record without sending a definition.");
        if (string.IsNullOrWhiteSpace(request.ExpectedRevision))
            return Refused("Name the revision the evidence is for.");
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > MaxNoteLength })
            return Refused($"A note can be at most {MaxNoteLength} characters.");

        if (await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false) is not { } saved)
            return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.NotFound, "The strategy definition was not found. Save it before recording evidence.");
        if (!string.Equals(saved.Revision, request.ExpectedRevision, StringComparison.Ordinal))
        {
            return new StrategyBuilderEvidenceResult(
                StrategyBuilderEvidenceStatus.RevisionConflict,
                "The saved definition changed. Reopen the latest revision before recording evidence for it.",
                saved.Revision);
        }

        var assumptions = request.Backtest;
        var backtest = assumptions with { Definition = saved.Definition };
        var recordedAt = _clock.GetUtcNow();
        var record = new StrategyBuilderEvidenceRecord(
            StrategyBuilderEvidenceStore.NewId(recordedAt),
            saved.DefinitionId,
            saved.Revision,
            StrategyDefinitionStore.ComputeEconomicFingerprint(saved.Definition),
            request.Kind,
            recordedAt,
            string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
            assumptions,
            [],
            saved.Definition,
            note);

        string? error;
        switch (request.Kind)
        {
            case StrategyBuilderEvidenceKind.Backtest:
                {
                    var response = await backtests.RunAsync(backtest, ct).ConfigureAwait(false);
                    error = response.Summary switch
                {
                    null => response.Error ?? "The backtest produced no result.",
                    // Bars outside the window leave a run with nothing in it, which shows nothing about the strategy.
                    { TradingDays: 0 } => "The window holds no trading days for the definition's instruments, so there is nothing to keep as evidence.",
                    _ => null
                };
                    if (error is null)
                    {
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            Backtest = new StrategyBuilderBacktestEvidence(
                                response.Summary!, response.Baseline, response.Attribution, response.TradeStatistics,
                                response.DataQuality?.Warnings ?? [], OutcomeFingerprint(response))
                        };
                    }

                    break;
                }

            case StrategyBuilderEvidenceKind.WalkForward:
                {
                    var response = await research.WalkForwardAsync(
                        new StrategyBuilderWalkForwardRequest(
                            backtest, request.Parameters, request.TrainingDays, request.TestDays, request.StepDays,
                            request.AnchoredTraining, request.Objective), ct).ConfigureAwait(false);
                    error = response.Windows is null ? response.Error ?? "The walk-forward study produced no result." : null;
                    if (error is null)
                    {
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            WalkForward = new StrategyBuilderWalkForwardEvidence(
                                request.TrainingDays, request.TestDays, request.StepDays, request.AnchoredTraining, response.Objective,
                                request.Parameters ?? [], response.Windows!.Count,
                                response.Windows.Count(window => window.Test is { Summary: not null }),
                                response.OutOfSampleNetPnl, response.OutOfSampleRuleContribution, response.OutOfSampleClosedTrades,
                                response.OutOfSampleWinRate, response.MeanTrainObjective, response.MeanTestObjective)
                        };
                    }

                    break;
                }

            case StrategyBuilderEvidenceKind.CostSensitivity:
                {
                    var response = await research.CostSensitivityAsync(
                        new StrategyBuilderCostSensitivityRequest(backtest, request.SlippageBasisPoints), ct).ConfigureAwait(false);
                    error = response.Runs is null
                        ? response.Error ?? "The cost study produced no result."
                        : response.Runs.All(run => run.Run.Summary is null)
                            ? response.Runs.FirstOrDefault(run => run.Run.Error is not null)?.Run.Error ?? "No slippage level produced a result."
                            : null;
                    if (error is null)
                    {
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            CostSensitivity = new StrategyBuilderCostEvidence(
                                [.. response.Runs!.Select(run => new StrategyBuilderCostLevel(run.SlippageBasisPoints, run.Run.RuleContribution, run.Run.Summary?.NetPnl))],
                                response.BreakevenSlippageBasisPoints)
                        };
                    }

                    break;
                }

            default:
                {
                    var response = await research.SweepAsync(
                        new StrategyBuilderSweepRequest(backtest, request.Parameters, request.Objective, request.PriorTrials), ct).ConfigureAwait(false);
                    error = response.Runs is null ? response.Error ?? "The sweep produced no result." : null;
                    if (error is null)
                    {
                        var best = response.BestRun is { } index ? response.Runs![index] : null;
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            Sweep = new StrategyBuilderSweepEvidence(
                                response.Objective, request.Parameters ?? [], response.Runs!.Count,
                                response.Runs.Count(run => run.Summary is null), request.PriorTrials,
                                best?.Parameters, best?.Objective, response.Selection, response.Stability?.WorstRetention)
                        };
                    }

                    break;
                }
        }

        if (error is not null)
            return Refused(error);

        return await store.AppendEvidenceAsync(tenantId, companyId, record, ct).ConfigureAwait(false)
            ? new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Evidence: record)
            : new StrategyBuilderEvidenceResult(
                StrategyBuilderEvidenceStatus.LimitReached,
                $"This definition already holds {StrategyBuilderEvidenceStore.MaxEvidencePerDefinition} evidence records, the most that are kept.");
    }

    /// <summary>
    /// Runs a retained backtest again, on the definition and assumptions it kept, and records
    /// whether the result was the same. The evidence itself is not changed.
    /// </summary>
    public async Task<StrategyBuilderEvidenceResult> ReproduceAsync(
        string tenantId, string companyId, string actor, string definitionId, string evidenceId, CancellationToken ct = default)
    {
        if (await GetEvidenceAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false) is not { } record)
            return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.NotFound, "The evidence was not found.");
        if (record is not { Kind: StrategyBuilderEvidenceKind.Backtest, Backtest: { } recorded, Definition: { } definition })
            return Refused("Only a retained backtest can be run again for comparison.");

        var response = await backtests.RunAsync(record.Assumptions with { Definition = definition }, ct).ConfigureAwait(false);
        var checkedAt = _clock.GetUtcNow();
        StrategyBuilderReproductionCheck check;
        if (response.Summary is null)
        {
            check = new StrategyBuilderReproductionCheck(
                StrategyBuilderEvidenceStore.NewId(checkedAt), evidenceId, checkedAt, Actor(actor),
                StrategyBuilderReproductionOutcome.CouldNotRun,
                $"The run could not be completed: {response.Error ?? "no result was produced"}",
                recorded.Summary.NetPnl, null, recorded.Summary.FillCount, null);
        }
        else
        {
            var same = string.Equals(OutcomeFingerprint(response), recorded.OutcomeFingerprint, StringComparison.Ordinal);
            check = new StrategyBuilderReproductionCheck(
                StrategyBuilderEvidenceStore.NewId(checkedAt), evidenceId, checkedAt, Actor(actor),
                same ? StrategyBuilderReproductionOutcome.Reproduced : StrategyBuilderReproductionOutcome.Diverged,
                same
                    ? "The same definition and assumptions produced the same daily equity and fills."
                    : "The same definition and assumptions produced a different result. Something the run reads has changed since the evidence was recorded: stored bars, dividends or corporate actions, Security Master records, or the engine. The comparison cannot say which.",
                recorded.Summary.NetPnl, response.Summary.NetPnl, recorded.Summary.FillCount, response.Summary.FillCount);
        }

        await store.AppendCheckAsync(tenantId, companyId, definitionId, check, ct).ConfigureAwait(false);
        return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Check: check);
    }

    /// <summary>
    /// Hash of a backtest's daily equity, headline counts and listed fills. Two runs share it
    /// only when they produced the same result.
    /// </summary>
    public static string OutcomeFingerprint(StrategyBuilderBacktestResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var text = new StringBuilder();
        if (response.Summary is { } summary)
        {
            text.Append(CultureInfo.InvariantCulture, $"summary|{summary.FinalEquity}|{summary.FillCount}|{summary.TotalTrades}|{summary.TotalCommissions}|{summary.CashEventIncome}\n");
        }

        foreach (var point in response.Equity ?? [])
            text.Append(CultureInfo.InvariantCulture, $"equity|{point.Date:yyyy-MM-dd}|{point.Equity}\n");
        foreach (var fill in response.Fills ?? [])
            text.Append(CultureInfo.InvariantCulture, $"fill|{fill.Date:yyyy-MM-dd}|{fill.Symbol}|{fill.Quantity}|{fill.Price}|{fill.Commission}\n");
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <summary>
    /// Reviews the saved revision against the evidence retained for it. Pure: it reads what it is
    /// given and writes nothing. Evidence run on a revision that trades differently never counts.
    /// </summary>
    public static StrategyBuilderReadinessReview Review(
        StrategyBuilderSavedDefinition? saved,
        StrategyBuilderValidation? validation,
        StrategyBuilderResearchRecords records,
        IReadOnlyList<StrategyBuilderEvidenceEntry> entries,
        int maxEvidenceAgeDays,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(entries);
        if (saved is null)
        {
            return new StrategyBuilderReadinessReview(
                StrategyBuilderReadinessOutcome.DefinitionMissing, now, maxEvidenceAgeDays,
                [
                    new("definition", "A saved definition", true, StrategyBuilderReadinessStatus.Missing,
                        "The definition is no longer saved. Its retained research can still be read, but there is no revision to review.", [])
                ],
                entries.Count);
        }

        var applicable = entries
            .Where(entry => entry.Applicability is StrategyBuilderEvidenceApplicability.Current or StrategyBuilderEvidenceApplicability.LabelOnlyDifference)
            .ToArray();
        var superseded = entries.Where(entry => entry.Applicability == StrategyBuilderEvidenceApplicability.Superseded).ToArray();
        StrategyBuilderEvidenceEntry? Latest(StrategyBuilderEvidenceKind kind) => applicable.FirstOrDefault(entry => entry.Record.Kind == kind);
        bool TooOld(StrategyBuilderEvidenceEntry entry) => now - entry.Record.RecordedAt > TimeSpan.FromDays(maxEvidenceAgeDays);
        string Age(StrategyBuilderEvidenceEntry entry) =>
            $"recorded {entry.Record.RecordedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} by {entry.Record.RecordedBy}";
        string Gap(string what) => superseded.Length > 0
            ? $"No {what} is retained for the saved revision. {Count(superseded.Length, "record")} for earlier revisions cannot stand in for it."
            : $"No {what} is retained for the saved revision.";

        var requirements = new List<StrategyBuilderReadinessRequirement>();

        // 1. The definition itself.
        var errors = validation?.Diagnostics.Count(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error) ?? 0;
        requirements.Add(validation is { IsRunnable: true }
            ? new("definition", "A definition that can be run", true, StrategyBuilderReadinessStatus.Satisfied,
                "The saved definition has no errors.", [])
            : new("definition", "A definition that can be run", true, StrategyBuilderReadinessStatus.Missing,
                validation is null ? "The saved definition could not be checked." : $"The saved definition has {Count(errors, "error")} and cannot be run.", []));

        // 2. The thesis.
        var thesis = records.Theses.LastOrDefault();
        requirements.Add(thesis is null
            ? new("thesis", "A written thesis with the result that would disprove it", true, StrategyBuilderReadinessStatus.Missing,
                "No thesis is recorded. Write down why the strategy should work and what result would mean it does not.", [])
            : new("thesis", "A written thesis with the result that would disprove it", true, StrategyBuilderReadinessStatus.Satisfied,
                $"Drop the idea if: {thesis.Thesis.FalsificationCriterion}", []));

        // 3. A backtest of this revision, recent and still reproducible.
        var backtest = Latest(StrategyBuilderEvidenceKind.Backtest);
        if (backtest is null)
        {
            requirements.Add(new("backtest", "A retained backtest of the saved revision", true, StrategyBuilderReadinessStatus.Missing, Gap("backtest"), []));
        }
        else if (backtest.LatestCheck is { Outcome: StrategyBuilderReproductionOutcome.Diverged } diverged)
        {
            requirements.Add(new("backtest", "A retained backtest of the saved revision", true, StrategyBuilderReadinessStatus.Stale,
                FormattableString.Invariant($"The backtest {Age(backtest)} no longer reproduces: net result {diverged.RecordedNetPnl:0.00} then, {diverged.ObservedNetPnl:0.00} when re-run on {diverged.CheckedAt.UtcDateTime:yyyy-MM-dd}. Record a new backtest on the current data."),
                [backtest.Record.EvidenceId]));
        }
        else if (TooOld(backtest))
        {
            requirements.Add(new("backtest", "A retained backtest of the saved revision", true, StrategyBuilderReadinessStatus.Stale,
                $"The latest backtest was {Age(backtest)}, more than {maxEvidenceAgeDays} days ago.", [backtest.Record.EvidenceId]));
        }
        else
        {
            var summary = backtest.Record.Backtest!.Summary;
            requirements.Add(new("backtest", "A retained backtest of the saved revision", true, StrategyBuilderReadinessStatus.Satisfied,
                FormattableString.Invariant($"Net result {summary.NetPnl:0.00} on {summary.InitialCapital:0.00} from {backtest.Record.Assumptions.From:yyyy-MM-dd} to {backtest.Record.Assumptions.To:yyyy-MM-dd}, {Age(backtest)}.")
                + (backtest.Applicability == StrategyBuilderEvidenceApplicability.LabelOnlyDifference
                    ? " It was run before the name, description or version label last changed; what the strategy trades is the same."
                    : ""),
                [backtest.Record.EvidenceId]));
        }

        // 4. What the trade rules added over holding the base allocation, after costs.
        if (saved.Definition.Rules.Count == 0)
        {
            requirements.Add(new("rule-contribution", "Trade rules that add to the baseline after costs", false, StrategyBuilderReadinessStatus.NotApplicable,
                "The definition has no trade rules, so there is no baseline to compare against.", []));
        }
        else if (backtest?.Record.Backtest?.Attribution is not { } attribution)
        {
            requirements.Add(new("rule-contribution", "Trade rules that add to the baseline after costs", false, StrategyBuilderReadinessStatus.Missing,
                backtest is null ? Gap("backtest") : "The retained backtest has no baseline run, so what the rules added is not known.",
                backtest is null ? [] : [backtest.Record.EvidenceId]));
        }
        else
        {
            requirements.Add(new("rule-contribution", "Trade rules that add to the baseline after costs", false,
                attribution.RuleContribution > 0m ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired,
                FormattableString.Invariant($"The rules added {attribution.RuleContribution:0.00} to a baseline of {attribution.BaselineNetPnl:0.00} after {attribution.Commissions:0.00} of commission.")
                + (attribution.RuleContribution > 0m ? "" : " The rules did not improve on holding the base allocation."),
                [backtest.Record.EvidenceId]));
        }

        // 5. Out-of-sample evidence.
        var walkForward = Latest(StrategyBuilderEvidenceKind.WalkForward);
        if (walkForward is null)
        {
            requirements.Add(new("out-of-sample", "A walk-forward study of the saved revision", true, StrategyBuilderReadinessStatus.Missing, Gap("walk-forward study"), []));
        }
        else if (TooOld(walkForward))
        {
            requirements.Add(new("out-of-sample", "A walk-forward study of the saved revision", true, StrategyBuilderReadinessStatus.Stale,
                $"The latest walk-forward study was {Age(walkForward)}, more than {maxEvidenceAgeDays} days ago.", [walkForward.Record.EvidenceId]));
        }
        else
        {
            var study = walkForward.Record.WalkForward!;
            var scored = study.WindowsScored > 0 && study.OutOfSampleRuleContribution is not null;
            requirements.Add(new("out-of-sample", "A walk-forward study of the saved revision", true,
                !scored || study.OutOfSampleRuleContribution <= 0m ? StrategyBuilderReadinessStatus.ReviewRequired : StrategyBuilderReadinessStatus.Satisfied,
                !scored
                    ? $"None of the {Count(study.Windows, "window")} produced an out-of-sample result."
                    : FormattableString.Invariant($"Over {study.WindowsScored} of {Count(study.Windows, "window")} the rules added {study.OutOfSampleRuleContribution:0.00} out of sample across {Count(study.OutOfSampleClosedTrades, "closed trade")}.")
                        + (study.OutOfSampleRuleContribution <= 0m ? " The rules did not add to the baseline on data they were not chosen on." : ""),
                [walkForward.Record.EvidenceId]));
        }

        // 6. Cost sensitivity, read against the slippage the backtest assumed.
        var cost = Latest(StrategyBuilderEvidenceKind.CostSensitivity);
        if (cost is null)
        {
            requirements.Add(new("cost-sensitivity", "A cost study of the saved revision", true, StrategyBuilderReadinessStatus.Missing, Gap("cost study"), []));
        }
        else if (TooOld(cost))
        {
            requirements.Add(new("cost-sensitivity", "A cost study of the saved revision", true, StrategyBuilderReadinessStatus.Stale,
                $"The latest cost study was {Age(cost)}, more than {maxEvidenceAgeDays} days ago.", [cost.Record.EvidenceId]));
        }
        else
        {
            var study = cost.Record.CostSensitivity!;
            var scoredLevels = study.Levels.Where(level => level.RuleContribution is not null).ToArray();
            var assumed = (backtest ?? cost).Record.Assumptions.SlippageBasisPoints;
            var (status, detail) = study.BreakevenSlippageBasisPoints switch
            {
                { } breakeven when breakeven <= assumed => (StrategyBuilderReadinessStatus.ReviewRequired,
                    FormattableString.Invariant($"The rules stop adding to the baseline at {breakeven:0.#} bp of slippage, at or below the {assumed:0.#} bp the backtest assumed.")),
                { } breakeven => (StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"The rules stop adding to the baseline at {breakeven:0.#} bp of slippage; the backtest assumed {assumed:0.#} bp.")),
                _ when scoredLevels.Length > 0 && scoredLevels[0].RuleContribution <= 0m => (StrategyBuilderReadinessStatus.ReviewRequired,
                    FormattableString.Invariant($"The rules already add nothing at the cheapest level tested ({scoredLevels[0].SlippageBasisPoints:0.#} bp), so cost is not what holds the result back.")),
                _ => (StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"The rules keep adding to the baseline up to the most expensive level tested ({scoredLevels[^1].SlippageBasisPoints:0.#} bp); the backtest assumed {assumed:0.#} bp."))
            };
            requirements.Add(new("cost-sensitivity", "A cost study of the saved revision", true, status, detail, [cost.Record.EvidenceId]));
        }

        // 7. How many variants were tried before this one was chosen.
        var sweep = Latest(StrategyBuilderEvidenceKind.Sweep);
        if (saved.Definition.Parameters.Count == 0)
        {
            requirements.Add(new("selection", "An account of the variants tried", false, StrategyBuilderReadinessStatus.NotApplicable,
                "The definition has no parameters to search over.", []));
        }
        else if (sweep is null)
        {
            requirements.Add(new("selection", "An account of the variants tried", false, StrategyBuilderReadinessStatus.Missing,
                "No parameter sweep is retained for the saved revision, so how many variants were tried before this one is not on record.", []));
        }
        else
        {
            var study = sweep.Record.Sweep!;
            var differing = (study.SelectedParameters ?? new Dictionary<string, double>())
                .Where(pair => !saved.Definition.Parameters.TryGetValue(pair.Key, out var value) || value != pair.Value)
                .Select(pair => pair.Key)
                .ToArray();
            var trials = study.Runs + study.PriorTrials;
            var (status, detail) = study switch
            {
                { SelectedParameters: null } => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"None of the {Count(study.Runs, "run")} could be ranked."),
                _ when differing.Length > 0 => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The sweep of {Count(trials, "variant")} chose different values for {string.Join(", ", differing)} than the saved revision uses, so its statistics describe another variant."),
                { Selection: { Status: StrategyBuilderSelectionStatus.Computed, DeflatedSharpe: { } deflated } } => (
                    deflated < 0.95 ? StrategyBuilderReadinessStatus.ReviewRequired : StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"The saved parameters are the best of {Count(trials, "variant")}. Allowing for that search, the probability its Sharpe ratio is above what chance alone would produce is {deflated:0.00}.")),
                _ => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The saved parameters are the best of {Count(trials, "variant")}, but the allowance for that search could not be computed{(study.Selection?.Reason is { Length: > 0 } reason ? $": {reason}" : ".")}")
            };
            requirements.Add(new("selection", "An account of the variants tried", false, status, detail, [sweep.Record.EvidenceId]));
        }

        // 8. What the run reported about its own input data.
        if (backtest?.Record.Backtest is { } quality)
        {
            requirements.Add(quality.DataQualityWarnings.Count == 0
                ? new("data-quality", "Input data without reported problems", false, StrategyBuilderReadinessStatus.Satisfied,
                    "The retained backtest reported no problems with its input data.", [backtest.Record.EvidenceId])
                : new("data-quality", "Input data without reported problems", false, StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The retained backtest reported {Count(quality.DataQualityWarnings.Count, "data finding")}: {quality.DataQualityWarnings[0]}", [backtest.Record.EvidenceId]));
        }
        else
        {
            requirements.Add(new("data-quality", "Input data without reported problems", false, StrategyBuilderReadinessStatus.Missing, Gap("backtest"), []));
        }

        // 9. Whether the backtest has been run again since it was recorded.
        if (backtest is not null)
        {
            requirements.Add(backtest.LatestCheck switch
            {
                { Outcome: StrategyBuilderReproductionOutcome.Reproduced } check => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Satisfied,
                    $"Re-run on {check.CheckedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} with the same result.", [backtest.Record.EvidenceId]),
                { Outcome: StrategyBuilderReproductionOutcome.Diverged } check => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Stale,
                    check.Detail, [backtest.Record.EvidenceId]),
                { } check => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.ReviewRequired,
                    check.Detail, [backtest.Record.EvidenceId]),
                _ => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Missing,
                    "The retained backtest has not been run again since it was recorded.", [backtest.Record.EvidenceId])
            });
        }

        var latestSuperseded = records.Evidence.FirstOrDefault(record =>
            superseded.Any(entry => string.Equals(entry.Record.EvidenceId, record.EvidenceId, StringComparison.Ordinal)));
        return new StrategyBuilderReadinessReview(
            requirements.Any(requirement => requirement.Mandatory
                && requirement.Status is StrategyBuilderReadinessStatus.Missing or StrategyBuilderReadinessStatus.Stale)
                ? StrategyBuilderReadinessOutcome.EvidenceIncomplete
                : requirements.Any(requirement => requirement.Status == StrategyBuilderReadinessStatus.ReviewRequired)
                    ? StrategyBuilderReadinessOutcome.FindingsToReview
                    : StrategyBuilderReadinessOutcome.EvidenceComplete,
            now,
            maxEvidenceAgeDays,
            requirements,
            superseded.Length,
            latestSuperseded?.DefinitionRevision,
            latestSuperseded?.Definition is { } earlier ? StrategyDefinitionChanges.Between(earlier, saved.Definition) : null);
    }

    private static StrategyBuilderEvidenceApplicability Applicability(
        StrategyBuilderEvidenceRecord record, StrategyBuilderSavedDefinition? saved, string? currentFingerprint) =>
        saved is null
            ? StrategyBuilderEvidenceApplicability.DefinitionMissing
            : string.Equals(record.DefinitionRevision, saved.Revision, StringComparison.Ordinal)
                ? StrategyBuilderEvidenceApplicability.Current
                : string.Equals(record.EconomicFingerprint, currentFingerprint, StringComparison.Ordinal)
                    ? StrategyBuilderEvidenceApplicability.LabelOnlyDifference
                    : StrategyBuilderEvidenceApplicability.Superseded;

    private static string Count(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count.ToString(CultureInfo.InvariantCulture)} {noun}s";

    private static string Actor(string actor) => string.IsNullOrWhiteSpace(actor) ? "unknown" : actor;

    private static StrategyBuilderEvidenceResult Refused(string error) => new(StrategyBuilderEvidenceStatus.Refused, error);
}
