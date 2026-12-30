using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Backfill;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Security-master-backed <see cref="IHistoricalSymbolTimelineResolver"/>: resolves the
/// requested symbol to a security (as-of the chunk date first, then as-of now, so both the
/// current and the retired ticker of a renamed security land on the same record), then picks
/// the ticker identifier whose validity interval covers the chunk date.
/// </summary>
public sealed class SecurityMasterHistoricalSymbolTimelineResolver : IHistoricalTickerWindowResolver
{
    private readonly Meridian.Contracts.SecurityMaster.ISecurityResolver _securityResolver;
    private readonly ISecurityMasterStore _store;
    private readonly ILogger<SecurityMasterHistoricalSymbolTimelineResolver> _logger;

    public SecurityMasterHistoricalSymbolTimelineResolver(
        Meridian.Contracts.SecurityMaster.ISecurityResolver securityResolver,
        ISecurityMasterStore store,
        ILogger<SecurityMasterHistoricalSymbolTimelineResolver> logger)
    {
        _securityResolver = securityResolver ?? throw new ArgumentNullException(nameof(securityResolver));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<string> ResolveTickerForDateAsync(string symbol, DateOnly date, CancellationToken ct = default)
        => (await ResolveWindowCoreAsync(symbol, date, date, allowMissingHistory: true, ct).ConfigureAwait(false))?.Ticker ?? symbol;

    public Task<BackfillTickerWindow?> ResolveWindowAsync(string symbol, DateOnly date, DateOnly through, CancellationToken ct = default)
        => ResolveWindowCoreAsync(symbol, date, through, allowMissingHistory: false, ct);

    private async Task<BackfillTickerWindow?> ResolveWindowCoreAsync(
        string symbol, DateOnly date, DateOnly through, bool allowMissingHistory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return null;
        }

        var normalized = symbol.Trim().ToUpperInvariant();
        var asOf = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var end = new DateTimeOffset(through.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var owners = await _store.FindTickerOwnersAsync(normalized, asOf, end, ct).ConfigureAwait(false);
        if (owners?.Select(owner => owner.SecurityId).Distinct().Count() > 1)
            throw new InvalidOperationException($"Ambiguous ticker ownership for {normalized} during {date} to {through}.");

        var securityId = await _securityResolver
                .ResolveAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, normalized, null, asOf), ct)
                .ConfigureAwait(false)
            ?? await _securityResolver
                .ResolveAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, normalized, null, DateTimeOffset.UtcNow), ct)
                .ConfigureAwait(false);
        if (securityId is null && owners is { Count: > 0 })
            securityId = owners[0].SecurityId;
        if (securityId is null)
            return null;
        if (owners?.Any(owner => owner.SecurityId != securityId) == true)
            throw new InvalidOperationException($"Conflicting ticker ownership for {normalized}.");

        var projection = await _store.GetProjectionAsync(securityId.Value, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The security for {normalized} is unavailable.");
        var windows = projection.Identifiers.Where(i => i.Kind == SecurityIdentifierKind.Ticker
            && i.ValidFrom <= end && (i.ValidTo is null || i.ValidTo > asOf)).ToArray();
        // A point lookup passes through an unmapped date. Acquisition still requires full coverage.
        if (allowMissingHistory && windows.Length == 0)
            return null;
        if (windows.Length != 1 || windows[0].ValidFrom > asOf || windows[0].ValidTo <= end
            || string.IsNullOrWhiteSpace(windows[0].Value))
            throw new InvalidOperationException($"No single unambiguous ticker window covers {normalized} during {date} to {through}.");

        var selected = windows[0];
        var ticker = selected.Value.Trim().ToUpperInvariant();
        if (ticker != normalized)
        {
            var historicalOwners = await _store.FindTickerOwnersAsync(ticker, asOf, end, ct).ConfigureAwait(false);
            if (historicalOwners?.Any(owner => owner.SecurityId != securityId) == true)
                throw new InvalidOperationException($"Ambiguous historical ticker ownership for {ticker}.");
            _logger.LogInformation("Backfill starting {Date} for {Symbol} resolves to {Ticker}", date, normalized, ticker);
        }
        return new(securityId.Value, projection.Version, ticker, selected.ValidFrom, selected.ValidTo);
    }
}
