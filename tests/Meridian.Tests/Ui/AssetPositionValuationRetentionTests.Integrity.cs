using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Evidence;

namespace Meridian.Tests.Ui;

public sealed partial class AssetPositionValuationRetentionTests
{
    [Fact]
    public async Task RetainAsync_UnmarkedUploadedCalculationLabels_CannotAcquireServerAuthority()
    {
        using var fixture = new AssetBondValuationFixture();
        var result = await fixture.ValueAsync();
        var upload = await CreateStore().WriteIntakeArtifactAsync(ClaimedCalculationUpload(result));
        var vaultsBefore = PublishedVaultIndexes();

        var retain = () => CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);
        var reopen = () => ListAsync(CreateStore());

        await retain.Should().ThrowAsync<InvalidOperationException>().WithMessage("*server-intake intent*");
        await reopen.Should().ThrowAsync<InvalidOperationException>().WithMessage("*server-intake receipt*");
        PublishedVaultIndexes().Should().BeEquivalentTo(vaultsBefore);
        (await CreateStore().TryGetVaultIdentityAsync(upload.VaultIdentity.VaultId, Tenant, Company))
            .Should().NotBeNull("rejection preserves the existing uploaded source");
    }

    [Fact]
    public async Task RetainAsync_CompletedReceiptWithCorruptOriginalBytes_RefusesInsteadOfReplacingEvidence()
    {
        using var fixture = new AssetBondValuationFixture();
        var result = await fixture.ValueAsync();
        var original = await CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);
        var identity = (await CreateStore().TryGetVaultIdentityAsync(original.VaultId, Tenant, Company))!;
        var sourcePath = Path.Combine(_root, identity.Artifacts.Single(artifact => artifact.Document is not null).RelativePath);
        await File.WriteAllTextAsync(sourcePath, "{\"synthetic\":\"corrupted retained calculation\"}");
        var vaultsBefore = PublishedVaultIndexes();

        var retain = () => CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);
        var reopen = () => ListAsync(CreateStore());

        await retain.Should().ThrowAsync<InvalidOperationException>();
        await reopen.Should().ThrowAsync<InvalidOperationException>();
        PublishedVaultIndexes().Should().BeEquivalentTo(vaultsBefore);
        (await File.ReadAllTextAsync(sourcePath)).Should().Be("{\"synthetic\":\"corrupted retained calculation\"}",
            "a retry does not overwrite or silently repair immutable source evidence");
    }

    private string[] PublishedVaultIndexes()
        => Directory.GetFiles(Path.Combine(_root, "workstation", "evidence", "_vault"), "*.json");

    private static EvidenceVaultIntakeRequestDto ClaimedCalculationUpload(AssetPositionMarketValuationDto result)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(result, AssetPositionValuationIdentity.JsonOptions);
        var subject = "asset-position-valuation:" + Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        { securityId = result.SecurityId, positionId = result.PositionId, bookId = result.LedgerBookId, accountId = result.AccountId }));
        return new("instrument", result.SecurityId.ToString("D"), FileEvidenceArtifactStore.AssetPositionValuationIntakeChannel,
            result.CalculationId + ".json", Convert.ToBase64String(content), "application/json",
            FileEvidenceArtifactStore.AssetPositionValuationSourceSystem, result.CalculationId, Actor, Sha256Digest.Compute(content),
            Linkage: new(subject, result.CalculationId, null, null, null))
        {
            TenantId = Tenant,
            Scope = Company,
            Actor = Actor,
            Classification = EvidenceDocumentClassificationDto.ValuationSupport,
            IntakeChannelKind = EvidenceDocumentIntakeChannelDto.Api
        };
    }
}
