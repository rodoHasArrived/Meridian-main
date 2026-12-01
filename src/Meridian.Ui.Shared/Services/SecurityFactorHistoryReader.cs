using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Assembles a security's dated factor history from its terms, corporate actions and recorded factor
/// observations. The factor-history route and the factor-drift report share it so both read the same
/// sources the same way.
/// </summary>
public static class SecurityFactorHistoryReader
{
    public static async Task<SecurityFactorHistoryDto> BuildAsync(
        SecurityDetailDto security,
        ISecurityMasterQueryService queryService,
        ISecurityFactorObservationStore? observationStore,
        DateTimeOffset asOf,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(queryService);
        var actions = await queryService.GetCorporateActionsAsync(security.SecurityId, ct).ConfigureAwait(false);
        // Review C3: recorded factor observations rank first and carry restatements.
        var observed = observationStore is null
            ? null
            : (await observationStore.ListEffectiveAsync(security.SecurityId, ct).ConfigureAwait(false))
                .Select(static observation => (observation.EffectiveDate, observation.Factor))
                .ToArray();
        var termSources = security.AssetSpecificTerms.ValueKind == JsonValueKind.Object
            && SecurityTermReader.TryGetProperty(security.AssetSpecificTerms, "profileFields", out var profileFields)
            && profileFields.ValueKind == JsonValueKind.Object
                ? new[] { profileFields, security.AssetSpecificTerms }
                : new[] { security.AssetSpecificTerms };
        return SecurityFactorHistoryProjector.Build(
            security.SecurityId,
            StructuredCashFlowTermsResolver.Resolve(security),
            SecurityTermReader.ReadDate(termSources, "factorDate", "currentFactorDate"),
            actions,
            asOf,
            observed);
    }
}
