using System.Collections.Concurrent;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Trading;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Adapters;

internal sealed class PaperLotRefusalException(string message) : InvalidOperationException(message);

internal sealed class PaperTradingGatewayTradingParameters
{
    private const int MaxCachedSymbols = 1024;
    private const int MaxCacheableSymbolLength = 64;

    private readonly ILogger _logger;
    private readonly ISecurityTradingParametersQueryService? _securityMaster;
    private readonly ISecurityIdentityQueryService? _securityIdentity;
    private readonly ISecurityResolver? _resolver;
    private readonly LogLevel _lookupFailureLogLevel;
    private readonly ConcurrentDictionary<string, TradingParametersDto> _tradingParamsCache =
        new(StringComparer.OrdinalIgnoreCase);

    public PaperTradingGatewayTradingParameters(
        ILogger logger,
        ISecurityTradingParametersQueryService? securityMaster,
        LogLevel lookupFailureLogLevel,
        ISecurityIdentityQueryService? securityIdentity = null,
        ISecurityResolver? resolver = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _securityMaster = securityMaster;
        _securityIdentity = securityIdentity ?? securityMaster as ISecurityIdentityQueryService;
        _resolver = resolver ?? _securityIdentity as ISecurityResolver;
        _lookupFailureLogLevel = lookupFailureLogLevel;
    }

    public bool HasIdentityLookup => _securityIdentity is not null || _resolver is not null;

    public async Task<string?> ValidateLotSizeAsync(OrderRequest request, CancellationToken ct)
    {
        var tradingParams = await TryGetTradingParamsAsync(request.Symbol, ct, request.PaperConvention?.SecurityId).ConfigureAwait(false);
        if (tradingParams?.LotSize is not { } lotSize || lotSize <= 0m)
        {
            return null;
        }

        var absQty = Math.Abs(request.Quantity);
        return absQty % lotSize == 0m
            ? null
            : $"Order quantity {absQty} is not a valid multiple of the lot-size {lotSize} for {request.Symbol}.";
    }

    public async Task<decimal?> LotSizeAsync(string symbol, CancellationToken ct) =>
        (await TryGetTradingParamsAsync(symbol, ct).ConfigureAwait(false))?.LotSize;

    public async Task<decimal> ResolveFillPriceAsync(
        OrderRequest request, decimal price, PaperMarketObservation observation, CancellationToken ct)
    {
        var tradingParams = await TryGetTradingParamsAsync(request.Symbol, ct, request.PaperConvention?.SecurityId).ConfigureAwait(false);
        var bound = request.Type is OrderType.Limit or OrderType.StopLimit
            ? PriceConstraint.NewLimit(request.LimitPrice.GetValueOrDefault())
            : PriceConstraint.Market;
        var decision = FillPricing.Paper(request.Side == OrderSide.Buy, bound, price,
            tradingParams?.TickSize ?? 0m, observation.EnvelopeLow, observation.EnvelopeHigh);
        return decision.ExecutablePrice
            ?? throw new InvalidOperationException($"The matcher supplied an invalid paper fill ({decision.Issue}).");
    }

    public async Task<(string AssetClass, SecurityLotUnitKind UnitKind, decimal Multiplier, Guid SecurityId)?> ResolveLotConventionAsync(
        string symbol, CancellationToken ct)
    {
        var detail = await FindSecurityAsync(symbol, ct).ConfigureAwait(false);
        if (detail is null)
            return null;
        if (detail.Status != SecurityStatusDto.Active)
            throw new PaperLotRefusalException("The Security Master record is inactive or has an unsupported status.");
        if (!string.Equals(detail.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            throw new PaperLotRefusalException("Paper settlement requires USD. The security currency cannot be booked without FX conversion.");
        if (SecurityMasterGate.IsOccSymbol(symbol) && (!SecurityAssetClassCatalog.TryGet(detail.AssetClass, out var descriptor) || !descriptor.UsesOccOptionSymbols))
            throw new PaperLotRefusalException("The option symbol resolves to a different asset class. Review the listed contract.");
        var (unitKind, multiplier) = LotQuantity.UnitFor(detail.AssetClass, detail.AssetSpecificTerms);
        return (detail.AssetClass, unitKind, multiplier, detail.SecurityId);
    }

    private async Task<SecurityDetailDto?> FindSecurityAsync(string symbol, CancellationToken ct)
    {
        if (_resolver is null)
            return await FindBySymbolAsync(symbol, ct).ConfigureAwait(false);

        var result = await SecurityMasterGate.ResolveActiveSymbolAsync(_resolver, symbol, checkOccFirst: true, ct).ConfigureAwait(false);
        if (result.Status == SecurityResolutionStatus.NotFound)
            return null;
        if (result.Status != SecurityResolutionStatus.Resolved || result.SecurityId is not { } id || id == Guid.Empty)
            throw new PaperLotRefusalException("The Security Master ticker is ambiguous or inactive. Review the listing before trading.");
        var detail = _securityIdentity is ISecurityMasterQueryService master
            ? await master.GetByIdAsync(id, ct).ConfigureAwait(false)
            : await FindBySymbolAsync(symbol, ct).ConfigureAwait(false);
        if (detail is null || detail.SecurityId != id)
            throw new PaperLotRefusalException("The Security Master could not load the resolved security. Review the listing before trading.");
        return detail;
    }

    private async Task<SecurityDetailDto?> FindBySymbolAsync(string symbol, CancellationToken ct)
    {
        if (_securityIdentity is null)
            return null;
        if (SecurityMasterGate.IsOccSymbol(symbol))
        {
            var contract = await _securityIdentity.GetByIdentifierAsync(
                SecurityIdentifierKind.OccOptionSymbol, symbol, provider: null, ct).ConfigureAwait(false);
            if (contract is not null)
                return contract;
        }
        return await _securityIdentity.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, symbol, provider: null, ct).ConfigureAwait(false);
    }

    private async Task<TradingParametersDto?> TryGetTradingParamsAsync(string symbol, CancellationToken ct, Guid? admittedId = null)
    {
        if (_securityMaster is null || _securityIdentity is null)
        {
            return null;
        }

        var cacheKey = admittedId is { } id ? $"id:{id:D}" : NormalizeSymbolForCache(symbol);
        if (cacheKey is not null && _tradingParamsCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var securityId = admittedId ?? (await FindSecurityAsync(symbol, ct).ConfigureAwait(false))?.SecurityId;
            if (securityId is null)
                return null;

            var result = await _securityMaster.GetCurrentTradingParametersAsync(securityId.Value, ct).ConfigureAwait(false);

            TryCache(cacheKey, result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Log(
                _lookupFailureLogLevel,
                ex,
                "Paper trading gateway skipped trading-parameter lookup for {Symbol}; lot-size and tick-size checks skipped.",
                symbol);
            return null;
        }
    }

    private void TryCache(string? cacheKey, TradingParametersDto? tradingParameters)
    {
        if (cacheKey is null || tradingParameters is null || _tradingParamsCache.Count >= MaxCachedSymbols)
        {
            return;
        }

        _tradingParamsCache[cacheKey] = tradingParameters;
    }

    private static string? NormalizeSymbolForCache(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return null;
        }

        var normalized = symbol.Trim().ToUpperInvariant();
        return normalized.Length <= MaxCacheableSymbolLength ? normalized : null;
    }
}

internal static class PaperTradingGatewayScaffoldPricing
{
    public static decimal ResolveScaffoldMarketFillPrice(PaperTradingGatewayOptions? options)
    {
        var scaffoldPrice = (options ?? new PaperTradingGatewayOptions()).ScaffoldMarketFillPrice;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scaffoldPrice, nameof(options));
        return scaffoldPrice;
    }

    public static bool ResolveAllowScaffoldMarketFills(PaperTradingGatewayOptions? options)
        => (options ?? new PaperTradingGatewayOptions()).AllowScaffoldMarketFills;

    public static string BuildNoReferencePriceRejectReason(string symbol)
        => $"No live reference price is available for '{symbol}' and scaffold fill pricing is disabled. " +
           "Wire a live feed price source, submit the order with an explicit price, or opt in via " +
           $"'{PaperTradingGatewayOptions.SectionKey}:{nameof(PaperTradingGatewayOptions.AllowScaffoldMarketFills)}'.";

    public static void WarnIfFirstUse(
        ref int warningIssued,
        ILogger logger,
        decimal scaffoldMarketFillPrice,
        string gatewayDescription)
    {
        if (Interlocked.Exchange(ref warningIssued, 1) != 0)
        {
            return;
        }

        logger.LogWarning(
            "{GatewayDescription} is filling market-style orders at the scaffold notional price {ScaffoldPrice}. " +
            "No live feed price source is wired in, so paper P&L computed from these fills is not meaningful. " +
            "Tune via configuration section '{SectionKey}' or wire a live feed price source.",
            gatewayDescription,
            scaffoldMarketFillPrice,
            PaperTradingGatewayOptions.SectionKey);
    }
}
