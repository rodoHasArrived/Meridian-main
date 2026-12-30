using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Evidence;

public sealed partial class FileEvidenceArtifactStore
{
    private const int MaximumDocumentContentBytes = 1024 * 1024;

    public Task<EvidenceManifestFile?> TryOpenDocumentContentAsync(string vaultId, string documentId,
        string tenantId, string scope, CancellationToken ct = default)
        => TryOpenLargeDocumentContentAsync(vaultId, documentId, tenantId, scope, MaximumDocumentContentBytes, ct);

    public async Task<EvidenceManifestFile?> TryOpenLargeDocumentContentAsync(string vaultId, string documentId,
        string tenantId, string scope, int maximumBytes, CancellationToken ct = default)
    {
        var content = await TryReadVerifiedDocumentContentAsync(vaultId, documentId, tenantId, scope, ct, maximumBytes).ConfigureAwait(false);
        return content is { } verified
            ? new(new MemoryStream(verified.Content, writable: false), verified.Document.ContentType ?? "application/octet-stream",
                verified.Document.FileName, verified.Document.ReceivedAt)
            : null;
    }

    private async Task<(byte[] Content, EvidenceDocumentDto Document)?> TryReadVerifiedDocumentContentAsync(
        string vaultId, string documentId, string tenantId, string scope, CancellationToken ct, int maximumBytes = MaximumDocumentContentBytes)
    {
        var identity = await TryGetVaultIdentityAsync(vaultId, tenantId, scope, ct).ConfigureAwait(false);
        if (identity is null || !TryResolveUniqueDocument(identity, documentId, out var document) || document is null
            || !TryResolveUniqueDocumentArtifact(identity, document, out var artifact) || artifact?.Document is null
            || !DocumentSemanticsMatch(document, artifact.Document) || !ManifestSnapshotDocumentMatches(identity, document)
            || !ArtifactContentMatchesDocument(artifact, document) || artifact.SizeBytes < 1 || artifact.SizeBytes > maximumBytes)
            return null;
        var path = ResolveVaultArtifactPath(identity.VaultId, artifact.RelativePath);
        if (path is null)
            return null;
        try
        {
            // Parse the same copied bytes whose digest is verified; a pathname cannot rebind them.
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (file.Length != artifact.SizeBytes)
                return null;
            var bytes = new byte[(int)artifact.SizeBytes];
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (!Sha256Digest.FixedEquals(Sha256Digest.Compute(bytes), artifact.ContentHashSha256))
                return null;
            return (bytes, document);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
