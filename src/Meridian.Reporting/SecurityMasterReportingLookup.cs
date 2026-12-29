using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Reporting;

/// <summary>
/// Shared, best-effort Security Master enrichment for reporting surfaces. Report generation and
/// NAV attribution both enrich ledger accounts by ticker and must degrade gracefully when the
/// Security Master is unavailable or has no match. This centralizes the "look up, swallow failure
/// into a debug log, continue" pattern so it is defined once instead of duplicated per service.
/// </summary>
internal static class SecurityMasterReportingLookup
{
    /// <summary>
    /// Resolves a security detail by ticker, returning <c>null</c> when the symbol is blank, no
    /// match exists, or the lookup fails (failures are logged at debug and swallowed).
    /// </summary>
    public static Task<SecurityDetailDto?> TryGetByTickerAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        string? symbol,
        CancellationToken ct)
        => TryGetByTickerAsync(securityMaster, log, symbol, asOfUtc: null, ct);

    /// <summary>
    /// Resolves a security detail by ticker at the requested transaction-time boundary.
    /// </summary>
    public static Task<SecurityDetailDto?> TryGetByTickerAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        string? symbol,
        DateTimeOffset? asOfUtc,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return Task.FromResult<SecurityDetailDto?>(null);
        }

        return SwallowAsync(
            log,
            symbol,
            ct,
            () => securityMaster.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                symbol,
                null,
                ct,
                asOfUtc));
    }

    /// <summary>
    /// Captures detail and economic terms from one point-in-time Security Master reference when
    /// the implementation supports governed reporting. Older implementations remain usable, but
    /// their current economic-definition lookup is explicitly marked as a legacy fallback.
    /// </summary>
    public static async Task<SecurityMasterReportingReference?> TryGetReportingReferenceByTickerAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        string? symbol,
        DateTimeOffset asOfUtc,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return null;
        }

        if (securityMaster is ISecurityMasterReportingQueryService pointInTimeQuery)
        {
            return await SwallowAsync(
                    log,
                    symbol,
                    ct,
                    () => pointInTimeQuery.GetReportingReferenceByIdentifierAsOfAsync(
                        SecurityIdentifierKind.Ticker,
                        symbol,
                        null,
                        asOfUtc,
                        ct))
                .ConfigureAwait(false);
        }

        var detail = await TryGetByTickerAsync(securityMaster, log, symbol, asOfUtc, ct)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return null;
        }

        var economicDefinition = await TryGetEconomicDefinitionAsync(
                securityMaster,
                log,
                detail.SecurityId,
                symbol,
                ct)
            .ConfigureAwait(false);

        return new SecurityMasterReportingReference(
            detail,
            economicDefinition,
            asOfUtc,
            SecurityMasterReportingResolutionMode.LegacyQueryFallback);
    }

    /// <summary>
    /// Resolves the security a ledger account posts to. An account keyed by SecurityId is read by that
    /// identity only: its ticker may since have been renamed or reused by another security, so a missing
    /// identity stays missing instead of being replaced by whatever holds the ticker now.
    /// </summary>
    public static Task<SecurityDetailDto?> TryGetForAccountAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        LedgerAccount account,
        CancellationToken ct)
        => account.SecurityId is { } securityId
            ? SwallowAsync(log, account.Symbol, ct, () => securityMaster.GetByIdAsync(securityId, ct))
            : TryGetByTickerAsync(securityMaster, log, account.Symbol, ct);

    /// <summary>The point-in-time reference for a ledger account, by the same identity rule.</summary>
    public static async Task<SecurityMasterReportingReference?> TryGetReportingReferenceForAccountAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        LedgerAccount account,
        DateTimeOffset asOfUtc,
        CancellationToken ct)
    {
        if (account.SecurityId is not { } securityId)
        {
            return await TryGetReportingReferenceByTickerAsync(securityMaster, log, account.Symbol?.Trim(), asOfUtc, ct)
                .ConfigureAwait(false);
        }

        if (securityMaster is ISecurityMasterReportingQueryService pointInTimeQuery)
        {
            return await SwallowAsync(log, account.Symbol, ct,
                () => pointInTimeQuery.GetReportingReferenceByIdAsOfAsync(securityId, asOfUtc, ct)).ConfigureAwait(false);
        }

        var detail = await SwallowAsync(log, account.Symbol, ct,
            () => securityMaster.GetByIdAsOfAsync(securityId, asOfUtc, ct)).ConfigureAwait(false);
        return detail is null
            ? null
            : new SecurityMasterReportingReference(
                detail,
                await TryGetEconomicDefinitionAsync(securityMaster, log, securityId, account.Symbol, ct).ConfigureAwait(false),
                asOfUtc,
                SecurityMasterReportingResolutionMode.LegacyQueryFallback);
    }

    /// <summary>
    /// Resolves a security's economic definition by id, swallowing failures into a debug log the
    /// same way the ticker lookup helper does.
    /// </summary>
    public static Task<SecurityEconomicDefinitionRecord?> TryGetEconomicDefinitionAsync(
        ISecurityMasterQueryService securityMaster,
        ILogger log,
        Guid securityId,
        string? symbol,
        CancellationToken ct)
        => SwallowAsync(
            log,
            symbol,
            ct,
            () => securityMaster.GetEconomicDefinitionByIdAsync(securityId, ct));

    private static async Task<T?> SwallowAsync<T>(
        ILogger log,
        string? symbol,
        CancellationToken ct,
        Func<Task<T?>> lookup)
        where T : class
    {
        try
        {
            return await lookup().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled report must not complete with this security treated as unknown.
            throw;
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Security Master lookup failed for symbol {Symbol}", symbol);
            return null;
        }
    }
}
