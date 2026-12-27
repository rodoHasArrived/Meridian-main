namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// What the trial ledger held for a retained sweep. The ledger is kept per saved definition in the
/// caller's tenant and company, so the figures here describe that definition's record only.
/// </summary>
/// <param name="DefinitionId">The saved definition the ledger counts for.</param>
/// <param name="CombinationsCounted">Combinations of this sweep that produced a result and were offered to the ledger.</param>
/// <param name="CountedPriorTrials">Distinct earlier variants on record before the sweep, excluding its own; null when the record could not be read.</param>
/// <param name="DeclaredPriorTrials">Earlier runs the researcher declared with the request.</param>
/// <param name="Recorded">False when the ledger could not be read or written, so this sweep's combinations are not on it.</param>
/// <param name="DistinctTrialsOnRecord">Distinct variants on record once this sweep's combinations were added; null when the record could not be read.</param>
public sealed record StrategyBuilderSweepTrialScope(
    string DefinitionId,
    int CombinationsCounted,
    int? CountedPriorTrials,
    int DeclaredPriorTrials,
    bool Recorded,
    int? DistinctTrialsOnRecord);

/// <summary>
/// A parameter sweep run against a saved definition and kept, cell by cell, so it can be reopened
/// and compared with another sweep of the same definition without running it again. It holds the
/// figures the sweep computed and nothing more: it is research evidence about one window and
/// grants no authority to trade.
/// </summary>
/// <param name="ExperimentId">Identifier within the definition; sorts by creation time.</param>
/// <param name="DefinitionId">Saved definition the sweep was run against.</param>
/// <param name="CreatedAt">When the sweep finished and was kept.</param>
/// <param name="DefinitionRevision">Content hash of the definition as posted with the sweep.</param>
/// <param name="EconomicFingerprint">Content hash of the same definition ignoring its name, description and version label.</param>
/// <param name="DatasetIdentity">
/// Content identity of the sealed working set every scored run verified, or <see cref="UnpinnedDataset"/>
/// when the sweep read the data root as is or its runs did not all verify the same sealed dataset.
/// </param>
/// <param name="WorkingSetId">The sealed working set the request named; null when none was named.</param>
/// <param name="DataSources">Which stored source each instrument's bars came from across the scored runs, by symbol then source; the most bars any run replayed from it.</param>
/// <param name="Assumptions">Window, capital, costs and data selection the sweep ran with; carries no definition.</param>
/// <param name="Objective">What the runs were ranked by.</param>
/// <param name="Parameters">The grid's axes: each parameter varied and the values tried.</param>
/// <param name="Runs">Every combination's parameters and figures, in grid order, as the sweep returned them.</param>
/// <param name="BestRun">Index into <paramref name="Runs"/> of the highest objective.</param>
/// <param name="Selection">The deflated Sharpe ratio assessment, as computed by the sweep.</param>
/// <param name="Stability">How the runs one step from the best scored, as computed by the sweep.</param>
/// <param name="Overfitting">The split-half probability of backtest overfitting, as computed by the sweep.</param>
/// <param name="Trials">What the trial ledger held for this sweep.</param>
/// <param name="Warnings">The sweep's warnings, followed by any about how it was kept.</param>
/// <param name="ContentHash">
/// SHA-256 of the record serialized with this field empty, exactly as those bytes were kept. The
/// kept file holds it beside the record, in its envelope; a file whose record bytes no longer hash
/// to it is counted as unreadable instead of being shown.
/// </param>
public sealed record StrategyBuilderSweepExperiment(
    string ExperimentId,
    string DefinitionId,
    DateTimeOffset CreatedAt,
    string DefinitionRevision,
    string EconomicFingerprint,
    string DatasetIdentity,
    string? WorkingSetId,
    IReadOnlyList<StrategyBuilderDataSource> DataSources,
    StrategyBuilderBacktestRequest Assumptions,
    StrategyBuilderObjective Objective,
    IReadOnlyList<StrategyBuilderParameterRange> Parameters,
    IReadOnlyList<StrategyBuilderResearchRun> Runs,
    int? BestRun,
    StrategyBuilderSelectionEvidence? Selection,
    StrategyBuilderParameterStability? Stability,
    StrategyBuilderOverfittingEvidence? Overfitting,
    StrategyBuilderSweepTrialScope Trials,
    IReadOnlyList<string> Warnings,
    string ContentHash = "")
{
    /// <summary>
    /// Dataset identity of a sweep that was not pinned to one verified sealed dataset. Other research
    /// records leave their dataset identity null in that case; a kept sweep names it explicitly so a
    /// missing identity always means a malformed record.
    /// </summary>
    public const string UnpinnedDataset = "unpinned";

    /// <summary>Added to a kept sweep whose request named a working set its runs did not all verify.</summary>
    public const string MixedDatasetWarning =
        "The sweep named a sealed working set, but its runs did not all verify the same sealed dataset, so the experiment is kept as unpinned. A rerun may read different history.";

    /// <summary>
    /// Builds the record for a sweep that ran. The runs keep the figures the sweep computed; the
    /// dataset identity and data sources are read from the runs that produced a result.
    /// </summary>
    internal static StrategyBuilderSweepExperiment FromSweep(
        string experimentId,
        string definitionId,
        DateTimeOffset createdAt,
        StrategyBuilderSweepRequest request,
        StrategyBuilderSweepResponse response,
        StrategyBuilderSweepTrialScope trials)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        var backtest = request.Backtest ?? throw new ArgumentException("A sweep needs a backtest request.", nameof(request));
        var definition = backtest.Definition ?? throw new ArgumentException("A sweep needs a strategy definition.", nameof(request));
        var runs = response.Runs ?? throw new ArgumentException("Only a sweep that ran can be kept.", nameof(response));
        var scored = runs.Where(run => run.Summary is not null).ToArray();

        var warnings = new List<string>(response.Warnings ?? []);
        var dataset = UnpinnedDataset;
        if (!string.IsNullOrWhiteSpace(backtest.WorkingSetId))
        {
            var identities = scored.Select(run => run.WorkingSet?.DatasetIdentity).Distinct(StringComparer.Ordinal).ToArray();
            if (identities is [{ Length: > 0 } single])
                dataset = single;
            else if (scored.Length > 0)
                warnings.Add(MixedDatasetWarning);
        }

        var sources = scored
            .SelectMany(run => run.DataSources ?? [])
            .GroupBy(source => (source.Symbol, source.Source))
            .Select(group => new StrategyBuilderDataSource(group.Key.Symbol, group.Key.Source, group.Max(source => source.Bars)))
            .OrderBy(source => source.Symbol, StringComparer.Ordinal)
            .ThenBy(source => source.Source, StringComparer.Ordinal)
            .ToArray();

        return new StrategyBuilderSweepExperiment(
            experimentId,
            definitionId,
            createdAt,
            StrategyDefinitionStore.ComputeRevision(definition),
            StrategyDefinitionStore.ComputeEconomicFingerprint(definition),
            dataset,
            string.IsNullOrWhiteSpace(backtest.WorkingSetId) ? null : backtest.WorkingSetId,
            sources,
            backtest with { Definition = null },
            response.Objective,
            [.. (request.Parameters ?? []).Select(range => new StrategyBuilderParameterRange(range.Name, [.. (range.Values ?? []).Distinct()]))],
            runs,
            response.BestRun,
            response.Selection,
            response.Stability,
            response.Overfitting,
            trials,
            warnings);
    }

    /// <summary>The headline of this experiment, for lists.</summary>
    public StrategyBuilderSweepExperimentSummary Summarize()
    {
        var best = BestRun is { } index && index >= 0 && index < Runs.Count ? Runs[index] : null;
        return new StrategyBuilderSweepExperimentSummary(
            ExperimentId,
            CreatedAt,
            DefinitionRevision,
            DatasetIdentity,
            Assumptions.From,
            Assumptions.To,
            Objective,
            Parameters,
            Runs.Count,
            Runs.Count(run => run.Summary is null),
            best?.Parameters,
            best?.Objective,
            Selection?.DeflatedSharpe,
            Overfitting?.ProbabilityOfOverfitting,
            Stability?.WorstRetention);
    }
}

/// <summary>The headline of one retained sweep.</summary>
/// <param name="ExperimentId">Identifier within the definition.</param>
/// <param name="CreatedAt">When it was kept.</param>
/// <param name="DefinitionRevision">Content hash of the definition swept.</param>
/// <param name="DatasetIdentity">Sealed dataset identity, or <see cref="StrategyBuilderSweepExperiment.UnpinnedDataset"/>.</param>
/// <param name="From">First day of the window.</param>
/// <param name="To">Last day of the window.</param>
/// <param name="Objective">What the runs were ranked by.</param>
/// <param name="Parameters">The grid's axes.</param>
/// <param name="Combinations">Combinations run.</param>
/// <param name="CombinationsFailed">Of those, combinations that produced no result.</param>
/// <param name="BestParameters">Parameters of the best run; null when none could be ranked.</param>
/// <param name="BestObjective">Its objective.</param>
/// <param name="DeflatedSharpe">Probability that the best run's Sharpe ratio exceeds what the search would produce by luck; null when not computed.</param>
/// <param name="ProbabilityOfOverfitting">Split-half probability of backtest overfitting; null when not computed.</param>
/// <param name="WorstRetention">Smallest share of the best objective kept one step away; null when not computed.</param>
public sealed record StrategyBuilderSweepExperimentSummary(
    string ExperimentId,
    DateTimeOffset CreatedAt,
    string DefinitionRevision,
    string DatasetIdentity,
    DateOnly From,
    DateOnly To,
    StrategyBuilderObjective Objective,
    IReadOnlyList<StrategyBuilderParameterRange> Parameters,
    int Combinations,
    int CombinationsFailed,
    IReadOnlyDictionary<string, double>? BestParameters,
    double? BestObjective,
    double? DeflatedSharpe,
    double? ProbabilityOfOverfitting,
    double? WorstRetention);

/// <summary>The sweeps retained for one saved definition, newest first.</summary>
/// <param name="DefinitionId">The definition.</param>
/// <param name="Experiments">Each retained sweep's headline, newest first.</param>
/// <param name="Unreadable">Files that could not be read or failed their integrity check.</param>
public sealed record StrategyBuilderSweepExperimentList(
    string DefinitionId,
    IReadOnlyList<StrategyBuilderSweepExperimentSummary> Experiments,
    int Unreadable);
