using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Evidence;

namespace Meridian.Ui.Shared.Services;

/// <summary>Retains and reopens the server's exact scoped explanation through the existing Evidence Vault.</summary>
public sealed class AssetPositionValuationEvidenceService(IEvidenceArtifactStore store)
{
    public const string SourceSystem = "Meridian.AssetPositionValuation";
    public const string IntakeChannel = "asset-position-valuation";
    private const int MaximumBytes = 1024 * 1024;

    public async Task<RetainedAssetPositionValuationDto> RetainAsync(AssetPositionMarketValuationDto result,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        RequireScope(result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId, tenantId, companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (result.BondExplanation is null || !AssetPositionValuationIdentity.IsValid(result))
            throw new InvalidOperationException("The calculation identity does not match the complete server-resolved explanation. Recalculate before retaining.");
        var content = JsonSerializer.SerializeToUtf8Bytes(result, AssetPositionValuationIdentity.JsonOptions);
        if (content.Length > MaximumBytes)
            throw new InvalidOperationException("The calculation evidence exceeds the retained document limit; no inputs were truncated or saved.");
        var subject = Subject(result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId);
        var request = new EvidenceVaultIntakeRequestDto("instrument", result.SecurityId.ToString("D"),
            IntakeChannel, result.CalculationId + ".json", Convert.ToBase64String(content), "application/json",
            SourceSystem, result.CalculationId, actor, Sha256Digest.Compute(content),
            Linkage: new(subject, result.CalculationId, null, null, null))
        {
            TenantId = tenantId,
            Scope = companyId,
            Actor = actor,
            Classification = EvidenceDocumentClassificationDto.ValuationSupport,
            IntakeChannelKind = EvidenceDocumentIntakeChannelDto.Api
        };
        var retained = await store.RetainIntakeOnceAsync(request, result.CalculationId!, ct).ConfigureAwait(false);
        return await ReadAsync(retained, result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId,
            tenantId, companyId, result.CalculationId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetainedAssetPositionValuationDto>> ListAsync(Guid securityId, Guid positionId,
        Guid bookId, string accountId, string tenantId, string companyId, CancellationToken ct = default)
    {
        RequireScope(securityId, positionId, bookId, accountId, tenantId, companyId);
        var identities = await store.FindByLinkageAsync(new(Subject(securityId, positionId, bookId, accountId),
            null, null, null, null)
        { TenantId = tenantId, Scope = companyId }, ct).ConfigureAwait(false);
        var results = new List<RetainedAssetPositionValuationDto>();
        foreach (var identity in identities)
            results.Add(await ReadAsync(identity, securityId, positionId, bookId, accountId, tenantId, companyId, null, ct).ConfigureAwait(false));
        if (results.GroupBy(result => result.CalculationId, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidOperationException("A calculation has ambiguous retained identities; restore its evidence before reopening.");
        return results;
    }

    public async Task<RetainedAssetPositionValuationDto?> GetAsync(Guid securityId, Guid positionId, Guid bookId,
        string accountId, string tenantId, string companyId, string calculationId, CancellationToken ct = default)
    {
        RequireScope(securityId, positionId, bookId, accountId, tenantId, companyId);
        if (!Sha256Digest.IsCanonical(calculationId))
            throw new ArgumentException("A canonical retained calculation identity is required.", nameof(calculationId));
        var identities = await store.FindByLinkageAsync(new(Subject(securityId, positionId, bookId, accountId),
            calculationId, null, null, null)
        { TenantId = tenantId, Scope = companyId }, ct).ConfigureAwait(false);
        return identities.Count switch
        {
            0 => null,
            1 => await ReadAsync(identities[0], securityId, positionId, bookId, accountId, tenantId, companyId, calculationId, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException("A calculation has ambiguous retained identities; restore its evidence before reopening.")
        };
    }

    private async Task<RetainedAssetPositionValuationDto> ReadAsync(EvidenceVaultIdentityDto identity,
        Guid securityId, Guid positionId, Guid bookId, string accountId, string tenantId, string companyId,
        string? calculationId, CancellationToken ct)
    {
        var document = identity.Documents.Count == 1 ? identity.Documents[0] : null;
        if (identity.TenantId != tenantId || identity.Scope != companyId || identity.SubjectKind != "instrument"
            || identity.SubjectId != securityId.ToString("D") || document is null
            || document.TenantId != tenantId || document.Scope != companyId
            || document.SourceSystem != SourceSystem || document.SourceChannel != IntakeChannel
            || document.Classification != EvidenceDocumentClassificationDto.ValuationSupport
            || document.ContentType != "application/json"
            || calculationId is not null && document.SourceReference != calculationId)
            throw new InvalidOperationException("The retained calculation's server provenance or exact ownership scope is invalid.");
        var file = await store.TryOpenDocumentContentAsync(identity.VaultId, document.DocumentId, tenantId, companyId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The retained calculation content is unavailable or fails integrity verification; restore its original evidence.");
        await using var stream = file.Content;
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > MaximumBytes)
                throw new InvalidOperationException("Retained calculation content exceeds the supported bound; no partial explanation is returned.");
            bytes.Write(buffer, 0, count);
        }
        var content = bytes.ToArray();
        AssetPositionMarketValuationDto? result;
        try
        { result = JsonSerializer.Deserialize<AssetPositionMarketValuationDto>(content, AssetPositionValuationIdentity.JsonOptions); }
        catch (JsonException ex) { throw new InvalidOperationException("Retained calculation content is unreadable; restore its original evidence.", ex); }
        if (!Sha256Digest.FixedEquals(document.SourceHashSha256, Sha256Digest.Compute(content))
            || result is null || result.SecurityId != securityId || result.PositionId != positionId
            || result.LedgerBookId != bookId || result.AccountId != accountId || result.BondExplanation is null
            || result.CalculationId != document.SourceReference || !AssetPositionValuationIdentity.IsValid(result))
            throw new InvalidOperationException("Retained calculation content, identity or scope differs from its original evidence.");
        var receipt = new EvidenceVaultIntakeRequestDto("instrument", securityId.ToString("D"), IntakeChannel,
            result.CalculationId + ".json", ContentType: "application/json", SourceSystem: SourceSystem,
            SourceReference: result.CalculationId, ExpectedContentHashSha256: document.SourceHashSha256,
            Linkage: new(Subject(securityId, positionId, bookId, accountId), result.CalculationId, null, null, null))
        { TenantId = tenantId, Scope = companyId, Classification = EvidenceDocumentClassificationDto.ValuationSupport };
        if (!await store.VerifyIntakeReceiptAsync(receipt, result.CalculationId!, identity.VaultId, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Retained calculation has no matching server-intake receipt; uploaded labels are not calculation authority.");
        return new(result.CalculationId!, identity.VaultId, document.DocumentId, document.SourceHashSha256, identity.RetainedAt, result);
    }

    private static string Subject(Guid securityId, Guid positionId, Guid bookId, string accountId)
        => "asset-position-valuation:" + Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        { securityId, positionId, bookId, accountId }));

    private static void RequireScope(Guid securityId, Guid positionId, Guid bookId, string accountId,
        string tenantId, string companyId)
    {
        if (securityId == Guid.Empty || positionId == Guid.Empty || bookId == Guid.Empty
            || string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            throw new ArgumentException("Exact security, position, ledger book, account, tenant and company scope is required.");
    }
}
