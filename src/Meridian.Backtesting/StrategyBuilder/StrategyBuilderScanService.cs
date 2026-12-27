using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Storage;
using Meridian.Storage.Services;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Scans: tries one strategy definition on many instruments. A universe scan backtests it on
/// each candidate and ranks them; a signal scan reports which candidates it is signalling on
/// as of a date; pair statistics describe how pairs of instruments move against each other.
/// </summary>
/// <remarks>
/// Every evaluation runs the definition through <see cref="StrategyBuilderBacktestService"/>,
/// so a scan sees exactly what a backtest of that candidate would. Research only: nothing is
/// stored and no authority to trade is granted.
/// </remarks>
public sealed class StrategyBuilderScanService(StrategyBuilderBacktestService backtests, string dataRoot)
{
    /// <summary>Most candidates one scan may evaluate.</summary>
    public const int MaxCandidates = 300;

    /// <summary>Longest lookback a signal scan may replay, in calendar days.</summary>
    public const int MaxLookbackDays = 3_660;

    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    /// <summary>Symbols with stored daily bars between the two dates, sorted.</summary>
    public async Task<IReadOnlyList<string>> StoredSymbolsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (to < from)
            return [];

        var catalog = new StorageCatalogService(dataRoot, new StorageOptions { RootPath = dataRoot });
        var symbols = await UniverseDiscovery.DiscoverAvailableSymbolsAsync(catalog, dataRoot, from, to, ct).ConfigureAwait(false);
        return [.. symbols.Order(StringComparer.Ordinal)];
    }

    /// <summary>Backtests the definition on every candidate and ranks them by the objective.</summary>
    public async Task<StrategyBuilderUniverseScanResponse> ScanUniverseAsync(
        StrategyBuilderUniverseScanRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Backtest?.Definition is not { } definition)
            return new StrategyBuilderUniverseScanResponse(NotRunnable, request.Objective, Error: "A backtest request with a strategy definition is required.");
        if (!Enum.IsDefined(request.Objective))
            return new StrategyBuilderUniverseScanResponse(NotRunnable, request.Objective, Error: "Unknown objective.");

        var validation = await backtests.ValidateAsync(definition, request.Backtest.To, ct).ConfigureAwait(false);
        if (!validation.IsRunnable)
            return new StrategyBuilderUniverseScanResponse(validation, request.Objective, Error: "The definition has errors and cannot be run.");
        // A scan row reports no benchmark figure, so no candidate's run measures one.
        var (studied, benchmarkError) = StrategyBuilderBacktestService.ForStudy(request.Backtest);
        if (benchmarkError is not null)
            return new StrategyBuilderUniverseScanResponse(validation, request.Objective, Error: benchmarkError);
        var backtest = studied!;

        var (candidates, error) = await CandidatesAsync(definition, request.Universe, backtest.From, backtest.To, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderUniverseScanResponse(validation, request.Objective, Error: error);

        var rows = new StrategyBuilderUniverseScanRow[candidates.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var candidate = candidates[index];
                var response = await backtests
                    .RunAsync(backtest with { Definition = Assign(definition, candidate), IncludeDailySeries = false }, token)
                    .ConfigureAwait(false);
                var none = new Dictionary<string, double>();
                var economicGap = StrategyBuilderEconomicEvidence.QualificationGap(definition, response.EconomicInputs);
                rows[index] = response.Summary is { } summary && economicGap is null
                    ? new StrategyBuilderUniverseScanRow(
                        candidate.Label!, candidate.Symbols,
                        StrategyBuilderResearchService.Score(none, response, summary, request.Objective),
                        Coverage(response.DataQuality),
                        response.DataQuality?.Warnings.Count ?? 0, response.EconomicInputs)
                    : new StrategyBuilderUniverseScanRow(
                        candidate.Label!, candidate.Symbols,
                        new StrategyBuilderResearchRun(none, Error: economicGap ?? StrategyBuilderResearchService.Failure(response)),
                        EconomicInputs: response.EconomicInputs);
            }).ConfigureAwait(false);

        var ranked = rows
            .OrderByDescending(row => row.Run.Objective is not null)
            .ThenByDescending(row => row.Run.Objective ?? double.MinValue)
            .ThenBy(row => row.Label, StringComparer.Ordinal)
            .ToArray();
        var warnings = new List<string>();
        if (ranked.Length > 1)
            warnings.Add($"The best of {ranked.Length} candidates will look good partly by chance. Confirm a candidate on a period the scan did not cover before relying on it.");
        var failed = ranked.Count(row => row.Run.Summary is null);
        if (failed > 0)
            warnings.Add($"{failed} of {ranked.Length} candidates could not be run; each row gives its reason.");
        return new StrategyBuilderUniverseScanResponse(validation, request.Objective, ranked, warnings);
    }

    /// <summary>Reports, for each candidate, whether the definition's rules are signalling as of a date.</summary>
    public async Task<StrategyBuilderSignalScanResponse> ScanSignalsAsync(
        StrategyBuilderSignalScanRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is not { } definition)
            return new StrategyBuilderSignalScanResponse(NotRunnable, Error: "A strategy definition is required.");
        if (request.LookbackDays is < 1 or > MaxLookbackDays)
            return new StrategyBuilderSignalScanResponse(NotRunnable, Error: $"The lookback must be between 1 and {MaxLookbackDays} days.");

        var asOf = request.AsOf ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var from = asOf.AddDays(-request.LookbackDays);
        var validation = await backtests.ValidateAsync(definition, asOf, ct).ConfigureAwait(false);
        if (!validation.IsRunnable)
            return new StrategyBuilderSignalScanResponse(validation, asOf, Error: "The definition has errors and cannot be run.");

        var (candidates, error) = await CandidatesAsync(definition, request.Universe, from, asOf, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderSignalScanResponse(validation, asOf, Error: error);

        var rows = new StrategyBuilderSignalScanRow[candidates.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var candidate = candidates[index];
                var assigned = Assign(definition, candidate);
                var response = await backtests
                    .RunAsync(new StrategyBuilderBacktestRequest(assigned, from, asOf, IncludeDailySeries: true), token)
                    .ConfigureAwait(false);
                var economicGap = StrategyBuilderEconomicEvidence.QualificationGap(assigned, response.EconomicInputs);
                rows[index] = economicGap is not null || response.Summary is null || response.Daily is not { Dates.Count: > 0 } daily
                    ? new StrategyBuilderSignalScanRow(candidate.Label!, candidate.Symbols,
                        Error: economicGap ?? StrategyBuilderResearchService.Failure(response), EconomicInputs: response.EconomicInputs)
                    : Standing(candidate, assigned, response, daily);
            }).ConfigureAwait(false);

        var ordered = rows
            // Failed candidates last; a definition without trade rules has nothing to signal and reads as quiet.
            .OrderBy(row => row.Rules is null ? 4
                : row.Rules.Count == 0 ? (int)StrategyBuilderSignalState.Quiet
                : (int)row.Rules.Min(rule => rule.State))
            .ThenBy(row => row.Label, StringComparer.Ordinal)
            .ToArray();
        var warnings = new List<string>
        {
            "A signal here is the definition's entry condition on the latest stored bar, replayed from a cold start over the lookback. It is research output, not an order."
        };
        var behind = ordered.Count(row => row.LastBarDate is { } last && last < asOf);
        if (behind > 0)
            warnings.Add($"{behind} of {ordered.Length} candidates have no bar on {asOf:yyyy-MM-dd}; each row shows the day it was evaluated on.");
        return new StrategyBuilderSignalScanResponse(validation, asOf, ordered, warnings);
    }

    /// <summary>Describes how each pair's spread has behaved over the window ending on its last day.</summary>
    public async Task<StrategyBuilderPairStatisticsResponse> PairStatisticsAsync(
        StrategyBuilderPairStatisticsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.To < request.From)
            return new StrategyBuilderPairStatisticsResponse(Error: "The end date is before the start date.");
        if (request.Window is < 3 or > 5_000)
            return new StrategyBuilderPairStatisticsResponse(Error: "The window must be between 3 and 5000 trading days.");
        if (string.IsNullOrWhiteSpace(request.SpreadExpression))
            return new StrategyBuilderPairStatisticsResponse(Error: "A spread expression is required.");

        var template = PairTemplate(request);
        var probe = StrategyDefinitionValidator.Validate(template);
        if (!StrategyDefinitionValidator.IsRunnable(probe))
        {
            return new StrategyBuilderPairStatisticsResponse(Error:
                $"The spread expression cannot be evaluated: {probe.First(d => d.Severity == StrategyDiagnosticSeverity.Error).Message}");
        }

        var pairSymbols = Distinct(request.Symbols);
        if (request.Pairs is not { Count: > 0 } && (long)pairSymbols.Count * (pairSymbols.Count - 1) / 2 > MaxCandidates)
        {
            return new StrategyBuilderPairStatisticsResponse(Error:
                $"{(long)pairSymbols.Count * (pairSymbols.Count - 1) / 2} pairs exceed the limit of {MaxCandidates}. Use fewer symbols.");
        }

        if (request.Pairs is { Count: > MaxCandidates * 4 })
            return new StrategyBuilderPairStatisticsResponse(Error: $"{request.Pairs.Count} pairs exceed the limit of {MaxCandidates}. Use fewer pairs.");

        var pairs = (request.Pairs is { Count: > 0 } listed
                ? listed.Where(pair => pair is not null).Select(pair => (A: Normalise(pair.A), B: Normalise(pair.B)))
                : Pairs(pairSymbols))
            .Where(pair => pair.A.Length > 0 && pair.B.Length > 0 && pair.A != pair.B)
            .Distinct()
            .ToArray();
        if (pairs.Length == 0)
            return new StrategyBuilderPairStatisticsResponse(Error: "List at least one pair, or two or more symbols to pair up.");
        if (pairs.Length > MaxCandidates)
            return new StrategyBuilderPairStatisticsResponse(Error: $"{pairs.Length} pairs exceed the limit of {MaxCandidates}. Use fewer symbols.");

        var rows = new StrategyBuilderPairStatisticsRow[pairs.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, pairs.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var (a, b) = pairs[index];
                var definition = template with { Instruments = [new() { Alias = "A", Symbol = a }, new() { Alias = "B", Symbol = b }] };
                var response = await backtests.RunAsync(
                    new StrategyBuilderBacktestRequest(
                        definition, request.From, request.To, CommissionPerShare: 0m, CommissionMinimum: 0m,
                        UseStoredDividends: false, IncludeDailySeries: true),
                    token).ConfigureAwait(false);
                if (response.Summary is null || response.Daily is not { Dates.Count: > 0 } daily)
                {
                    rows[index] = new StrategyBuilderPairStatisticsRow(a, b, Error: StrategyBuilderResearchService.Failure(response));
                    return;
                }

                double? Last(string name) => daily.Series.TryGetValue(name, out var values) ? values[^1] : null;
                rows[index] = new StrategyBuilderPairStatisticsRow(
                    a, b, daily.Dates[^1],
                    (int)(Last("observations") ?? 0d),
                    Last("both_traded"),
                    Last("spread"), Last("spread_mean"), Last("spread_stdev"), Last("spread_z"),
                    Last("half_life"), Last("return_correlation"),
                    Last("dollar_volume_a"), Last("dollar_volume_b"));
            }).ConfigureAwait(false);

        var ordered = rows
            .OrderBy(row => row.Error is not null)
            .ThenBy(row => row.HalfLifeDays is null)
            .ThenBy(row => row.HalfLifeDays ?? double.MaxValue)
            .ThenBy(row => row.A, StringComparer.Ordinal).ThenBy(row => row.B, StringComparer.Ordinal)
            .ToArray();
        var warnings = new List<string>
        {
            $"Each figure looks back {request.Window} trading days from the pair's last day. A short half-life in one window is a reason to backtest the pair, not evidence that the spread will keep reverting."
        };
        if (!request.RequireFreshPrices)
            warnings.Add("Carried-forward prices were used on days an instrument did not trade, which makes thinly traded pairs look more stable than they are.");
        return new StrategyBuilderPairStatisticsResponse(ordered, warnings);
    }

    private static StrategyBuilderValidation NotRunnable => new(false, []);

    private static StrategyDefinition PairTemplate(StrategyBuilderPairStatisticsRequest request)
    {
        var window = request.Window.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new StrategyDefinition
        {
            Name = "Pair statistics",
            Instruments = [new() { Alias = "A", Symbol = "A" }, new() { Alias = "B", Symbol = "B" }],
            Data = new DataPolicy { RequireFreshPrices = request.RequireFreshPrices, ResetWindowsOnGap = false },
            Series =
            [
                new() { Name = "spread", Expression = request.SpreadExpression },
                new() { Name = "observations", Expression = $"count(spread, {window})" },
                new() { Name = "spread_mean", Expression = $"mean(spread, {window}, 3)" },
                new() { Name = "spread_stdev", Expression = $"stdev(spread, {window}, 3)" },
                new() { Name = "spread_z", Expression = $"zscore(spread, {window}, 3)" },
                new() { Name = "half_life", Expression = $"half_life(spread, {window}, 3)" },
                // A return only counts when both instruments traded today and on the trading day
                // before, so the two returns being correlated cover the same interval. Dividing by
                // zero makes a value missing, which is how the other days are left out.
                new() { Name = "both_today", Expression = "A.traded * B.traded" },
                new() { Name = "both_before", Expression = "lag(both_today, 1)" },
                new() { Name = "return_a", Expression = "pct_change(A.close, 1) / (both_today * both_before)" },
                new() { Name = "return_b", Expression = "pct_change(B.close, 1) / (both_today * both_before)" },
                new() { Name = "return_correlation", Expression = $"corr(return_a, return_b, {window}, 3)" },
                new() { Name = "both_traded", Expression = $"mean(both_today, {window})" },
                new() { Name = "dollar_volume_a", Expression = $"median(A.dollar_volume, {window})" },
                new() { Name = "dollar_volume_b", Expression = $"median(B.dollar_volume, {window})" }
            ]
        };
    }

    private static StrategyBuilderSignalScanRow Standing(
        StrategyBuilderScanCandidate candidate, StrategyDefinition definition, StrategyBuilderBacktestResponse response, StrategyBuilderDailySeries daily)
    {
        var lastDay = daily.Dates[^1];
        var journal = response.Journal ?? [];
        var today = journal.Where(row => row.Date == lastDay).SelectMany(row => row.Events).ToArray();
        var openRules = (response.Trades ?? [])
            .Where(trade => trade.Status != ComposedTradeStatus.Closed)
            .Select(trade => trade.Rule)
            .ToHashSet(StringComparer.Ordinal);
        var rules = definition.Rules.Select(rule =>
        {
            var lastSignal = journal
                .Where(row => row.Events.Any(e => e.Rule == rule.Name && e.Action is ComposedStrategyAction.Enter or ComposedStrategyAction.Blocked))
                .Select(row => (DateOnly?)row.Date)
                .LastOrDefault();
            if (today.Any(e => e.Rule == rule.Name && e.Action == ComposedStrategyAction.Enter))
                return new StrategyBuilderRuleSignal(rule.Name, StrategyBuilderSignalState.Entered, LastSignalDate: lastSignal);
            if (today.FirstOrDefault(e => e.Rule == rule.Name && e.Action == ComposedStrategyAction.Blocked) is { } blocked)
                return new StrategyBuilderRuleSignal(rule.Name, StrategyBuilderSignalState.Blocked, blocked.Reason, lastSignal);
            return new StrategyBuilderRuleSignal(
                rule.Name,
                openRules.Contains(rule.Name) ? StrategyBuilderSignalState.InTrade : StrategyBuilderSignalState.Quiet,
                LastSignalDate: lastSignal);
        }).ToArray();

        return new StrategyBuilderSignalScanRow(
            candidate.Label!, candidate.Symbols, lastDay,
            daily.Series.ToDictionary(pair => pair.Key, pair => pair.Value[^1], StringComparer.OrdinalIgnoreCase),
            rules, EconomicInputs: response.EconomicInputs);
    }

    /// <summary>The definition with each instrument's symbol replaced by the candidate's.</summary>
    private static StrategyDefinition Assign(StrategyDefinition definition, StrategyBuilderScanCandidate candidate) =>
        definition with
        {
            Instruments =
            [
                .. definition.Instruments.Select(instrument =>
                    candidate.Symbols.TryGetValue(instrument.Alias, out var symbol) ? instrument with { Symbol = symbol } : instrument)
            ]
        };

    private async Task<(IReadOnlyList<StrategyBuilderScanCandidate> Candidates, string? Error)> CandidatesAsync(
        StrategyDefinition definition, StrategyBuilderScanUniverse? universe, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var aliases = definition.Instruments.Select(instrument => instrument.Alias).Where(alias => !string.IsNullOrWhiteSpace(alias)).ToArray();
        if (aliases.Length == 0)
            return ([], "The definition declares no instruments to scan over.");

        List<StrategyBuilderScanCandidate> candidates;
        if (universe?.Candidates is { Count: > 0 } listed)
        {
            candidates = [];
            foreach (var candidate in listed)
            {
                var symbols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (alias, symbol) in candidate?.Symbols ?? new Dictionary<string, string>())
                    symbols[alias] = Normalise(symbol);
                var missing = aliases.Where(alias => !symbols.TryGetValue(alias, out var symbol) || symbol.Length == 0).ToArray();
                if (missing.Length > 0)
                    return ([], $"A candidate gives no symbol for {string.Join(", ", missing)}. Every candidate needs a symbol for each of: {string.Join(", ", aliases)}.");
                if (symbols.Keys.Except(aliases, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } unknown)
                    return ([], $"A candidate assigns '{unknown}', which is not an instrument of the definition ({string.Join(", ", aliases)}).");
                candidates.Add(new StrategyBuilderScanCandidate(
                    aliases.ToDictionary(alias => alias, alias => symbols[alias], StringComparer.OrdinalIgnoreCase), candidate!.Label));
            }
        }
        else
        {
            var symbols = Distinct(universe?.Symbols);
            if (symbols.Count == 0 && universe?.AllStoredSymbols == true)
                symbols = await StoredSymbolsAsync(from, to, ct).ConfigureAwait(false);
            if (symbols.Count == 0)
                return ([], "Nothing to scan: list candidates or symbols, or ask for every stored symbol.");

            switch (aliases.Length)
            {
                case 1:
                    if (symbols.Count > MaxCandidates)
                        return ([], $"{symbols.Count} candidates exceed the limit of {MaxCandidates}. Use fewer symbols or list candidates explicitly.");
                    candidates = [.. symbols.Select(symbol => new StrategyBuilderScanCandidate(new Dictionary<string, string> { [aliases[0]] = symbol }))];
                    break;
                case 2:
                    if (symbols.Count < 2)
                        return ([], "A two-instrument definition needs at least two symbols to pair up.");

                    // Counted before any pair is built: a few thousand symbols make millions of pairs.
                    var pairCount = (long)symbols.Count * (symbols.Count - 1) / 2;
                    if (pairCount > MaxCandidates)
                        return ([], $"{pairCount} candidates exceed the limit of {MaxCandidates}. Use fewer symbols or list candidates explicitly.");
                    candidates =
                    [
                        .. Pairs(symbols).Select(pair => new StrategyBuilderScanCandidate(
                            new Dictionary<string, string> { [aliases[0]] = pair.A, [aliases[1]] = pair.B }))
                    ];
                    break;
                default:
                    return ([], $"Candidates can only be generated for definitions with one or two instruments; this one has {aliases.Length}. List the candidates explicitly.");
            }
        }

        if (candidates.Count > MaxCandidates)
            return ([], $"{candidates.Count} candidates exceed the limit of {MaxCandidates}. Use fewer symbols or list candidates explicitly.");

        return (
            [
                .. candidates.Select(candidate => candidate with
                {
                    Label = string.IsNullOrWhiteSpace(candidate.Label)
                        ? string.Join(" / ", aliases.Select(alias => candidate.Symbols[alias]))
                        : candidate.Label.Trim()
                })
            ],
            null);
    }

    private static IEnumerable<(string A, string B)> Pairs(IReadOnlyList<string> symbols)
    {
        for (var i = 0; i < symbols.Count; i++)
        {
            for (var j = i + 1; j < symbols.Count; j++)
                yield return (symbols[i], symbols[j]);
        }
    }

    private static IReadOnlyList<string> Distinct(IReadOnlyList<string>? symbols) =>
        [.. (symbols ?? []).Select(Normalise).Where(symbol => symbol.Length > 0).Distinct(StringComparer.Ordinal)];

    private static string Normalise(string? symbol) => (symbol ?? "").Trim().ToUpperInvariant();

    private static double? Coverage(ComposedDataQualityReport? report) =>
        report is { TradingDays: > 0, Instruments.Count: > 0 }
            ? report.Instruments.Min(instrument => (double)instrument.PrintedDays / report.TradingDays)
            : null;
}
