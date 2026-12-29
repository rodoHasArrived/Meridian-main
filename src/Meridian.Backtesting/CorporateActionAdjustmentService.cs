using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.AssetOperations;
using Actions = Meridian.FSharp.Ledger.CorporateActions;
using ILivePositionCorporateActionAdjuster = Meridian.Contracts.SecurityMaster.ILivePositionCorporateActionAdjuster;

namespace Meridian.Backtesting;

/// <summary>
/// Adjusts historical bar prices and volumes for corporate actions (stock splits and dividends)
/// using Security Master data.
/// </summary>
public sealed class CorporateActionAdjustmentService : ICorporateActionAdjustmentService, ILivePositionCorporateActionAdjuster
{
    private readonly ISecurityCorporateActionsQueryService _queryService;
    private readonly ISecurityResolver _resolver;
    private readonly ILogger<CorporateActionAdjustmentService> _logger;
    private readonly IFactorPaydownProjectionService _factorPaydownProjector;

    public CorporateActionAdjustmentService(
        ISecurityCorporateActionsQueryService queryService,
        ISecurityResolver resolver,
        ILogger<CorporateActionAdjustmentService> logger,
        IFactorPaydownProjectionService? factorPaydownProjector = null)
    {
        ArgumentNullException.ThrowIfNull(queryService);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(logger);

        _queryService = queryService;
        _resolver = resolver;
        _logger = logger;
        _factorPaydownProjector = factorPaydownProjector ?? new FactorPaydownProjectionService();
    }

    public Task<CorporateActionAdjustmentPlan> PrepareAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        CancellationToken ct = default)
        => PrepareResearchAsync(bars, ticker, effectiveThroughUtc, CorporateActionInformation.EndOfPeriodRestated, ct);

    public Task<CorporateActionAdjustmentPlan> PrepareResearchAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        CancellationToken ct = default)
        => PrepareForSecurityAsync(bars, ticker, null, effectiveThroughUtc, information, ct);

    /// <inheritdoc />
    public async Task<CorporateActionAdjustmentPlan> PrepareForSecurityAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        Guid? securityId,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(information);
        information = new(RecordedThroughUtc: information.RecordedThroughUtc?.ToUniversalTime());
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        ct.ThrowIfCancellationRequested();

        var normalizedTicker = ticker.Trim().ToUpperInvariant();
        var effectiveThrough = effectiveThroughUtc.ToUniversalTime();
        var states = await GetVisibleStatesAsync(normalizedTicker, securityId, Sessions(bars), effectiveThrough, information, ct)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return PreparePlan(bars, normalizedTicker, effectiveThrough, information, states, ct);
    }

    public async Task<IReadOnlyList<HistoricalBar>> AdjustAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0)
            return bars;

        var plan = await PrepareAsync(bars, ticker, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        var adjustedBars = new List<HistoricalBar>(bars.Count);
        foreach (var bar in bars)
        {
            ct.ThrowIfCancellationRequested();
            adjustedBars.Add(plan.Apply(bar));
        }

        return adjustedBars;
    }

    public async Task<HistoricalBar> AdjustBarAsync(
        HistoricalBar bar,
        string ticker,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bar);
        var plan = await PrepareAsync([bar], ticker, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        return plan.Apply(bar);
    }

    public async IAsyncEnumerable<HistoricalBar> AdjustAsync(
        IAsyncEnumerable<HistoricalBar> bars,
        string ticker,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);

        var normalizedTicker = ticker.Trim().ToUpperInvariant();
        var effectiveThrough = DateTimeOffset.UtcNow;
        var information = CorporateActionInformation.EndOfPeriodRestated;
        // The first bar says from when the ticker's holder matters.
        await using var source = bars.GetAsyncEnumerator(ct);
        var buffered = new List<HistoricalBar>();
        if (await source.MoveNextAsync().ConfigureAwait(false))
            buffered.Add(source.Current);
        var states = await GetVisibleStatesAsync(normalizedTicker, null, buffered is [var opening] ? (opening.SessionDate, null) : null, effectiveThrough, information, ct)
            .ConfigureAwait(false);
        if (!states.Any(state => IsEligible(state, DateOnly.FromDateTime(effectiveThrough.UtcDateTime))))
        {
            foreach (var bar in buffered)
                yield return bar;
            while (await source.MoveNextAsync().ConfigureAwait(false))
                yield return source.Current;
            yield break;
        }

        while (await source.MoveNextAsync().ConfigureAwait(false))
            buffered.Add(source.Current);

        var plan = PreparePlan(buffered, normalizedTicker, effectiveThrough, information, states, ct);
        foreach (var bar in buffered)
        {
            ct.ThrowIfCancellationRequested();
            yield return plan.Apply(bar);
        }
    }

    private async Task<IReadOnlyList<CorporateActionEffectiveState>> GetVisibleStatesAsync(
        string ticker,
        Guid? securityId,
        (DateOnly First, DateOnly? Last)? sessions,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            return [];

        securityId ??= await _resolver.ResolveAsync(
            new ResolveSecurityRequest(
                IdentifierKind: SecurityIdentifierKind.Ticker,
                IdentifierValue: ticker,
                Provider: null,
                AsOfUtc: effectiveThroughUtc),
            ct).ConfigureAwait(false);

        if (securityId is null && !information.RecordedThroughUtc.HasValue)
            securityId = await FindOwnerSinceAsync(ticker, sessions, effectiveThroughUtc, ct).ConfigureAwait(false);

        if (securityId is null)
        {
            if (information.RecordedThroughUtc.HasValue)
                throw new InvalidOperationException($"Cannot establish corporate-action history for unresolved ticker {ticker}.");

            _logger.LogWarning(
                "Security not found in master for ticker {Ticker} at effective-through {EffectiveThroughUtc}",
                ticker,
                effectiveThroughUtc);
            return [];
        }

        // Only a record-time cut-off asks for record times; the ordinary query keeps the
        // established corporate-action representation.
        var actions = information.RecordedThroughUtc.HasValue
            ? await _queryService.GetCorporateActionRevisionsAsync(securityId.Value, ct).ConfigureAwait(false)
            : await _queryService.GetCorporateActionsIncludingMergedAsync(securityId.Value, ct).ConfigureAwait(false);

        // Filter before projecting. A later cancellation must not hide its earlier confirmed parent.
        if (information.RecordedThroughUtc is { } cutoff)
        {
            // Two histories cannot be read as one at a past record time: the merge itself was recorded later.
            foreach (var merged in await _queryService.FindMergedSecurityIdsAsync(securityId.Value, ct).ConfigureAwait(false) ?? [])
            {
                if ((await _queryService.GetCorporateActionRevisionsAsync(merged, ct).ConfigureAwait(false)).Count > 0)
                    throw new InvalidOperationException($"Corporate actions of {ticker} are also stored for {merged}, which was merged with it. A record-time cutoff cannot combine them.");
            }

            if (actions.Any(a => a.RecordedAtUtc is null || a.RecordedAtUtc == DateTimeOffset.MinValue))
                throw new InvalidOperationException($"Corporate-action record time is missing for {ticker}.");

            actions = actions.Where(a => a.RecordedAtUtc <= cutoff).ToArray();
            var visible = actions.ToDictionary(a => a.CorpActId);
            var superseded = new HashSet<Guid>();
            foreach (var action in actions)
            {
                ct.ThrowIfCancellationRequested();
                if (action.SecurityId != securityId ||
                    (action.SupersedesCorpActId is { } parentId &&
                     (!visible.TryGetValue(parentId, out var parent) ||
                      parent.RecordedAtUtc > action.RecordedAtUtc || !superseded.Add(parentId))))
                    throw new InvalidOperationException($"Incomplete or ambiguous corporate-action history for {ticker}.");
            }
        }

        var states = CorporateActionEffectiveStateProjector.Project(actions, effectiveThroughUtc);
        if (information.RecordedThroughUtc.HasValue && states.Sum(state => state.Timeline.Count) != actions.Count)
            throw new InvalidOperationException($"Cyclic corporate-action history for {ticker}.");

        return states;
    }

    private static (DateOnly First, DateOnly? Last)? Sessions(IReadOnlyList<HistoricalBar> bars)
        => bars.Count == 0 ? null : (bars.Min(static bar => bar.SessionDate), bars.Max(static bar => bar.SessionDate));

    /// <summary>
    /// Whose ticker it was when the last day names nobody: the only holder during the bars (a stream does not
    /// know its last one, so it counts holders until the last day), or the security
    /// the engine assumes when all of them were loaded later.
    /// </summary>
    /// <exception cref="InvalidOperationException">Several securities held it, so the bars cannot be adjusted for one of them.</exception>
    private async Task<Guid?> FindOwnerSinceAsync(
        string ticker, (DateOnly First, DateOnly? Last)? sessions, DateTimeOffset effectiveThroughUtc, CancellationToken ct)
    {
        if (sessions is { } span && AppliedOn.StartOf(span.First).Instant is var from && from <= effectiveThroughUtc
            && await _resolver.FindClaimWindowsAsync(SecurityIdentifierKind.Ticker, ticker, ct).ConfigureAwait(false) is { } windows)
        {
            var through = span.Last is { } last && AppliedOn.StartOf(last.AddDays(1)).Instant.AddTicks(-1) is var end && end < effectiveThroughUtc
                ? end : effectiveThroughUtc;
            var owners = SecurityIdentityClaims.InWindow(windows, from, through);
            if (owners.Count > 1)
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Ticker {ticker} belonged to {owners.Count} securities from {from:yyyy-MM-dd} to {through:yyyy-MM-dd} ({string.Join(", ", owners.Select(static owner => owner.SecurityId))}), so its prices cannot be adjusted. Split the period by security."));
            if (owners is [var only])
                return only.SecurityId;
        }

        return await SecurityReplayTerms.FindAssumedOwnerAsync(_resolver, ticker, new(effectiveThroughUtc), ct).ConfigureAwait(false);
    }

    private static bool IsEligible(CorporateActionEffectiveState state, DateOnly effectiveThrough)
        => !state.IsCancelled &&
           state.Effective.LifecycleState is null or CorporateActionLifecycleStates.Confirmed &&
           state.Effective.ExDate <= effectiveThrough;

    private static CorporateActionAdjustmentPlan PreparePlan(
        IReadOnlyList<HistoricalBar> bars,
        string normalizedTicker,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        IReadOnlyList<CorporateActionEffectiveState> states,
        CancellationToken ct)
    {
        var effectiveThrough = DateOnly.FromDateTime(effectiveThroughUtc.UtcDateTime);
        var sortedActions = states.Where(state => IsEligible(state, effectiveThrough))
            .Select(state => state.Effective).ToArray();

        if (sortedActions.Any(static action =>
            CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor) &&
            ((descriptor.AdjustmentBehavior == CorporateActionAdjustmentBehavior.PriceScaling && action.SplitRatio is > 0m and not 1m) ||
             (descriptor.AdjustmentBehavior == CorporateActionAdjustmentBehavior.CashDistribution && action.DividendPerShare is > 0m))))
        {
            // Validate the complete history before adjusted/unknown closes could enter a
            // dividend reference factor or a partially prepared plan could escape to replay.
            foreach (var bar in bars)
            {
                ct.ThrowIfCancellationRequested();
                CorporateActionAdjustmentPlan.RequireRawPriceBasis(bar);
            }
        }

        var dividendFactors = BuildDividendFactors(bars, sortedActions, ct);
        var steps = new List<(DateOnly ExDate, decimal SplitDivisor, decimal DividendFactor)>();
        foreach (var group in sortedActions.GroupBy(static action => action.ExDate))
        {
            ct.ThrowIfCancellationRequested();
            var splitDivisor = group
                .Where(static action =>
                    CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor) &&
                    descriptor.AdjustmentBehavior == CorporateActionAdjustmentBehavior.PriceScaling &&
                    action.SplitRatio is > 0m)
                .Aggregate(1m, static (product, action) => product * action.SplitRatio!.Value);
            var dividendFactor = dividendFactors.GetValueOrDefault(group.Key, 1m);
            if (splitDivisor != 1m || dividendFactor != 1m)
                steps.Add((group.Key, splitDivisor, dividendFactor));
        }

        var decisions = new List<CorporateActionDecision>(states.Count);
        foreach (var state in states)
        {
            var action = state.Effective;
            var recognized = CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor);
            var outcome = state switch
            {
                { IsCancelled: true } => "Cancelled",
                _ when action.LifecycleState is not (null or CorporateActionLifecycleStates.Confirmed) => "Unconfirmed",
                _ when action.ExDate > effectiveThrough => "AfterEconomicCutoff",
                _ when !recognized => "Unsupported",
                _ => descriptor.AdjustmentBehavior switch
                {
                    CorporateActionAdjustmentBehavior.PriceScaling when action.SplitRatio is > 0m => "Split",
                    CorporateActionAdjustmentBehavior.CashDistribution when action.DividendPerShare is > 0m =>
                        dividendFactors.ContainsKey(action.ExDate) ? "Dividend" : "NoValidDividendFactor",
                    _ => "NoAdjustment"
                }
            };
            decisions.Add(new(information, effectiveThroughUtc, action.SecurityId, state.Timeline[0].CorpActId,
                action.CorpActId, action.SupersedesCorpActId, action.RecordedAtUtc?.ToUniversalTime(),
                action.ExDate, action.EventType, action.LifecycleState, action.SplitRatio, action.DividendPerShare, outcome));
        }

        return new CorporateActionAdjustmentPlan(
            normalizedTicker,
            effectiveThroughUtc,
            HashPlanContent(normalizedTicker, effectiveThroughUtc, bars, information, states, ct),
            bars.Count,
            steps,
            information,
            decisions.AsReadOnly());
    }

    private static IReadOnlyDictionary<DateOnly, decimal> BuildDividendFactors(
        IReadOnlyList<HistoricalBar> bars,
        IReadOnlyList<CorporateActionDto> sortedActions,
        CancellationToken ct)
    {
        if (bars.Count == 0)
            return new Dictionary<DateOnly, decimal>();

        var barsByDate = bars
            .OrderBy(static bar => bar.SessionDate)
            .ToArray();
        var factors = new Dictionary<DateOnly, decimal>();

        var dividendGroups = sortedActions
            .Where(static action =>
                CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor) &&
                descriptor.AdjustmentBehavior == CorporateActionAdjustmentBehavior.CashDistribution &&
                action.DividendPerShare is > 0m)
            .GroupBy(static action => action.ExDate)
            .OrderBy(static group => group.Key);
        var barIndex = 0;
        decimal? previousClose = null;

        foreach (var dividendGroup in dividendGroups)
        {
            ct.ThrowIfCancellationRequested();
            while (barIndex < barsByDate.Length && barsByDate[barIndex].SessionDate < dividendGroup.Key)
            {
                if ((barIndex & 1023) == 0)
                    ct.ThrowIfCancellationRequested();
                previousClose = barsByDate[barIndex].Close;
                barIndex++;
            }
            var dividendAmount = dividendGroup.Sum(static action => action.DividendPerShare!.Value);

            if (Actions.DividendFactor(previousClose, dividendAmount) is { } factor)
                factors[dividendGroup.Key] = factor;
        }

        return factors;
    }

    private static string HashPlanContent(
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        IReadOnlyList<HistoricalBar> bars,
        CorporateActionInformation information,
        IReadOnlyList<CorporateActionEffectiveState> states,
        CancellationToken ct)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        using var hash = CorporateActionContentHasher.Create();
        CorporateActionContentHasher.AppendValue(hash, ticker);
        CorporateActionContentHasher.AppendValue(hash, effectiveThroughUtc.ToUniversalTime().Ticks.ToString(invariant));
        CorporateActionContentHasher.AppendValue(hash, bars.Count.ToString(invariant));

        // End-of-period restatement keeps the established content version: only the eligible
        // effective actions, without record times or revision roots. Record-time fields enter
        // the hash only when a cut-off is requested.
        if (information.RecordedThroughUtc is not { } recordedThrough)
        {
            var eligible = states.Where(state => IsEligible(state, DateOnly.FromDateTime(effectiveThroughUtc.UtcDateTime)))
                .Select(static state => state.Effective)
                .OrderBy(static a => a.ExDate)
                .ThenBy(static a => a.CorpActId)
                .ToArray();
            CorporateActionContentHasher.AppendValue(hash, eligible.Length.ToString(invariant));
            foreach (var bar in bars)
            {
                ct.ThrowIfCancellationRequested();
                CorporateActionContentHasher.AppendBar(hash, bar);
            }

            foreach (var action in eligible)
            {
                ct.ThrowIfCancellationRequested();
                CorporateActionContentHasher.AppendValue(hash, action.CorpActId.ToString("N"));
                CorporateActionContentHasher.AppendValue(hash, action.SupersedesCorpActId?.ToString("N"));
                CorporateActionContentHasher.AppendValue(hash, action.LifecycleState);
                CorporateActionContentHasher.AppendValue(hash, CorporateActionEconomicFingerprint.Compute(action));
            }

            return CorporateActionContentHasher.Complete(hash);
        }

        CorporateActionContentHasher.AppendValue(hash, information.Mode);
        CorporateActionContentHasher.AppendValue(hash, recordedThrough.UtcTicks.ToString(invariant));
        CorporateActionContentHasher.AppendValue(hash, states.Count.ToString(invariant));

        foreach (var bar in bars)
        {
            ct.ThrowIfCancellationRequested();
            CorporateActionContentHasher.AppendBar(hash, bar);
        }

        foreach (var state in states)
        {
            ct.ThrowIfCancellationRequested();
            var action = state.Effective;
            CorporateActionContentHasher.AppendValue(hash, state.Timeline[0].CorpActId.ToString("N"));
            CorporateActionContentHasher.AppendValue(hash, action.RecordedAtUtc?.UtcTicks.ToString(invariant));
            CorporateActionContentHasher.AppendValue(hash, action.CorpActId.ToString("N"));
            CorporateActionContentHasher.AppendValue(hash, action.SupersedesCorpActId?.ToString("N"));
            CorporateActionContentHasher.AppendValue(hash, action.LifecycleState);
            CorporateActionContentHasher.AppendValue(hash, CorporateActionEconomicFingerprint.Compute(action));
        }

        return CorporateActionContentHasher.Complete(hash);
    }

    /// <inheritdoc />
    public Task<PositionCorporateActionAdjustment> AdjustPositionAsync(
        string ticker,
        decimal quantity,
        decimal costBasis,
        DateTimeOffset positionOpenedAt,
        CancellationToken ct = default)
        => AdjustPositionCoreAsync(ticker, quantity, costBasis, null, positionOpenedAt, ct);

    /// <inheritdoc />
    public Task<PositionCorporateActionAdjustment> AdjustPositionAsync(
        string ticker,
        decimal quantity,
        decimal costBasis,
        decimal totalCostBasis,
        DateTimeOffset positionOpenedAt,
        CancellationToken ct = default)
        => AdjustPositionCoreAsync(ticker, quantity, costBasis, totalCostBasis, positionOpenedAt, ct);

    private async Task<PositionCorporateActionAdjustment> AdjustPositionCoreAsync(
        string ticker,
        decimal quantity,
        decimal costBasis,
        decimal? retainedTotalCostBasis,
        DateTimeOffset positionOpenedAt,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ticker) || quantity == 0m)
        {
            return new PositionCorporateActionAdjustment(
                ticker ?? string.Empty, quantity, quantity, costBasis, costBasis, ActionCount: 0);
        }

        var securityId = await _resolver.ResolveAsync(
            new ResolveSecurityRequest(
                IdentifierKind: SecurityIdentifierKind.Ticker,
                IdentifierValue: ticker,
                Provider: null,
                AsOfUtc: null),
            ct).ConfigureAwait(false);

        if (securityId is null)
        {
            _logger.LogDebug(
                "AdjustPositionAsync: symbol '{Ticker}' not found in Security Master — no adjustment applied",
                ticker);
            return new PositionCorporateActionAdjustment(ticker, quantity, quantity, costBasis, costBasis, ActionCount: 0);
        }

        var actions = await _queryService.GetCorporateActionsAsync(securityId.Value, ct)
            .ConfigureAwait(false);

        var relevantActions = CorporateActionEffectiveStateProjector
            .ProjectEffectiveActions(actions, DateTimeOffset.UtcNow)
            .Where(a => a.ExDate > DateOnly.FromDateTime(positionOpenedAt.UtcDateTime))
            .OrderBy(static a => a.ExDate)
            .ToList();

        if (relevantActions.Count == 0)
        {
            return new PositionCorporateActionAdjustment(ticker, quantity, quantity, costBasis, costBasis, ActionCount: 0);
        }

        var adjustedQuantity = quantity;
        var adjustedCostBasis = costBasis;
        var adjustedTotalCostBasis = retainedTotalCostBasis;
        var appliedActions = 0;

        foreach (var action in relevantActions)
        {
            var eventType = CorporateActionEventTypes.Normalize(action.EventType);
            if (CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor) &&
                descriptor.AdjustmentBehavior == CorporateActionAdjustmentBehavior.PriceScaling &&
                action.SplitRatio.HasValue &&
                action.SplitRatio.Value != 0m)
            {
                var split = Actions.Split(adjustedQuantity, adjustedCostBasis, adjustedTotalCostBasis, action.SplitRatio.Value);
                adjustedQuantity = split.Quantity;
                adjustedCostBasis = split.UnitBasis;
                appliedActions++;
            }
            else if (eventType == CorporateActionEventTypes.MergerAbsorption &&
                     action.ExchangeRatio is > 0m)
            {
                adjustedQuantity *= action.ExchangeRatio.Value;
                // Preserve this compatibility adjuster's existing merger economics: its
                // unit basis remains unchanged while quantity follows the exchange ratio.
                adjustedTotalCostBasis *= action.ExchangeRatio.Value;
                appliedActions++;
            }
            else if (eventType == CorporateActionEventTypes.PrincipalPaydown &&
                     action.DistributionRatio is > 0m)
            {
                var heldFace = Math.Abs(adjustedQuantity);
                var positionId = DeriveCompatibilityPositionId(securityId.Value, ticker);
                var projection = _factorPaydownProjector.Project(new FactorPaydownProjectionRequest(
                    securityId.Value,
                    positionId,
                    PositionVersion: 1,
                    ExpectedPositionVersion: 1,
                    HeldFace: heldFace,
                    PriorFactor: 1m,
                    CurrentFactor: 1m - action.DistributionRatio.Value,
                    Currency: action.Currency ?? string.Empty,
                    EffectiveDate: action.ExDate,
                    OccurredAtUtc: new DateTimeOffset(action.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    SourceDomain: "SecurityMaster",
                    SourceEntityId: action.CorpActId.ToString("D"),
                    SourceContentHash: HashCorporateAction(action),
                    EvidenceLinks: [$"security-master://corporate-actions/{action.CorpActId:D}"]));
                if (projection.ProducesPostingCandidate && heldFace > 0m)
                {
                    var totalBasis = adjustedTotalCostBasis ?? heldFace * adjustedCostBasis;
                    var adjustedTotalBasis = Math.Max(0m, totalBasis - projection.PrincipalPaydown!.Value);
                    if (adjustedTotalCostBasis.HasValue)
                        adjustedTotalCostBasis = adjustedTotalBasis;
                    adjustedCostBasis = adjustedTotalBasis / heldFace;
                    appliedActions++;
                }
                else
                {
                    _logger.LogWarning(
                        "AdjustPositionAsync skipped principal paydown {CorporateActionId} for {Ticker}: {Issues}",
                        action.CorpActId,
                        ticker,
                        string.Join("; ", projection.Issues.Select(static issue => issue.Message)));
                }
            }
        }

        if (adjustedTotalCostBasis.HasValue && adjustedQuantity != 0m)
            adjustedCostBasis = adjustedTotalCostBasis.Value / Math.Abs(adjustedQuantity);

        _logger.LogInformation(
            "AdjustPositionAsync: applied {ActionCount} corporate action(s) to {Ticker} position; " +
            "quantity {OrigQty} → {AdjQty}, cost basis {OrigCb:F4} → {AdjCb:F4}",
            appliedActions, ticker, quantity, adjustedQuantity, costBasis, adjustedCostBasis);

        return new PositionCorporateActionAdjustment(
            ticker, quantity, adjustedQuantity, costBasis, adjustedCostBasis, appliedActions)
        {
            AdjustedTotalCostBasis = adjustedTotalCostBasis
        };
    }

    private static Guid DeriveCompatibilityPositionId(Guid securityId, string ticker)
        => new(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{securityId:N}:factor-position:{ticker.Trim().ToUpperInvariant()}")));

    private static string HashCorporateAction(CorporateActionDto action)
    {
        var source = string.Join(
            '|',
            action.CorpActId.ToString("N"),
            action.SecurityId.ToString("N"),
            action.EventType,
            action.ExDate.ToString("yyyy-MM-dd"),
            action.DistributionRatio?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            action.Currency ?? string.Empty,
            action.LifecycleState ?? string.Empty);
        return $"sha256:{Sha256Digest.ComputeUtf8(source)}";
    }
}

