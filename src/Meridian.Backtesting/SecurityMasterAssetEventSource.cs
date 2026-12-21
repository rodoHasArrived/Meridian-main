using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting;

/// <summary>
/// Supplies portfolio asset events (dividends, splits) for a backtest universe.
/// </summary>
public interface IBacktestAssetEventSource
{
    /// <summary>
    /// Returns the asset events effective within <paramref name="from"/>..<paramref name="to"/>
    /// (inclusive) for <paramref name="symbols"/>, ordered by effective time.
    /// </summary>
    Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
        IReadOnlyCollection<string> symbols,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default) => LoadAsync(symbols, from, to, ct);

    /// <summary>
    /// Compatibility entry point for sources implementing the original automatic-replay contract.
    /// The engine calls GetAssetEventsAsync, which forwards to an existing LoadAsync implementation.
    /// A source implementing neither entry point fails explicitly rather than recursing.
    /// </summary>
    Task<IReadOnlyList<AssetEvent>> LoadAsync(
        IReadOnlyCollection<string> symbols,
        DateOnly from,
        DateOnly through,
        CancellationToken ct = default)
        => throw new NotSupportedException("The corporate-action source must implement an asset-event loading entry point.");
}

/// <summary>
/// Builds backtest asset events from confirmed Security Master corporate actions, so a raw-price
/// run does not depend on a hand-maintained event list.
/// </summary>
/// <remarks>
/// Adapts the ticker resolver to the same replay policy as the identity-query source.
/// </remarks>
public sealed class SecurityMasterAssetEventSource : IBacktestAssetEventSource
{
    private readonly ISecurityCorporateActionsQueryService _queryService;
    private readonly ISecurityResolver _resolver;
    private readonly ILogger<SecurityMasterAssetEventSource> _logger;
    private readonly ISecurityMasterQueryService? _successors;

    public SecurityMasterAssetEventSource(
        ISecurityCorporateActionsQueryService queryService,
        ISecurityResolver resolver,
        ILogger<SecurityMasterAssetEventSource> logger)
        : this(queryService, resolver, logger, queryService as ISecurityMasterQueryService)
    {
    }

    internal SecurityMasterAssetEventSource(
        ISecurityCorporateActionsQueryService queryService,
        ISecurityResolver resolver,
        ILogger<SecurityMasterAssetEventSource> logger,
        ISecurityMasterQueryService? successors)
    {
        ArgumentNullException.ThrowIfNull(queryService);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(logger);

        _queryService = queryService;
        _resolver = resolver;
        _logger = logger;
        _successors = successors;
    }

    public Task<IReadOnlyList<AssetEvent>> LoadAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default)
        => GetAssetEventsAsync(symbols, from, to, ct);

    public Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default)
        => SecurityMasterBacktestAssetEventSource.LoadCoreAsync(
            symbols, from, to, ResolveAsync, _queryService, _successors, ct);

    private async Task<Guid?> ResolveAsync(string symbol, DateTimeOffset at, CancellationToken ct)
    {
        var securityId = await _resolver.ResolveAsync(
            new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, symbol, Provider: null, AsOfUtc: at), ct)
            .ConfigureAwait(false);
        if (securityId is null)
            _logger.LogWarning("No Security Master record for {Symbol}; no asset events were generated for it", symbol);
        return securityId;
    }
}
