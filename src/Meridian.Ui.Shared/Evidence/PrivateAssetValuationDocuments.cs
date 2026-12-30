using Meridian.Contracts.Integrity;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.PrivateCapital;

namespace Meridian.Ui.Shared.Evidence;

/// <summary>Keeps private-valuation documents in the evidence vault, one immutable package per valuation.</summary>
public sealed class PrivateAssetValuationDocuments(IEvidenceArtifactStore vault) : IPrivateAssetValuationDocuments
{
    private const string Channel = "private-asset-valuation";

    public async Task<PrivateCapitalEvidence> RetainAsync(PrivateCapitalScope scope, Guid privateAssetId, Guid valuationId,
        string fileName, string contentType, byte[] content, string actor, CancellationToken ct)
    {
        var (asset, valuation) = (privateAssetId.ToString("D"), valuationId.ToString("D"));
        var hash = Sha256Digest.Compute(content);
        var identity = await vault.RetainIntakeOnceAsync(new EvidenceVaultIntakeRequestDto("private-asset", asset, Channel,
            fileName, Convert.ToBase64String(content), contentType, "Meridian.PrivateAssetValuation", valuation, actor, hash,
            Linkage: new($"private-asset:{asset}", valuation, null, null, null))
        {
            TenantId = scope.TenantId,
            Scope = scope.CompanyId,
            Actor = actor,
            Classification = EvidenceDocumentClassificationDto.ValuationSupport,
            IntakeChannelKind = EvidenceDocumentIntakeChannelDto.Api
        }, valuation, ct).ConfigureAwait(false);
        return new(identity.VaultId, identity.Documents.Single().DocumentId, hash);
    }

    public async Task<byte[]?> OpenAsync(PrivateCapitalScope scope, PrivateCapitalEvidence document, CancellationToken ct)
    {
        var file = await vault.TryOpenLargeDocumentContentAsync(document.VaultId, document.DocumentId, scope.TenantId,
            scope.CompanyId, PrivateAssetValuationPolicy.MaxDocumentBytes, ct).ConfigureAwait(false);
        if (file is null)
            return null;
        await using var stream = file.Content;
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var content = buffer.ToArray();
        // The vault proved the bytes match its own digest; this proves they are the ones this valuation named.
        return Sha256Digest.FixedEquals(Sha256Digest.Compute(content), document.ContentHash) ? content : null;
    }
}
