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

/// <summary>A source that can also say which stored actions it left out on purpose, for the run's disclosure.</summary>
internal interface IDisclosingAssetEventSource : IBacktestAssetEventSource
{
    Task<StoredAssetEvents> LoadStoredAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct = default);
}

/// <summary>The events of a source, and one sentence for each stored symbol change that needed no event.</summary>
internal sealed record StoredAssetEvents(IReadOnlyList<AssetEvent> Events, IReadOnlyList<string> SymbolChangesNotReplayed)
{
    public static async Task<StoredAssetEvents> LoadAsync(
        IBacktestAssetEventSource source, IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct)
        => source is IDisclosingAssetEventSource disclosing
            ? await disclosing.LoadStoredAsync(symbols, from, through, ct).ConfigureAwait(false)
            : new(await source.GetAssetEventsAsync(symbols, from, through, ct).ConfigureAwait(false), []);
}

/// <summary>
/// Builds backtest asset events from confirmed Security Master corporate actions, so a raw-price
/// run does not depend on a hand-maintained event list.
/// </summary>
/// <remarks>
/// This adapter resolves the opening ticker through the host resolver, for hosts without an identity
/// query service. Both sources use the same economic rules and require raw prices. Successors require as-of Security Master data.
/// </remarks>
public sealed class SecurityMasterAssetEventSource : IDisclosingAssetEventSource
{
    private readonly ISecurityCorporateActionsQueryService _queryService;
    private readonly ISecurityResolver _resolver;
    private readonly ISecurityMasterQueryService? _master;
    private readonly ILogger<SecurityMasterAssetEventSource> _logger;

    public SecurityMasterAssetEventSource(
        ISecurityCorporateActionsQueryService queryService,
        ISecurityResolver resolver,
        ILogger<SecurityMasterAssetEventSource> logger)
        : this(queryService, resolver, logger, null)
    {
    }

    internal SecurityMasterAssetEventSource(
        ISecurityCorporateActionsQueryService queryService,
        ISecurityResolver resolver,
        ILogger<SecurityMasterAssetEventSource> logger,
        ISecurityMasterQueryService? master)
    {
        ArgumentNullException.ThrowIfNull(queryService);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(logger);

        _queryService = queryService;
        _resolver = resolver;
        _logger = logger;
        _master = master;
    }

    public Task<IReadOnlyList<AssetEvent>> LoadAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default)
        => GetAssetEventsAsync(symbols, from, to, ct);

    public async Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default)
        => (await LoadStoredAsync(symbols, from, to, ct).ConfigureAwait(false)).Events;

    Task<StoredAssetEvents> IDisclosingAssetEventSource.LoadStoredAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct)
        => LoadStoredAsync(symbols, from, through, ct);

    private Task<StoredAssetEvents> LoadStoredAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct)
        => SecurityMasterBacktestAssetEventSource.LoadResolvedAsync(
            symbols, from, through, (symbol, at, token) => ResolveAsync(symbol, at, through, token), _queryService, _master, ct);

    private async Task<Guid?> ResolveAsync(string symbol, DateTimeOffset at, DateOnly through, CancellationToken ct)
    {
        var id = await _resolver.ResolveAsync(
            new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, symbol, Provider: null, AsOfUtc: at),
            ct).ConfigureAwait(false);
        id ??= await SecurityReplayTerms.FindAssumedOwnerAsync(
            _resolver, symbol, new(new DateTimeOffset(through, TimeOnly.MaxValue, TimeSpan.Zero)), ct).ConfigureAwait(false);
        if (id is null)
            _logger.LogWarning("No Security Master record for {Symbol} at {AsOf}; no asset events were generated for it", symbol, at);
        return id;
    }
}
