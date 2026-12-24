using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Metrics;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Ledger;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Core backtesting engine. Drives a multi-symbol chronological merge over locally-stored
/// JSONL data, dispatches events to the strategy, processes fills, and records cash flows.
/// </summary>
public sealed partial class BacktestEngine(
    ILogger<BacktestEngine> logger,
    StorageCatalogService catalogService,
    ISecurityTradingParametersQueryService? securityMasterQueryService,
    ICorporateActionAdjustmentService? corporateActionAdjustment = null,
    IBacktestPreflightService? backtestPreflightService = null,
    ISecurityIdentityQueryService? securityIdentityQueryService = null,
    IBacktestAssetEventSource? assetEventSource = null)
{
    /// <summary>Retains the aggregate-query constructor used by compiled consumers.</summary>
    public BacktestEngine(
        ILogger<BacktestEngine> logger,
        StorageCatalogService catalogService,
        ISecurityMasterQueryService? securityMasterQueryService = null,
        ICorporateActionAdjustmentService? corporateActionAdjustment = null,
        IBacktestPreflightService? backtestPreflightService = null)
        : this(logger, catalogService, (ISecurityTradingParametersQueryService?)securityMasterQueryService,
            corporateActionAdjustment, backtestPreflightService, securityMasterQueryService)
    {
    }

    private readonly ISecurityIdentityQueryService? _securityIdentity =
        securityIdentityQueryService ?? securityMasterQueryService as ISecurityIdentityQueryService;

    /// <summary>Optional canonical settlement query port; ignored by legacy replay and existing mapped event sources.</summary>
    public ISecurityCorporateActionsQueryService? CanonicalCorporateActionQueries { get; init; }

    /// <summary>Optional authoritative action source; aggregate-query callers also receive the built-in bridge.</summary>
    public IBacktestAssetEventSource? AssetEventSource { get; init; }

    /// <summary>
    /// Optional durable journal store. When set, runs whose request names a
    /// <see cref="BacktestRequest.LedgerJournalScopeId"/> write every posted journal to it as they go.
    /// </summary>
    public ILedgerJournalLogFactory? LedgerJournals { get; init; }

    /// <summary>
    /// Runs a complete backtest, replaying all events in the requested date/symbol range.
    /// </summary>
    /// <param name="request">Backtest parameters.</param>
    /// <param name="strategy">Strategy implementation to drive.</param>
    /// <param name="progress">Optional real-time progress notifications.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<BacktestResult> RunAsync(
        BacktestRequest request,
        IBacktestStrategy strategy,
        IProgress<BacktestProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(strategy);

        if (request.CorporateActions.RecordedThroughUtc.HasValue &&
            (!request.AdjustForCorporateActions || corporateActionAdjustment is null ||
             request.CorporateActionMode != BacktestCorporateActionMode.Legacy ||
             request.PopulateAssetEventsFromSecurityMaster || request.AssetEvents is { Count: > 0 }))
            throw new InvalidOperationException("A record-time cutoff requires enabled corporate-action adjustment and a configured service without portfolio action accounting.");

        request.OrderBookReplay?.Validate();
        if (request.ValidateWarmup() is { Count: > 0 } warmupProblems)
            throw new ArgumentException(string.Join(" ", warmupProblems), nameof(request));
        if (!Enum.IsDefined(request.CorporateActionMode))
            throw new ArgumentOutOfRangeException(nameof(request), "Unknown corporate-action mode.");
        var rawCanonical = request.CorporateActionMode == BacktestCorporateActionMode.RawPricesWithCanonicalEvents;
        if (rawCanonical && request.PopulateAssetEventsFromSecurityMaster)
            throw new InvalidOperationException("Canonical settlement mode cannot be combined with PopulateAssetEventsFromSecurityMaster; select one source accounting mode.");
        // Resolve a broker fee schedule before any data is read, so an unknown, re-versioned or
        // non-equity schedule refuses the run instead of falling back to another commission model.
        var feeSchedule = BrokerFeeScheduleSelection.Resolve(request);
        await using var rawCapture = new CanonicalReplayCapture();

        var startedUtc = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        var stageTimer = new StageTimer(BacktestStage.ValidatingRequest);
        logger.LogInformation("Backtesting '{Strategy}' from {From} to {To} in {DataRoot}",
            strategy.Name, request.From, request.To, request.DataRoot);

        if (backtestPreflightService is not null)
        {
            var preflightReport = await backtestPreflightService
                .RunAsync(new BacktestPreflightRequestDto(request.From, request.To, request.DataRoot, request.Symbols, request.DefaultExecutionModel.ToString()), ct)
                .ConfigureAwait(false);

            progress?.Report(new BacktestProgressEvent(
                ProgressFraction: 0d,
                CurrentDate: request.From,
                PortfolioValue: request.InitialCash,
                EventsProcessed: 0,
                Message: preflightReport.SummaryMessage,
                LiveMetrics: null,
                Stage: stageTimer.CurrentStage,
                StageElapsed: stageTimer.StageElapsed,
                TotalElapsed: stageTimer.TotalElapsed,
                StageTelemetry: BuildStageTelemetry(stageTimer, preflightReport.SummaryMessage)));

            if (!preflightReport.IsReadyToRun)
            {
                var failures = string.Join("; ",
                    preflightReport.Checks
                        .Where(c => c.Status == BacktestPreflightCheckStatusDto.Failed)
                        .Select(c => $"{c.Name}: {c.Message}"));

                throw new InvalidOperationException($"Backtest preflight failed: {failures}");
            }
        }

        // A run bound to a sealed research working set reads only data the set sealed, unchanged.
        ResearchWorkingSetEvidence? workingSetEvidence = null;
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions = null;
        // The warm-up reads from this date, so everything the strategy sees is verified, not only the window.
        var warmupStart = request.WarmupFrom;
        DateOnly? sealedStart = null;
        if (request.ResearchWorkingSetId is { } workingSetId)
        {
            var decision = await CheckWorkingSetAsync(warmupStart ?? request.From).ConfigureAwait(false);
            if (!decision.Permitted && decision.Manifest is { } sealedSet && warmupStart < sealedSet.From)
            {
                // Nothing before the sealed range can be verified, so the warm-up starts with it
                // and the disclosure says what was left out.
                sealedStart = sealedSet.From;
                warmupStart = sealedSet.From < request.From ? sealedSet.From : null;
                decision = await CheckWorkingSetAsync(warmupStart ?? request.From).ConfigureAwait(false);
            }

            Task<ResearchWorkingSetReplayDecision> CheckWorkingSetAsync(DateOnly readFrom) => FileResearchWorkingSetStore
                .CheckReplayAsync(request.DataRoot, workingSetId, request.Symbols, readFrom, request.To, ct: ct);
            if (!decision.Permitted || decision.Manifest is null || decision.Verification is null)
                throw new InvalidOperationException($"Research working set check failed: {decision.Reason}");

            verifiedPartitions = decision.VerifiedPartitions;
            workingSetEvidence = new ResearchWorkingSetEvidence(
                decision.Manifest.WorkingSetId,
                decision.Manifest.Name,
                decision.Manifest.DatasetIdentity,
                decision.Manifest.SealedAtUtc,
                decision.Verification.VerifiedAtUtc,
                decision.Verification.FilesChecked,
                decision.CoverageGaps,
                decision.Manifest.UsageRights.ToString());
            logger.LogInformation("Backtest reads research working set {WorkingSetId} (dataset {DatasetIdentity}), {Partitions} partition(s) verified",
                workingSetEvidence.WorkingSetId, workingSetEvidence.DatasetIdentity, workingSetEvidence.PartitionsVerified);
        }

        // 1. Discover universe
        stageTimer.Transition(BacktestStage.ValidatingCoverage);
        var universe = await UniverseDiscovery.DiscoverAsync(
            catalogService, request.DataRoot, request.Symbols, request.From, request.To, ct)
            .ConfigureAwait(false);
        var replayIdentityAsOf = new DateTimeOffset(request.To.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var resolvedIdentities = new Dictionary<string, SecurityDetailDto?>(StringComparer.OrdinalIgnoreCase);
        var scheduleResolver = new HistoricalSessionScheduleResolver(
            _securityIdentity, identityAsOfUtc: replayIdentityAsOf, resolvedIdentities: resolvedIdentities);
        var inputEvidence = new BacktestInputEvidence(request.DataRoot, scheduleResolver);

        if (rawCanonical && universe.Count == 0)
            throw new InvalidOperationException("Canonical raw-price replay requires a nonempty historical-bar universe.");

        if (universe.Count == 0 && request.AssetEvents is not { Count: > 0 })
        {
            logger.LogWarning("No symbols found in data root '{DataRoot}' for the requested date range", request.DataRoot);
            stageTimer.Transition(BacktestStage.Completed);
            stageTimer.Stop();
            var empty = CreateEmptyResult(request, universe, sw.Elapsed) with
            {
                ResearchWorkingSet = workingSetEvidence,
                ProviderProvenance = ResearchProviderProvenance.Create(request, startedUtc, DateTimeOffset.UtcNow,
                    preflightEnabled: backtestPreflightService is not null, corporateActionsApplied: false,
                    datasetIdentity: workingSetEvidence?.DatasetIdentity)
            };
            return await AttachCoverageAsync(empty, inputEvidence, ct).ConfigureAwait(false);
        }

        logger.LogInformation("Universe contains {Count} symbols: {Symbols}",
            universe.Count, universe.Count == 0 ? "(asset-event-only run)" : string.Join(", ", universe.Take(10)) + (universe.Count > 10 ? "…" : string.Empty));

        // The explicit population mode retains its original request-event precedence and
        // adjusted-price refusal. Do not populate automatically first and bypass those guards.
        var storedActionSource = !rawCanonical && request.ApplyStoredCorporateActions && !request.PopulateAssetEventsFromSecurityMaster
            ? AssetEventSource ?? (_securityIdentity is not null && securityMasterQueryService is ISecurityCorporateActionsQueryService actions
                ? new SecurityMasterBacktestAssetEventSource(_securityIdentity, actions,
                    securityMasterQueryService as ISecurityMasterQueryService)
                : null)
            : null;
        if (storedActionSource is not null && request.CorporateActions.RecordedThroughUtc.HasValue)
            throw new InvalidOperationException("Set ApplyStoredCorporateActions to false to use a fixed cutoff for adjusted prices.");
        if (storedActionSource is not null)
        {
            var storedEvents = await storedActionSource.GetAssetEventsAsync(universe.ToArray(), request.From, request.To, ct).ConfigureAwait(false);
            request = request with
            {
                AssetEvents = SecurityMasterBacktestAssetEventSource.Merge(storedEvents, request.AssetEvents ?? [])
            };
        }

        // Resolve explicit population before freezing the replay universe. Keep the original
        // request intact so generated events are never fingerprinted as manual overrides.
        var resolvedAssetEvents = await ResolveAssetEventsAsync(request, universe, ct).ConfigureAwait(false);
        if (resolvedAssetEvents is not null && (storedActionSource is not null || request.AssetEvents is null))
        {
            var successorSymbols = resolvedAssetEvents.Where(static item => item.TargetSymbol is not null)
                .Select(static item => item.DestinationSymbol).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (successorSymbols.Length > 0)
            {
                var successors = await UniverseDiscovery.DiscoverAsync(
                    catalogService, request.DataRoot, successorSymbols, request.From, request.To, ct).ConfigureAwait(false);
                var missing = successorSymbols.Where(symbol => !successors.Contains(symbol)).ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException($"Corporate-action successors require historical replay data: {string.Join(", ", missing)}.");
                universe = universe.Concat(successors).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        var (warmupActions, warmupActionsError) = warmupStart is { } actionsFrom
            ? await LoadWarmupActionsAsync(request, storedActionSource, universe, actionsFrom, ct).ConfigureAwait(false)
            : ([], null);

        // 1b. Pre-flight Security Master validation — resolve all universe symbols before the
        //     event loop begins so bad symbol lists surface immediately. Missing and inactive
        //     symbols feed the bias-disclosure report attached to the result.
        var ownership = new Dictionary<string, (ReplayIdentityLookup Lookup, SecurityIdentityClaim? Owner)>(StringComparer.OrdinalIgnoreCase);
        var (missingSecurityMasterSymbols, inactiveSecurityMasterSymbols, lotConventions) =
            await PreResolveUniverseAsync(universe, request, replayIdentityAsOf, resolvedIdentities, ownership, ct).ConfigureAwait(false);

        // 2. Resolve per-symbol tick sizes from Security Master (best-effort; missing symbols are silently skipped).
        var tickSizes = await ResolveTickSizesAsync(resolvedIdentities, replayIdentityAsOf, request.To, ct)
            .ConfigureAwait(false);

        var canonicalQueries = CanonicalCorporateActionQueries ?? securityMasterQueryService as ISecurityCorporateActionsQueryService;
        var canonicalActions = rawCanonical
            ? await CanonicalBacktestActions.PrepareAsync(request, universe,
                _securityIdentity ?? canonicalQueries as ISecurityIdentityQueryService, canonicalQueries, ct).ConfigureAwait(false)
            : null;

        // Freeze what the fill and position models use before callbacks or replay.
        // Ownership checks use today's record of the replay window. They do not
        // establish that each security was continuously listed or known at the time.
        var replayFrom = new DateTimeOffset(request.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var replayThrough = new DateTimeOffset(request.To.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        var securityInputs = universe.OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase).Select(symbol =>
        {
            var detail = resolvedIdentities.GetValueOrDefault(symbol);
            var owner = ownership.GetValueOrDefault(symbol);
            var canonical = canonicalActions?.Identities[symbol];
            if (canonical is { } resolved && (detail?.SecurityId ?? owner.Owner?.SecurityId) is { } preflight
                && resolved.SecurityId != preflight)
                throw new InvalidOperationException($"Canonical and preflight owners differ for '{symbol}'. Split the replay or verify the identifier history.");
            var (unit, multiplier) = lotConventions.TryGetValue(symbol, out var lot) ? lot : (SecurityLotUnitKind.Shares, 1m);
            return new ReplaySecurityInput(symbol.ToUpperInvariant(), replayFrom, replayThrough, replayIdentityAsOf,
                owner.Lookup, owner.Owner?.SecurityId, owner.Owner?.IsActive, detail?.SecurityId, detail?.Version,
                detail?.Status, unit, multiplier, detail is null ? ReplayTickLookup.IdentityMissing : tickSizes.Lookup(symbol),
                tickSizes.Window(symbol, replayFrom, replayThrough))
            {
                CanonicalSecurityId = canonical?.SecurityId,
                CanonicalStreamVersion = canonical?.Version
            };
        }).ToArray();

        // Own the entire validated raw replay before strategy callbacks or opening journals.
        var replaySymbols = ResolveReplaySymbolOrder(universe, request.Symbols);
        if (workingSetEvidence is not null)
        {
            // Successor symbols from stored renames join the universe after the working-set check.
            var uncheckedSymbols = replaySymbols
                .Where(symbol => !(request.Symbols ?? []).Contains(symbol, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (uncheckedSymbols.Length > 0)
            {
                throw new InvalidOperationException(
                    $"Research working set check failed: the replay would also read {string.Join(", ", uncheckedSymbols)} (successor symbols), which were not checked against working set '{workingSetEvidence.Name}'.");
            }
        }

        var symbolOrder = replaySymbols.Select((symbol, rank) => (symbol, rank))
            .ToDictionary(static pair => pair.symbol, static pair => pair.rank, StringComparer.OrdinalIgnoreCase);

        var portfolioActionAccounting = !rawCanonical && (storedActionSource is not null || resolvedAssetEvents is { Count: > 0 });
        IReadOnlyList<IAsyncEnumerable<MarketEvent>> streams = [];
        if (rawCanonical)
        {
            streams = await BuildSymbolStreamsAsync(replaySymbols, request with { AdjustForCorporateActions = false }, ct, inputEvidence: inputEvidence, verifiedPartitions: verifiedPartitions).ConfigureAwait(false);
            await rawCapture.CaptureAsync(streams, symbolOrder, ct).ConfigureAwait(false);
            streams = [rawCapture.ReadAsync(ct)];
        }

        // 3. Set up portfolio, fill models, context
        if (feeSchedule is not null)
            BrokerFeeScheduleSelection.RequireShareLots(feeSchedule, lotConventions);
        var commissionModel = FaceValueQuotedCommissionModel.Wrap(BuildCommissionModel(request, feeSchedule), lotConventions);
        // Backtest books are bound to the posting chart: unknown accounts and lines without
        // functional-currency detail are hard errors rather than silently accepted postings.
        var ledger = new BacktestLedger(LedgerPolicy.Trading());
        // Stream the books to a durable, hash-chained journal while the run posts them, so a run
        // that crashes still leaves auditable books. Disposal on failure keeps what was written.
        await using var journalStream = OpenLedgerJournalStream(request, ledger);
        var startTimestamp = new DateTimeOffset(request.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var accounts = request.ResolveAccounts();
        var portfolio = new SimulatedPortfolio(accounts, request.DefaultBrokerageAccountId, commissionModel, ledger, startTimestamp, lotConventions)
        {
            FailOnLedgerIntegrityBreak = request.FailOnLedgerIntegrityBreak,
            ShortBorrowFeeRates = request.ShortBorrowFeeRates ?? new Dictionary<string, double>(),
            MarketDataEvidence = inputEvidence.PriceEvidence,
            MarketDataInputEvidence = inputEvidence.PriceInputEvidence,
            SecurityIdentity = symbol => resolvedIdentities.GetValueOrDefault(symbol)?.SecurityId
        };
        if (canonicalActions is not null)
            portfolio.ConfigureCanonicalActions(canonicalActions);
        var ctx = new BacktestContext(portfolio, universe, ledger, request.DefaultBrokerageAccountId);
        var orderBookFillModel = new OrderBookFillModel(
            commissionModel,
            queueAheadFraction: request.OrderBookQueueAheadFraction)
        { TickHistory = tickSizes };
        var barFillModel = new BarMidpointFillModel(commissionModel, request.SlippageBasisPoints, spreadAware: true, maxParticipationRate: request.MaxParticipationRate, conservatism: request.FillConservatism) { TickHistory = tickSizes };
        var marketImpactFillModel = new MarketImpactFillModel(
            commissionModel,
            request.MarketImpactCoefficient,
            request.SlippageBasisPoints,
            maxParticipationRate: request.MaxParticipationRate,
            conservatism: request.FillConservatism)
        { TickHistory = tickSizes };
        var participation = new BarParticipationTally();

        var pendingOrders = new List<Order>();
        var allSnapshots = new List<PortfolioSnapshot>();
        var allCashFlows = new List<CashFlowEntry>();
        var allFills = new List<FillEvent>();

        var assetEventsByDate = BuildAssetEventIndex(
            resolvedAssetEvents,
            request.From,
            request.To);

        // 3. Initialise strategy. With a warm-up, the clock starts where the warm-up replay does.
        var warmup = new WarmupReplay(warmupStart, request.From) { SealedStart = sealedStart };
        ctx.CurrentTime = warmup.Active
            ? new DateTimeOffset(warmupStart!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : startTimestamp;
        ctx.CurrentDate = warmupStart ?? request.From;
        ctx.IsWarmingUp = warmup.Active;
        ctx.Random = new Random(request.RandomSeed ?? BacktestDefaults.RandomSeed);
        strategy.Initialize(ctx);
        ApplyScheduledAssetEvents(request.From, assetEventsByDate, portfolio, ctx);

        // 4. Build legacy streams at their original boundary after strategy initialization.
        stageTimer.Transition(BacktestStage.LoadingData);
        var evidence = new List<CorporateActionPlanEvidence>();
        // Position/cash economics and backwards-adjusted bars cannot both account for the same
        // action. Retain the original request and the captured events as run provenance.
        // A warm-up reads from its own start date; adjustment still uses the window's factors.
        var streamRequest = warmupStart is { } warmupFrom ? request with { From = warmupFrom } : request;
        if (!rawCanonical)
            streams = await BuildSymbolStreamsAsync(replaySymbols,
                portfolioActionAccounting ? streamRequest with { AdjustForCorporateActions = false } : streamRequest, ct, inputEvidence: inputEvidence, verifiedPartitions: verifiedPartitions, evidence: evidence).ConfigureAwait(false);
        var delistingMonitor = new DelistingMonitor(request.DelistingPolicy, request.DelistingHaircutPercent, request.DelistingGraceDays,
            request.DelistedSymbols, await FindDelistedDataEndsAsync(replaySymbols, request, verifiedPartitions, ct).ConfigureAwait(false));

        // 5. Replay loop — multi-symbol chronological merge
        stageTimer.Transition(BacktestStage.Replaying);
        var currentDay = request.From;
        long eventsProcessed = 0;
        var sourceCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        var totalDays = (request.To.ToDateTime(TimeOnly.MinValue) - request.From.ToDateTime(TimeOnly.MinValue)).Days + 1;
        var rollingState = new RollingMetricsState(portfolio.ComputeCurrentEquity());
        var dayAttempts = new HashSet<Guid>();
        var historicalPriceBases = new Dictionary<string, HistoricalPriceBasis>(StringComparer.OrdinalIgnoreCase);

        // An unmastered symbol is screened too: it is where a split is most likely to be missing.
        var splitDetector = new UnexplainedSplitDetector(
            (resolvedAssetEvents ?? []).Concat(warmupActions).Concat(canonicalActions?.PriceEffects() ?? []),
            symbol => resolvedIdentities.GetValueOrDefault(symbol)?.AssetClass is not { } assetClass
                || BacktestInstrumentSupport.IsShareSized(assetClass));

        var projections = new Dictionary<string, StreamingMark>(StringComparer.OrdinalIgnoreCase);
        await foreach (var received in MultiSymbolMergeEnumerator.MergeAsync(streams, ct, symbolOrder))
        {
            ct.ThrowIfCancellationRequested();
            var evt = received;
            // Admit the observation before it can update a mark or signal a new order.
            // Reuse this one depth budget for every execution against the snapshot.
            var depth = orderBookFillModel.Prepare(evt, request.OrderBookReplay);
            if (depth is not null && (depth.Admission != BookAdmission.Admitted ||
                !string.Equals(depth.Snapshot.Symbol, evt.EffectiveSymbol, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!projections.TryGetValue(evt.EffectiveSymbol, out var projection))
                projections[evt.EffectiveSymbol] = projection = new StreamingMark();
            var action = projection.Apply(ref evt);
            // A retained publication without the evidence needed for admission must
            // not advance the simulation clock, cover a session, or enter the source mix.
            if (action is StreamAction.Ignore or StreamAction.EvidenceOnly)
                continue;

            if (portfolioActionAccounting && resolvedAssetEvents is { Count: > 0 } &&
                evt.Payload is HistoricalBar { PriceBasis: not HistoricalPriceBasis.Raw })
                throw new InvalidOperationException("Corporate-action portfolio accounting requires explicitly raw historical bars with PriceBasis.Raw; adjusted or unknown price bases cannot establish the action's cash and position economics.");

            if (evt.Payload is HistoricalBar or AggregateBarPayload)
            {
                var basis = evt.Payload is HistoricalBar historicalBar ? historicalBar.PriceBasis : HistoricalPriceBasis.Raw;
                if (historicalPriceBases.TryGetValue(evt.EffectiveSymbol, out var previousBasis) && previousBasis != basis)
                    throw new InvalidOperationException($"Historical replay for {evt.EffectiveSymbol} cannot mix {previousBasis} and {basis} price bases.");

                historicalPriceBases[evt.EffectiveSymbol] = basis;
            }

            var evtDate = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);

            // Warm-up history before the window reaches the strategy only: no fills, day-end
            // accounting or delisting screening, and no orders survive. Its bars are screened for
            // missing splits, because the strategy's series carry them into the window.
            if (evtDate < request.From)
            {
                warmup.AdvanceTo(evtDate, strategy, ctx);
                ctx.CurrentTime = evt.Timestamp;
                ctx.CurrentDate = evtDate;
                if (action is StreamAction.Cancel or StreamAction.Withdraw)
                {
                    ctx.MarkUnavailable(evt.EffectiveSymbol);
                    inputEvidence.InvalidatePrice(evt.EffectiveSymbol);
                    if (action == StreamAction.Cancel)
                        continue;
                }

                var warmupRevision = action == StreamAction.Replace;
                inputEvidence.Observe(evt, warmupRevision, projection.MarksPrice, warmup: true);
                if (projection.MarksPrice && UpdateLastPrice(portfolio, evt, projection.BookMidpoint))
                    ctx.MarkAvailable(evt.EffectiveSymbol);
                if (warmupRevision)
                    continue;
                if (evt.Payload is HistoricalBar warmupBar)
                    splitDetector.Observe(evt.EffectiveSymbol, warmupBar);
                if (evt.Payload is AggregateBarPayload)
                    continue;

                warmup.CountEvent();
                DispatchEvent(strategy, ctx, evt);
                warmup.DiscardOrders(strategy, ctx);
                continue;
            }

            warmup.Finish(strategy, ctx);

            // Day boundary — close out the previous day and apply any gap-day asset events.
            if (evtDate > currentDay)
            {
                AdvanceDays(currentDay, evtDate, portfolio, ctx, strategy, pendingOrders, allSnapshots, allCashFlows, assetEventsByDate, progress, request.From, totalDays, eventsProcessed, rollingState, stageTimer, delistingMonitor, allFills, logger, request.FillTiming, dayAttempts, ct);
                currentDay = evtDate;
            }

            ctx.CurrentTime = evt.Timestamp;
            ctx.CurrentDate = evtDate;
            if (action is StreamAction.Cancel or StreamAction.Withdraw)
            {
                ctx.MarkUnavailable(evt.EffectiveSymbol);
                inputEvidence.InvalidatePrice(evt.EffectiveSymbol);
                if (action == StreamAction.Cancel)
                    continue;
            }
            var reprice = action == StreamAction.Replace;
            inputEvidence.Observe(evt, reprice, projection.MarksPrice);
            if (projection.MarksPrice && UpdateLastPrice(portfolio, evt, projection.BookMidpoint))
                ctx.MarkAvailable(evt.EffectiveSymbol);
            // A revision updates the mark at receipt. It cannot create another fill,
            // a second strategy callback or an additional independent observation.
            if (reprice)
                continue;
            if (evt.Payload is HistoricalBar dailyBar)
                splitDetector.Observe(evt.EffectiveSymbol, dailyBar);
            eventsProcessed++;
            var providerId = ProviderProvenanceLabels.PublicProviderId(evt.Source) ?? "unrecorded";
            sourceCounts[providerId] = sourceCounts.GetValueOrDefault(providerId) + 1;
            delistingMonitor.RecordEvent(evt.EffectiveSymbol, evtDate);
            if (evt.Payload is AggregateBarPayload)
                continue;
            // Cancellations requested at an earlier day end take effect before this event can
            // fill anything.
            ApplyStrategyCancellations(ctx, pendingOrders, strategy, dayAttempts);

            // Dispatch to strategy
            DispatchEvent(strategy, ctx, evt);

            // Collect new orders placed by strategy
            var newOrders = ctx.DrainPendingOrders();
            pendingOrders.AddRange(newOrders);

            // Try to fill pending orders against current event
            ProcessPendingOrders(pendingOrders, evt, orderBookFillModel, barFillModel, marketImpactFillModel, commissionModel, portfolio, strategy, ctx, allFills, logger, rollingState, dayAttempts, depth, request.DefaultExecutionModel, request.FillTiming, request.MaxParticipationRate, request.OrderBookReplay, participation);

            // A cancellation requested while this event was being dispatched was decided on
            // seeing the event, so it cannot pre-empt the fills the event itself produced: an
            // order already working traded during the bar, before its close was known. It stops
            // whatever is left from here on.
            ApplyStrategyCancellations(ctx, pendingOrders, strategy, dayAttempts);
        }

        // A window with no events of its own still ends the warm-up before its first day-end.
        warmup.Finish(strategy, ctx);

        // Final day-end for the last processed day and any remaining asset-event-only dates.
        ProcessDayEnd(currentDay, portfolio, pendingOrders, ctx, strategy, allSnapshots, allCashFlows, delistingMonitor, allFills, logger, request.FillTiming, dayAttempts, ct);
        for (var date = currentDay.AddDays(1); date <= request.To; date = date.AddDays(1))
        {
            ApplyScheduledAssetEvents(date, assetEventsByDate, portfolio, ctx, pendingOrders);
            ProcessDayEnd(date, portfolio, pendingOrders, ctx, strategy, allSnapshots, allCashFlows, delistingMonitor, allFills, logger, request.FillTiming, dayAttempts, ct);
        }

        strategy.OnFinished(ctx);

        // 6. Compute metrics
        stageTimer.Transition(BacktestStage.ComputingMetrics);
        var metrics = BacktestMetricsEngine.Compute(allSnapshots, allCashFlows, allFills, request);
        sw.Stop();

        stageTimer.Transition(BacktestStage.Completed);
        stageTimer.Stop();
        progress?.Report(new BacktestProgressEvent(
            ProgressFraction: 1.0,
            CurrentDate: request.To,
            PortfolioValue: portfolio.ComputeCurrentEquity(),
            EventsProcessed: eventsProcessed,
            Message: "Complete",
            LiveMetrics: null,
            Stage: stageTimer.CurrentStage,
            StageElapsed: stageTimer.StageElapsed,
            TotalElapsed: stageTimer.TotalElapsed,
            StageTelemetry: BuildStageTelemetry(stageTimer, "Complete")));

        if (double.IsNaN(metrics.Xirr))
            logger.LogWarning("XIRR bisection did not converge for this backtest run; Xirr will be reported as NaN. Check cash-flow patterns for non-standard sign changes.");

        logger.LogInformation(
            "Backtest complete: {Events} events, final equity {Equity:C}, net PnL {NetPnl:C} in {Elapsed}ms",
            eventsProcessed, metrics.FinalEquity, metrics.NetPnl, sw.ElapsedMilliseconds);

        var tradeTickets = BuildTradeTickets(allCashFlows);
        var tcaReport = PostSimulationTcaReporter.Generate(request, allFills);
        var biasDisclosure = BuildBiasDisclosure(
            request,
            corporateActionsApplied: !rawCanonical && request.AdjustForCorporateActions && corporateActionAdjustment is not null,
            missingSecurityMasterSymbols,
            inactiveSecurityMasterSymbols,
            delistingMonitor,
            storedCorporateActionsApplied: portfolioActionAccounting,
            snapshots: allSnapshots,
            participation: participation.Summarize(BacktestDefaults.ParticipationDisclosureThreshold),
            warmup: warmup);
        var ledgerIntegrityBreaks = portfolio.LedgerIntegrityBreaks;
        if (ledgerIntegrityBreaks.Count > 0)
        {
            logger.LogWarning(
                "Backtest completed with {BreakCount} ledger integrity difference(s); first on {FirstBreakAt} ({FirstBreakCheck})",
                ledgerIntegrityBreaks.Count, ledgerIntegrityBreaks[0].AsOf, ledgerIntegrityBreaks[0].Check);
            biasDisclosure = WithLedgerIntegrityDisclosure(biasDisclosure, ledgerIntegrityBreaks);
        }

        if (splitDetector.Moves is { Count: > 0 } splitMoves)
        {
            logger.LogWarning(
                "Backtest replayed {MoveCount} split-sized overnight price move(s) that no applied corporate action explains; first in {Symbol} on {Session}",
                splitMoves.Count, splitMoves[0].Symbol, splitMoves[0].Session);
            biasDisclosure = WithUnexplainedSplitDisclosure(biasDisclosure, splitMoves);
        }

        // A run whose books could not be stored must not complete as if they were.
        if (journalStream is not null)
            await journalStream.CompleteAsync(ct).ConfigureAwait(false);

        var result = new BacktestResult(request, universe, allSnapshots, allCashFlows, allFills, metrics, ledger, sw.Elapsed, eventsProcessed, tradeTickets, tcaReport, BiasDisclosure: biasDisclosure)
        {
            LedgerIntegrityBreaks = ledgerIntegrityBreaks,
            CorporateActionPlans = evidence.OrderBy(plan => plan.Ticker, StringComparer.Ordinal).ToArray(),
            CanonicalCorporateActions = canonicalActions?.Snapshot,
            ResearchWorkingSet = workingSetEvidence,
            WarmupShareCountChanges = warmupActions
                .Where(action => action.PositionFactor != 1m && DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime) > warmup.FirstDay)
                .ToArray(),
            WarmupActionsError = warmup.FirstDay is null ? null : warmupActionsError,
            ProviderProvenance = ResearchProviderProvenance.Create(request, startedUtc, DateTimeOffset.UtcNow, sourceCounts,
                preflightEnabled: backtestPreflightService is not null,
                corporateActionsApplied: rawCanonical || portfolioActionAccounting ||
                    (request.AdjustForCorporateActions && corporateActionAdjustment is not null),
                datasetIdentity: workingSetEvidence?.DatasetIdentity)
        };
        return await AttachCoverageAsync(result, inputEvidence, ct, securityInputs).ConfigureAwait(false);
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private LedgerJournalStream? OpenLedgerJournalStream(BacktestRequest request, BacktestLedger ledger)
    {
        if (LedgerJournals is null || string.IsNullOrWhiteSpace(request.LedgerJournalScopeId))
            return null;

        var log = LedgerJournals.Open(request.LedgerJournalScopeId, ledger.Policy);
        return LedgerJournalStream.Attach(ledger, log);
    }

    private static IReadOnlyList<string> ResolveReplaySymbolOrder(
        IReadOnlySet<string> universe,
        IReadOnlyList<string>? requestedSymbols)
    {
        if (requestedSymbols is { Count: > 0 })
        {
            return requestedSymbols
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol) && universe.Contains(symbol))
                .Select(static symbol => symbol.Trim().ToUpperInvariant())
                .Concat(universe.Order(StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        return universe
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal Task<IReadOnlyList<IAsyncEnumerable<MarketEvent>>> BuildSymbolStreamsAsync(
        IReadOnlyList<string> replaySymbols,
        BacktestRequest request,
        CancellationToken ct,
        Func<string, IReadOnlyDictionary<string, int>, CancellationToken, IAsyncEnumerable<MarketEvent>>? sourceFactory = null,
        BacktestInputEvidence? inputEvidence = null,
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions = null,
        List<CorporateActionPlanEvidence>? evidence = null)
    {
        // The replayer validates every source record but spools only the request window, so a short
        // backtest over a long history no longer sorts and merges events it would discard. The
        // date filter below stays, with the same UTC-date rule, for injected sources.
        sourceFactory ??= (root, symbols, token) =>
            ReadStoredEventsAsync(new JsonlReplayer(root, symbols, request.From, request.To)
            {
                OrderByReceipt = true,
                VerifiedPartitions = verifiedPartitions
            }, inputEvidence, token);
        var sourceSymbols = new Dictionary<string, Dictionary<string, int>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var rank = 0; rank < replaySymbols.Count; rank++)
        {
            ct.ThrowIfCancellationRequested();
            var symbol = replaySymbols[rank];
            var symbolRoot = Path.GetFullPath(Path.Combine(request.DataRoot, symbol.ToUpperInvariant()));
            if (verifiedPartitions is not null || !Directory.Exists(symbolRoot))
                symbolRoot = Path.GetFullPath(request.DataRoot); // flat or provider/date layout fallback

            if (!sourceSymbols.TryGetValue(symbolRoot, out var symbols))
                sourceSymbols.Add(symbolRoot, symbols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
            symbols.TryAdd(symbol, rank);
        }

        var allowedSources = NormalizeBarSources(request.BarSources);
        var streams = new List<IAsyncEnumerable<MarketEvent>>();
        foreach (var (sourceRoot, symbols) in sourceSymbols)
        {
            // JsonlReplayer filters selected symbols before sorting and uses the same ranks as the
            // outer merge. Shared roots are therefore captured once, rather than once per symbol.
            var source = FilterBySymbolsAndDate(sourceFactory(sourceRoot, symbols, ct), symbols, request.From, request.To, allowedSources, ct);
            if (inputEvidence is not null)
                source = inputEvidence.VerifyAsync(source, ct);
            if (request.CorporateActionMode == BacktestCorporateActionMode.Legacy && request.AdjustForCorporateActions && corporateActionAdjustment != null)
            {
                streams.Add(CapturePrepareAndReplayAsync(source, symbols, request, evidence, ct));
                continue;
            }

            streams.Add(source);
        }
        return Task.FromResult<IReadOnlyList<IAsyncEnumerable<MarketEvent>>>(streams);
    }

    private static async IAsyncEnumerable<MarketEvent> ReadStoredEventsAsync(
        JsonlReplayer replayer, BacktestInputEvidence? inputEvidence, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in replayer.ReadEventsAsync(ct).ConfigureAwait(false))
            yield return evt;
        inputEvidence?.RecordExcluded(replayer.NonDailyBarsExcluded);
    }

    /// <summary>
    /// Captures the exact filtered replay used to prepare a corporate-action plan, then executes
    /// from that immutable snapshot. Preparation and execution therefore cannot observe different
    /// market data when a source partition is concurrently appended or replaced.
    /// </summary>
    private async IAsyncEnumerable<MarketEvent> CapturePrepareAndReplayAsync(
        IAsyncEnumerable<MarketEvent> source,
        IReadOnlyDictionary<string, int> symbols,
        BacktestRequest request,
        List<CorporateActionPlanEvidence>? evidence,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var snapshotPath = Path.Combine(
            Path.GetTempPath(),
            $"meridian-backtest-snapshot-{Guid.NewGuid():N}.jsonl");

        try
        {
            var historicalBars = symbols.Keys.ToDictionary(
                static symbol => symbol, static _ => new List<HistoricalBar>(), StringComparer.OrdinalIgnoreCase);
            var snapshotOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows())
                snapshotOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var writer = new StreamWriter(new FileStream(snapshotPath, snapshotOptions)))
            {
                await foreach (var evt in source.WithCancellation(ct).ConfigureAwait(false))
                {
                    if (evt.Payload is HistoricalBar bar)
                        historicalBars[evt.EffectiveSymbol].Add(bar);

                    var json = JsonSerializer.Serialize(
                        evt,
                        MarketDataJsonContext.HighPerformanceOptions);
                    await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
                }

                await writer.FlushAsync(ct).ConfigureAwait(false);
            }

            var effectiveThroughUtc = new DateTimeOffset(
                request.To.ToDateTime(TimeOnly.MaxValue),
                TimeSpan.Zero);
            var plans = new Dictionary<string, CorporateActionAdjustmentPlan>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in symbols.OrderBy(static pair => pair.Value).Select(static pair => pair.Key))
            {
                var adjustmentPlan = await corporateActionAdjustment!
                    .PrepareResearchAsync(historicalBars[symbol], symbol, effectiveThroughUtc, request.CorporateActions, ct)
                    .ConfigureAwait(false);
                if (adjustmentPlan.EffectiveThroughUtc != effectiveThroughUtc ||
                    adjustmentPlan.Evidence.Information != request.CorporateActions)
                    throw new InvalidOperationException($"Corporate-action plan for {symbol} used different cutoffs.");

                evidence?.Add(adjustmentPlan.Evidence);
                plans.Add(symbol, adjustmentPlan);
                logger.LogInformation(
                    "Prepared corporate-action plan {ContentVersion} for {Symbol}: {BarCount} bars through {EffectiveThroughUtc}",
                    adjustmentPlan.ContentVersion,
                    symbol,
                    adjustmentPlan.BarCount,
                    adjustmentPlan.EffectiveThroughUtc);
            }

            await foreach (var evt in ReadCapturedSnapshotAsync(snapshotPath, ct).ConfigureAwait(false))
            {
                if (evt.Payload is HistoricalBar bar)
                {
                    var plan = plans[evt.EffectiveSymbol];
                    yield return evt with { Symbol = plan.Ticker, Payload = plan.Apply(bar) };
                }
                else
                {
                    yield return evt;
                }
            }
        }
        finally
        {
            if (File.Exists(snapshotPath))
                File.Delete(snapshotPath);
        }
    }

    /// <summary>
    /// Replays an engine-owned capture. Any blank, malformed, or null event makes the adjusted run
    /// fail closed because preparation and execution must observe the same complete snapshot.
    /// </summary>
    internal static async IAsyncEnumerable<MarketEvent> ReadCapturedSnapshotAsync(
        string snapshotPath,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);

        await using var stream = new FileStream(
            snapshotPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);
        var lineNumber = 0L;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                yield break;

            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                throw new InvalidDataException(
                    $"Captured backtest snapshot '{snapshotPath}' contains a blank event at line {lineNumber}.");
            }

            MarketEvent? evt;
            try
            {
                evt = JsonSerializer.Deserialize<MarketEvent>(
                    line,
                    MarketDataJsonContext.HighPerformanceOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"Captured backtest snapshot '{snapshotPath}' contains invalid JSON at line {lineNumber}.",
                    ex);
            }

            if (evt is null)
            {
                throw new InvalidDataException(
                    $"Captured backtest snapshot '{snapshotPath}' contains a null event at line {lineNumber}.");
            }

            yield return evt;
        }
    }

    /// <summary>
    /// Compatibility wrapper for callers that explicitly exercise the legacy per-bar seam.
    /// </summary>
    internal static async IAsyncEnumerable<MarketEvent> ApplyCorporateActionAdjustmentsAsync(
        IAsyncEnumerable<MarketEvent> source,
        string symbol,
        ICorporateActionAdjustmentService adjustmentService,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in source.WithCancellation(ct))
        {
            if (evt.Payload is HistoricalBar bar)
            {
                // Hot replay path: adjust one bar at a time so large mixed streams do not retain
                // MarketEvent windows while waiting for corporate-action batch flushes.
                var adjustedBar = await adjustmentService.AdjustBarAsync(bar, symbol, ct).ConfigureAwait(false);
                yield return evt with { Symbol = symbol, Payload = adjustedBar };
            }
            else
            {
                yield return evt;
            }
        }
    }

    /// <summary>
    /// Explicit request events always win. Otherwise, when the request opts in, events come from
    /// the configured source. The opt-in fails closed rather than silently running without events
    /// or counting each action twice on back-adjusted prices.
    /// </summary>
    private async Task<IReadOnlyList<AssetEvent>?> ResolveAssetEventsAsync(
        BacktestRequest request,
        IReadOnlyCollection<string> universe,
        CancellationToken ct)
    {
        if (request.CorporateActionMode == BacktestCorporateActionMode.RawPricesWithCanonicalEvents ||
            request.AssetEvents is not null || !request.PopulateAssetEventsFromSecurityMaster)
        {
            return request.AssetEvents;
        }

        if (request.AdjustForCorporateActions)
        {
            throw new InvalidOperationException(
                "PopulateAssetEventsFromSecurityMaster requires AdjustForCorporateActions = false: " +
                "back-adjusted prices already contain dividends and splits, so applying them as asset events would count them twice.");
        }

        var source = assetEventSource ?? AssetEventSource;
        if (source is null)
        {
            throw new InvalidOperationException(
                "PopulateAssetEventsFromSecurityMaster was requested but no Security Master asset-event source is configured on this host.");
        }

        var assetEvents = await source
            .GetAssetEventsAsync(universe, request.From, request.To, ct)
            .ConfigureAwait(false);
        logger.LogInformation(
            "Populated {Count} asset events from the Security Master for {SymbolCount} symbols",
            assetEvents.Count,
            universe.Count);
        return assetEvents;
    }

    /// <summary>
    /// Stored corporate actions between the start of a warm-up and the window. They are never posted,
    /// because nothing is held then; they say where the warm-up's unadjusted prices change level.
    /// Actions that cannot be read are reported rather than ending the run: a strategy that carries
    /// no prices into the window is unaffected.
    /// </summary>
    private async Task<(IReadOnlyList<AssetEvent> Actions, string? Error)> LoadWarmupActionsAsync(
        BacktestRequest request,
        IBacktestAssetEventSource? storedActionSource,
        IReadOnlySet<string> universe,
        DateOnly warmupStart,
        CancellationToken ct)
    {
        var source = storedActionSource
            ?? (request.PopulateAssetEventsFromSecurityMaster && request.AssetEvents is null ? assetEventSource ?? AssetEventSource : null);
        if (source is null)
            return ([], null);

        try
        {
            return (await source.GetAssetEventsAsync(universe.ToArray(), warmupStart, request.From.AddDays(-1), ct).ConfigureAwait(false), null);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Corporate actions during the warm-up from {WarmupFrom} could not be read", warmupStart);
            return ([], ex.Message);
        }
    }

    /// <summary>
    /// The last date inside the window on which each symbol recorded as delisted has stored data, so
    /// a gap in the middle of its history is not taken for the delisting. Only the delisting sweep
    /// reads these dates; no later price reaches the strategy.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateOnly>> FindDelistedDataEndsAsync(
        IReadOnlyList<string> replaySymbols,
        BacktestRequest request,
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions,
        CancellationToken ct)
    {
        var ends = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        var delisted = replaySymbols
            .Where(symbol => request.DelistedSymbols?.Contains(symbol, StringComparer.OrdinalIgnoreCase) == true)
            .ToArray();
        if (delisted.Length == 0)
            return ends;

        var streams = await BuildSymbolStreamsAsync(
            delisted, request with { AdjustForCorporateActions = false }, ct, verifiedPartitions: verifiedPartitions).ConfigureAwait(false);
        foreach (var stream in streams)
        {
            await foreach (var evt in stream.WithCancellation(ct).ConfigureAwait(false))
            {
                var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
                if (!ends.TryGetValue(evt.EffectiveSymbol, out var latest) || latest < date)
                    ends[evt.EffectiveSymbol] = date;
            }
        }

        return ends;
    }

    private static Dictionary<DateOnly, List<AssetEvent>> BuildAssetEventIndex(
        IReadOnlyList<AssetEvent>? assetEvents,
        DateOnly from,
        DateOnly to)
    {
        if (assetEvents is not { Count: > 0 })
            return [];

        return assetEvents
            .Where(assetEvent =>
            {
                var eventDate = DateOnly.FromDateTime(assetEvent.EffectiveAt.UtcDateTime);
                return eventDate >= from && eventDate <= to;
            })
            .GroupBy(assetEvent => DateOnly.FromDateTime(assetEvent.EffectiveAt.UtcDateTime))
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(assetEvent => assetEvent.EffectiveAt).ToList());
    }

    private static void ApplyScheduledAssetEvents(
        DateOnly date,
        IReadOnlyDictionary<DateOnly, List<AssetEvent>> assetEventsByDate,
        SimulatedPortfolio portfolio,
        BacktestContext ctx,
        List<Order>? pendingOrders = null)
    {
        portfolio.SettleProceeds(date);
        portfolio.ApplyCanonicalActions(date, pendingOrders);
        if (!assetEventsByDate.TryGetValue(date, out var assetEvents))
            return;

        foreach (var assetEvent in assetEvents)
        {
            ctx.CurrentDate = date;
            ctx.CurrentTime = assetEvent.EffectiveAt;
            portfolio.ApplyAssetEvent(assetEvent);
            if (pendingOrders is not null)
                RestingOrderSplitAdjuster.Adjust(pendingOrders, assetEvent);
        }
    }

    private static void AdvanceDays(
        DateOnly fromDay,
        DateOnly toDay,
        SimulatedPortfolio portfolio,
        BacktestContext ctx,
        IBacktestStrategy strategy,
        List<Order> pendingOrders,
        List<PortfolioSnapshot> snapshots,
        List<CashFlowEntry> allCashFlows,
        IReadOnlyDictionary<DateOnly, List<AssetEvent>> assetEventsByDate,
        IProgress<BacktestProgressEvent>? progress,
        DateOnly requestFrom,
        int totalDays,
        long eventsProcessed,
        RollingMetricsState rollingState,
        StageTimer stageTimer,
        DelistingMonitor delistingMonitor,
        List<FillEvent> allFills,
        ILogger logger,
        FillTiming fillTiming,
        HashSet<Guid> dayAttempts,
        CancellationToken ct)
    {
        ProcessDayEnd(fromDay, portfolio, pendingOrders, ctx, strategy, snapshots, allCashFlows, delistingMonitor, allFills, logger, fillTiming, dayAttempts, ct);

        for (var date = fromDay.AddDays(1); date <= toDay; date = date.AddDays(1))
        {
            ApplyScheduledAssetEvents(date, assetEventsByDate, portfolio, ctx, pendingOrders);

            if (date < toDay)
                ProcessDayEnd(date, portfolio, pendingOrders, ctx, strategy, snapshots, allCashFlows, delistingMonitor, allFills, logger, fillTiming, dayAttempts, ct);

            var equity = portfolio.ComputeCurrentEquity();
            var daysElapsed = (date.ToDateTime(TimeOnly.MinValue) - requestFrom.ToDateTime(TimeOnly.MinValue)).Days;

            // Update rolling metrics state with the daily equity observation.
            rollingState.RecordDay(equity);

            // Emit intermediate metrics every 20 trading days once at least 60 have elapsed.
            IntermediateMetrics? liveMetrics = null;
            if (progress != null && rollingState.TradingDays >= 60 && rollingState.TradingDays % 20 == 0)
                liveMetrics = rollingState.Snapshot();

            progress?.Report(new BacktestProgressEvent(
                ProgressFraction: (double)daysElapsed / totalDays,
                CurrentDate: date,
                PortfolioValue: equity,
                EventsProcessed: eventsProcessed,
                Message: null,
                LiveMetrics: liveMetrics,
                Stage: stageTimer.CurrentStage,
                StageElapsed: stageTimer.StageElapsed,
                TotalElapsed: stageTimer.TotalElapsed,
                StageTelemetry: BuildStageTelemetry(stageTimer)));
        }
    }

    private static BacktestStageTelemetryDto BuildStageTelemetry(StageTimer stageTimer, string? stageMessage = null)
        => new(stageTimer.CurrentStage, stageTimer.StageElapsed, stageTimer.TotalElapsed, stageMessage);

    private static async IAsyncEnumerable<MarketEvent> FilterBySymbolsAndDate(
        IAsyncEnumerable<MarketEvent> source,
        IReadOnlyDictionary<string, int> symbols,
        DateOnly from,
        DateOnly to,
        IReadOnlySet<string>? allowedSources,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var evt in source.WithCancellation(ct))
        {
            if (!symbols.ContainsKey(evt.EffectiveSymbol))
                continue;
            if (allowedSources is not null && !allowedSources.Contains(BacktestInputEvidence.SourceLabel(evt.Source)))
                continue;
            var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
            if (date < from || date > to)
                continue;
            yield return evt;
        }
    }

    /// <summary>
    /// The request's source restriction in the form events are labelled with, or null when the
    /// request has none. A restriction that names nothing is refused: it would replay no events
    /// and read as an instrument with no history.
    /// </summary>
    internal static IReadOnlySet<string>? NormalizeBarSources(IReadOnlyList<string>? sources)
    {
        if (sources is null)
            return null;
        var set = sources.Select(BacktestInputEvidence.SourceLabel).ToHashSet(StringComparer.Ordinal);
        if (set.Count == 0 || sources.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("A bar-source restriction must name at least one source, and no name may be blank.");
        return set;
    }

    private static bool UpdateLastPrice(SimulatedPortfolio portfolio, MarketEvent evt, decimal? bookMidpoint)
    {
        decimal? price = evt.Payload switch
        {
            Trade t => t.Price,
            BboQuotePayload { IsTwoSided: true } bbo => bbo.MidPrice ?? (bbo.BidPrice + bbo.AskPrice) / 2m,
            AggregateBarPayload aggregate => aggregate.Close,
            HistoricalBar bar => bar.Close,
            LOBSnapshot => bookMidpoint,
            _ => null
        };
        if (price is not > 0m)
            return false;
        portfolio.UpdateLastPrice(evt.EffectiveSymbol, price.Value);
        return true;
    }

    private static void DispatchEvent(IBacktestStrategy strategy, BacktestContext ctx, MarketEvent evt)
    {
        switch (evt.Payload)
        {
            case Trade t:
                strategy.OnTrade(t, ctx);
                break;
            case BboQuotePayload q:
                strategy.OnQuote(q, ctx);
                break;
            case HistoricalBar bar:
                strategy.OnBar(bar, ctx);
                break;
            case LOBSnapshot lob:
                strategy.OnOrderBook(lob, ctx);
                break;
        }
    }

    private static void ProcessPendingOrders(
        List<Order> pendingOrders,
        MarketEvent evt,
        IFillModel lobModel,
        IFillModel barModel,
        IFillModel marketImpactModel,
        ICommissionModel commissionModel,
        SimulatedPortfolio portfolio,
        IBacktestStrategy strategy,
        BacktestContext ctx,
        List<FillEvent> allFills,
        ILogger<BacktestEngine> logger,
        RollingMetricsState rollingState,
        HashSet<Guid> dayAttempts,
        SnapshotDepth? depth,
        ExecutionModel requestDefault,
        FillTiming fillTiming,
        decimal maxParticipationRate,
        OrderBookReplayPolicy? bookPolicy,
        BarParticipationTally participation)
    {
        if (pendingOrders.Count == 0)
            return;

        var filled = new List<Guid>();
        // Only shared budgets need a priority sort. Fix the visit count up front
        // so contingent orders cannot trade on the event that created them.
        var budget = ParticipationBudget.ForEvent(evt, maxParticipationRate);
        var priority = budget is null && depth is null
            ? null
            : ParticipationBudget.PriorityOrder(pendingOrders, evt.EffectiveSymbol);
        var visits = priority?.Count ?? pendingOrders.Count;
        for (var visit = 0; visit < visits; visit++)
        {
            var i = priority is null ? visits - visit - 1 : priority[visit];
            var order = pendingOrders[i];
            if (!order.Symbol.Equals(evt.EffectiveSymbol, StringComparison.OrdinalIgnoreCase))
                continue;

            // Next-bar semantics: an order may only fill against events strictly later than the
            // event that was being dispatched when it was placed. This blocks the same-bar
            // look-ahead of signalling on a bar's close and filling inside that very bar.
            if (fillTiming == FillTiming.NextBar && evt.Timestamp <= order.SubmittedAt)
                continue;

            var model = SelectFillModel(order, evt, lobModel, barModel, marketImpactModel, requestDefault);
            if (bookPolicy is not null && evt.Payload is HistoricalBar or LOBSnapshot)
            {
                // With explicit replay rules, only the selected model's observations
                // count. A late receipt can still predate the order's exchange arrival.
                if (model is OrderBookFillModel
                    ? depth is null || !depth.CanAttempt(order.SubmittedAt, bookPolicy.MinimumLatency, fillTiming == FillTiming.SameBar)
                    : depth is not null)
                    continue;
            }

            BookSweep? sweep = null;
            var result = depth is not null && model is OrderBookFillModel book
                ? book.TryFillShared(order, evt, depth, bookPolicy!.MinimumLatency, fillTiming == FillTiming.SameBar, out sweep)
                : budget is not null && model is IParticipationAwareFillModel participationAware
                    ? participationAware.TryFill(order, evt, budget.Remaining)
                    : model.TryFill(order, evt);
            var acceptedFilledQuantity = 0L;
            var acceptedCommission = 0m;
            var acceptedNotional = 0m;
            var commissionOrder = order;

            var candidates = result.Fills;
            var allOrNone = candidates.Count > 1 && !BarTimeInForce.AllowsPartialFill(order);
            if (allOrNone)
            {
                try
                {
                    portfolio.ValidateFullFill(candidates);
                }
                catch (FillRejectedException ex)
                {
                    logger.LogWarning(ex, "All slices rejected for order {OrderId} on {Symbol}.", order.OrderId, order.Symbol);
                    // Preserve the attempt for time-in-force and trigger handling below.
                    candidates = [];
                }
            }

            var reprice = false;
            for (var sliceIndex = 0; sliceIndex < candidates.Count; sliceIndex++)
            {
                var candidate = candidates[sliceIndex];
                // The model prices fees cumulatively. Recompute after the first refusal
                // so rejected slices never consume an order minimum or maximum.
                var fill = reprice ? candidate with
                {
                    Commission = OrderCommission.CalculateIncrement(commissionModel, commissionOrder,
                        candidate.FilledQuantity, candidate.FillPrice)
                } : candidate;
                if (order.DecisionPrice is { } decisionPrice)
                    fill = fill with { DecisionPrice = decisionPrice };
                try
                {
                    portfolio.ProcessFill(fill);
                }
                catch (FillRejectedException ex) when (!allOrNone)
                {
                    reprice = true;
                    // The account refused the fill before changing any state (short selling or
                    // margin disabled, or a fill raw-price replay cannot represent). Discard it
                    // rather than ending the run. Other failures may leave the portfolio partly
                    // updated, so they are not caught here and end the run instead.
                    logger.LogWarning(ex,
                        "Fill rejected for order {OrderId} on {Symbol}: {Message}. The fill has been discarded.",
                        fill.OrderId, fill.Symbol, ex.Message);
                    continue;
                }

                ContingentOrderManager.ReconcileOcoSiblings(pendingOrders, order, fill);
                allFills.Add(fill);
                if (evt.Payload is HistoricalBar tradedBar && model is not OrderBookFillModel)
                    participation.Record(tradedBar, evt.Timestamp, fill.FilledQuantity);
                acceptedFilledQuantity += fill.FilledQuantity;
                acceptedCommission += fill.Commission;
                acceptedNotional += Math.Abs(fill.FilledQuantity) * fill.FillPrice;
                commissionOrder = commissionOrder with
                {
                    FilledQuantity = order.FilledQuantity + acceptedFilledQuantity,
                    CommissionCharged = order.CommissionCharged + acceptedCommission,
                    FilledNotional = order.FilledNotional + acceptedNotional
                };
                rollingState.IncrementFills();
                budget?.Consume(fill.FilledQuantity);
                if (sweep is not null)
                    depth!.Accept(sweep.Slices[sliceIndex]);
                strategy.OnOrderFill(fill, ctx);

                foreach (var contingentOrder in ContingentOrderManager.CreateContingentOrders(order, fill))
                    pendingOrders.Add(contingentOrder);
            }

            var updatedOrder = BarTimeInForce.RemainingOrder(order, commissionOrder, result);
            if (updatedOrder is null)
            {
                dayAttempts.Remove(order.OrderId);
                filled.Add(order.OrderId);
            }
            else
            {
                if (fillTiming == FillTiming.NextBar && order.TimeInForce == TimeInForce.Day &&
                    evt.Payload is HistoricalBar or LOBSnapshot)
                    dayAttempts.Add(order.OrderId);
                pendingOrders[i] = updatedOrder;
            }
        }

        if (strategy is Meridian.Backtesting.Sdk.Strategies.IBacktestOrderTerminationObserver observer)
            foreach (var terminal in pendingOrders.Where(o => filled.Contains(o.OrderId)
                || o.HasEndedUnfilled()))
                observer.OnOrderTerminated(terminal.OrderId);
        pendingOrders.RemoveAll(o =>
            filled.Contains(o.OrderId) ||
            o.HasEndedUnfilled() ||
            (o.Status == OrderStatus.Filled && o.IsComplete));
    }

    /// <summary>
    /// Stops the working orders the strategy cancelled and tells a strategy that tracks order
    /// outcomes that each has ended.
    /// </summary>
    private static void ApplyStrategyCancellations(BacktestContext ctx, List<Order> pendingOrders,
        IBacktestStrategy strategy, HashSet<Guid> dayAttempts)
    {
        var cancelled = ctx.ApplyCancellations(pendingOrders);
        if (cancelled.Count == 0)
            return;
        var observer = strategy as Meridian.Backtesting.Sdk.Strategies.IBacktestOrderTerminationObserver;
        foreach (var order in cancelled)
        {
            dayAttempts.Remove(order.OrderId);
            observer?.OnOrderTerminated(order.OrderId);
        }
    }

    private static void ProcessDayEnd(
        DateOnly date,
        SimulatedPortfolio portfolio,
        List<Order> pendingOrders,
        BacktestContext ctx,
        IBacktestStrategy strategy,
        List<PortfolioSnapshot> snapshots,
        List<CashFlowEntry> allCashFlows,
        DelistingMonitor delistingMonitor,
        List<FillEvent> allFills,
        ILogger logger,
        FillTiming fillTiming,
        HashSet<Guid> dayAttempts,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        portfolio.AccrueDailyInterest(date);
        ctx.CurrentDate = date;
        strategy.OnDayEnd(date, ctx);

        // Delisting sweep runs before the snapshot so forced liquidations are reflected in the
        // day's equity instead of carrying a stale mark forward.
        delistingMonitor.ProcessDayEnd(date, portfolio, pendingOrders, allFills, logger);

        for (var i = pendingOrders.Count - 1; i >= 0; i--)
        {
            if (pendingOrders[i].TimeInForce != TimeInForce.Day)
                continue;

            // A daily signal survives until a later observation can actually attempt it.
            if (fillTiming != FillTiming.NextBar || dayAttempts.Contains(pendingOrders[i].OrderId))
                pendingOrders.RemoveAt(i);
        }
        dayAttempts.Clear();

        var ts = new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var snapshot = portfolio.TakeSnapshot(ts, date);
        snapshots.Add(snapshot);
        allCashFlows.AddRange(snapshot.DayCashFlows);
    }

    private BacktestResult CreateEmptyResult(BacktestRequest request, IReadOnlySet<string> universe, TimeSpan elapsed)
    {
        var metrics = BacktestMetricsEngine.Compute([], [], [], request);
        var biasDisclosure = BuildBiasDisclosure(
            request,
            corporateActionsApplied: request.AdjustForCorporateActions && corporateActionAdjustment is not null,
            missingSecurityMasterSymbols: [],
            inactiveSecurityMasterSymbols: [],
            delistingMonitor: null);
        return new BacktestResult(request, universe, [], [], [], metrics, new BacktestLedger(), elapsed, 0, [], BiasDisclosure: biasDisclosure);
    }

    private static async Task<BacktestResult> AttachCoverageAsync(
        BacktestResult result, BacktestInputEvidence evidence, CancellationToken ct,
        IReadOnlyList<ReplaySecurityInput>? securityInputs = null)
    {
        var request = result.Request;
        var requiredInstruments = result.Universe.Concat(request.Symbols ?? []).ToArray();
        var coverage = await evidence.CompleteAsync(requiredInstruments, request.From, request.To, ct).ConfigureAwait(false);

        var incomplete = coverage.Instruments.Where(static item => item.Status == "Incomplete")
            .Select(static item => $"{item.Instrument} ({item.ObservedSessions}/{item.ExpectedSessions} sessions)").ToArray();
        var unknown = coverage.Instruments.Where(static item => item.Status == "Unknown")
            .Select(static item => item.Instrument).ToArray();
        var disclosures = new List<BiasDisclosureItem>();
        if (securityInputs is { Count: > 0 })
        {
            coverage = coverage with { SecurityInputs = securityInputs };
            if (securityInputs.Any(row => row.TickLookup == ReplayTickLookup.Failed || row.IdentityLookup == ReplayIdentityLookup.PointFailed))
                disclosures.Add(new("backtest-security-input-failed", BiasSeverity.Warning, "Security Master lookup failed",
                    "At least one identity or tick lookup failed. Review the retained per-symbol fallback evidence before comparing fills."));
        }
        if (incomplete.Length > 0)
            disclosures.Add(new("backtest-data-incomplete", BiasSeverity.Warning, "Data incomplete",
                $"Expected session coverage is below 100% for {string.Join(", ", incomplete)}."));
        if (unknown.Length > 0 || coverage.Instruments.Count == 0)
            disclosures.Add(new("backtest-coverage-unknown", BiasSeverity.Caution, "Coverage unknown",
                unknown.Length > 0
                    ? $"Calendar or input evidence is unavailable for {string.Join(", ", unknown)}."
                    : "No instruments were available to assess."));

        return result with
        {
            EngineMetadata = (result.EngineMetadata ?? new BacktestEngineMetadata("MeridianNative")) with
            {
                InputCoverage = coverage,
                CoverageWarnings = evidence.ExclusionWarnings is { Count: > 0 } excluded
                    ? [.. result.EngineMetadata?.CoverageWarnings ?? [], .. excluded]
                    : result.EngineMetadata?.CoverageWarnings
            },
            BiasDisclosure = result.BiasDisclosure! with
            {
                Items = result.BiasDisclosure!.Items.Concat(disclosures).OrderByDescending(static item => item.Severity).ToArray()
            }
        };
    }

    /// <summary>
    /// Builds the honest-assumptions report attached to every result: which execution semantics the
    /// run used, where the universe came from, and every detected data-quality issue that could
    /// flatter the numbers. Items are ordered most severe first.
    /// </summary>
    /// <summary>
    /// Says how a run that held short positions financed them. Crediting a rebate, or charging no
    /// borrow fee, flatters a short strategy: most accounts earn nothing on short-sale proceeds,
    /// and hard-to-borrow names can cost several percent a year.
    /// </summary>
    internal static BiasDisclosureItem? BuildShortFinancingDisclosure(IReadOnlyList<PortfolioSnapshot> snapshots)
    {
        // Configuration can include accounts and securities that were never used. Only report
        // posted net payments, and check coverage separately for each short account-day.
        var charged = new SortedSet<string>(StringComparer.Ordinal);
        var uncharged = false;
        var maxRebate = 0d;
        foreach (var snapshot in snapshots)
        {
            var financed = new HashSet<(string? Account, string Symbol)>();
            foreach (var flow in snapshot.DayCashFlows.OfType<ShortRebateCashFlow>())
            {
                if (flow.Amount == 0m)
                    continue;
                financed.Add((flow.AccountId, flow.Symbol));
                if (flow.Amount < 0m)
                    charged.Add(flow.Symbol);
                else
                    maxRebate = Math.Max(maxRebate, flow.AnnualRebateRate);
            }
            foreach (var account in snapshot.Accounts.Values)
            {
                if (account.Positions.Values.Any(position => position.ExactQuantity < 0m
                    && !financed.Contains((account.AccountId, position.Symbol))))
                    uncharged = true;
            }
        }

        var fees = charged.Count == 0 ? "No net borrow fee was charged."
            : $"Net borrow fees were charged on {string.Join(", ", charged)}.";
        if (uncharged)
            fees += " Some short positions had no net financing payment. Check hard-to-borrow costs.";

        if (maxRebate > 0)
        {
            return new BiasDisclosureItem(
                "short-financing", BiasSeverity.Caution, "Short rebate credited",
                FormattableString.Invariant($"Net rebates reached {maxRebate * 100:0.00}% a year. Most accounts receive no rebate on short-sale proceeds. ") + fees);
        }
        if (charged.Count == 0 && !uncharged)
            return null;
        return new BiasDisclosureItem(
            "short-financing", uncharged ? BiasSeverity.Caution : BiasSeverity.Info,
            charged.Count == 0 ? "Short borrow cost not modelled" : "Short borrow fees charged", fees);
    }

    /// <summary>
    /// Says how much of each bar's volume the run assumed it could trade. A missing cap is a
    /// caution even when no bar was heavily traded, because the result could not have been limited
    /// by liquidity; heavy participation on any bar is a warning (backtesting-009).
    /// </summary>
    internal static BiasDisclosureItem LiquidityDisclosure(decimal maxParticipationRate, BarParticipationSummary? participation)
    {
        var threshold = BacktestDefaults.ParticipationDisclosureThreshold;
        var capped = maxParticipationRate > 0m;
        var cap = capped
            ? $"Orders on a bar could fill at most {Math.Min(maxParticipationRate, 1m).ToString("P0", CultureInfo.InvariantCulture)} of its traded volume, shared between them."
            : "Orders were not limited to a share of each bar's traded volume, so any size filled at the bar price. Bars with no traded volume filled nothing.";

        var figures = participation is not { BarsTraded: > 0 } summary
            ? " No order filled against bar volume."
            : string.Create(CultureInfo.InvariantCulture,
                $" {summary.BarsAboveThreshold} of {summary.BarsTraded} traded bar(s) had more than {threshold:P0} of their volume filled; the largest share was {summary.LargestParticipation.GetValueOrDefault():P1} ({summary.LargestSymbol} at {summary.LargestAt?.UtcDateTime:yyyy-MM-dd HH:mm}Z).")
                + (summary.ZeroVolumeBars > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" {summary.ZeroVolumeBars} bar(s) with no recorded volume were filled.")
                    : string.Empty);

        var heavy = participation is { } p && (p.BarsAboveThreshold > 0 || p.ZeroVolumeBars > 0);
        var severity = heavy ? BiasSeverity.Warning : capped ? BiasSeverity.Info : BiasSeverity.Caution;
        var title = heavy
            ? "Fills took a large share of bar volume"
            : capped ? "Fills limited by bar volume" : "Fills not limited by bar volume";
        return new BiasDisclosureItem("liquidity", severity, title, cap + figures);
    }

    private static BiasDisclosureReport BuildBiasDisclosure(
        BacktestRequest request,
        bool corporateActionsApplied,
        IReadOnlyList<string> missingSecurityMasterSymbols,
        IReadOnlyList<string> inactiveSecurityMasterSymbols,
        DelistingMonitor? delistingMonitor,
        bool storedCorporateActionsApplied = false,
        IReadOnlyList<PortfolioSnapshot>? snapshots = null,
        BarParticipationSummary? participation = null,
        WarmupReplay? warmup = null)
    {
        var items = new List<BiasDisclosureItem>();
        var universeIsExplicit = request.Symbols is { Count: > 0 };
        var delistingLiquidations = delistingMonitor?.Liquidations ?? [];

        items.Add(request.FillTiming == FillTiming.SameBar
            ? new BiasDisclosureItem(
                "fill-timing", BiasSeverity.Warning, "Same-bar execution",
                "Orders fill against the same bar that generated the signal. A strategy reacting to a bar's close can trade inside that bar, which is impossible live — results may embed look-ahead bias.")
            : new BiasDisclosureItem(
                "fill-timing", BiasSeverity.Info, "Next-bar execution",
                "Orders placed in reaction to an event are eligible to fill no earlier than the symbol's next event, eliminating same-bar look-ahead."));

        items.Add(request.FillConservatism == FillConservatism.Optimistic
            ? new BiasDisclosureItem(
                "fill-conservatism", BiasSeverity.Warning, "Optimistic limit/stop fills",
                "Limit orders fill on a bare touch of the limit price and triggered stops execute at the bar midpoint, which can beat the stop. Fill rates and prices are flattered relative to live trading.")
            : new BiasDisclosureItem(
                "fill-conservatism", BiasSeverity.Info, "Conservative limit/stop fills",
                "Limit orders require the bar to trade through the limit (a bare touch does not fill) and stop fills are anchored to the worse of the stop and the open, so simulated executions cannot beat prices achievable live."));

        items.Add(LiquidityDisclosure(request.MaxParticipationRate, participation));
        if (request.WarmupFrom is { } warmupFrom)
            items.Add(WarmupReplay.Disclosure(warmupFrom, request.From, warmup));

        items.Add(universeIsExplicit
            ? new BiasDisclosureItem(
                "universe", BiasSeverity.Caution, "Universe fixed by the caller",
                "The symbol list was supplied explicitly. If it was chosen with knowledge of later performance (e.g. today's index members or known winners), the run embeds selection/survivorship bias.")
            : new BiasDisclosureItem(
                "universe", BiasSeverity.Warning, "Universe discovered from local data",
                "The tradeable universe is whatever has data on disk for the period. Unless the dataset includes delisted and acquired names, losers are silently excluded and the run has survivorship bias."));

        if (request.CorporateActionMode == BacktestCorporateActionMode.RawPricesWithCanonicalEvents)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Info, "Raw prices with canonical accounting events",
                "Explicitly unadjusted bars were replayed with frozen effective Security Master dividend and split terms, ex-date receivables and pay-date cash settlement. This snapshot does not establish which announcements were historically known."));
        }
        else if (storedCorporateActionsApplied)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Info, "Corporate-action portfolio accounting",
                "Captured Security Master or supplied actions were applied to positions and cash; prices replayed unadjusted to avoid counting splits and distributions twice. Stored cash distributions use ex-date holdings and are credited on the ex-date; payable-date settlement is not modeled. Security Master revisions are current knowledge, not historical transaction visibility."));
        }
        else if (!request.AdjustForCorporateActions)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjustment disabled",
                "Bar prices are not adjusted for splits or dividends; price jumps around corporate actions will distort signals and returns."));
        }
        else if (!corporateActionsApplied)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjustment unavailable",
                "Adjustment was requested but no corporate-action adjustment service is configured, so prices replayed unadjusted."));
        }
        else
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjusted prices",
                request.CorporateActions.RecordedThroughUtc is { } cutoff
                    ? $"One Security Master record-time cutoff ({cutoff:u}) applies to the whole window. Earlier bars can reflect later actions."
                    : "End-of-period restated prices use current revisions, including corrections recorded after the window."));
        }

        if (missingSecurityMasterSymbols.Count > 0)
        {
            items.Add(new BiasDisclosureItem(
                "security-master-missing", BiasSeverity.Caution, $"{missingSecurityMasterSymbols.Count} symbol(s) missing from Security Master",
                $"No Security Master record for: {string.Join(", ", missingSecurityMasterSymbols.Take(10))}{(missingSecurityMasterSymbols.Count > 10 ? ", …" : string.Empty)}. Corporate-action adjustment and tick-size resolution were unavailable for these symbols."));
        }

        if (inactiveSecurityMasterSymbols.Count > 0)
        {
            items.Add(new BiasDisclosureItem(
                "security-master-inactive", BiasSeverity.Caution, $"{inactiveSecurityMasterSymbols.Count} inactive symbol(s) in universe",
                $"Marked Inactive in the Security Master (delisted or renamed): {string.Join(", ", inactiveSecurityMasterSymbols.Take(10))}{(inactiveSecurityMasterSymbols.Count > 10 ? ", …" : string.Empty)}."));
        }

        if (request.DelistingPolicy == DelistingPolicy.Hold)
        {
            items.Add(new BiasDisclosureItem(
                "delisting-policy", BiasSeverity.Warning, "Delisted positions held at stale marks",
                "Positions in symbols whose data ends mid-run stay open and marked at the last observed price, overstating equity for delisted names."
                + (request.DelistedSymbols is { Count: > 0 } delisted
                    ? $" Symbols recorded as delisted are liquidated instead: {string.Join(", ", delisted.Take(10))}{(delisted.Count > 10 ? ", …" : string.Empty)}."
                    : string.Empty)));
        }

        if (delistingMonitor?.HeldStaleSymbols is { Count: > 0 } heldStale)
        {
            items.Add(new BiasDisclosureItem(
                "delisting-held", BiasSeverity.Warning, $"{heldStale.Count} position(s) held after their data ended",
                $"Data stopped for more than {request.DelistingGraceDays} session(s) while a position was open in: {string.Join(", ", heldStale.Take(10))}{(heldStale.Count > 10 ? ", …" : string.Empty)}. "
                + "The positions stayed open at the last observed price, so equity may be overstated if the names were delisted."));
        }

        if (delistingLiquidations.Count > 0)
        {
            var symbols = delistingLiquidations.Select(static l => l.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            items.Add(new BiasDisclosureItem(
                "delisting-liquidations", BiasSeverity.Caution, $"{symbols.Count} position(s) force-liquidated on data end",
                $"Data ended before the backtest range did for: {string.Join(", ", symbols.Take(10))}{(symbols.Count > 10 ? ", …" : string.Empty)}. Positions were closed at the last observed price (haircut {request.DelistingHaircutPercent:P0}); actual delisting proceeds may differ."));
        }

        if (delistingMonitor is { FailedLiquidationSymbols.Count: > 0 })
        {
            items.Add(new BiasDisclosureItem(
                "delisting-liquidation-failed", BiasSeverity.Warning, "Delisting liquidation rejected by account rules",
                $"Forced liquidation failed for: {string.Join(", ", delistingMonitor.FailedLiquidationSymbols.Distinct(StringComparer.OrdinalIgnoreCase))}. These positions remain open at stale marks."));
        }

        if (snapshots is not null && BuildShortFinancingDisclosure(snapshots) is { } shortFinancing)
            items.Add(shortFinancing);

        items.Add(new BiasDisclosureItem(
            "in-sample", BiasSeverity.Caution, "Single-period result — not validated out-of-sample",
            "This is one simulation over the full requested period. If parameters were tuned on the same period, the result is in-sample; use the walk-forward harness for out-of-sample evidence."));

        return new BiasDisclosureReport(
            request.FillTiming,
            request.FillConservatism,
            request.DelistingPolicy,
            universeIsExplicit ? BiasDisclosureReport.UniverseSourceExplicit : BiasDisclosureReport.UniverseSourceDiscovered,
            corporateActionsApplied,
            missingSecurityMasterSymbols,
            inactiveSecurityMasterSymbols,
            delistingLiquidations,
            items.OrderByDescending(static item => item.Severity).ToList());
    }

    /// <summary>
    /// Day-end ledger differences are retained on the result, but a run that does not opt into
    /// <see cref="BacktestRequest.FailOnLedgerIntegrityBreak"/> still completes. Disclosing them
    /// with the run's other caveats puts the difference in front of every surface that shows the
    /// result, rather than leaving it in a field no reader inspects.
    /// </summary>
    internal static BiasDisclosureReport WithLedgerIntegrityDisclosure(
        BiasDisclosureReport disclosure,
        IReadOnlyList<LedgerIntegrityBreak> breaks)
    {
        if (breaks.Count == 0)
            return disclosure;

        var first = breaks[0];
        var checks = breaks.Select(static item => item.Check).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var days = breaks.Select(static item => item.AsOf).Distinct().Count();
        var item = new BiasDisclosureItem(
            "ledger-integrity-break",
            BiasSeverity.Warning,
            $"{breaks.Count} ledger integrity difference(s) on {days} day(s)",
            $"The run's ledger did not reconcile to its portfolio at day-end ({string.Join(", ", checks)}). "
            + $"First difference {first.AsOf:yyyy-MM-dd}: {first.Message} Expected {first.Expected.ToString(CultureInfo.InvariantCulture)}, "
            + $"ledger {first.Actual.ToString(CultureInfo.InvariantCulture)}. Treat reported cash, basis and P&L as unverified until the difference is explained.");
        return disclosure with
        {
            Items = disclosure.Items.Append(item).OrderByDescending(static entry => entry.Severity).ToList()
        };
    }

    /// <summary>
    /// Discloses overnight moves that look like a split the run did not account for. The run still
    /// completes: a real price collapse can look the same, so the reader decides.
    /// </summary>
    internal static BiasDisclosureReport WithUnexplainedSplitDisclosure(
        BiasDisclosureReport disclosure,
        IReadOnlyList<UnexplainedSplitMove> moves)
    {
        if (moves.Count == 0)
            return disclosure;

        const int maximumListed = 5;
        var listed = string.Join("; ", moves.Take(maximumListed).Select(static move =>
        {
            var ratio = move.SplitRatio >= 1m
                ? FormattableString.Invariant($"{move.SplitRatio:0.##}-for-1 split")
                : FormattableString.Invariant($"1-for-{1m / move.SplitRatio:0.##} reverse split");
            return FormattableString.Invariant($"{move.Symbol} {move.Session:yyyy-MM-dd} opened at {move.Open:0.####} against an expected {move.ExpectedOpen:0.####} (like a {ratio}")
                + (move.ActionApplied ? ", after the actions the run applied)" : ")");
        }));
        var item = new BiasDisclosureItem(
            "possible-missing-split",
            BiasSeverity.Warning,
            $"{moves.Count} possible missing or misapplied split(s)",
            $"{listed}{(moves.Count > maximumListed ? "; …" : string.Empty)}. No corporate action applied by this run explains the move. "
            + "Check the Security Master for a missing or wrong split, and whether these prices were already adjusted. "
            + "A genuine overnight price move can look the same. Until checked, treat returns for these symbols as unverified.");
        return disclosure with
        {
            Items = disclosure.Items.Append(item).OrderByDescending(static entry => entry.Severity).ToList()
        };
    }

    private static IFillModel SelectFillModel(
        Order order,
        MarketEvent evt,
        IFillModel lobModel,
        IFillModel barModel,
        IFillModel marketImpactModel,
        ExecutionModel requestDefault = ExecutionModel.Auto)
    {
        // Order-level setting takes precedence; fall back to request default, then auto-select.
        var effective = order.ExecutionModel == ExecutionModel.Auto ? requestDefault : order.ExecutionModel;
        return effective switch
        {
            ExecutionModel.OrderBook => lobModel,
            ExecutionModel.BarMidpoint => barModel,
            ExecutionModel.MarketImpact => marketImpactModel,
            _ => evt.Payload is LOBSnapshot ? lobModel : barModel
        };
    }

    private static ICommissionModel BuildCommissionModel(BacktestRequest request, IBrokerFeeSchedule? feeSchedule) =>
        request.CommissionKind switch
        {
            BacktestCommissionKind.BrokerSchedule => new BrokerFeeScheduleCommissionModel(
                feeSchedule ?? throw new InvalidOperationException("A broker fee schedule run reached replay without a resolved schedule."),
                BrokerFeeScheduleSelection.NativeMarket,
                BrokerFeeScheduleSelection.NativeCurrency),
            BacktestCommissionKind.Free => new FixedCommissionModel(0m),
            BacktestCommissionKind.Percentage => new PercentageCommissionModel(
                basisPoints: request.CommissionRate,
                minimumPerOrder: request.CommissionMinimum),
            _ => new PerShareCommissionModel(
                perShare: request.CommissionRate,
                minimumPerOrder: request.CommissionMinimum,
                maximumPerOrder: request.CommissionMaximum)
        };

    internal static IReadOnlyList<TradeTicket> BuildTradeTickets(IReadOnlyList<CashFlowEntry> cashFlows)
    {
        var tickets = new List<TradeTicket>(cashFlows.Count);

        foreach (var flow in cashFlows.OrderBy(flow => flow.Timestamp))
        {
            switch (flow)
            {
                case TradeCashFlow trade:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        trade.Timestamp,
                        "trade_cash_flow",
                        trade.Symbol,
                        $"Trade execution cash impact for {trade.Symbol} ({trade.Quantity} @ {trade.Price:F4}).",
                        trade.Amount,
                        trade.Quantity,
                        trade.Price,
                        trade.AccountId));
                    break;
                case CommissionCashFlow commission:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        commission.Timestamp,
                        "commission",
                        commission.Symbol,
                        $"Commission charged for order {commission.OrderId} on {commission.Symbol}.",
                        commission.Amount,
                        AccountId: commission.AccountId,
                        OrderId: commission.OrderId));
                    break;
                case AssetEventCashFlow assetEvent:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        assetEvent.Timestamp,
                        $"asset_event:{assetEvent.EventType}".ToLowerInvariant(),
                        assetEvent.Symbol,
                        BuildAssetEventNarrative(assetEvent),
                        assetEvent.Amount,
                        assetEvent.UnitsImpacted,
                        assetEvent.CashPerShare,
                        AccountId: assetEvent.AccountId));
                    break;
                case DividendCashFlow dividend:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        dividend.Timestamp,
                        "dividend",
                        dividend.Symbol,
                        $"Dividend receipt/charge for {dividend.Symbol} ({dividend.Shares} shares @ {dividend.DividendPerShare:F4}).",
                        dividend.Amount,
                        dividend.Shares,
                        dividend.DividendPerShare,
                        dividend.AccountId));
                    break;
                case MarginInterestCashFlow margin:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        margin.Timestamp,
                        "margin_interest",
                        Symbol: null,
                        Narrative: $"Margin interest accrual at {margin.AnnualRate:P2} annualized rate.",
                        CashImpact: margin.Amount,
                        AccountId: margin.AccountId));
                    break;
                case CashInterestCashFlow cashInterest:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        cashInterest.Timestamp,
                        "cash_interest",
                        Symbol: null,
                        Narrative: $"Cash interest accrual at {cashInterest.AnnualRate:P2} annualized rate.",
                        CashImpact: cashInterest.Amount,
                        AccountId: cashInterest.AccountId));
                    break;
                case ShortRebateCashFlow shortRebate:
                    tickets.Add(new TradeTicket(
                        Guid.NewGuid(),
                        shortRebate.Timestamp,
                        "short_rebate",
                        shortRebate.Symbol,
                        $"Short rebate on {shortRebate.Symbol} ({shortRebate.ShortShares} shares @ {shortRebate.AnnualRebateRate:P2}).",
                        shortRebate.Amount,
                        shortRebate.ShortShares,
                        AccountId: shortRebate.AccountId));
                    break;
            }
        }

        return tickets;
    }

    private static string BuildAssetEventNarrative(AssetEventCashFlow assetEvent)
    {
        if (!string.IsNullOrWhiteSpace(assetEvent.Description))
            return assetEvent.Description!;

        var related = string.IsNullOrWhiteSpace(assetEvent.RelatedSymbol)
            ? string.Empty
            : $" related symbol {assetEvent.RelatedSymbol}.";

        return $"{assetEvent.EventType} on {assetEvent.Symbol}: {assetEvent.UnitsImpacted} units impacted at {assetEvent.CashPerShare:F4} cash/share.{related}";
    }

    /// <summary>
    /// Pre-flight check: resolves every symbol in the universe against the Security Master
    /// before the event loop starts.  When a symbol is absent and
    /// <see cref="BacktestRequest.FailOnUnknownSymbols"/> is <see langword="true"/>, throws
    /// so the caller gets a clear error before wasting time on a long replay.
    /// When <see langword="false"/> (default), logs a warning and continues.
    /// Returns the lists of missing and Inactive symbols for the bias-disclosure report.
    /// </summary>
    private async Task<(IReadOnlyList<string> Missing, IReadOnlyList<string> Inactive,
        IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> LotConventions)> PreResolveUniverseAsync(
        IReadOnlySet<string> universe,
        BacktestRequest request,
        DateTimeOffset universeAsOf,
        Dictionary<string, SecurityDetailDto?> resolvedIdentities,
        Dictionary<string, (ReplayIdentityLookup Lookup, SecurityIdentityClaim? Owner)> ownership,
        CancellationToken ct)
    {
        var definitions = new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase);
        if (_securityIdentity is null || universe.Count == 0)
            return ([], [], ResolveLotConventions(definitions));

        var missing = new List<string>();
        var inactive = new List<string>();

        var from = new DateTimeOffset(request.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var through = new DateTimeOffset(request.To.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        foreach (var symbol in universe)
        {
            ct.ThrowIfCancellationRequested();
            // Positions are keyed by symbol. Combining two owners would transfer holdings,
            // lot conventions and trading rules between unrelated instruments.
            var owners = await _securityIdentity.FindTickerOwnersAsync(symbol, from, through, ct).ConfigureAwait(false);
            if (owners is { Count: > 1 })
                throw new InvalidOperationException(
                    $"Backtest aborted: ticker {symbol} has multiple Security Master owners during {request.From:yyyy-MM-dd} to {request.To:yyyy-MM-dd} UTC " +
                    $"({string.Join(", ", owners.Select(owner => owner.SecurityId))}). Split the replay by security or resolve the conflicting identifier windows.");

            var lookup = owners is null ? ReplayIdentityLookup.PointOnly : ReplayIdentityLookup.WindowChecked;
            SecurityDetailDto? detail;
            try
            {
                detail = await _securityIdentity.GetByIdentifierAsync(
                    SecurityIdentifierKind.Ticker, symbol, provider: null, ct, asOfUtc: universeAsOf).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && owners is null && !request.FailOnUnknownSymbols)
            {
                lookup = ReplayIdentityLookup.PointFailed;
                logger.LogWarning(ex, "Point lookup for {Symbol} failed during pre-flight.", symbol);
                detail = null;
            }

            if (owners is not null && detail is not null && (owners.Count == 0 || owners[0].SecurityId != detail.SecurityId))
                throw new InvalidOperationException(
                    $"Backtest aborted: ticker {symbol} resolved to {detail.SecurityId} without a matching ownership claim in the replay window. Check identifier validity dates.");

            // Coverage, lot conventions, positions and trading rules share one resolution.
            ownership[symbol] = (lookup, owners?.SingleOrDefault());
            resolvedIdentities[symbol] = detail;
            if (detail is null)
            {
                missing.Add(symbol);
                logger.LogWarning(
                    "Backtest symbol {Symbol} is not registered in the Security Master. " +
                    "Price adjustments and tick-size resolution will be unavailable for this symbol.",
                    symbol);
            }
            else
            {
                definitions[symbol] = detail;
                if (detail.Status == SecurityStatusDto.Inactive)
                {
                    inactive.Add(symbol);
                    logger.LogWarning(
                        "Backtest symbol {Symbol} (SecurityId={SecurityId}) is marked Inactive in the Security Master. " +
                        "It may represent a delisted or renamed instrument.",
                        symbol, detail.SecurityId);
                }
            }
        }

        if (missing.Count > 0 && request.FailOnUnknownSymbols)
        {
            throw new InvalidOperationException(
                $"Backtest aborted: {missing.Count} symbol(s) not found in the Security Master " +
                $"and FailOnUnknownSymbols=true. Missing: {string.Join(", ", missing)}. " +
                "Import the securities via POST /api/security-master/import or set FailOnUnknownSymbols=false to warn and continue.");
        }

        return (missing, inactive, ResolveLotConventions(definitions));
    }

    // Native replay values a position as quantity * unit price, or quantity * percent-of-par / 100
    // for face-value (bond) lots. Resolve definitions before replay and refuse conventions requiring
    // contract pricing, rather than opening a share lot and silently applying share economics.
    // Symbol-only runs retain their explicit legacy equity assumption; known fund definitions carry
    // their own Units denomination and known bonds carry FaceValue.
    internal static IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> ResolveLotConventions(
        IReadOnlyDictionary<string, SecurityDetailDto> definitions)
    {
        var result = new Dictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, security) in definitions)
        {
            var convention = LotQuantity.UnitFor(security.AssetClass, security.AssetSpecificTerms);
            if (!BacktestInstrumentSupport.CanPriceLot(convention.UnitKind, convention.Multiplier))
            {
                throw new NotSupportedException($"Native backtesting cannot price '{symbol}' ({security.AssetClass}) with lot unit {convention.UnitKind} and multiplier {convention.Multiplier}. A compatible asset pricing model is required.");
            }
            result[symbol] = convention;
        }
        return result;
    }

    private async Task<ReplayTickHistory> ResolveTickSizesAsync(
        IReadOnlyDictionary<string, SecurityDetailDto?> identities, DateTimeOffset asOfOffset, DateOnly to, CancellationToken ct)
    {
        var result = new ReplayTickHistory();
        if (securityMasterQueryService is null || identities.Count == 0)
            return result;

        var through = new DateTimeOffset(to.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        foreach (var (symbol, detail) in identities)
        {
            ct.ThrowIfCancellationRequested();
            if (detail is null)
                continue;
            try
            {
                if (securityMasterQueryService is ISecurityTradingParameterHistory history)
                {
                    var rows = await history.GetTradingParameterHistoryAsync(detail.SecurityId, through, ct).ConfigureAwait(false);
                    result.Add(symbol, detail.SecurityId, rows);
                }
                else
                {
                    // Preserve the point-only adapter contract. It cannot establish a grid
                    // for earlier fills, even if it returns an older timestamp.
                    var point = await securityMasterQueryService.GetTradingParametersAsync(detail.SecurityId, asOfOffset, ct).ConfigureAwait(false);
                    result.Add(symbol, detail.SecurityId,
                        point is not null && point.AsOf <= asOfOffset ? [point] : [], asOfOffset);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failed(symbol);
                logger.LogWarning(ex, "Failed to resolve tick size for symbol {Symbol}; using default", symbol);
            }
        }

        return result;
    }
}

/// <summary>
/// Mutable state bag for computing O(1) rolling Sharpe ratio and drawdown during backtest replay.
/// Not thread-safe; updated exclusively on the engine thread.
/// </summary>
internal sealed class RollingMetricsState
{
    private decimal _prevEquity;
    private decimal _peakEquity;
    private double _sumExcess;
    private double _sumSqExcess;

    public int TradingDays { get; private set; }
    public int FillCount { get; private set; }

    public RollingMetricsState(decimal initialEquity)
    {
        _prevEquity = initialEquity;
        _peakEquity = initialEquity;
    }

    /// <summary>Records one day's equity observation and updates running statistics.</summary>
    public void RecordDay(decimal equity)
    {
        TradingDays++;

        if (_prevEquity > 0)
        {
            var dailyReturn = (double)((equity - _prevEquity) / _prevEquity);
            // excess return vs risk-free 0
            _sumExcess += dailyReturn;
            _sumSqExcess += dailyReturn * dailyReturn;
        }

        if (equity > _peakEquity)
            _peakEquity = equity;

        _prevEquity = equity;
    }

    public void IncrementFills(int count = 1) => FillCount += count;

    /// <summary>Computes a snapshot of current rolling metrics.</summary>
    public IntermediateMetrics Snapshot()
    {
        var n = TradingDays;
        double sharpe = 0;
        if (n >= 2)
        {
            var mean = _sumExcess / n;
            var variance = (_sumSqExcess / n) - (mean * mean);
            var stdDev = variance > 0 ? Math.Sqrt(variance) : 0;
            sharpe = stdDev > 0 ? mean / stdDev * Math.Sqrt(365) : 0;
        }

        var drawdownPct = _peakEquity > 0
            ? (double)((_peakEquity - _prevEquity) / _peakEquity)
            : 0;

        return new IntermediateMetrics(sharpe, drawdownPct, FillCount, n);
    }
}
