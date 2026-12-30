using System.Collections.Concurrent;
using Meridian.Core.Config;
using Meridian.Contracts.Coordination;
using Meridian.Core.Logging;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Collectors;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Serilog;

namespace Meridian.Application.Subscriptions;

/// <summary>
/// Applies AppConfig symbol changes at runtime (hot reload).
/// Responsible for:
/// - registering symbols with collectors (domain)
/// - subscribing/unsubscribing market depth (infrastructure) via IMarketDataClient
/// - tracking option contract subscriptions for equity and index options
/// </summary>
public sealed class SubscriptionOrchestrator
{
    private readonly MarketDepthCollector _depthCollector;
    private readonly TradeDataCollector _tradeCollector;
    private readonly OptionDataCollector? _optionCollector;
    private readonly IMarketDataClient _ib;
    private readonly string _providerId;
    private readonly ISubscriptionOwnershipService? _ownershipService;
    private readonly ISecurityMasterQueryService? _securityMasterQuery;
    private readonly ILogger _log;
    private readonly DataFreshnessSlaMonitor? _freshness;
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    // symbol -> subscription id
    private readonly ConcurrentDictionary<string, int> _tradeSubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _depthSubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _optionSubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SymbolConfig> _lastConfig = new(StringComparer.OrdinalIgnoreCase);
    private StreamSettings? _initialSettings;

    // Keep only the non-secret settings that determine the collection endpoint
    // and its channels. Reapplying symbols cannot replace the running client.
    private sealed record StreamSettings(DataSourceKind Source, string? Feed = null, string? CryptoFeed = null,
        bool Sandbox = false, bool Delayed = false, bool Trades = true, bool Quotes = false, bool Bars = false)
    {
        public static StreamSettings From(AppConfig config) => config.DataSource switch
        {
            DataSourceKind.Alpaca => new(config.DataSource, Normalize(config.Alpaca?.Feed ?? "iex"),
                Normalize(config.Alpaca?.CryptoFeed ?? "us"), Sandbox: config.Alpaca?.UseSandbox == true,
                Quotes: config.Alpaca?.SubscribeQuotes == true, Bars: config.Alpaca?.SubscribeBars == true),
            DataSourceKind.Polygon => new(config.DataSource, Normalize(config.Polygon?.Feed ?? "stocks"),
                Delayed: config.Polygon?.UseDelayed == true, Trades: config.Polygon?.SubscribeTrades ?? true,
                Quotes: config.Polygon?.SubscribeQuotes == true, Bars: config.Polygon?.SubscribeAggregates == true),
            _ => new(config.DataSource)
        };

        private static string Normalize(string value) => value.Trim().ToLowerInvariant();
    }

    public SubscriptionOrchestrator(
        MarketDepthCollector depthCollector,
        TradeDataCollector tradeCollector,
        IMarketDataClient ibClient,
        string providerId,
        ISubscriptionOwnershipService? ownershipService = null,
        ILogger? log = null,
        OptionDataCollector? optionCollector = null,
        ISecurityMasterQueryService? securityMasterQuery = null,
        DataFreshnessSlaMonitor? freshness = null)
    {
        _depthCollector = depthCollector ?? throw new ArgumentNullException(nameof(depthCollector));
        _tradeCollector = tradeCollector ?? throw new ArgumentNullException(nameof(tradeCollector));
        _ib = ibClient ?? throw new ArgumentNullException(nameof(ibClient));
        _providerId = string.IsNullOrWhiteSpace(providerId) ? "unknown" : providerId.Trim();
        _ownershipService = ownershipService;
        _log = log ?? LoggingSetup.ForContext<SubscriptionOrchestrator>();
        _optionCollector = optionCollector;
        _securityMasterQuery = securityMasterQuery;
        _freshness = freshness;

        if (_optionCollector is not null)
            _log.Information("OptionDataCollector available; option data will be collected by the option collector, while subscriptions remain managed by SubscriptionOrchestrator");
    }

    public IReadOnlyDictionary<string, int> DepthSubscriptions => _depthSubs;
    public IReadOnlyDictionary<string, int> TradeSubscriptions => _tradeSubs;
    public IReadOnlyDictionary<string, int> OptionSubscriptions => _optionSubs;

    /// <summary>
    /// Gets the total number of active subscriptions (trades + depth + options).
    /// </summary>
    public int ActiveSubscriptionCount => _tradeSubs.Count + _depthSubs.Count(p => p.Value > 0) + _optionSubs.Count;

    /// <summary>
    /// Returns true if the given symbol config represents an option contract.
    /// </summary>
    public static bool IsOptionSymbol(SymbolConfig sc) =>
        string.Equals(sc.SecurityType, "OPT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(sc.SecurityType, "IND_OPT", StringComparison.OrdinalIgnoreCase)
        || sc.InstrumentType is InstrumentType.EquityOption or InstrumentType.IndexOption;

    public async Task ApplyAsync(AppConfig cfg, CancellationToken ct = default)
    {
        if (cfg is null)
            throw new ArgumentNullException(nameof(cfg));

        await _applyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var desired = new Dictionary<string, SymbolConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (var configuredSymbol in cfg.Symbols ?? Array.Empty<SymbolConfig>())
            {
                if (string.IsNullOrWhiteSpace(configuredSymbol.Symbol))
                    continue;

                var symbol = configuredSymbol.Symbol.Trim();
                // Keep the first declaration, including its collection and contract settings.
                // Normalize the provider payload as well as the dictionary key.
                if (!desired.TryAdd(symbol, configuredSymbol with { Symbol = symbol }))
                    _log.Warning("Ignoring duplicate subscription configuration for {Symbol}; the first declaration is used", symbol);
            }

            // Asset-specific sockets are built at startup. A reload must not drop
            // the working subscriptions before discovering that it needs a new socket.
            if (_ib is ISubscriptionRoute route)
            {
                var settings = StreamSettings.From(cfg);
                var changed = _initialSettings is not null && _initialSettings != settings;
                if (desired.Values.Any(s => (s.SubscribeTrades || s.SubscribeDepth) &&
                        (changed || !route.CanServeSubscription(s))))
                    throw new InvalidOperationException(
                        "The active stream cannot serve the requested configuration. Check asset types and restart to change feeds or channels.");
                _initialSettings ??= settings;
            }

            // Unsubscribe removed symbols
            var allKeys = desired.Keys
                .Concat(_depthSubs.Keys)
                .Concat(_tradeSubs.Keys)
                .Concat(_optionSubs.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var existing in allKeys)
            {
                if (!desired.TryGetValue(existing, out var requested) ||
                    _lastConfig.TryGetValue(existing, out var prior) &&
                    (prior.InstrumentType != requested.InstrumentType ||
                     !string.Equals(prior.SecurityType, requested.SecurityType, StringComparison.OrdinalIgnoreCase)))
                {
                    await RemoveRequestAsync("depth", existing, _depthSubs).ConfigureAwait(false);
                    await RemoveRequestAsync("trades", existing, _tradeSubs).ConfigureAwait(false);
                    await RemoveRequestAsync("options", existing, _optionSubs).ConfigureAwait(false);
                    _log.Information("Unsubscribed {Symbol} (removed or instrument changed)", existing);
                }
            }

            // Keep attempts separate from successful IDs: a provider can return zero or a
            // negative ID without throwing, and the next Apply must still retry that request.
            var locallyAttemptedSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Apply desired set
            // Some providers use the depth method for best quotes. An explicit level-one
            // product never fills a level-two collector. Keep legacy untyped clients compatible.
            var capabilities = _ib.ProviderCapabilities;
            var bestQuotesOnly = capabilities is { SupportsMarketDepth: false } &&
                capabilities.DeclaredMarketDataCapabilities?.Any(p => p.Capability == MarketDataCapabilityKind.Level1Snapshot) == true;
            foreach (var kvp in desired)
            {
                var symbol = kvp.Key;
                var sc = kvp.Value;
                _lastConfig.TryGetValue(symbol, out var previous);

                // Security Master validation for new subscriptions: surface mismatches early
                // rather than silently subscribing to unknown or inactive symbols.
                if (previous is null && _securityMasterQuery is not null)
                {
                    await ValidateSymbolInSecurityMasterAsync(symbol, ct).ConfigureAwait(false);
                }

                var isOption = IsOptionSymbol(sc);

                if (previous is null)
                {
                    if (isOption)
                    {
                        _log.Information(
                            "Subscribing option {Symbol}: type={InstrumentType}, strike={Strike}, right={Right}, expiry={Expiry}",
                            symbol, sc.InstrumentType, sc.Strike, sc.Right, sc.LastTradeDateOrContractMonth);
                    }
                    else
                    {
                        _log.Information("Subscribing {Symbol}: trades={Trades}, depth={Depth}, levels={Levels}",
                            symbol, sc.SubscribeTrades, sc.SubscribeDepth, sc.DepthLevels);
                    }
                }
                else if (HasChanged(previous, sc))
                {
                    _log.Information(
                        "Updating {Symbol} subscription: trades {PrevTrades}->{Trades}, depth {PrevDepth}->{Depth}, levels {PrevLevels}->{Levels}",
                        symbol,
                        previous.SubscribeTrades,
                        sc.SubscribeTrades,
                        previous.SubscribeDepth,
                        sc.SubscribeDepth,
                        previous.DepthLevels,
                        sc.DepthLevels);
                }

                // Only explicit option BBO products may use this provider method.
                // Never request an L2 book merely because an option was selected.
                var allowQuote = !isOption || capabilities?.DeclaredMarketDataCapabilities?.Any(
                    product => product.Capability == MarketDataCapabilityKind.Level1Snapshot &&
                        product.AssetClasses.Contains(nameof(MarketDataAssetClass.Options))) == true;
                if (await ApplyProductsAsync(sc, isOption, sc.SubscribeDepth && allowQuote,
                        !isOption && !bestQuotesOnly, ct).ConfigureAwait(false))
                    locallyAttemptedSymbols.Add(symbol);
            }

            // Scope freshness to subscriptions owned or attempted by this process. Failed
            // attempts, including nonpositive IDs, must still age into violations; another
            // owner's subscriptions and deliberately disabled symbols must not page here.
            // A configured liquidity profile sets the symbol's freshness threshold, so a thinly
            // traded instrument such as a preferred series is not paged on the liquid default.
            _freshness?.SynchronizeSymbols(
                desired.Values
                    .Where(s => (s.SubscribeTrades || s.SubscribeDepth) &&
                        (locallyAttemptedSymbols.Contains(s.Symbol.Trim()) || _tradeSubs.ContainsKey(s.Symbol.Trim()) ||
                            _depthSubs.ContainsKey(s.Symbol.Trim()) || _optionSubs.ContainsKey(s.Symbol.Trim())))
                    .Select(s => s.Symbol.Trim()),
                desired.Values
                    .Where(s => s.LiquidityProfile.HasValue)
                    .ToDictionary(s => s.Symbol.Trim(), s => s.LiquidityProfile!.Value, StringComparer.OrdinalIgnoreCase));

            _lastConfig.Clear();
            foreach (var kvp in desired)
            {
                _lastConfig[kvp.Key] = kvp.Value;
            }
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// Re-requests market depth for one symbol whose book went stale: cancels the current provider
    /// depth request, clears the collector's book and stale flag, and subscribes again with the
    /// symbol's last applied configuration, so the provider replays a full book from empty.
    /// <see cref="ApplyAsync"/> cannot do this: with an unchanged configuration it keeps the
    /// existing request and never resets the book.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when depth was re-requested; <see langword="false"/> when this
    /// process holds no depth request for the symbol (not configured for depth, an option, or
    /// owned by another instance), in which case nothing is changed.
    /// </returns>
    /// <exception cref="InvalidOperationException">The provider refused the new depth request.</exception>
    public async Task<bool> ResubscribeDepthAsync(string symbol, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return false;

        symbol = symbol.Trim();
        await _applyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_lastConfig.TryGetValue(symbol, out var sc)
                || !sc.SubscribeDepth
                || IsOptionSymbol(sc)
                || !_depthCollector.IsSubscribed(symbol)
                || !_depthSubs.TryGetValue(symbol, out var currentId))
            {
                return false;
            }

            if (currentId > 0)
                _ib.UnsubscribeMarketDepth(currentId);
            // A cancelled replacement must not point at the old, already cancelled request.
            _depthSubs[symbol] = -1;

            // Reset after the cancel so the replayed book starts from empty and the stale flag clears.
            _depthCollector.ResetSymbolStream(symbol);

            int newId;
            try
            {
                newId = _ib.SubscribeMarketDepth(sc);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep the symbol owned with a failed marker so the next attempt retries it.
                _depthSubs[symbol] = -1;
                throw new InvalidOperationException($"Market depth resubscription for '{symbol}' failed.", ex);
            }

            _depthSubs[symbol] = newId > 0 ? newId : -1;
            if (newId <= 0)
                throw new InvalidOperationException($"Provider returned no market depth subscription for '{symbol}'.");

            _log.Information("Re-requested market depth for {Symbol} after a depth integrity failure", symbol);
            return true;
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private async Task<bool> ApplyProductsAsync(SymbolConfig config, bool isOption, bool quotes, bool trackBook, CancellationToken ct)
    {
        var symbol = config.Symbol;
        var trades = isOption ? _optionSubs : _tradeSubs;
        // Only serialize the initial pair of requests. Otherwise two instances can each
        // win a different product while acquiring the same free symbol. Keep the existing
        // product leases so an independently owned or declined channel never blocks the other.
        var pair = _ownershipService is not null && quotes && config.SubscribeTrades &&
            !_depthSubs.ContainsKey(symbol) && !trades.ContainsKey(symbol);
        if (pair && !(await TryAcquireOwnershipAsync("pair", symbol, ct).ConfigureAwait(false)).Acquired)
            return false;
        try
        {
            if (quotes && trackBook)
                _depthCollector.RegisterSubscription(symbol);
            var requestedQuote = await ApplyRequestAsync(config, "depth", _depthSubs, quotes, ct).ConfigureAwait(false);
            var requestedTrade = await ApplyRequestAsync(config, isOption ? "options" : "trades", trades,
                config.SubscribeTrades, ct).ConfigureAwait(false);
            return requestedQuote || requestedTrade;
        }
        finally
        {
            if (!_depthSubs.ContainsKey(symbol) || !trackBook)
                _depthCollector.UnregisterSubscription(symbol);
            if (pair)
                await ReleaseOwnershipAsync("pair", symbol, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RemoveRequestAsync(string kind, string symbol, ConcurrentDictionary<string, int> subscriptions)
    {
        if (!subscriptions.TryGetValue(symbol, out var id))
            return;

        // Apply and depth recovery share the gate. Keep the handle, book and lease intact
        // if the provider throws so a retry can still cancel the original request.
        if (id > 0)
        {
            if (kind == "depth")
                _ib.UnsubscribeMarketDepth(id);
            else
                _ib.UnsubscribeTrades(id);
        }

        subscriptions.TryRemove(symbol, out _);
        if (kind == "depth")
            _depthCollector.UnregisterSubscription(symbol);
        await ReleaseOwnershipAsync(kind, symbol, CancellationToken.None).ConfigureAwait(false);
    }

    // Each product owns its lease. A missing trade lease cannot suppress a quote
    // request or vice versa. A declined local ID must not block the next Apply.
    private async Task<bool> ApplyRequestAsync(SymbolConfig config, string kind,
        ConcurrentDictionary<string, int> subscriptions, bool enabled, CancellationToken ct)
    {
        var symbol = config.Symbol;
        if (!enabled)
        {
            await RemoveRequestAsync(kind, symbol, subscriptions).ConfigureAwait(false);
            return false;
        }
        var retry = subscriptions.TryGetValue(symbol, out var current);
        if (retry && current > 0)
            return false;
        // A failed depth recovery holds a lease but has no live handle. Refresh
        // ownership before retrying it, even if no more book events can arrive.
        var ownership = await TryAcquireOwnershipAsync(kind, symbol, ct).ConfigureAwait(false);
        if (retry)
            subscriptions.TryRemove(symbol, out _);
        if (!ownership.Acquired)
            return false;
        try
        {
            var id = kind == "depth" ? _ib.SubscribeMarketDepth(config) : _ib.SubscribeTrades(config);
            if (id > 0)
            {
                subscriptions[symbol] = id;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Failed to subscribe {Kind} for {Symbol}. Provider may be unavailable.", kind, symbol);
        }
        finally
        {
            if (!subscriptions.ContainsKey(symbol))
                await ReleaseOwnershipAsync(kind, symbol, CancellationToken.None).ConfigureAwait(false);
        }
        return true;
    }

    private async Task<LeaseAcquireResult> TryAcquireOwnershipAsync(string kind, string symbol, CancellationToken ct)
    {
        if (_ownershipService is null)
            return new LeaseAcquireResult(true, false, null, null, null, null);

        var result = await _ownershipService.TryAcquireAsync(_providerId, kind, symbol, ct).ConfigureAwait(false);
        if (!result.Acquired)
        {
            _log.Information(
                "Skipped subscribing {Kind} for {Symbol} because lease is owned by {Owner} until {Expiry}",
                kind,
                symbol,
                result.CurrentOwner,
                result.CurrentExpiryUtc);
        }

        return result;
    }

    private Task ReleaseOwnershipAsync(string kind, string symbol, CancellationToken ct)
    {
        if (_ownershipService is null)
            return Task.CompletedTask;

        return _ownershipService.ReleaseAsync(_providerId, kind, symbol, ct);
    }

    private static bool HasChanged(SymbolConfig previous, SymbolConfig current)
    {
        return previous.SubscribeTrades != current.SubscribeTrades
               || previous.SubscribeDepth != current.SubscribeDepth
               || previous.DepthLevels != current.DepthLevels
               || !string.Equals(previous.Exchange, current.Exchange, StringComparison.OrdinalIgnoreCase)
               || !string.Equals(previous.LocalSymbol, current.LocalSymbol, StringComparison.OrdinalIgnoreCase)
               || !string.Equals(previous.PrimaryExchange, current.PrimaryExchange, StringComparison.OrdinalIgnoreCase)
               || previous.Strike != current.Strike
               || previous.Right != current.Right
               || previous.LastTradeDateOrContractMonth != current.LastTradeDateOrContractMonth;
    }

    /// <summary>
    /// Checks whether <paramref name="symbol"/> is known and active in the Security Master.
    /// Emits a structured warning when the symbol is absent or inactive so operators can
    /// fix their subscription list before collecting bad data, without blocking the subscription.
    /// </summary>
    private async Task ValidateSymbolInSecurityMasterAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var detail = await _securityMasterQuery!.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker, symbol, provider: null, ct).ConfigureAwait(false);

            if (detail is null)
            {
                _log.Warning(
                    "Symbol {Symbol} is not registered in the Security Master. " +
                    "Subscription will proceed but enrichment and validation will be unavailable. " +
                    "Import the security via POST /api/security-master/import to resolve this.",
                    symbol);
            }
            else if (detail.Status == SecurityStatusDto.Inactive)
            {
                _log.Warning(
                    "Symbol {Symbol} (SecurityId={SecurityId}) is marked Inactive in the Security Master. " +
                    "Subscription will proceed but the symbol may represent a delisted or renamed instrument.",
                    symbol, detail.SecurityId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort only — never block a subscription on a Security Master outage.
            _log.Debug(ex, "Security Master validation for {Symbol} failed; proceeding with subscription.", symbol);
        }
    }
}
