using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

internal sealed record SecurityPricingEvidence(
    SecurityPriceGoldenCopyDto? Price, SecurityPricingHierarchyDto? Hierarchy, string? Unavailable = null);

/// <summary>Reads an indicative price. This path has no authority to issue a selection receipt.</summary>
internal sealed class SecurityPricingEvidenceReader(ISecurityMasterPricingService? pricing)
{
    public async Task<SecurityPricingEvidence> ReadAsync(
        WorkspaceReadContext context, Guid securityId, ILogger logger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pricing is null)
            return new(null, null, "Pricing evidence is unavailable on this host.");

        try
        {
            // The existing workbench pricing key is the verified fund profile. Never substitute a
            // client-supplied account or read a new hierarchy when an evaluated one was supplied.
            var price = await pricing.PreviewGoldenCopyPriceAsync(
                securityId, context.FundProfileId, context.AsOfUtc, ct).ConfigureAwait(false);
            var hierarchy = price?.HierarchySnapshot
                ?? await pricing.GetPricingHierarchyAsync(securityId, context.FundProfileId, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (hierarchy is not null && (hierarchy.SecurityId != securityId || hierarchy.AsOf > context.AsOfUtc
                || !string.Equals(hierarchy.AccountId?.Trim() ?? "", context.FundProfileId ?? "", StringComparison.OrdinalIgnoreCase)))
                return new(null, null, "The pricing hierarchy does not match the selected security, fund or time.");

            if (price is not null && !HasMatchingEvidence(price, hierarchy, securityId, context.AsOfUtc))
                return new(null, null, "The price preview does not match the selected security, hierarchy or evaluation time.");

            return new(price, hierarchy);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(ex, "Price preview unavailable for security {SecurityId}", securityId);
            return new(null, null, "Pricing evidence is temporarily unavailable.");
        }
    }

    private static bool HasMatchingEvidence(SecurityPriceGoldenCopyDto price, SecurityPricingHierarchyDto? hierarchy,
        Guid securityId, DateTimeOffset asOf)
    {
        if (price.SecurityId != securityId || price.PriceAsOf > asOf || price.EvaluatedAsOf != asOf
            || price.KnowledgeAsOf != asOf || hierarchy is null || price.HierarchyAsOf != hierarchy.AsOf
            || string.IsNullOrWhiteSpace(price.SelectedSource) || price.Unit == SecurityPriceUnit.Unspecified
            || !Enum.IsDefined(price.Unit) || price.ComparisonPrices.Any(row => row.PriceAsOf > asOf))
            return false;

        return hierarchy.Entries.Any(entry =>
            string.Equals(entry.SourceId.Trim(), price.SelectedSource.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
