using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterQueryService : ISecurityAppliedTermsReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityAppliedTerms>> GetAppliedTermsAsync(
        Guid securityId, AppliedOn through, KnownOn knownOn, CancellationToken ct = default)
    {
        var timeline = await new SecurityMasterValidTimeQuery(_eventStore)
            .GetTimelineAsync(securityId, knownOn.Instant, ct).ConfigureAwait(false);
        var applied = timeline.Where(segment => segment.ValidFrom <= through.Instant).ToArray();
        if (applied.Length == 0)
            return [];

        // The same aliases an as-of rebuild attaches; they carry their own validity dates.
        var aliases = (await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false))?.Aliases;
        return [.. applied.Select(segment => new SecurityAppliedTerms(
            SecurityMasterMapping.ToDetail(SecurityEconomicDefinitionAdapter.ToProjection(segment.Definition, aliases)),
            TradingParameters(securityId, segment.Definition.CommonTerms, segment.ValidFrom),
            segment.ValidFrom,
            segment.RecordedAt)
        {
            // A later status or identifier change repeats these terms under a newer version.
            RecordedVersion = timeline
                .Where(other => SecurityTermsValidTime.EconomicallyEqual(other.Definition, segment.Definition))
                .Max(static other => other.RecordedStreamVersion)
        })];
    }
}
