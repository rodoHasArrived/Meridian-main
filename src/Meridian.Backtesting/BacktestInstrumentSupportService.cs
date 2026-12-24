using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Logging;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting;

/// <summary>
/// Answers "can this be backtested?" for symbols, by reading what each one is from the Security
/// Master and applying <see cref="BacktestInstrumentSupport"/>, the rule the engine refuses through.
/// Read-only: it starts no run and reads no market data.
/// </summary>
public sealed class BacktestInstrumentSupportService(
    ISecurityIdentityQueryService? identities = null,
    ISecurityMasterQueryService? securityMaster = null,
    TimeProvider? timeProvider = null,
    ILogger<BacktestInstrumentSupportService>? logger = null)
{
    /// <summary>Most symbols one report assesses.</summary>
    public const int MaxSymbols = 50;

    private readonly ISecurityIdentityQueryService? _identities = identities ?? securityMaster;

    /// <summary>False when no Security Master is configured, or it reports itself unavailable.</summary>
    public bool IsSecurityMasterAvailable =>
        _identities is not null and not ISecurityMasterRuntimeStatus { IsAvailable: false }
        && securityMaster is not ISecurityMasterRuntimeStatus { IsAvailable: false };

    /// <summary>Assesses the symbols and lists every asset class. <paramref name="asOf"/> defaults to now.</summary>
    public async Task<BacktestInstrumentSupportReportDto> ReportAsync(
        IReadOnlyList<string>? symbols, DateTimeOffset? asOf = null, CancellationToken ct = default)
    {
        var at = asOf ?? (timeProvider ?? TimeProvider.System).GetUtcNow();
        return new BacktestInstrumentSupportReportDto(
            at,
            await AssessAsync(symbols ?? [], at, ct).ConfigureAwait(false),
            BacktestInstrumentSupport.DescribeAssetClasses(),
            BacktestInstrumentSupport.Limitations);
    }

    /// <summary>
    /// Assesses each distinct symbol as of <paramref name="asOf"/>, in the order given. A lookup that
    /// fails makes that symbol unknown rather than supported, and does not stop the others.
    /// With <paramref name="window"/>, it also applies the ownership and recording rules of a replay of
    /// that window.
    /// </summary>
    public async Task<IReadOnlyList<BacktestSymbolSupportDto>> AssessAsync(
        IEnumerable<string> symbols, DateTimeOffset asOf, CancellationToken ct = default,
        ReplaySupportWindow? window = null)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var results = new List<BacktestSymbolSupportDto>();
        foreach (var symbol in Normalize(symbols))
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await AssessAsync(symbol, asOf, window, ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>Trims, upper-cases and de-duplicates symbols, dropping blanks and keeping order.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> symbols) =>
    [
        .. symbols
            .Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(static symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
    ];

    private async Task<BacktestSymbolSupportDto> AssessAsync(
        string symbol, DateTimeOffset asOf, ReplaySupportWindow? window, CancellationToken ct)
    {
        if (!IsSecurityMasterAvailable)
            return Unreadable(symbol);

        SecurityDetailDto? detail;
        ReplayTermsRecordedLater? recordedLater = null;
        try
        {
            detail = await _identities!
                .GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, provider: null, ct, asOf)
                .ConfigureAwait(false);
            // The engine's order: who carried the ticker, then what the only owner was on the date.
            var owners = window is not null || detail is null
                ? await _identities.FindTickerOwnersAsync(symbol, window?.From ?? asOf, window?.Through ?? asOf, ct).ConfigureAwait(false)
                : null;
            if (window is not null && owners is { Count: > 1 })
                return Refused(symbol, null, "The ticker belonged to more than one security in this period. Split the replay by security.");
            if (window is not null && owners is not null && detail is not null && !owners.Any(owner => owner.SecurityId == detail.SecurityId))
                return Refused(symbol, detail.SecurityId, "The security it names now did not carry the ticker in this period. Check the identifier dates.");
            if (detail is null && owners is [var sole])
            {
                var appliedOn = new AppliedOn(asOf);
                if (window is { RequireTermsRecordedByEnd: true })
                    return Refused(symbol, sole.SecurityId, SecurityReplayTerms.NotRecordedReason(symbol, sole.SecurityId, appliedOn));
                var applied = await SecurityReplayTerms.ReadAsync(_identities, sole.SecurityId, appliedOn, KnownOn.Now(timeProvider), ct, securityMaster)
                    .ConfigureAwait(false);
                if (applied is not [.., var terms])
                    return Refused(symbol, sole.SecurityId, SecurityReplayTerms.NoTermsReason(symbol, sole.SecurityId, appliedOn));
                detail = terms.Security;
                recordedLater = new(terms.Basis, terms.AppliesFrom, terms.RecordedAt);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Backtest support for {Symbol} is unknown: the Security Master lookup failed.", LogSanitizer.Sanitize(symbol));
            return Unreadable(symbol);
        }

        if (detail is null)
            return new BacktestSymbolSupportDto(symbol, BacktestSymbolResolution.NotFound, BacktestInstrumentSupport.ForUnregisteredSymbol());

        var active = detail.Status == SecurityStatusDto.Active;
        return new BacktestSymbolSupportDto(
            symbol,
            BacktestSymbolResolution.Resolved,
            BacktestInstrumentSupport.ForSecurity(detail.AssetClass, detail.AssetSpecificTerms, detail.Currency, active),
            detail.SecurityId,
            detail.DisplayName,
            detail.AssetClass,
            detail.Currency,
            IsInactive: !active)
        {
            TermsRecordedLater = recordedLater
        };
    }

    private static BacktestSymbolSupportDto Refused(string symbol, Guid? securityId, string reason) =>
        new(symbol, BacktestSymbolResolution.Resolved, BacktestInstrumentSupport.ForRefusedSymbol(reason), securityId);

    private static BacktestSymbolSupportDto Unreadable(string symbol) =>
        new(symbol, BacktestSymbolResolution.Unavailable, BacktestInstrumentSupport.ForUnreadableSymbol());
}

/// <summary>The replay a support check is for.</summary>
public sealed record ReplaySupportWindow(DateTimeOffset From, DateTimeOffset Through, bool RequireTermsRecordedByEnd = false);
