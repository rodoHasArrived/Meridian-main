using Meridian.Contracts.SecurityMaster;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Application.Backfill;

/// <summary>
/// Supplies declarative instances with effective-dated provider identifiers recorded in Security
/// Master: the security is found by its canonical ticker, and its <see cref="SecurityIdentifierKind.ProviderSymbol"/>
/// identifiers whose provider is the instance or its connector become identifier windows.
/// </summary>
/// <remarks>
/// Reads only. When the ticker is not in Security Master, or names more than one security, no
/// windows are returned and the instance's own policy for unmapped symbols applies.
/// </remarks>
public sealed class SecurityMasterInstrumentWindowSource(ISecurityIdentityQueryService securities) : IDeclarativeInstrumentWindowSource
{
    private readonly ISecurityIdentityQueryService _securities = securities ?? throw new ArgumentNullException(nameof(securities));

    /// <inheritdoc />
    public string Name => DeclarativeInstrumentMap.SecurityMasterOrigin;

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeclarativeInstrumentWindow>> GetWindowsAsync(
        string canonicalSymbol, IReadOnlyCollection<string> providerKeys, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalSymbol);
        ArgumentNullException.ThrowIfNull(providerKeys);
        var security = await _securities.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, canonicalSymbol.Trim(), null, ct)
            .ConfigureAwait(false);
        return security is null
            ? []
            : DeclarativeInstrumentMap.FromSecurityMasterIdentifiers(canonicalSymbol.Trim(), security.Identifiers, providerKeys);
    }
}
