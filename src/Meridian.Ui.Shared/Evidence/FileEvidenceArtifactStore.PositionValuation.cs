using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Evidence;

public sealed partial class FileEvidenceArtifactStore
{
    public const string AssetPositionValuationSourceSystem = "Meridian.AssetPositionValuation";
    public const string AssetPositionValuationIntakeChannel = "asset-position-valuation";

    public async Task<RetainedAssetPositionValuationDto> RetainAssetPositionValuationAsync(AssetPositionMarketValuationDto result,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        RequireAssetPositionValuationScope(result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId, tenantId, companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (result.BondExplanation is null || !AssetPositionValuationIdentity.IsValid(result))
            throw new InvalidOperationException("The calculation identity does not match the complete server-resolved explanation. Recalculate before retaining.");
        var content = JsonSerializer.SerializeToUtf8Bytes(result, AssetPositionValuationIdentity.JsonOptions);
        if (content.Length > MaximumDocumentContentBytes)
            throw new InvalidOperationException("The calculation evidence exceeds the retained document limit; no inputs were truncated or saved.");
        var subject = AssetPositionValuationSubject(result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId);
        var request = new EvidenceVaultIntakeRequestDto("instrument", result.SecurityId.ToString("D"),
            AssetPositionValuationIntakeChannel, result.CalculationId + ".json", Convert.ToBase64String(content), "application/json",
            AssetPositionValuationSourceSystem, result.CalculationId, actor, Sha256Digest.Compute(content),
            Linkage: new(subject, result.CalculationId, null, null, null))
        {
            TenantId = tenantId,
            Scope = companyId,
            Actor = actor,
            Classification = EvidenceDocumentClassificationDto.ValuationSupport,
            IntakeChannelKind = EvidenceDocumentIntakeChannelDto.Api
        };
        var retained = await RetainIntakeOnceAsync(request, result.CalculationId!, ct).ConfigureAwait(false);
        var verified = await ReadAssetPositionValuationAsync(retained, result.SecurityId, result.PositionId, result.LedgerBookId, result.AccountId,
            tenantId, companyId, result.CalculationId, ct).ConfigureAwait(false);
        await IndexValuationRevisionAsync(verified, tenantId, companyId, ct).ConfigureAwait(false);
        return verified;
    }

    public async Task<IReadOnlyList<RetainedAssetPositionValuationDto>> ListAssetPositionValuationsAsync(Guid securityId, Guid positionId,
        Guid bookId, string accountId, string tenantId, string companyId, CancellationToken ct = default)
    {
        RequireAssetPositionValuationScope(securityId, positionId, bookId, accountId, tenantId, companyId);
        var identities = await FindByLinkageAsync(new(AssetPositionValuationSubject(securityId, positionId, bookId, accountId),
            null, null, null, null)
        { TenantId = tenantId, Scope = companyId }, ct).ConfigureAwait(false);
        var results = new List<RetainedAssetPositionValuationDto>();
        foreach (var identity in identities)
            results.Add(await ReadAssetPositionValuationAsync(identity, securityId, positionId, bookId, accountId, tenantId, companyId, null, ct).ConfigureAwait(false));
        if (results.GroupBy(result => result.CalculationId, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidOperationException("A calculation has ambiguous retained identities; restore its evidence before reopening.");
        return results;
    }

    public async Task<RetainedAssetPositionValuationDto?> GetAssetPositionValuationAsync(Guid securityId, Guid positionId, Guid bookId,
        string accountId, string tenantId, string companyId, string calculationId, CancellationToken ct = default)
    {
        RequireAssetPositionValuationScope(securityId, positionId, bookId, accountId, tenantId, companyId);
        if (!Sha256Digest.IsCanonical(calculationId))
            throw new ArgumentException("A canonical retained calculation identity is required.", nameof(calculationId));
        var identities = await FindByLinkageAsync(new(AssetPositionValuationSubject(securityId, positionId, bookId, accountId),
            calculationId, null, null, null)
        { TenantId = tenantId, Scope = companyId }, ct).ConfigureAwait(false);
        return identities.Count switch
        {
            0 => null,
            1 => await ReadAssetPositionValuationAsync(identities[0], securityId, positionId, bookId, accountId, tenantId, companyId, calculationId, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException("A calculation has ambiguous retained identities; restore its evidence before reopening.")
        };
    }

    private async Task<RetainedAssetPositionValuationDto> ReadAssetPositionValuationAsync(EvidenceVaultIdentityDto identity,
        Guid securityId, Guid positionId, Guid bookId, string accountId, string tenantId, string companyId,
        string? calculationId, CancellationToken ct)
    {
        var retained = await ReadVerifiedValuationForBookAsync(identity, securityId, bookId, tenantId, companyId, calculationId, ct)
            .ConfigureAwait(false);
        if (retained.Result.PositionId != positionId || retained.Result.AccountId != accountId)
            throw new InvalidOperationException("The retained position or account differs from the requested scope.");
        return retained;
    }

    private async Task<RetainedAssetPositionValuationDto> ReadVerifiedValuationForBookAsync(EvidenceVaultIdentityDto identity,
        Guid securityId, Guid bookId, string tenantId, string companyId, string? calculationId, CancellationToken ct)
    {
        var document = identity.Documents.Count == 1 ? identity.Documents[0] : null;
        if (identity.TenantId != tenantId || identity.Scope != companyId || identity.SubjectKind != "instrument"
            || identity.SubjectId != securityId.ToString("D") || document is null
            || document.TenantId != tenantId || document.Scope != companyId
            || document.SourceSystem != AssetPositionValuationSourceSystem || document.SourceChannel != AssetPositionValuationIntakeChannel
            || document.Classification != EvidenceDocumentClassificationDto.ValuationSupport
            || document.ContentType != "application/json"
            || calculationId is not null && document.SourceReference != calculationId)
            throw new InvalidOperationException("The retained calculation's server provenance or exact ownership scope is invalid.");
        var verified = await TryReadVerifiedDocumentContentAsync(identity.VaultId, document.DocumentId, tenantId, companyId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The retained calculation content is unavailable or fails integrity verification; restore its original evidence.");
        var content = verified.Content;
        AssetPositionMarketValuationDto? result;
        try
        { result = JsonSerializer.Deserialize<AssetPositionMarketValuationDto>(content, AssetPositionValuationIdentity.JsonOptions); }
        catch (JsonException ex) { throw new InvalidOperationException("Retained calculation content is unreadable; restore its original evidence.", ex); }
        if (!Sha256Digest.FixedEquals(document.SourceHashSha256, Sha256Digest.Compute(content))
            || result is null || result.SecurityId != securityId || result.PositionId == Guid.Empty
            || result.LedgerBookId != bookId || string.IsNullOrWhiteSpace(result.AccountId) || result.BondExplanation is null
            || result.CalculationId != document.SourceReference || !AssetPositionValuationIdentity.IsValid(result))
            throw new InvalidOperationException("Retained calculation content, identity or scope differs from its original evidence.");
        var receipt = new EvidenceVaultIntakeRequestDto("instrument", securityId.ToString("D"), AssetPositionValuationIntakeChannel,
            result.CalculationId + ".json", ContentType: "application/json", SourceSystem: AssetPositionValuationSourceSystem,
            SourceReference: result.CalculationId, ExpectedContentHashSha256: document.SourceHashSha256,
            Linkage: new(AssetPositionValuationSubject(securityId, result.PositionId, bookId, result.AccountId), result.CalculationId, null, null, null))
        { TenantId = tenantId, Scope = companyId, Classification = EvidenceDocumentClassificationDto.ValuationSupport };
        if (!await VerifyIntakeReceiptAsync(receipt, result.CalculationId!, identity.VaultId, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Retained calculation has no matching server-intake receipt; uploaded labels are not calculation authority.");
        return new(result.CalculationId!, identity.VaultId, document.DocumentId, document.SourceHashSha256, identity.RetainedAt, result);
    }

    private static string AssetPositionValuationSubject(Guid securityId, Guid positionId, Guid bookId, string accountId)
        => "asset-position-valuation:" + Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        { securityId, positionId, bookId, accountId }));

    private static void RequireAssetPositionValuationScope(Guid securityId, Guid positionId, Guid bookId, string accountId,
        string tenantId, string companyId)
    {
        if (securityId == Guid.Empty || positionId == Guid.Empty || bookId == Guid.Empty
            || string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            throw new ArgumentException("Exact security, position, ledger book, account, tenant and company scope is required.");
    }
}
