using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// Presents one declarative provider instance's corporate-action capability through the shared
/// <see cref="ICorporateActionProvider"/> contract, so Security Master ingest consumes a
/// configuration-only provider without provider-specific code.
/// </summary>
/// <remarks>
/// The instance is resolved when a fetch starts, not when this adapter is constructed: the host
/// activates declarative instances with the rest of its historical providers. An instance that is
/// registered but not activated (for example its secret is missing) answers with an explicit
/// <c>instance-not-activated</c> failure instead of an empty, apparently complete history.
/// </remarks>
public sealed class DeclarativeCorporateActionProvider : ICorporateActionProvider
{
    private readonly Func<DeclarativeHistoricalDataProvider?> _resolve;

    /// <param name="instanceId">Provider-instance identity; also the source of every observation.</param>
    /// <param name="upstreamLineage">Upstream source the instance redistributes.</param>
    /// <param name="resolve">Returns the activated instance, or null when it is not active.</param>
    public DeclarativeCorporateActionProvider(string instanceId, string upstreamLineage, Func<DeclarativeHistoricalDataProvider?> resolve)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamLineage);
        ProviderId = instanceId;
        UpstreamLineage = upstreamLineage;
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
    }

    /// <inheritdoc />
    public string ProviderId { get; }

    /// <inheritdoc />
    public string? UpstreamLineage { get; }

    /// <summary>A definition cannot certify itself as acceptance-grade evidence.</summary>
    public CorporateActionProviderReleaseStatusDto ReleaseStatus => CorporateActionProviderReleaseStatusDto.ReviewOnly;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(string ticker, Guid securityId, CancellationToken ct = default)
        => (await FetchWithOutcomeAsync(ticker, securityId, ct).ConfigureAwait(false)).Observations;

    /// <inheritdoc />
    public Task<CorporateActionFetchResult> FetchWithOutcomeAsync(string ticker, Guid securityId, CancellationToken ct = default)
    {
        var instance = _resolve();
        if (instance is null || !string.Equals(instance.Name, ProviderId, StringComparison.Ordinal))
            return Task.FromResult(new CorporateActionFetchResult([], CorporateActionFetchStatus.Unavailable, [new("instance-not-activated")])
            {
                Reason = $"Declarative provider instance '{ProviderId}' is registered but not active (disabled, invalid, or its secret is not configured)."
            });
        return instance.FetchCorporateActionsAsync(ticker, securityId, ct);
    }
}
