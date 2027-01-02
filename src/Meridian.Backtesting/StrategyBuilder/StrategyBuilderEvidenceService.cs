using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Strategies.Artifacts;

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
    TimeProvider? clock = null,
    StrategyArtifactRegistry? artifacts = null,
    StrategyBuilderTrialService? trialCounts = null)
{
    /// <summary>Evidence older than this is reported stale unless the caller chooses another age.</summary>
    public const int DefaultMaxEvidenceAgeDays = 90;

    /// <summary>Longest evidence age a caller may ask the review to accept.</summary>
    public const int MaxEvidenceAgeDaysLimit = 3_650;

    /// <summary>Longest thesis field.</summary>
    public const int MaxThesisFieldLength = 4_000;

    /// <summary>Longest note kept with a record.</summary>
    public const int MaxNoteLength = 2_000;

    /// <summary>Most cash events a recorded request may carry.</summary>
    public const int MaxCashEvents = 5_000;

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
        var checksByEvidence = records.Checks.ToLookup(check => check.EvidenceId, StringComparer.Ordinal);
        var entries = records.Evidence
            .Select(record => new StrategyBuilderEvidenceEntry(
                record with { Definition = null },
                Applicability(record, saved, currentFingerprint),
                checksByEvidence[record.EvidenceId].FirstOrDefault(),
                checksByEvidence[record.EvidenceId].FirstOrDefault(IsConclusive)))
            .ToArray();

        StrategyBuilderValidation? validation = saved is null
            ? null
            : await backtests.ValidateAsync(saved.Definition, DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime), ct).ConfigureAwait(false);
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
        if ((await store.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false)).Theses.Count >= StrategyBuilderEvidenceStore.MaxThesesPerDefinition)
        {
            return new StrategyBuilderEvidenceResult(
                StrategyBuilderEvidenceStatus.LimitReached,
                $"This definition already holds {StrategyBuilderEvidenceStore.MaxThesesPerDefinition} versions of its thesis, the most that are kept.");
        }

        var revision = await store.AppendThesisAsync(
            tenantId, companyId, definitionId, cleaned, actor, saved.Revision, _clock.GetUtcNow(), ct).ConfigureAwait(false);
        return new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Thesis: revision);
    }

    /// <summary>
    /// Runs the requested research on the saved definition and keeps the result. Refused, with
    /// nothing written, when the saved definition is not the revision named, when the request
    /// carries its own definition, or when the research produces no result.
    /// </summary>
    public Task<StrategyBuilderEvidenceResult> RecordAsync(
        string tenantId,
        string companyId,
        string actor,
        string definitionId,
        StrategyBuilderRecordEvidenceRequest? request,
        CancellationToken ct = default) =>
        RecordCoreAsync(tenantId, companyId, actor, definitionId, request, null, ct);

    // Only the worker can reserve an evidence ID. Persisting it before replay lets recovery
    // recognize an append that finished just before a process failure, without repeating it.
    internal async Task<StrategyBuilderEvidenceResult> RecordCoreAsync(
        string tenantId, string companyId, string actor, string definitionId,
        StrategyBuilderRecordEvidenceRequest? request, ResearchCapture? capture, CancellationToken ct)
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

        // Checked before any research runs, so a request that cannot be kept costs nothing.
        if (!string.Equals(saved.Revision, StrategyDefinitionStore.ComputeRevision(saved.Definition), StringComparison.Ordinal))
            return Refused("The saved definition does not match its recorded revision. Save it again before recording evidence.");
        if (request.Backtest.CashEvents is { Count: > MaxCashEvents })
            return Refused($"At most {MaxCashEvents} cash events can be kept with a record.");
        if (await store.CountEvidenceAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false) >= StrategyBuilderEvidenceStore.MaxEvidencePerDefinition)
            return LimitReached();

        // A record keeps no benchmark figure, so neither its assumptions nor its runs name one.
        var (assumptions, benchmarkError) = StrategyBuilderBacktestService.ForStudy(request.Backtest);
        if (benchmarkError is not null)
            return Refused(benchmarkError);
        var backtest = assumptions! with { Definition = saved.Definition, CaptureReplayBars = capture is not null };
        var recordedAt = _clock.GetUtcNow();
        var record = new StrategyBuilderEvidenceRecord(
            capture?.RecordId ?? StrategyBuilderEvidenceStore.NewId(recordedAt),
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

        // The read starts before a retained record exists. Keep disposal suspended until the
        // evidence is committed or the run ends, without holding up other reference writers.
        using var researchLease = await store.BeginResearchAsync(ct).ConfigureAwait(false);
        string? error;
        switch (request.Kind)
        {
            case StrategyBuilderEvidenceKind.Backtest:
                {
                    // A recorded backtest is a variant tried like any other, so it is counted too.
                    var response = (trialCounts is null
                            ? null
                            : await trialCounts.BacktestAsync(tenantId, companyId, saved.DefinitionId, backtest, ct).ConfigureAwait(false))
                        ?? await backtests.RunAsync(backtest, ct).ConfigureAwait(false);
                    capture?.Observe(response);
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
                            Backtest = BacktestEvidence(response)
                        };
                    }

                    break;
                }

            case StrategyBuilderEvidenceKind.WalkForward:
                {
                    var response = await research.WalkForwardAsync(
                        new StrategyBuilderWalkForwardRequest(
                            backtest, request.Parameters, request.TrainingDays, request.TestDays, request.StepDays,
                            request.AnchoredTraining, request.Objective, EmbargoDays: request.EmbargoDays), ct).ConfigureAwait(false);
                    error = response.Windows switch
                    {
                        null => response.Error ?? "The walk-forward study produced no result.",
                        // Windows that all failed show nothing out of sample, which is not evidence.
                        var windows when !windows.Any(window => window.Test is { Summary.TradingDays: > 0 }) =>
                            windows.Select(window => window.Error ?? window.Test?.Error).FirstOrDefault(text => text is not null)
                            ?? "No walk-forward window produced an out-of-sample result, so there is nothing to keep as evidence.",
                        _ => null
                    };
                    if (error is null)
                    {
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            WalkForward = new StrategyBuilderWalkForwardEvidence(
                                request.TrainingDays, request.TestDays, request.StepDays, request.AnchoredTraining, response.Objective,
                                request.Parameters ?? [], response.Windows!.Count,
                                response.Windows.Count(window => window.Test is { Summary.TradingDays: > 0 }),
                                response.OutOfSampleNetPnl, response.OutOfSampleRuleContribution, response.OutOfSampleClosedTrades,
                                response.OutOfSampleWinRate, response.MeanTrainObjective, response.MeanTestObjective)
                            { Diagnostics = response.Diagnostics, EmbargoDays = request.EmbargoDays }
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
                        : response.Runs.All(run => run.Run.Summary is not { TradingDays: > 0 })
                            ? response.Runs.FirstOrDefault(run => run.Run.Error is not null)?.Run.Error ?? "No slippage level produced a result over any trading day, so there is nothing to keep as evidence."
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

            case StrategyBuilderEvidenceKind.SourceAgreement:
                {
                    var study = new StrategyBuilderProviderSensitivityRequest(backtest, Sources: request.Sources);
                    if (request.PriceToleranceBasisPoints is { } tolerance)
                        study = study with { PriceToleranceBasisPoints = tolerance };
                    var response = await research.ProviderSensitivityAsync(study, ct).ConfigureAwait(false);
                    error = response.Runs is null
                        ? response.Error ?? "The source comparison produced no result."
                        : response.AsStored is not { TradingDays: > 0 }
                            ? "The window holds no trading days for the definition's instruments, so there is nothing to keep as evidence."
                            : null;
                    if (error is null)
                    {
                        // A store with one source is kept as it is: that is what the data showed, and the
                        // review reads it as a comparison that could not be made, not as agreement.
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            SourceAgreement = SourceEvidence(response)
                        };
                    }

                    break;
                }

            default:
                {
                    // With the count wired, the retained sweep allows for the variants already tried on
                    // this definition. Its own combinations are recognized, so recording a sweep that
                    // was just run on screen does not count them twice.
                    var sweep = new StrategyBuilderSweepRequest(backtest, request.Parameters, request.Objective, request.PriorTrials);
                    var response = (trialCounts is null
                            ? null
                            : await trialCounts.SweepAsync(tenantId, companyId, saved.DefinitionId, sweep, ct).ConfigureAwait(false))
                        ?? await research.SweepAsync(sweep, ct).ConfigureAwait(false);
                    error = response.Runs is null
                        ? response.Error ?? "The sweep produced no result."
                        : response.Runs.All(run => run.Summary is not { TradingDays: > 0 })
                            ? response.Runs.FirstOrDefault(run => run.Error is not null)?.Error
                                ?? "No combination produced a result over any trading day, so there is nothing to keep as evidence."
                            : null;
                    if (error is null)
                    {
                        var best = response.BestRun is { } index ? response.Runs![index] : null;
                        record = record with
                        {
                            Warnings = response.Warnings ?? [],
                            Sweep = new StrategyBuilderSweepEvidence(
                                response.Objective, request.Parameters ?? [], response.Runs!.Count,
                                response.Runs.Count(run => run.Summary is null), request.PriorTrials,
                                best?.Parameters, best?.Objective, response.Selection, response.Stability?.WorstRetention, response.Overfitting)
                        };
                    }

                    break;
                }
        }

        if (error is not null)
            return Refused(error);

        if (saved.Definition.Series.Any(series => series.EconomicInput is not null))
        {
            if (artifacts is null)
                return Refused("The immutable composed research artifact registry is unavailable.");
            var artifact = StrategyArtifact.FromComposedResearch(tenantId, companyId, definitionId, saved.Definition);
            record = record with { StrategyArtifactId = await artifacts.RetainAsync(artifact, ct).ConfigureAwait(false) };
        }

        capture?.Verify(record);
        return await store.AppendEvidenceAsync(tenantId, companyId, record, ct).ConfigureAwait(false)
            ? new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Evidence: record)
            : LimitReached();
    }

    /// <summary>
    /// Runs a retained backtest again, on the definition and assumptions it kept, and records
    /// whether the result, and every figure the record states, was the same. The evidence itself is
    /// not changed.
    /// </summary>
    public async Task<StrategyBuilderEvidenceResult> ReproduceAsync(
        string tenantId, string companyId, string actor, string definitionId, string evidenceId, CancellationToken ct = default) =>
        (await RepeatAsync(tenantId, companyId, actor, definitionId, evidenceId, ct).ConfigureAwait(false)).Result;

    /// <summary><see cref="ReproduceAsync"/> with what the re-run itself found; null unless it produced a result.</summary>
    internal async Task<(StrategyBuilderEvidenceResult Result, StrategyBuilderBacktestEvidence? Observed, IReadOnlyList<string> Warnings)> RepeatAsync(
        string tenantId, string companyId, string actor, string definitionId, string evidenceId, CancellationToken ct,
        ResearchCapture? capture = null)
    {
        if (!StrategyBuilderEvidenceStore.IsValidRecordId(evidenceId))
            return (new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.NotFound, "The evidence was not found."), null, []);
        var all = await store.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        if (all.Evidence.FirstOrDefault(candidate => string.Equals(candidate.EvidenceId, evidenceId, StringComparison.Ordinal)) is not { } record)
            return (new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.NotFound, "The evidence was not found."), null, []);
        if (all.Checks.Count >= StrategyBuilderEvidenceStore.MaxChecksPerDefinition)
        {
            return (new StrategyBuilderEvidenceResult(
                StrategyBuilderEvidenceStatus.LimitReached,
                $"This definition already holds {StrategyBuilderEvidenceStore.MaxChecksPerDefinition} re-runs, the most that are kept."), null, []);
        }
        if (record is not { Kind: StrategyBuilderEvidenceKind.Backtest, Backtest: { } recorded, Definition: { } definition })
            return (Refused("Only a retained backtest can be run again for comparison."), null, []);

        capture?.Verify(record);
        var response = await backtests.RunAsync(record.Assumptions with
        {
            Definition = definition,
            CaptureReplayBars = capture is not null
        }, ct).ConfigureAwait(false);
        capture?.Observe(response);
        StrategyBuilderBacktestEvidence? observed = null;
        var checkedAt = _clock.GetUtcNow();
        StrategyBuilderReproductionCheck check;
        if (response.Summary is null)
        {
            check = new StrategyBuilderReproductionCheck(
                capture?.RecordId ?? StrategyBuilderEvidenceStore.NewId(checkedAt), evidenceId, checkedAt, Actor(actor),
                StrategyBuilderReproductionOutcome.CouldNotRun,
                $"The run could not be completed: {response.Error ?? "no result was produced"}",
                recorded.Summary.NetPnl, null, recorded.Summary.FillCount, null);
        }
        else
        {
            observed = BacktestEvidence(response);
            // The fingerprint says what the backtest gives, not what the record states beside it, so
            // the stated figures are compared too.
            var sameOutcome = string.Equals(observed.OutcomeFingerprint, recorded.OutcomeFingerprint, StringComparison.Ordinal);
            var differences = DescribeFigureDifferences(recorded, observed);
            var unchanged = await store.IsUnchangedAsync(tenantId, companyId, record, ct).ConfigureAwait(false) is not false;
            var same = sameOutcome && differences.Count == 0 && unchanged;
            check = new StrategyBuilderReproductionCheck(
                capture?.RecordId ?? StrategyBuilderEvidenceStore.NewId(checkedAt), evidenceId, checkedAt, Actor(actor),
                same ? StrategyBuilderReproductionOutcome.Reproduced : StrategyBuilderReproductionOutcome.Diverged,
                same
                    ? "The same definition and assumptions produced the same daily equity, fills and figures."
                    : sameOutcome && differences.Count > 0
                    ? $"The daily equity and fills are the same, but the record states other figures: {Listed(differences)}. The record, or how a figure is worked out, has changed since it was recorded."
                    : sameOutcome
                    ? ChangedRecordReason
                    : "The same definition and assumptions produced a different result. Something the run reads has changed since the evidence was recorded: stored bars, dividends or corporate actions, Security Master records, or the engine. The comparison cannot say which.",
                recorded.Summary.NetPnl, response.Summary.NetPnl, recorded.Summary.FillCount, response.Summary.FillCount);
        }

        await store.AppendCheckAsync(tenantId, companyId, definitionId, check, ct).ConfigureAwait(false);
        return (new StrategyBuilderEvidenceResult(StrategyBuilderEvidenceStatus.Recorded, Check: check), observed, response.Warnings ?? []);
    }

    /// <summary>Shown when a record's file no longer matches the digest kept when it was recorded.</summary>
    internal const string ChangedRecordReason =
        "This record no longer matches the fingerprint kept when it was recorded, so what it states cannot be relied on.";

    internal static StrategyBuilderBacktestEvidence BacktestEvidence(StrategyBuilderBacktestResponse response) => new(
        response.Summary!, response.Baseline, response.Attribution, response.TradeStatistics,
        response.DataQuality?.Warnings ?? [], OutcomeFingerprint(response), response.EconomicInputs)
    {
        SecurityTermInputs = response.SecurityTermInputs,
        BiasWarnings = response.BiasWarnings,
        DatasetIdentity = response.WorkingSet?.DatasetIdentity
    };

    /// <summary>
    /// Every figure the record states that a re-run does not give, as "net pnl 5 recorded, 4 now".
    /// Values are compared exactly. A part the record never kept is not a figure it states.
    /// </summary>
    internal static IReadOnlyList<string> DescribeFigureDifferences(StrategyBuilderBacktestEvidence recorded, StrategyBuilderBacktestEvidence observed)
    {
        var differences = new List<string>();
        var context = StrategyBuilderJsonContext.Default;
        Compare("", recorded.Summary, observed.Summary, context.StrategyBuilderBacktestSummary);
        Compare("rules-off ", recorded.Baseline, observed.Baseline, context.StrategyBuilderBacktestSummary);
        Compare("attribution ", recorded.Attribution, observed.Attribution, context.StrategyBuilderAttribution);
        Compare("closed-trade ", recorded.TradeStatistics, observed.TradeStatistics, context.ComposedTradeStatistics);
        // Null means the record predates the field or read unsealed data, which is unknown rather than different.
        if (recorded.DatasetIdentity is { } dataset && !string.Equals(dataset, observed.DatasetIdentity, StringComparison.Ordinal))
            differences.Add($"dataset identity {dataset} recorded, {observed.DatasetIdentity ?? "none"} now");
        return differences;

        void Compare<T>(string part, T? left, T? right, JsonTypeInfo<T> type) where T : class
        {
            if (left is null)
                return;
            var now = right is null ? default : JsonSerializer.SerializeToElement(right, type);
            foreach (var property in JsonSerializer.SerializeToElement(left, type).EnumerateObject())
            {
                var value = now.ValueKind == JsonValueKind.Object && now.TryGetProperty(property.Name, out var found) ? found : default;
                if (value.ValueKind == JsonValueKind.Undefined || !JsonElement.DeepEquals(property.Value, value))
                    differences.Add($"{part}{Words(property.Name)} {Text(property.Value)} recorded, {Text(value)} now");
            }
        }

        static string Words(string name) => string.Concat(name.Select(static c => char.IsUpper(c) ? $" {char.ToLowerInvariant(c)}" : $"{c}")).Trim();

        static string Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "none",
            JsonValueKind.Array or JsonValueKind.Object => "(a breakdown)",
            _ => value.GetRawText()
        };
    }

    private static string Listed(IReadOnlyList<string> differences) =>
        string.Join("; ", differences.Take(6)) + (differences.Count > 6 ? $"; and {differences.Count - 6} more" : "");

    /// <summary>
    /// Hash of a backtest's daily equity beside its rules-off baseline, headline figures, what
    /// the rules contributed, and the listed fills. Two runs share it only when they produced
    /// the same result. Fills beyond those listed are covered by the fill count alone.
    /// </summary>
    public static string OutcomeFingerprint(StrategyBuilderBacktestResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var text = new StringBuilder();
        if (response.Summary is { } summary)
            text.Append(CultureInfo.InvariantCulture, $"summary|{Plain(summary.FinalEquity)}|{summary.FillCount}|{summary.TotalTrades}|{Plain(summary.TotalCommissions)}|{Plain(summary.CashEventIncome)}\n");
        if (response.Attribution is { } attribution)
            text.Append(CultureInfo.InvariantCulture, $"attribution|{Plain(attribution.BaselineNetPnl)}|{Plain(attribution.RuleContribution)}|{Plain(attribution.ClosedTradePnl)}\n");

        foreach (var point in response.Equity ?? [])
            text.Append(CultureInfo.InvariantCulture, $"equity|{point.Date:yyyy-MM-dd}|{Plain(point.Equity)}|{(point.BaselineEquity is { } baseline ? Plain(baseline) : "")}\n");
        foreach (var fill in response.Fills ?? [])
            text.Append(CultureInfo.InvariantCulture, $"fill|{fill.Date:yyyy-MM-dd}|{fill.Symbol}|{fill.Quantity}|{Plain(fill.Price)}|{Plain(fill.Commission)}\n");
        foreach (var input in (response.EconomicInputs ?? []).OrderBy(input => input.SeriesName, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"economic|{input.ReceiptSha256}|{input.AdmissionSha256}\n");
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
                $"Written {thesis.RecordedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} by {thesis.RecordedBy}. Drop the idea if: {thesis.Thesis.FalsificationCriterion}", []));

        // 3. A backtest of this revision, recent and still reproducible.
        var backtest = Latest(StrategyBuilderEvidenceKind.Backtest);
        if (backtest is null)
        {
            requirements.Add(new("backtest", "A retained backtest of the saved revision", true, StrategyBuilderReadinessStatus.Missing, Gap("backtest"), []));
        }
        else if (Conclusive(backtest) is { Outcome: StrategyBuilderReproductionOutcome.Diverged } diverged)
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
                FormattableString.Invariant($"Net result {summary.NetPnl:0.00} on {summary.InitialCapital:0.00} from {backtest.Record.Assumptions.From:yyyy-MM-dd} to {backtest.Record.Assumptions.To:yyyy-MM-dd}, {Age(backtest)}. Charged {backtest.Record.Assumptions.SlippageBasisPoints:0.#} bp of slippage and {backtest.Record.Assumptions.CommissionPerShare:0.####} commission per share.")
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
            // Without trade rules there is no baseline, so the study is read on its net result.
            var hasRules = saved.Definition.Rules.Count > 0;
            var result = hasRules ? study.OutOfSampleRuleContribution : study.OutOfSampleNetPnl;
            var diagnostics = study.Diagnostics;
            // Earlier records count observed tests but cannot prove baseline coverage for rules.
            var complete = study.Windows > 0 && study.WindowsScored == study.Windows && result is not null
                && (diagnostics is null ? !hasRules
                    : diagnostics.Complete && diagnostics.Windows.Count == study.Windows
                        && diagnostics.Basis == (hasRules ? StrategyBuilderObjective.RuleContribution : StrategyBuilderObjective.NetPnl)
                        && diagnostics.Total == result);
            var basis = hasRules ? "rule contribution" : "net result";
            var detail = !complete
                ? diagnostics is null && hasRules
                    ? "This earlier study did not retain baseline coverage by window. Record a new walk-forward study to verify rule contribution."
                    : $"Test results with trading days cover {study.WindowsScored} of {Count(study.Windows, "window")}. Complete {basis} is unverified."
                : FormattableString.Invariant($"Out-of-sample {basis} across all {study.Windows} test periods was {result:0.00##########################}.")
                    + (result <= 0m ? " The result was not positive." : "");
            if (diagnostics is not null && !diagnostics.Complete)
                detail += $" {diagnostics.MeasuredWindows} windows measured {basis}. Inspect the missing periods.";
            if (complete && diagnostics is { DependsOnStrongest: true })
                detail += FormattableString.Invariant($" Omitting the strongest test period leaves {diagnostics.WithoutStrongest:0.00##########################}.");
            requirements.Add(new("out-of-sample", "A walk-forward study of the saved revision", true,
                complete && result > 0m ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired,
                detail,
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
            // The study scores what the rules added; a definition without rules is scored on its net result.
            var hasRules = saved.Definition.Rules.Count > 0;
            var (stops, keeps) = hasRules
                ? ("The rules stop adding to the baseline", "The rules keep adding to the baseline")
                : ("The net result reaches zero", "The net result stays positive");
            var scoredLevels = study.Levels
                .Select(level => (level.SlippageBasisPoints, Result: hasRules ? level.RuleContribution : level.NetPnl))
                .Where(level => level.Result is not null)
                .ToArray();
            var assumed = (backtest ?? cost).Record.Assumptions.SlippageBasisPoints;
            var (status, detail) = study.BreakevenSlippageBasisPoints switch
            {
                _ when scoredLevels.Length == 0 => (StrategyBuilderReadinessStatus.ReviewRequired,
                    "No slippage level produced a result to read."),
                { } breakeven when breakeven <= assumed => (StrategyBuilderReadinessStatus.ReviewRequired,
                    FormattableString.Invariant($"{stops} at {breakeven:0.#} bp of slippage, at or below the {assumed:0.#} bp the backtest assumed.")),
                { } breakeven => (StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"{stops} at {breakeven:0.#} bp of slippage; the backtest assumed {assumed:0.#} bp.")),
                _ when scoredLevels[0].Result <= 0m => (StrategyBuilderReadinessStatus.ReviewRequired,
                    FormattableString.Invariant($"The result is already at or below zero at the cheapest level tested ({scoredLevels[0].SlippageBasisPoints:0.#} bp), so cost is not what holds it back.")),
                _ when scoredLevels[^1].SlippageBasisPoints < assumed => (StrategyBuilderReadinessStatus.ReviewRequired,
                    FormattableString.Invariant($"The most expensive level that produced a result was {scoredLevels[^1].SlippageBasisPoints:0.#} bp, below the {assumed:0.#} bp the backtest assumed, so the study does not show the result holding at that cost.")),
                _ => (StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"{keeps} up to the most expensive level tested ({scoredLevels[^1].SlippageBasisPoints:0.#} bp); the backtest assumed {assumed:0.#} bp."))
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
            // The selection evidence carries declared and counted earlier variants; records kept
            // before variants were counted, or with no selection evidence, hold the declared figure.
            var trials = study.Runs + Math.Max(study.PriorTrials, study.Selection?.PriorTrials ?? 0);
            var (status, detail) = study switch
            {
                { SelectedParameters: null } => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"None of the {Count(study.Runs, "run")} could be ranked."),
                { Selection.EarlierCountUnreadable: true } => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The sweep allows for {Count(trials, "variant")}, but the record of variants tried earlier on this definition could not be read when it ran, so more were tried than it allows for. Restore the record and record the sweep again."),
                _ when differing.Length > 0 => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The sweep of {Count(trials, "variant")} chose different values for {string.Join(", ", differing)} than the saved revision uses, so its statistics describe another variant."),
                { Selection: { Status: StrategyBuilderSelectionStatus.Computed, DeflatedSharpe: { } deflated } } => (
                    deflated < 0.95 ? StrategyBuilderReadinessStatus.ReviewRequired : StrategyBuilderReadinessStatus.Satisfied,
                    FormattableString.Invariant($"The saved parameters are the best of {Count(trials, "variant")}. Allowing for that search, the probability its Sharpe ratio is above what chance alone would produce is {deflated:0.000}.")),
                _ => (StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The saved parameters are the best of {Count(trials, "variant")}, but the allowance for that search could not be computed{(study.Selection?.Reason is { Length: > 0 } reason ? $": {reason}" : ".")}")
            };
            if (study.Overfitting is { Status: StrategyBuilderSelectionStatus.Computed, ProbabilityOfOverfitting: { } overfitting } split)
            {
                // Reported beside the deflated Sharpe ratio; the requirement's status still rests on that figure alone.
                detail += FormattableString.Invariant(
                    $" Choosing on one half of the window and checking on the other, the choice ranked at or below the median in {overfitting:0.000} of {split.Splits} splits.");
            }

            requirements.Add(new("selection", "An account of the variants tried", false, status, detail, [sweep.Record.EvidenceId]));
        }

        // 8. What the run's data-quality report found. Other warnings stay with the record.
        if (backtest?.Record.Backtest is { } quality)
        {
            var others = backtest.Record.Warnings.Count - quality.DataQualityWarnings.Count(backtest.Record.Warnings.Contains);
            var kept = others > 0 ? $" {Count(others, "other warning")} from the run {(others == 1 ? "is" : "are")} kept with the record." : "";
            requirements.Add(quality.DataQualityWarnings.Count == 0
                ? new("data-quality", "A data-quality report without findings", false, StrategyBuilderReadinessStatus.Satisfied,
                    $"The retained backtest's data-quality report listed no findings.{kept}", [backtest.Record.EvidenceId])
                : new("data-quality", "A data-quality report without findings", false, StrategyBuilderReadinessStatus.ReviewRequired,
                    $"The retained backtest's data-quality report listed {Count(quality.DataQualityWarnings.Count, "finding")}: {quality.DataQualityWarnings[0]}{kept}", [backtest.Record.EvidenceId]));

            // The window, costs and cash events come from the researcher, so the review says when they flatter the result.
            var assumed = backtest.Record.Assumptions;
            var concerns = new List<string>();
            if (assumed.SlippageBasisPoints == 0m && assumed.CommissionPerShare == 0m)
                concerns.Add("no slippage or commission was charged");
            if (assumed.CashEvents is { Count: > 0 } cashEvents)
                concerns.Add($"{Count(cashEvents.Count, "cash event")} supplied with the request {(cashEvents.Count == 1 ? "was" : "were")} credited as income");
            if (assumed.MaxParticipationRate == 0m)
                concerns.Add("orders were not limited to a share of the day's volume");
            foreach (var bias in backtest.Record.Backtest?.BiasWarnings ?? [])
                concerns.Add($"the engine reported \"{bias.Title}\": {bias.Detail.TrimEnd('.')}");
            requirements.Add(concerns.Count == 0
                ? new("assumptions", "Assumptions that do not flatter the result", false, StrategyBuilderReadinessStatus.Satisfied,
                    "The retained backtest charged costs, capped orders by volume and took no income from the request.", [backtest.Record.EvidenceId])
                : new("assumptions", "Assumptions that do not flatter the result", false, StrategyBuilderReadinessStatus.ReviewRequired,
                    $"In the retained backtest {string.Join("; ", concerns)}.", [backtest.Record.EvidenceId]));
        }
        else
        {
            requirements.Add(new("data-quality", "A data-quality report without findings", false, StrategyBuilderReadinessStatus.Missing, Gap("backtest"), []));
        }

        // 9. Whether the result depends on which stored source the bars came from.
        requirements.Add(SourceRequirement(Latest(StrategyBuilderEvidenceKind.SourceAgreement), TooOld, Age, maxEvidenceAgeDays));

        // 10. Whether the backtest has been run again since it was recorded.
        if (backtest is not null)
        {
            var attempt = backtest.LatestCheck;
            var conclusive = Conclusive(backtest);
            var failedSince = attempt is { Outcome: StrategyBuilderReproductionOutcome.CouldNotRun } && conclusive is not null
                ? $" A later attempt on {attempt.CheckedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} could not run, which changes nothing about that comparison."
                : "";
            requirements.Add((conclusive, attempt) switch
            {
                ({ Outcome: StrategyBuilderReproductionOutcome.Diverged } check, _) => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Stale,
                    check.Detail + failedSince, [backtest.Record.EvidenceId]),
                (_, { Outcome: StrategyBuilderReproductionOutcome.CouldNotRun } check) => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.ReviewRequired,
                    check.Detail, [backtest.Record.EvidenceId]),
                ({ } check, _) => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Satisfied,
                    $"Re-run on {check.CheckedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} with the same result.", [backtest.Record.EvidenceId]),
                _ => new("reproduction", "A backtest that still reproduces", false, StrategyBuilderReadinessStatus.Missing,
                    "The retained backtest has not been run again since it was recorded.", [backtest.Record.EvidenceId])
            });
        }

        if (saved.Definition.Series.Any(series => series.EconomicInput is not null))
        {
            var gap = StrategyBuilderEconomicEvidence.QualificationGap(saved.Definition, backtest?.Record.Backtest?.EconomicInputs);
            var id = backtest?.Record.StrategyArtifactId;
            var ready = gap is null && StrategyArtifact.IsValidId(id)
                && validation?.IsRunnable == true && backtest is not null && !TooOld(backtest)
                && backtest.LatestCheck?.Outcome == StrategyBuilderReproductionOutcome.Reproduced;
            requirements.Add(new("economic-inputs", "Receipt-bound economic evidence reproduced", true,
                ready ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.Missing,
                ready ? "The latest backtest reproduces its complete point-in-time economic evidence."
                    : gap ?? "Retain the exact scoped artifact, verify the receipts, and reproduce the current backtest.",
                backtest is null ? [] : [backtest.Record.EvidenceId]));
            requirements.Add(new("economic-runtime", "Governed execution compatibility", true,
                StrategyBuilderReadinessStatus.Missing,
                "Composed economic research has no approved paper/live execution adapter. Research evidence is not trading authority.", []));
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

    /// <summary>The counts and signs of a source comparison, without its per-trade and per-instrument lists.</summary>
    private static StrategyBuilderSourceEvidence SourceEvidence(StrategyBuilderProviderSensitivityResponse response) => new(
        response.PriceToleranceBasisPoints,
        [
            .. response.Runs!.Select(run => new StrategyBuilderSourceRunEvidence(
                run.Source, run.Status, run.Summary?.NetPnl, run.Summary?.TotalReturn, run.Entries, run.ClosedTrades, run.RuleContribution))
        ],
        [
            .. (response.Comparisons ?? []).Select(pair => new StrategyBuilderSourcePairEvidence(
                pair.First, pair.Second, pair.Agreement, pair.SharedEntries, pair.OnlyInFirst, pair.OnlyInSecond, pair.ExitDifferences,
                pair.NetPnlDifference, pair.TotalReturnDifference, pair.NetPnlSignDiffers, pair.RuleContributionSignDiffers,
                pair.Prices.Sum(price => price.SharedDays),
                pair.Prices.Sum(price => price.DisputedDays),
                pair.Prices.Sum(price => price.OnlyInFirst),
                pair.Prices.Sum(price => price.OnlyInSecond),
                // Max over nullable values skips an instrument with no shared day and is null when none has one.
                pair.Prices.Max(price => price.LargestDifferenceBasisPoints)) { Impact = pair.Impact })
        ],
        response.StoredSources)
    { DatasetIdentity = response.DatasetIdentity };

    /// <summary>Most pairs of sources a review line describes; the rest are counted.</summary>
    private const int MaxDescribedSourcePairs = 4;

    private const string SourceTitle = "A result that does not depend on the data source";

    /// <summary>
    /// Reads the latest source comparison. One source is a comparison that could not be made, never
    /// agreement; sources that agree are reported with what was compared and what was not.
    /// </summary>
    private static StrategyBuilderReadinessRequirement SourceRequirement(
        StrategyBuilderEvidenceEntry? entry,
        Func<StrategyBuilderEvidenceEntry, bool> tooOld,
        Func<StrategyBuilderEvidenceEntry, string> age,
        int maxEvidenceAgeDays)
    {
        if (entry is null)
        {
            return new("source-agreement", SourceTitle, false, StrategyBuilderReadinessStatus.Missing,
                "No source comparison is retained for the saved revision, so whether the result depends on which data source the bars came from is not on record.", []);
        }

        string[] ids = [entry.Record.EvidenceId];
        var study = entry.Record.SourceAgreement!;
        var old = tooOld(entry);

        // A comparison that raised a question keeps raising it when it ages: an advisory line
        // that went quiet with time would let the question lapse without anyone answering it.
        StrategyBuilderReadinessRequirement Read(bool question, string detail) => new(
            "source-agreement", SourceTitle, false,
            question ? StrategyBuilderReadinessStatus.ReviewRequired
                : old ? StrategyBuilderReadinessStatus.Stale : StrategyBuilderReadinessStatus.Satisfied,
            !old ? detail
                : question ? $"{detail} This comparison was also {age(entry)}, more than {maxEvidenceAgeDays} days ago."
                : $"The latest source comparison was {age(entry)}, more than {maxEvidenceAgeDays} days ago.",
            ids);

        var uncompared = study.UncomparedSources();
        var leftOut = uncompared.Count == 0
            ? ""
            : $" {string.Join(", ", uncompared)} {(uncompared.Count == 1 ? "is" : "are")} stored and {(uncompared.Count == 1 ? "was" : "were")} not compared.";
        var ran = study.Sources.Where(source => source.Status == StrategyBuilderProviderRunStatus.Ran).ToArray();
        var notRun = study.Sources.Where(source => source.Status != StrategyBuilderProviderRunStatus.Ran).ToArray();
        var unrun = string.Concat(notRun.Select(source => source.Status == StrategyBuilderProviderRunStatus.IncompleteCoverage
            ? $" {source.Source} was not run: it holds no bars for at least one instrument."
            : $" The run on {source.Source} failed."));

        if (ran.Length < 2 || study.Comparisons.Count == 0)
        {
            var only = ran.Length switch
            {
                1 when study.Sources.Count == 1 => $"The comparison ran on one source only ({ran[0].Source})",
                1 => $"Only {ran[0].Source} could be run on its own bars",
                0 => "No source could be run on its own bars",
                _ => "No two sources were set against each other"
            };
            return Read(question: true,
                $"{only}, so the result's dependence on its data source cannot be assessed. This is not agreement between sources.{unrun}{leftOut}");
        }

        // The rules' sign is unknown for a pair when the definition has rules and one run had no baseline.
        var hasRules = ran.Any(source => source.RuleContribution is not null);
        bool Flagged(StrategyBuilderSourcePairEvidence pair) =>
            pair.Agreement == StrategyBuilderProviderAgreement.DifferentTrades || pair.NetPnlSignDiffers || pair.RuleContributionSignDiffers == true
            || pair.Impact?.NeedsReview == true || Vacuous(pair) is not null || (hasRules && pair.RuleContributionSignDiffers is null);

        // Pairs that raise a question are described first, so a long list never hides one.
        var ordered = study.Comparisons.OrderByDescending(Flagged).ToArray();
        var flagged = ordered.Count(Flagged);
        var rest = ordered.Length - MaxDescribedSourcePairs;
        var more = rest <= 0
            ? ""
            : $" {Count(rest, "more pair")} {(rest == 1 ? "is" : "are")} kept with the record"
                + (flagged > MaxDescribedSourcePairs
                    ? $", {(flagged - MaxDescribedSourcePairs).ToString(CultureInfo.InvariantCulture)} of them requiring review."
                    : ".");
        return Read(
            question: flagged > 0 || notRun.Length > 0 || uncompared.Count > 0,
            string.Join(" ", ordered.Take(MaxDescribedSourcePairs).Select(pair =>
                DescribePair(pair, study.PriceToleranceBasisPoints) + DescribeImpact(pair.Impact)
                + (Vacuous(pair) is { } nothing ? $" {nothing}" : "")
                + (hasRules && pair.RuleContributionSignDiffers is null ? " Whether the rules added value on both is not known: one run had no baseline." : "")))
            + more + unrun + leftOut
            + " Only daily closes are compared, and agreement between sources does not show that either is correct.");
    }

    /// <summary>Why two runs that did not disagree still show nothing: no day in common, or no trade on either.</summary>
    private static string? Vacuous(StrategyBuilderSourcePairEvidence pair) =>
        pair.SharedDays == 0
            ? "The two hold no day in common, so no close was compared."
            : pair.SharedEntries == 0 && pair.OnlyInFirst == 0 && pair.OnlyInSecond == 0
                ? "Neither run made a trade, so the sources were not tested against each other."
                : null;

    private static string DescribeImpact(StrategyBuilderProviderImpact? impact)
    {
        // Historical files predate this measurement. Preserve their original advisory policy.
        if (impact is not { NeedsReview: true })
            return "";

        var detail = impact.WidestDifference is { } gap
            ? FormattableString.Invariant($" Widest shared equity gap (second less first) {gap.Difference:G29} on {gap.Date:yyyy-MM-dd}.")
            : "";
        if (impact.Incomplete)
            detail += " Equity or fill comparability is limited.";
        if (impact.FirstRepeatedSessions || impact.SecondRepeatedSessions)
            detail += " A source replayed repeated sessions.";
        if (impact.FirstFillDifference is { } date)
            detail += FormattableString.Invariant($" Simulated fills first differ on {date:yyyy-MM-dd}.");
        if (impact.FirstMaxDrawdown != impact.SecondMaxDrawdown)
            detail += " Full-run drawdowns differ or one is unavailable.";
        if (impact.CommissionDifference != 0m)
            detail += FormattableString.Invariant($" Commission difference {impact.CommissionDifference:G29}.");
        return detail;
    }

    private static string DescribePair(StrategyBuilderSourcePairEvidence pair, decimal toleranceBasisPoints)
    {
        var trades = pair.Agreement == StrategyBuilderProviderAgreement.DifferentTrades
            ? $"made different trades: {Count(pair.OnlyInFirst, "trade")} only {pair.First} made, {Count(pair.OnlyInSecond, "trade")} only {pair.Second} made and {pair.SharedEntries.ToString(CultureInfo.InvariantCulture)} both made"
                + (pair.ExitDifferences > 0 ? $", {pair.ExitDifferences.ToString(CultureInfo.InvariantCulture)} of those exited differently" : "")
            : $"made the same {Count(pair.SharedEntries, "trade")}";
        var oneSided = pair.DaysOnlyInFirst + pair.DaysOnlyInSecond;
        var days = FormattableString.Invariant($"{pair.DisputedDays} of {Count(pair.SharedDays, "shared day")} {(pair.DisputedDays == 1 ? "is" : "are")} disputed at {toleranceBasisPoints:0.##} bp")
            + (oneSided > 0 ? $", and {Count(oneSided, "day")} {(oneSided == 1 ? "is" : "are")} held by one of them only" : "");
        // Under a cent is the study's own threshold for two runs ending with the same result.
        var result = Math.Abs(pair.NetPnlDifference) < 0.01m
            ? "The net result is the same."
            : FormattableString.Invariant($"{pair.Second}'s net result is {Math.Abs(pair.NetPnlDifference):0.00} {(pair.NetPnlDifference < 0m ? "below" : "above")} {pair.First}'s.");
        var sign = pair.NetPnlSignDiffers
            ? " One run made money and the other lost it."
            : pair.RuleContributionSignDiffers == true
                ? " The rules added value on one source and cost it on the other."
                : "";
        return $"{pair.First} and {pair.Second} {trades}; {days}. {result}{sign}";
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

    private static bool IsConclusive(StrategyBuilderReproductionCheck check) =>
        check.Outcome is StrategyBuilderReproductionOutcome.Reproduced or StrategyBuilderReproductionOutcome.Diverged;

    /// <summary>The last completed comparison for an entry, whichever field carries it.</summary>
    private static StrategyBuilderReproductionCheck? Conclusive(StrategyBuilderEvidenceEntry entry) =>
        entry.LatestConclusiveCheck ?? (entry.LatestCheck is { } latest && IsConclusive(latest) ? latest : null);

    private static string Count(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count.ToString(CultureInfo.InvariantCulture)} {noun}s";

    private static string Actor(string actor) => string.IsNullOrWhiteSpace(actor) ? "unknown" : actor;

    private static StrategyBuilderEvidenceResult Refused(string error) => new(StrategyBuilderEvidenceStatus.Refused, error);

    private static StrategyBuilderEvidenceResult LimitReached() => new(
        StrategyBuilderEvidenceStatus.LimitReached,
        $"This definition already holds {StrategyBuilderEvidenceStore.MaxEvidencePerDefinition} evidence records, the most that are kept.");

    /// <summary>A decimal written without trailing zeros, so 10.5 and 10.50 hash alike.</summary>
    private static string Plain(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
