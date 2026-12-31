using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.ReferenceRates;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Backtests strategy definitions over the daily bars stored under the data root.</summary>
/// <remarks>
/// This is research: it reads stored market data and returns a result, and grants no authority
/// to trade. Promotion to paper or live remains the governed Strategy Designer path.
/// </remarks>
public sealed class StrategyBuilderBacktestService(
    Func<BacktestRequest, BacktestEngine> engineFactory,
    string dataRoot,
    StrategyBuilderReferenceService? references = null,
    StrategyBuilderDividendStore? dividends = null,
    FileFredEconomicDatasetStore? economicStore = null,
    Func<(string TenantId, string CompanyId)?>? economicScope = null)
{
    private readonly StrategyBuilderReferenceService _references = references ?? new StrategyBuilderReferenceService(null);
    private readonly AsyncLocal<(string TenantId, string CompanyId)?> _workerScope = new();

    /// <summary>Longest window a single request may cover.</summary>
    public const int MaxYears = 40;

    /// <summary>Most fills returned in one response; the summary still counts them all.</summary>
    public const int MaxReturnedFills = 5_000;

    /// <summary>Most sources one request may restrict its bars to.</summary>
    public const int MaxBarSources = 16;

    /// <summary>Starter definitions offered by the builder.</summary>
    public static IReadOnlyList<StrategyBuilderExample> Examples { get; } =
    [
        new(
            "preferred-pair-rotation",
            "Preferred pair rotation",
            "Holds two preferred shares of one issuer and rotates into whichever has the abnormally high yield, using a rolling z-score of their yield spread, deviation filters, a time stop, a stop loss, and sizing capped by the thinner leg's liquidity.",
            StrategyDefinitionExamples.PreferredPairRotation()),
        new(
            "preferred-pair-rotation-recorded-dividends",
            "Preferred pair rotation from recorded dividends",
            "The same rotation with nothing typed in: each leg's yield comes from the Security Master's dividend history, and a leg within 90 days of its call date is not rotated into.",
            StrategyDefinitionExamples.PreferredPairRotationFromReferenceData()),
        new(
            "mean-reversion-dip",
            "Single-instrument mean reversion",
            "Buys one instrument when its close is more than two deviations below its 20-day mean, and exits on reversion, after ten days, or at a 5% loss.",
            StrategyDefinitionExamples.MeanReversionDip()),
        new(
            "trend-allocation",
            "Trend-following allocation",
            "Holds a risk asset while it is above its 100-day average and a defensive asset otherwise, rebalancing weekly, with a drawdown halt.",
            StrategyDefinitionExamples.TrendAllocation()),
        new(
            "sector-momentum-rotation",
            "Sector momentum rotation",
            "Ranks a group of sector funds each month by momentum per unit of volatility and holds the best three, sized by inverse volatility, with unfilled slots left in cash and half exposure in a market downtrend.",
            StrategyDefinitionExamples.SectorMomentumRotation()),
        new(
            "staged-breakout",
            "Staged breakout",
            "Buys a breakout in three stages as the trade proves itself, sells half at a target, and trails a stop below the best close.",
            StrategyDefinitionExamples.StagedBreakout()),
        new(
            "financed-income-selection",
            "Financed income selection",
            "Holds the preferred shares whose contractual income most exceeds the cost of financing them, avoiding any close to a call, and goes to cash when none clears the hurdle.",
            StrategyDefinitionExamples.FinancedIncomeSelection())
    ];

    /// <summary>
    /// Validates <paramref name="definition"/> against the Security Master as of
    /// <paramref name="asOf"/> (today when omitted).
    /// </summary>
    public async Task<StrategyBuilderValidation> ValidateAsync(
        StrategyDefinition definition, DateOnly? asOf = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var reference = await _references
            .ResolveAsync(definition, asOf ?? DateOnly.FromDateTime(DateTime.UtcNow), ct)
            .ConfigureAwait(false);
        (reference, _, _) = await WithRecordedDividendsAsync(
            definition, reference, [], StrategyBuilderCorporateActionSource.SecurityMaster, useStored: true, ct).ConfigureAwait(false);
        return StrategyBuilderValidation.Of(definition, reference);
    }

    /// <summary>Runs <paramref name="request"/> and returns its result, or the reason it could not run.</summary>
    public Task<StrategyBuilderBacktestResponse> RunAsync(StrategyBuilderBacktestRequest request, CancellationToken ct = default) =>
        RunAsync(request, studyInputs: null, ct);

    /// <summary>Runs one backtest of a study, sharing the study's stored bars.</summary>
    internal async Task<StrategyBuilderBacktestResponse> RunAsync(
        StrategyBuilderBacktestRequest request, StudyReplayInputs? studyInputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is null)
            return Refused(new StrategyBuilderValidation(false, []), "A strategy definition is required.");

        var (reference, cashEventRows, storedDividendSymbols) = await ResolveReplayInputsAsync(request, ct).ConfigureAwait(false);
        var validation = StrategyBuilderValidation.Of(request.Definition, reference);
        if (!validation.IsRunnable)
            return new StrategyBuilderBacktestResponse(validation, Error: "The definition has errors and cannot be run.");

        if (RequestError(request) is { } requestError)
            return Refused(validation, requestError);

        var unresolved = reference.Instruments
            .Where(card => card.Status is StrategyBuilderInstrumentStatus.NotFound or StrategyBuilderInstrumentStatus.Unavailable)
            .Select(card => card.Symbol)
            .ToArray();
        if (request.RequireSecurityMaster && unresolved.Length > 0)
        {
            return Refused(validation, reference.SecurityMasterAvailable
                ? $"The run requires every instrument to be in the Security Master, and {string.Join(", ", unresolved)} is not."
                : "The run requires the Security Master, which is not configured on this host.");
        }

        IReadOnlyDictionary<string, FredEconomicDataset> economicDatasets;
        IReadOnlyDictionary<string, RetainedFredEconomicDataset> retainedEconomicInputs;
        ComposedStrategy strategy;
        try
        {
            retainedEconomicInputs = await LoadEconomicDatasetsAsync(request.Definition, ct).ConfigureAwait(false);
            economicDatasets = retainedEconomicInputs.ToDictionary(pair => pair.Key, pair => pair.Value.Receipt.Dataset, StringComparer.Ordinal);
            strategy = new ComposedStrategy(request.Definition, referenceData: reference.Data, economicDatasets: economicDatasets);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException
            or IOException or StrategyDefinitionException)
        {
            return Refused(validation, $"The retained economic inputs could not be admitted: {ex.Message}");
        }
        var cashEvents = cashEventRows
            .Select(cashEvent => new AssetEvent(
                new DateTimeOffset(cashEvent.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
                cashEvent.Symbol.Trim().ToUpperInvariant(),
                AssetEventType.Dividend,
                CashPerShare: cashEvent.CashPerShare,
                Description: "Strategy builder cash event"))
            .ToArray();

        // Outside dividends belong only to benchmark valuation. Never schedule them on
        // the strategy's books or deliver them to its callbacks and rules-off baseline.
        AssetEvent[]? benchmarkOnly = null;
        if (request.CorporateActions == StrategyBuilderCorporateActionSource.CashEventsOnly
            && NormalizeBenchmark(request.BenchmarkSymbol) is { } benchmark
            && !strategy.Symbols.Contains(benchmark, StringComparer.OrdinalIgnoreCase))
        {
            benchmarkOnly = cashEvents.Where(e => e.Symbol == benchmark).ToArray();
            cashEvents = cashEvents.Where(e => e.Symbol != benchmark).ToArray();
        }

        var engineRequest = EngineRequest(
            request,
            strategy.Symbols,
            dataRoot,
            cashEvents,
            reference.Instruments
                .Where(static card => card.Status == StrategyBuilderInstrumentStatus.Inactive)
                .Select(static card => card.Symbol)
                .ToArray());

        // The run and its rules-off baseline read the same bars, so even a single backtest shares them.
        if (request.Definition.Rules.Count > 0)
            studyInputs ??= StudyReplayInputs.For(engineRequest);
        using var replayBars = request.CaptureReplayBars ? new ReplayBarFingerprint() : null;
        BacktestResult result;
        try
        {
            result = await engineFactory(engineRequest).RunAsync(engineRequest, strategy, progress: null, studyInputs, benchmarkOnly, replayBars, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or NotSupportedException)
        {
            return Refused(validation, $"The backtest could not run: {ex.Message}");
        }

        var missing = strategy.Symbols.Where(symbol => !result.Universe.Contains(symbol)).ToArray();
        var coverage = result.EngineMetadata?.InputCoverage;
        var windowSources = WindowSources(coverage);
        var read = windowSources.Select(row => row.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Length == 0 && request.BarSources is not null)
        {
            // The universe is found from what is stored, not from what the restriction let through,
            // so an instrument the chosen sources hold nothing for has to be found from the bars read.
            var unread = strategy.Symbols.Where(symbol => !read.Contains(symbol)).ToArray();
            if (unread.Length > 0)
            {
                return Refused(validation,
                    $"No daily bars from {string.Join(", ", request.BarSources)} are stored for {string.Join(", ", unread)} " +
                    $"between {request.From:yyyy-MM-dd} and {request.To:yyyy-MM-dd}. Another source's bars were not substituted.");
            }
        }

        if (missing.Length == 0 && request.DataReceivedThroughUtc is { } cutoff
            && strategy.Symbols.Where(symbol => !read.Contains(symbol)).ToArray() is { Length: > 0 } notYetStored)
        {
            return Refused(validation,
                $"No daily bars for {string.Join(", ", notYetStored)} between {request.From:yyyy-MM-dd} and {request.To:yyyy-MM-dd} " +
                $"had been received by the data cutoff, {cutoff.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.");
        }

        // Weekly, monthly or intraday files put an instrument in the universe but replay no bars.
        if (missing.Length == 0)
        {
            missing = strategy.Symbols.Where(symbol => !read.Contains(symbol)
                && coverage?.NonDailyBarSymbols.Contains(symbol, StringComparer.OrdinalIgnoreCase) == true).ToArray();
        }

        if (missing.Length > 0)
        {
            return Refused(validation,
                $"No stored daily bars for {string.Join(", ", missing)} between {request.From:yyyy-MM-dd} and {request.To:yyyy-MM-dd}. " +
                "Backfill them or import them with --import-bars-csv.");
        }

        if (ShareCountChangeError(request.Definition, strategy.Symbols, result) is { } shareCountError)
            return Refused(validation, shareCountError);

        var economicEvidence = StrategyBuilderEconomicEvidence.Capture(request.Definition, retainedEconomicInputs, strategy.Journal);
        var warnings = new List<string>(result.EngineMetadata?.CoverageWarnings ?? []);
        foreach (var series in request.Definition.Series.Where(series => series.EconomicInput is not null))
        {
            var binding = series.EconomicInput!;
            var missingDays = strategy.Journal.Count(day => day.Series[series.Name] is null);
            warnings.Add($"Economic input {series.Name}: receipt {binding.ReceiptSha256}, native units {binding.NativeUnits}, policy {FredEconomicInformationAdmission.PolicyId}; {missingDays} of {strategy.Journal.Count} trading days unavailable. No later revision or missing value was substituted.");
        }
        if (result.Fills.Count > MaxReturnedFills)
            warnings.Add($"Only the first {MaxReturnedFills} of {result.Fills.Count} fills are listed.");
        warnings.Add(request.CorporateActions switch
        {
            StrategyBuilderCorporateActionSource.AdjustedPrices =>
                "Prices are back-adjusted for corporate actions where adjustment data exists. Yield and price-level series read adjusted prices, and no dividend cash is credited.",
            StrategyBuilderCorporateActionSource.CashEventsOnly =>
                "Only the cash events in the request were applied, on unadjusted prices. Splits and other Security Master actions were not.",
            _ when !reference.SecurityMasterAvailable =>
                "The Security Master is not configured, so no stored corporate actions were applied: prices are unadjusted and only the request's cash events were credited.",
            _ when unresolved.Length > 0 =>
                $"Confirmed Security Master corporate actions were applied on unadjusted prices, except for {string.Join(", ", unresolved)}, which the Security Master does not know.",
            _ => "Confirmed Security Master corporate actions were applied to positions and cash, on unadjusted prices."
        });

        if (storedDividendSymbols.Count > 0)
            warnings.Add($"Dividends for {string.Join(", ", storedDividendSymbols)} came from the imported dividend history. Dividends for an outside benchmark affect only its return.");

        var summary = Summarise(result, strategy.Journal.Count);
        var dataQuality = strategy.DataQuality;
        warnings.AddRange(dataQuality.Warnings);
        var dataSources = DescribeSources(result.EngineMetadata?.InputCoverage?.SourceMix);
        warnings.AddRange(MixedSourceWarnings(dataSources));
        var repeated = RepeatedSessionWarnings(DescribeSources(windowSources), SessionsWithBars(request.Definition, strategy)).ToArray();
        warnings.AddRange(repeated);
        if (request.BarSources is not null)
            warnings.Add($"Only bars stored from {string.Join(", ", request.BarSources)} were read; bars from any other source were left out.");
        var significance = ComposedTradeSignificance.From(strategy.Trades);
        if (request.Definition.Rules.Count > 0 && significance.ClosedTrades < ComposedTradeSignificance.MinimumTrades)
            warnings.Add(significance.Verdict);

        // The baseline answers "what did the rules add?": the same definition with its trade
        // rules switched off, over the same window with the same costs.
        StrategyBuilderBacktestSummary? baselineSummary = null;
        StrategyBuilderAttribution? attribution = null;
        Dictionary<DateOnly, decimal>? baselineEquity = null;
        var trades = strategy.Trades;
        var statistics = ComposedTradeStatistics.From(trades);
        if (request.Definition.Rules.Count > 0)
        {
            try
            {
                var baselineStrategy = new ComposedStrategy(request.Definition with { Rules = [] }, referenceData: reference.Data, economicDatasets: economicDatasets);
                // The baseline answers what the rules added; measuring it against the benchmark too
                // would read the benchmark's bars a second time for a figure nothing reports.
                var baselineRequest = engineRequest with { BenchmarkSymbol = null };
                var baseline = await engineFactory(baselineRequest).RunAsync(baselineRequest, baselineStrategy, progress: null, studyInputs, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(request.WorkingSetId)
                    && (string.IsNullOrWhiteSpace(result.ResearchWorkingSet?.DatasetIdentity)
                        || result.ResearchWorkingSet.DatasetIdentity != baseline.ResearchWorkingSet?.DatasetIdentity))
                    throw new InvalidDataException("The rules-off run did not verify the same sealed dataset.");
                baselineSummary = Summarise(baseline, baselineStrategy.Journal.Count);
                baselineEquity = baseline.Snapshots.GroupBy(snapshot => snapshot.Date).ToDictionary(group => group.Key, group => group.Last().TotalEquity);
                attribution = new StrategyBuilderAttribution(
                    summary.NetPnl,
                    baselineSummary.NetPnl,
                    summary.NetPnl - baselineSummary.NetPnl,
                    statistics.TotalRelativePnl,
                    summary.CashEventIncome,
                    baselineSummary.CashEventIncome,
                    summary.TotalCommissions,
                    baselineSummary.TotalCommissions);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or NotSupportedException or StrategyDefinitionException)
            {
                warnings.Add($"The baseline run (trade rules switched off) could not be completed, so no attribution is available: {ex.Message}");
            }
        }

        return new StrategyBuilderBacktestResponse(
            validation,
            summary,
            [.. result.Snapshots.Select(snapshot => new StrategyBuilderEquityPoint(
                snapshot.Date,
                snapshot.TotalEquity,
                baselineEquity is not null && baselineEquity.TryGetValue(snapshot.Date, out var value) ? value : null))],
            [.. result.Fills.Take(MaxReturnedFills).Select(fill => new StrategyBuilderFill(
                DateOnly.FromDateTime(fill.FilledAt.UtcDateTime), fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.Commission))],
            [.. strategy.Journal.Where(row => row.Events.Count > 0)],
            [.. strategy.ExpandedDefinition.Series.Select(series => series.Name)],
            warnings,
            Baseline: baselineSummary,
            Attribution: attribution,
            Trades: trades,
            TradeStatistics: statistics,
            DataQuality: dataQuality,
            SignalBreakdown: SignalBreakdown(request.Definition, strategy.Journal),
            Daily: request.IncludeDailySeries ? DailySeries(strategy.ExpandedDefinition, strategy) : null,
            TradeSignificance: significance,
            Regimes: Regimes(request.RegimeSeries, strategy.Journal, trades),
            DataSources: dataSources,
            WorkingSet: result.ResearchWorkingSet,
            EconomicInputs: economicEvidence.Count == 0 ? null : economicEvidence)
        {
            RepeatedSessions = repeated.Length > 0,
            SecurityTermInputs = EvaluatedTerms(reference.Instruments, strategy),
            InputCoverage = result.EngineMetadata?.InputCoverage,
            ReplayBarsHash = replayBars?.Current,
            ObservedPriceBases = replayBars?.PriceBases is { Count: > 0 } bases ? bases : null,
            DataReceivedThroughUtc = result.EngineMetadata?.InputCoverage?.DataReceivedThroughUtc,
            BiasWarnings = BiasWarnings(result.BiasDisclosure),
            Benchmark = result.Metrics.BenchmarkRelative
        };
    }

    /// <summary>
    /// The engine settings a builder request stands for. A run copied into strategy history states its
    /// costs through this too, so the two cannot drift apart.
    /// </summary>
    internal static BacktestRequest EngineRequest(
        StrategyBuilderBacktestRequest request,
        IReadOnlyList<string> symbols,
        string dataRoot,
        IReadOnlyList<AssetEvent> cashEvents,
        IReadOnlyList<string> inactiveSymbols) => new(
            request.From,
            request.To,
            Symbols: symbols,
            InitialCash: request.InitialCash,
            DataRoot: dataRoot,
            AssetEvents: cashEvents.Count > 0 ? cashEvents : null,
            FailOnUnknownSymbols: request.RequireSecurityMaster,
            SlippageBasisPoints: request.SlippageBasisPoints,
            CommissionKind: request.CommissionPerShare > 0m ? BacktestCommissionKind.PerShare : BacktestCommissionKind.Free,
            CommissionRate: request.CommissionPerShare,
            CommissionMinimum: request.CommissionMinimum,
            // Actions applied to positions and cash are only correct against unadjusted prices:
            // adjusted prices already contain them, and applying both would count income twice.
            AdjustForCorporateActions: request.CorporateActions == StrategyBuilderCorporateActionSource.AdjustedPrices,
            MaxParticipationRate: request.MaxParticipationRate,
            // Thin instruments have multi-day gaps; a gap is not a delisting. A name the Security
            // Master records as inactive did stop trading, so it is liquidated when its data ends.
            DelistingPolicy: DelistingPolicy.Hold)
        {
            DelistedSymbols = inactiveSymbols.Count > 0 ? inactiveSymbols : null,
            ApplyStoredCorporateActions = request.CorporateActions == StrategyBuilderCorporateActionSource.SecurityMaster,
            BarSources = request.BarSources,
            ResearchWorkingSetId = string.IsNullOrWhiteSpace(request.WorkingSetId) ? null : request.WorkingSetId.Trim(),
            WarmupFrom = request.WarmupFrom,
            BenchmarkSymbol = NormalizeBenchmark(request.BenchmarkSymbol),
            DataReceivedThroughUtc = request.DataReceivedThroughUtc
        };

    // Engine bias items the Builder reports itself or that hold for every Builder run: an explicit
    // universe, the single-period caveat (the review has its own out-of-sample requirement), the
    // always-on hold policy (the run-specific "delisting-held" item names what it affected) and the
    // corporate-action mode (warned above in the Builder's own words).
    private static readonly HashSet<string> BuilderReportedBiasCodes = new(StringComparer.Ordinal)
    {
        "universe", "in-sample", "delisting-policy", "corporate-actions"
    };

    /// <summary>
    /// The engine's warnings and cautions about this run that could flatter its result, for the
    /// review's assumptions check (backtesting-011). Null when there are none.
    /// </summary>
    internal static IReadOnlyList<BiasDisclosureItem>? BiasWarnings(BiasDisclosureReport? disclosure)
    {
        var items = (disclosure?.Items ?? [])
            .Where(static item => item.Severity is BiasSeverity.Warning or BiasSeverity.Caution
                && !BuilderReportedBiasCodes.Contains(item.Code))
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<StrategyBuilderSecurityTermInput>? EvaluatedTerms(
        IReadOnlyList<StrategyBuilderInstrumentCard> instruments, ComposedStrategy strategy)
    {
        var inputs = new List<StrategyBuilderSecurityTermInput>();
        foreach (var card in instruments)
        {
            foreach (var input in card.VersionedInputs)
            {
                if (!strategy.HasEvaluatedReferenceConstant(input.Alias, input.ReferenceField))
                    continue;
                // A legacy or inconsistent provider may supply the number without reliable identity.
                if (input.StreamVersion <= 0 || input.SecurityId == Guid.Empty || input.SecurityId != card.SecurityId)
                    return null;
                inputs.Add(input);
            }
        }
        return inputs;
    }

    /// <summary>
    /// Splits closed trades by the sign of a series on the day each was entered. Null when no
    /// series was asked for or the definition has none by that name.
    /// </summary>
    private static IReadOnlyList<StrategyBuilderRegimeResult>? Regimes(
        string? series, IReadOnlyList<ComposedStrategyObservation> journal, IReadOnlyList<ComposedTrade> trades)
    {
        if (string.IsNullOrWhiteSpace(series) || journal.Count == 0 || !journal[0].Series.ContainsKey(series))
            return null;

        var byDate = journal.ToDictionary(row => row.Date, row => row.Series.GetValueOrDefault(series));
        StrategyBuilderRegimeResult Bucket(string label, Func<double?, bool> matches)
        {
            var bucket = trades
                .Where(trade => trade.Status == ComposedTradeStatus.Closed && matches(byDate.GetValueOrDefault(trade.EntryDate)))
                .ToArray();
            var returns = bucket.Where(trade => trade.Return is not null).Select(trade => trade.Return!.Value).ToArray();
            return new StrategyBuilderRegimeResult(
                label, bucket.Length, bucket.Count(trade => trade.RelativePnl > 0m), bucket.Sum(trade => trade.RelativePnl ?? 0m),
                returns.Length > 0 ? returns.Average() : null);
        }

        return
        [
            Bucket($"{series} above zero at entry", value => value > 0d),
            Bucket($"{series} at or below zero at entry", value => value <= 0d),
            Bucket($"{series} missing at entry", value => value is null)
        ];
    }

    /// <summary>Per rule, how many entry signals traded and how many each reason turned away.</summary>
    private static IReadOnlyList<StrategyBuilderRuleSignals> SignalBreakdown(
        StrategyDefinition definition, IReadOnlyList<ComposedStrategyObservation> journal)
    {
        var events = journal.SelectMany(row => row.Events).Where(e => e.Rule is not null).ToArray();
        return
        [
            .. definition.Rules.Select(rule => new StrategyBuilderRuleSignals(
                rule.Name,
                events.Count(e => e.Action == ComposedStrategyAction.Enter && e.Rule == rule.Name),
                [
                    .. events
                        .Where(e => e.Action == ComposedStrategyAction.Blocked && e.Rule == rule.Name)
                        .GroupBy(e => e.Reason ?? "unspecified", StringComparer.Ordinal)
                        .Select(group => new StrategyBuilderBlockedSignals(group.Key, group.Count()))
                        .OrderByDescending(blocked => blocked.Count)
                        .ThenBy(blocked => blocked.Reason, StringComparer.Ordinal)
                ]))
        ];
    }

    private static StrategyBuilderDailySeries DailySeries(StrategyDefinition definition, ComposedStrategy strategy)
    {
        var journal = strategy.Journal;
        var closes = strategy.DailyCloses;
        var aliases = strategy.InstrumentAliases;
        return new StrategyBuilderDailySeries(
            [.. journal.Select(row => row.Date)],
            definition.Series.Select(series => series.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(
                name => name,
                name => (IReadOnlyList<double?>)[.. journal.Select(row => row.Series.GetValueOrDefault(name))],
                StringComparer.OrdinalIgnoreCase),
            Enumerable.Range(0, aliases.Count).ToDictionary(
                index => aliases[index],
                index => (IReadOnlyList<decimal?>)[.. closes.Select(day => day[index])],
                StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Fixes the imported dividend histories a request would use into the request itself, as
    /// cash events, so a study of many runs reads them once and every run sees the same
    /// payments even if a history is replaced while the study is running. Returns the request
    /// unchanged when it would use none, and the symbols whose histories were taken.
    /// </summary>
    public async Task<(StrategyBuilderBacktestRequest Request, IReadOnlyList<string> StoredSymbols)> FreezeStoredDividendsAsync(
        StrategyBuilderBacktestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is null || !request.UseStoredDividends || dividends is null
            || request.CorporateActions == StrategyBuilderCorporateActionSource.AdjustedPrices)
        {
            return (request, []);
        }

        var (_, events, stored) = await ResolveReplayInputsAsync(request, ct).ConfigureAwait(false);
        return stored.Count == 0
            ? (request, [])
            : (request with { CashEvents = [.. events], UseStoredDividends = false }, stored);
    }

    /// <summary>Resolve definitions, identity and dividend inputs as of the same window used in replay.</summary>
    internal async Task<(StrategyBuilderReferenceResult Reference, IReadOnlyList<StrategyBuilderCashEvent> CashEvents, IReadOnlyList<string> StoredSymbols)>
        ResolveReplayInputsAsync(StrategyBuilderBacktestRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request.Definition);
        var reference = await _references.ResolveAsync(request.Definition, request.To, ct).ConfigureAwait(false);
        return await WithRecordedDividendsAsync(request.Definition, reference, request.CashEvents ?? [],
            request.CorporateActions, request.UseStoredDividends, ct, request.BenchmarkSymbol).ConfigureAwait(false);
    }

    /// <summary>
    /// How the stored data now differs from the request's sealed working set, or null when it still
    /// matches or the set could not be checked.
    /// </summary>
    internal async Task<string?> SealedDataChangeAsync(StrategyBuilderBacktestRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.WorkingSetId) || request.Definition is null)
            return null;
        var symbols = request.Definition.Instruments.Select(instrument => instrument.Symbol).ToArray();
        Task<ResearchWorkingSetReplayDecision> CheckAsync(DateOnly from) => FileResearchWorkingSetStore
            .CheckReplayAsync(dataRoot, request.WorkingSetId.Trim(), symbols, from, request.To, ct: ct);

        var from = request.WarmupFrom is { } warmup && warmup < request.From ? warmup : request.From;
        var decision = await CheckAsync(from).ConfigureAwait(false);
        // The engine shortens a warm-up that starts before the sealed range; check what it reads.
        if (decision.Manifest is { } manifest && from < manifest.From && manifest.From <= request.From)
            decision = await CheckAsync(manifest.From).ConfigureAwait(false);
        return decision.Verification is { Integrity: ResearchWorkingSetIntegrity.Changed } ? decision.Reason : null;
    }

    /// <summary>One reading of the stored bars for a study whose runs lie inside <paramref name="request"/>'s warm-up and window.</summary>
    internal static StudyReplayInputs ShareStoredBars(StrategyBuilderBacktestRequest request, int warmupDays = 0)
    {
        var from = request.WarmupFrom is { } warmup && warmup < request.From ? warmup : request.From;
        return new StudyReplayInputs(from.AddDays(-warmupDays), request.To);
    }

    /// <summary>
    /// The bars read inside the window. Warm-up bars are in the source mix, because a change of source
    /// there still moves the rolling series, but they are not trading days of the run.
    /// </summary>
    private static IReadOnlyList<BacktestSourceCount> WindowSources(BacktestInputCoverage? coverage)
    {
        var warmup = (coverage?.WarmupSourceMix ?? []).ToDictionary(row => (row.Symbol, row.Source), row => row.Bars);
        return
        [
            .. (coverage?.SourceMix ?? [])
                .Select(row => row with { Bars = row.Bars - warmup.GetValueOrDefault((row.Symbol, row.Source)) })
                .Where(row => row.Bars > 0)
        ];
    }

    private static IReadOnlyList<StrategyBuilderDataSource>? DescribeSources(IReadOnlyList<BacktestSourceCount>? mix) =>
        mix is not { Count: > 0 }
            ? null
            : [
                .. mix
                    .OrderBy(row => row.Symbol, StringComparer.Ordinal)
                    .ThenBy(row => row.Source, StringComparer.Ordinal)
                    .Select(row => new StrategyBuilderDataSource(row.Symbol, row.Source, row.Bars))
            ];

    /// <summary>
    /// One warning per instrument whose bars came from more than one source. Providers differ in
    /// which trades they print and how they adjust prices, so a series stitched from two of them
    /// can move where the source changes without the market having moved.
    /// </summary>
    internal static IEnumerable<string> MixedSourceWarnings(IReadOnlyList<StrategyBuilderDataSource>? sources) =>
        (sources ?? [])
            .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group =>
                $"{group.Key}'s bars came from {group.Count()} sources ({string.Join(", ", group.Select(row => $"{row.Source}: {row.Bars}"))}). " +
                "Sources can disagree on a day's prices, so a signal near a change of source may reflect the change, not the market. Compare the sources for this instrument before relying on the result.");

    /// <summary>Per symbol, how many trading days of the run had a bar for it.</summary>
    internal static IReadOnlyDictionary<string, int> SessionsWithBars(StrategyDefinition definition, ComposedStrategy strategy)
    {
        var aliases = strategy.InstrumentAliases;
        var closes = strategy.DailyCloses;
        var sessions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < aliases.Count; index++)
        {
            var symbol = definition.Instruments
                .FirstOrDefault(instrument => string.Equals(instrument.Alias, aliases[index], StringComparison.OrdinalIgnoreCase))?.Symbol;
            if (string.IsNullOrWhiteSpace(symbol))
                continue;
            var column = index;
            sessions[symbol.Trim().ToUpperInvariant()] = closes.Count(day => day[column] is not null);
        }

        return sessions;
    }

    /// <summary>
    /// One warning per instrument that was read more bars than it had trading days. The replay
    /// takes every stored bar, so a session stored from two sources is replayed twice: orders can
    /// fill against either copy, and the copy read last sets the close the rules see.
    /// </summary>
    internal static IEnumerable<string> RepeatedSessionWarnings(
        IReadOnlyList<StrategyBuilderDataSource>? sources, IReadOnlyDictionary<string, int> sessionsWithBars) =>
        (sources ?? [])
            .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Symbol: group.Key, Bars: group.Sum(row => row.Bars),
                Sessions: sessionsWithBars.TryGetValue(group.Key, out var sessions) ? sessions : (int?)null))
            .Where(row => row.Sessions is { } sessions && row.Bars > sessions)
            .Select(row =>
                $"{row.Symbol} was read {row.Bars} bars for {row.Sessions} trading days, so {row.Bars - row.Sessions!.Value} sessions were replayed more than once. " +
                "Orders could fill against either copy of a repeated session and the copy read last set its close. " +
                "Restrict the run to one source, or run the source comparison, before relying on the result.");

    private static string? BarSourceError(IReadOnlyList<string>? sources) => sources switch
    {
        null => null,
        { Count: 0 } => "A source restriction must name at least one source; leave it out to read every stored bar.",
        _ when sources.Any(string.IsNullOrWhiteSpace) => "A source name cannot be blank.",
        { Count: > MaxBarSources } => $"At most {MaxBarSources} sources can be named.",
        _ => null
    };

    /// <summary>
    /// Adds dividends the Security Master does not hold. An instrument with no recorded
    /// distributions takes the request's cash events for its symbol, or failing those its
    /// imported dividend history; these are returned as cash events to credit and also become
    /// the distributions its dividend fields read, so a yield comes from what was paid.
    /// </summary>
    private async Task<(StrategyBuilderReferenceResult Reference, IReadOnlyList<StrategyBuilderCashEvent> CashEvents, IReadOnlyList<string> StoredSymbols)>
        WithRecordedDividendsAsync(
            StrategyDefinition definition,
            StrategyBuilderReferenceResult reference,
            IReadOnlyList<StrategyBuilderCashEvent> requestEvents,
            StrategyBuilderCorporateActionSource source,
            bool useStored,
            CancellationToken ct,
            string? benchmarkSymbol = null)
    {
        var events = requestEvents.Where(cashEvent => cashEvent is not null && !string.IsNullOrWhiteSpace(cashEvent.Symbol)).ToList();
        if (source == StrategyBuilderCorporateActionSource.AdjustedPrices)
            return (reference, events, []);

        var bySymbol = events
            .GroupBy(cashEvent => StrategyBuilderDividendStore.Normalise(cashEvent.Symbol), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var stored = new List<string>();
        if (source == StrategyBuilderCorporateActionSource.CashEventsOnly && useStored && dividends is not null
            && NormalizeBenchmark(benchmarkSymbol) is { } outside && StrategyBuilderDividendStore.IsValidSymbol(outside)
            && !bySymbol.ContainsKey(outside)
            && !definition.Instruments.Any(i => string.Equals(i.Symbol?.Trim(), outside, StringComparison.OrdinalIgnoreCase))
            && await dividends.GetAsync(outside, ct).ConfigureAwait(false) is { Dividends.Count: > 0 } outsideHistory)
        {
            events.AddRange(outsideHistory.Dividends.Select(row => new StrategyBuilderCashEvent(outside, row.ExDate, row.AmountPerShare)));
            stored.Add(outside);
        }

        var byAlias = new Dictionary<string, StrategyInstrumentReference>(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var instrument in definition.Instruments)
        {
            if (string.IsNullOrWhiteSpace(instrument.Alias))
                continue;

            var current = reference.Data.For(instrument.Alias);
            byAlias[instrument.Alias] = current;
            // Under the Security Master source the engine applies its record itself, so adding
            // more for the same instrument would pay the income twice.
            var hasRecord = current.Distributions.Count > 0;
            if (hasRecord && source == StrategyBuilderCorporateActionSource.SecurityMaster)
                continue;

            var symbol = StrategyBuilderDividendStore.Normalise(instrument.Symbol);
            if (!bySymbol.TryGetValue(symbol, out var symbolEvents))
            {
                if (!useStored || dividends is null
                    || await dividends.GetAsync(symbol, ct).ConfigureAwait(false) is not { Dividends.Count: > 0 } history)
                {
                    continue;
                }

                symbolEvents = [.. history.Dividends.Select(row => new StrategyBuilderCashEvent(symbol, row.ExDate, row.AmountPerShare))];
                bySymbol[symbol] = symbolEvents;
                events.AddRange(symbolEvents);
                stored.Add(symbol);
            }

            if (hasRecord)
                continue;

            var distributions = symbolEvents
                .Where(cashEvent => cashEvent.CashPerShare > 0m)
                .GroupBy(cashEvent => cashEvent.Date)
                .Select(group => new StrategyCashDistribution(group.Key, group.Sum(cashEvent => cashEvent.CashPerShare)))
                .ToArray();
            if (distributions.Length == 0)
                continue;

            byAlias[instrument.Alias] = new StrategyInstrumentReference(current.Constants, current.Dates, distributions);
            changed = true;
        }

        return (changed ? reference with { Data = new StrategyReferenceData(byAlias) } : reference, events, stored);
    }

    private static StrategyBuilderBacktestSummary Summarise(BacktestResult result, int tradingDays)
    {
        var metrics = result.Metrics;
        return new StrategyBuilderBacktestSummary(
            metrics.InitialCapital,
            metrics.FinalEquity,
            metrics.NetPnl,
            metrics.TotalReturn,
            metrics.AnnualizedReturn,
            Finite(metrics.SharpeRatio),
            metrics.MaxDrawdownPercent,
            metrics.TotalTrades,
            Finite(metrics.WinRate),
            metrics.TotalCommissions,
            result.CashFlows.OfType<AssetEventCashFlow>().Sum(flow => flow.Amount),
            result.Fills.Count,
            tradingDays);
    }

    /// <summary>
    /// Makes backtests started by the calling flow read retained inputs as the given tenant and
    /// company, until disposed. For the background study worker, which has no request to take a
    /// scope from; the scope must be the one saved from the authenticated submission.
    /// </summary>
    /// <exception cref="InvalidOperationException">A scope is already in use, or the host is acting for another one.</exception>
    internal IDisposable UseScope(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        if (_workerScope.Value is not null)
            throw new InvalidOperationException("A background scope is already in use and cannot be nested.");
        if (!CanUseScope(tenantId, companyId))
            throw new InvalidOperationException("The host is acting for a different tenant or company.");
        _workerScope.Value = (tenantId, companyId);
        return new WorkerScope(_workerScope);
    }

    /// <summary>False when the host itself is signed in as, or answering, a different tenant or company.</summary>
    internal bool CanUseScope(string tenantId, string companyId) =>
        economicScope?.Invoke() is not { } host
        || (string.Equals(host.TenantId, tenantId, StringComparison.Ordinal) && string.Equals(host.CompanyId, companyId, StringComparison.Ordinal));

    private sealed class WorkerScope(AsyncLocal<(string TenantId, string CompanyId)?> scope) : IDisposable
    {
        public void Dispose() => scope.Value = null;
    }

    private async Task<IReadOnlyDictionary<string, RetainedFredEconomicDataset>> LoadEconomicDatasetsAsync(
        StrategyDefinition definition, CancellationToken ct)
    {
        var datasets = new Dictionary<string, RetainedFredEconomicDataset>(StringComparer.Ordinal);
        var bindings = definition.Series.Where(series => series.EconomicInput is not null)
            .Select(series => series.EconomicInput!).ToArray();
        if (bindings.Length == 0)
            return datasets;
        if (economicStore is null || (_workerScope.Value ?? economicScope?.Invoke()) is not { } scope
            || string.IsNullOrWhiteSpace(scope.TenantId) || string.IsNullOrWhiteSpace(scope.CompanyId))
            throw new InvalidOperationException("Retained economic research requires an authenticated tenant/company scope.");
        if (bindings.Select(binding => binding.ReceiptSha256).Distinct(StringComparer.Ordinal).Count() > 16)
            throw new ArgumentException("A strategy can read at most sixteen retained economic datasets.");
        foreach (var binding in bindings)
        {
            if (datasets.ContainsKey(binding.ReceiptSha256))
                continue;
            var retained = await economicStore.ReadAsync(scope.TenantId, scope.CompanyId, binding.ReceiptSha256, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A required retained economic dataset is not available in this scope.");
            if (!retained.Receipt.HasBoundConnector)
                throw new InvalidOperationException("The economic receipt predates immutable connector binding. Reacquire it through an owned FRED connection.");
            datasets.Add(binding.ReceiptSha256, retained);
        }
        return datasets;
    }

    /// <summary>The benchmark symbol as the engine keys it; null when the request names none.</summary>
    internal static string? NormalizeBenchmark(string? symbol) =>
        string.IsNullOrWhiteSpace(symbol) ? null : StrategyBuilderDividendStore.Normalise(symbol);

    /// <summary>Why <paramref name="symbol"/> cannot be a benchmark; null when it can, or names none.</summary>
    internal static string? BenchmarkError(string? symbol) =>
        NormalizeBenchmark(symbol) is { } benchmark && !StrategyBuilderDividendStore.IsValidSymbol(benchmark)
            ? "The benchmark must be a symbol of at most 32 letters, digits, '.' or '-', starting with a letter."
            : null;

    /// <summary>
    /// The backtest a study runs in place of <paramref name="request"/>. No study reports a
    /// benchmark, so a named one is removed and none of the study's runs reads its bars. A malformed
    /// one is refused first, with the message a single run gives, so every route that takes a
    /// backtest request checks the field alike. Error is null when the request may run.
    /// </summary>
    internal static (StrategyBuilderBacktestRequest? Request, string? Error) ForStudy(StrategyBuilderBacktestRequest? request)
    {
        if (request?.BenchmarkSymbol is not { } symbol)
            return (request, null);
        return BenchmarkError(symbol) is { } error ? (request, error) : (request with { BenchmarkSymbol = null }, null);
    }

    internal static string? RequestError(StrategyBuilderBacktestRequest request)
    {
        if (request.To < request.From)
            return "The end date is before the start date.";
        if (request.To.DayNumber - request.From.DayNumber > MaxYears * 366)
            return $"The window is longer than {MaxYears} years.";
        if (new BacktestRequest(request.From, request.To) { WarmupFrom = request.WarmupFrom }.ValidateWarmup() is { Count: > 0 } warmupProblems)
            return string.Join(" ", warmupProblems);
        if (request.InitialCash <= 0m)
            return "Initial cash must be positive.";
        if (request.MaxParticipationRate is < 0m or > 1m)
            return "The participation rate must be between 0 and 1.";
        if (request.SlippageBasisPoints is < 0m or > 1_000m)
            return "Slippage must be between 0 and 1000 basis points.";
        if (request.CommissionPerShare < 0m || request.CommissionMinimum < 0m)
            return "Commissions cannot be negative.";
        if ((request.CashEvents ?? []).Any(cashEvent => cashEvent is null || string.IsNullOrWhiteSpace(cashEvent.Symbol) || cashEvent.CashPerShare == 0m))
            return "Every cash event needs a symbol and a non-zero amount per share.";
        if (!Enum.IsDefined(request.CorporateActions))
            return "Unknown corporate action source.";
        if (BarSourceError(request.BarSources) is { } sourceError)
            return sourceError;
        if (BenchmarkError(request.BenchmarkSymbol) is { } benchmarkError)
            return benchmarkError;
        if (!string.IsNullOrWhiteSpace(request.RegimeSeries)
            && !StrategyDefinitionValidator.ExpandedSeries(request.Definition!).Any(series => string.Equals(series.Name, request.RegimeSeries, StringComparison.OrdinalIgnoreCase)))
        {
            return $"'{request.RegimeSeries}' is not a series of the definition, so trades cannot be split by it.";
        }
        if (request.CorporateActions == StrategyBuilderCorporateActionSource.AdjustedPrices && request.CashEvents is { Count: > 0 })
            return "Cash events cannot be combined with adjusted prices: the adjustment already contains the payments.";
        return null;
    }

    /// <summary>
    /// Refuses a run in which a split or other share-count change was applied to an instrument
    /// the definition trades. The engine rescales the position, but a definition's trade records,
    /// rolling series and dividend fields still read pre-event quantities and unadjusted closes:
    /// a 2:1 split reads as a 50% loss, so stops fire falsely, exits sell only the pre-split
    /// share count, and the trade statistics sweeps rank by are wrong. A split during the warm-up
    /// leaves the same mixed closes in the series the window opens with. A definition made only of
    /// base allocations reads none of these, so it still runs.
    /// </summary>
    private static string? ShareCountChangeError(
        StrategyDefinition definition, IReadOnlyList<string> symbols, BacktestResult result)
    {
        if (definition is { Rules.Count: 0, Series.Count: 0, Rebalances.Count: 0, Halts.Count: 0 } && definition.Selections is not { Count: > 0 })
            return null;

        var traded = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] Changes(IReadOnlyList<AssetEvent>? events) =>
        [
            .. (events ?? [])
                .Where(assetEvent => assetEvent.PositionFactor != 1m && traded.Contains(assetEvent.Symbol))
                .Select(assetEvent => $"{assetEvent.Symbol.ToUpperInvariant()} on {DateOnly.FromDateTime(assetEvent.EffectiveAt.UtcDateTime):yyyy-MM-dd}")
                .Distinct(StringComparer.Ordinal)
        ];

        var changes = Changes(result.Request.AssetEvents);
        if (changes.Length == 0)
        {
            if (result.WarmupActionsError is { } unreadable)
            {
                return $"Corporate actions during the warm-up could not be read, so a split in it cannot be ruled out: {unreadable} " +
                    "Run it on adjusted prices, or shorten the warm-up.";
            }

            var warmupChanges = Changes(result.WarmupShareCountChanges);
            return warmupChanges.Length == 0
                ? null
                : $"A split or other share-count change falls inside the warm-up before the window ({string.Join(", ", warmupChanges)}). " +
                    "The rolling series would open the window mixing prices from before and after it. Run it on adjusted prices, " +
                    "or shorten the warm-up so it does not span the change.";
        }

        return $"A split or other share-count change falls inside the window ({string.Join(", ", changes)}). " +
            "Trade rules, series and dividend fields do not yet follow a share-count change on unadjusted prices, " +
            "so the run would fire false exits and misreport its trades. Run it on adjusted prices, " +
            "or choose a window that does not span the change.";
    }

    private static StrategyBuilderBacktestResponse Refused(StrategyBuilderValidation validation, string error) =>
        new(validation, Error: error);

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;
}
