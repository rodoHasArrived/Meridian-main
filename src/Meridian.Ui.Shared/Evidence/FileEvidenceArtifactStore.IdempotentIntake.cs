using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Evidence;

public sealed partial class FileEvidenceArtifactStore
{
    public async Task<EvidenceVaultIdentityDto> RetainIntakeOnceAsync(EvidenceVaultIntakeRequestDto request,
        string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (tenant, scope) = RequireWriteScope(request.TenantId, request.Scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (request.Linkage?.RunId != idempotencyKey || string.IsNullOrWhiteSpace(request.Linkage.EvidenceSubject)
            || !Sha256Digest.IsCanonical(request.ExpectedContentHashSha256))
            throw new ArgumentException("Idempotent intake requires exact subject/run linkage and an expected content hash.");
        var key = IntakeKey(request, tenant, scope, idempotencyKey);
        var path = Path.Combine(_rootDirectory, "_idempotent-intake", key + ".json");
        var requestHash = IntakeRequestHash(request, tenant, scope);
        await using var lease = await ExclusiveFileLock.AcquireAsync(path + ".lock", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        IntakeOnceMarker marker;
        if (File.Exists(path))
        {
            marker = JsonSerializer.Deserialize<IntakeOnceMarker>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
                ?? throw new InvalidOperationException("Retained intake identity is unreadable; restore the evidence.");
            if (marker.RequestHash != requestHash)
                throw new InvalidOperationException("The intake key already identifies different content or provenance.");
        }
        else
        {
            if ((await FindByLinkageAsync(new(request.Linkage.EvidenceSubject, idempotencyKey,
                null, null, null)
            { TenantId = tenant, Scope = scope }, ct).ConfigureAwait(false)).Count != 0)
                throw new InvalidOperationException("Existing evidence has no server-intake intent; labels cannot grant calculation authority.");
            // Persist the exact publication identity before any artifact write. A retry must
            // never mistake an unreadable index or an orphan package for a new calculation.
            var capturedAt = DateTimeOffset.UtcNow;
            marker = new(requestHash, null, capturedAt,
                PlannedIntakeVaultId(request, tenant, scope, capturedAt));
            await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(marker), ct).ConfigureAwait(false);
        }
        if (!HasValidIntakePlan(marker, request, tenant, scope)
            && !(marker.VaultId is not null && marker.CapturedAt is null && marker.PlannedVaultId is null))
            throw new InvalidOperationException("Retained intake publication identity is missing or inconsistent; restore the evidence before retrying.");
        EvidenceVaultIdentityDto identity;
        if (marker.VaultId is not null)
            identity = await TryGetVaultIdentityAsync(marker.VaultId, tenant, scope, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Retained intake identity is missing or corrupt; restore the evidence.");
        else
        {
            var plannedVaultId = marker.PlannedVaultId!;
            var published = await TryGetVaultIdentityAsync(plannedVaultId, tenant, scope, ct).ConfigureAwait(false);
            if (published is null && Path.Exists(Path.Combine(_rootDirectory, "_vault", plannedVaultId + ".json")))
                throw new InvalidOperationException("Retained intake publication is unreadable; restore the original evidence before retrying.");
            // The existing quota coordinator may reclaim its own unpublished attempt. The same
            // deterministic target and no-overwrite publication guard refuse unknown orphans.
            // Published evidence is reopened only by this planned identity, never by labels.
            identity = published ?? (await WriteIntakeArtifactCoreAsync(request, marker.CapturedAt, ct)
                .ConfigureAwait(false)).VaultIdentity;
        }
        var document = identity.Documents.Count == 1 ? identity.Documents[0] : null;
        if (identity.SubjectKind != request.SubjectKind || identity.SubjectId != request.SubjectId
            || document is null || document.SourceHashSha256 != request.ExpectedContentHashSha256
            || document.SourceSystem != request.SourceSystem || document.SourceReference != request.SourceReference
            || document.SourceChannel != request.IntakeChannel || document.Classification != request.Classification
            || document.ContentType != request.ContentType
            || !await VerifyRetainedContentAsync(identity.VaultId, tenant, scope, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Retained intake content, scope or provenance no longer matches; restore the evidence.");
        if (marker.VaultId is null)
            await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(marker with { VaultId = identity.VaultId }), ct).ConfigureAwait(false);
        return identity;
    }

    public async Task<bool> VerifyIntakeReceiptAsync(EvidenceVaultIntakeRequestDto request, string idempotencyKey,
        string vaultId, CancellationToken ct = default)
    {
        var (tenant, scope) = RequireWriteScope(request.TenantId, request.Scope);
        var key = IntakeKey(request, tenant, scope, idempotencyKey);
        var path = Path.Combine(_rootDirectory, "_idempotent-intake", key + ".json");
        if (!File.Exists(path))
            return false;
        try
        {
            var marker = JsonSerializer.Deserialize<IntakeOnceMarker>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            return marker is not null && marker.VaultId == vaultId && marker.RequestHash == IntakeRequestHash(request, tenant, scope)
                && (HasValidIntakePlan(marker, request, tenant, scope)
                    || marker.CapturedAt is null && marker.PlannedVaultId is null);
        }
        catch (JsonException) { return false; }
    }

    private static string IntakeKey(EvidenceVaultIntakeRequestDto request, string tenant, string scope, string idempotencyKey)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        { tenant, scope, request.SubjectKind, request.SubjectId, idempotencyKey }));

    private static string IntakeRequestHash(EvidenceVaultIntakeRequestDto request, string tenant, string scope)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            tenant,
            scope,
            request.SubjectKind,
            request.SubjectId,
            request.Linkage,
            request.SourceSystem,
            request.SourceReference,
            request.IntakeChannel,
            request.FileName,
            request.ContentType,
            request.Classification,
            request.ExpectedContentHashSha256
        }));

    private static string PlannedIntakeVaultId(EvidenceVaultIntakeRequestDto request, string tenant, string scope,
        DateTimeOffset capturedAt)
        => BuildIntakeVaultId(RequireText(request.SubjectKind, nameof(request.SubjectKind)),
            RequireText(request.SubjectId, nameof(request.SubjectId)), RequireText(request.FileName, nameof(request.FileName)),
            request.ExpectedContentHashSha256!, capturedAt, tenant, scope);

    private static bool HasValidIntakePlan(IntakeOnceMarker marker, EvidenceVaultIntakeRequestDto request, string tenant, string scope)
        => marker.CapturedAt is { } capturedAt && capturedAt != default && capturedAt.Offset == TimeSpan.Zero
            && marker.PlannedVaultId == PlannedIntakeVaultId(request, tenant, scope, capturedAt)
            && (marker.VaultId is null || marker.VaultId == marker.PlannedVaultId);

    private sealed record IntakeOnceMarker(string RequestHash, string? VaultId, DateTimeOffset? CapturedAt = null,
        string? PlannedVaultId = null);
}
