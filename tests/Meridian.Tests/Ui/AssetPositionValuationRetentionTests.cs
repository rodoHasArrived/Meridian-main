using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Ledger;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>The shared browser/WPF evidence store must reopen the exact calculation from the real vault.</summary>
[Trait("Category", "Integration")]
public sealed partial class AssetPositionValuationRetentionTests : IDisposable
{
    private const string Tenant = "synthetic-valuation-tenant";
    private const string Company = "synthetic-valuation-company";
    private const string Actor = "synthetic-investment-accountant";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-bond-valuation-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RetainAsync_RepeatedRequestAndLaterPriceCorrection_ReopensBothExactResultsAfterRestart()
    {
        using var fixture = new AssetBondValuationFixture();
        var original = await fixture.ValueAsync();
        var service = CreateStore();
        var retained = await service.RetainAssetPositionValuationAsync(original, Tenant, Company, Actor);
        var retry = await service.RetainAssetPositionValuationAsync(original, Tenant, Company, Actor);
        retry.VaultId.Should().Be(retained.VaultId);
        retry.DocumentId.Should().Be(retained.DocumentId);
        retry.ContentHashSha256.Should().Be(retained.ContentHashSha256);
        (await ListAsync(service)).Should().ContainSingle();

        var correctionReceipt = Guid.Parse("60000000-0000-0000-0000-000000000021");
        fixture.Selection = fixture.Selection! with
        {
            GoldenCopyPrice = 99m,
            PriceAsOf = fixture.Selection.PriceAsOf.AddHours(1),
            SelectionReceiptId = correctionReceipt
        };
        fixture.Request = fixture.Request with { SelectionReceiptId = correctionReceipt };
        var corrected = await fixture.ValueAsync();
        corrected.UnrealizedPnl.Should().Be(20_000m);
        await service.RetainAssetPositionValuationAsync(corrected, Tenant, Company, Actor);

        // A new store instance forces the reopen through copied bytes on disk.
        var reopened = await ListAsync(CreateStore());
        reopened.Should().HaveCount(2);
        var old = reopened.Single(item => item.CalculationId == original.CalculationId);
        var current = reopened.Single(item => item.CalculationId == corrected.CalculationId);
        old.Result.Price.Should().Be(98m);
        old.Result.SelectionReceiptId.Should().Be(AssetBondValuationFixture.PriceReceiptId);
        old.Result.BondExplanation!.DirtyMarketValue.Should().Be(995_000m);
        old.Result.UnrealizedPnl.Should().Be(10_000m);
        current.Result.Price.Should().Be(99m);
        current.Result.SelectionReceiptId.Should().Be(correctionReceipt);
        current.Result.UnrealizedPnl.Should().Be(20_000m);
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(old.Result),
            JsonSerializer.SerializeToElement(original)).Should().BeTrue("retention is not a new valuation against today's price");
        old.ContentHashSha256.Should().Be(retained.ContentHashSha256);
        var byIdentity = await CreateStore().GetAssetPositionValuationAsync(original.SecurityId, original.PositionId,
            original.LedgerBookId, original.AccountId, Tenant, Company, original.CalculationId!);
        byIdentity!.Result.UnrealizedPnl.Should().Be(10_000m);
        byIdentity.ContentHashSha256.Should().Be(retained.ContentHashSha256);
    }

    [Fact]
    public async Task RetainAsync_MissingAccrued_ReopensPartialResultWithoutInventingZeroOrComparablePnl()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Journals.RemoveAll(journal =>
            journal.Entry.Lines[0].Account.Name == LedgerAccounts.AccruedInterestReceivableAccountName);
        var result = await fixture.ValueAsync();
        await CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);

        var reopened = (await ListAsync(CreateStore())).Single().Result;

        reopened.Status.Should().Be("Partial");
        reopened.BondExplanation!.Completeness.Should().Be("Partial");
        reopened.BondExplanation.DirtyMarketValue.Should().Be(995_000m);
        reopened.BondExplanation.PrincipalCarryingAmount.Should().Be(970_000m);
        reopened.BondExplanation.AccruedInterestCarryingAmount.Should().BeNull();
        reopened.BondExplanation.ComparableCarryingValue.Should().BeNull();
        reopened.UnrealizedPnl.Should().BeNull("25,000 dirty less principal is not a comparable result without accrued evidence");
        reopened.Blockers.Should().NotBeEmpty();
        reopened.CalculationId.Should().Be(result.CalculationId);
    }

    [Fact]
    public async Task RetainAsync_OffsettingObservedAccrued_ReopensMeasuredZeroWithUnavailableBasis()
    {
        using var fixture = new AssetBondValuationFixture(new(2026, 1, 1));
        fixture.Journals.Add(fixture.CreateJournal(3, LedgerAccounts.AccruedInterestReceivableAccountName, -15_000m));
        var result = await fixture.ValueAsync();
        await CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);

        var reopened = (await ListAsync(CreateStore())).Single().Result;

        reopened.BondExplanation!.SettlementAccruedInterest.Should().Be(0m);
        reopened.BondExplanation.AccruedInterestCarryingAmount.Should().Be(0m);
        reopened.BondExplanation.ComparableCarryingValue.Should().BeNull();
        reopened.UnrealizedPnl.Should().BeNull();
        reopened.BondExplanation.AccountingContributions.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("security")]
    [InlineData("position")]
    [InlineData("book")]
    [InlineData("account")]
    [InlineData("tenant")]
    [InlineData("company")]
    public async Task ListAsync_AnotherScope_CannotReadRetainedResult(string mismatch)
    {
        using var fixture = new AssetBondValuationFixture();
        var result = await fixture.ValueAsync();
        await CreateStore().RetainAssetPositionValuationAsync(result, Tenant, Company, Actor);
        var other = Guid.Parse("60000000-0000-0000-0000-000000000099");

        var reopened = await CreateStore().ListAssetPositionValuationsAsync(
            mismatch == "security" ? other : result.SecurityId,
            mismatch == "position" ? other : result.PositionId,
            mismatch == "book" ? other : result.LedgerBookId,
            mismatch == "account" ? "another-account" : result.AccountId,
            mismatch == "tenant" ? "another-tenant" : Tenant,
            mismatch == "company" ? "another-company" : Company);

        reopened.Should().BeEmpty();
        var byIdentity = await CreateStore().GetAssetPositionValuationAsync(
            mismatch == "security" ? other : result.SecurityId,
            mismatch == "position" ? other : result.PositionId,
            mismatch == "book" ? other : result.LedgerBookId,
            mismatch == "account" ? "another-account" : result.AccountId,
            mismatch == "tenant" ? "another-tenant" : Tenant,
            mismatch == "company" ? "another-company" : Company,
            result.CalculationId!);
        byIdentity.Should().BeNull();
    }

    [Fact]
    public async Task RetainAsync_ChangedAmountUnderOriginalIdentity_RejectsAndPreservesOriginal()
    {
        using var fixture = new AssetBondValuationFixture();
        var original = await fixture.ValueAsync();
        var service = CreateStore();
        await service.RetainAssetPositionValuationAsync(original, Tenant, Company, Actor);
        var changed = original with { UnrealizedPnl = 25_000m };

        var retain = () => service.RetainAssetPositionValuationAsync(changed, Tenant, Company, Actor);

        await retain.Should().ThrowAsync<InvalidOperationException>();
        var retained = (await ListAsync(CreateStore())).Single();
        retained.CalculationId.Should().Be(original.CalculationId);
        retained.Result.UnrealizedPnl.Should().Be(10_000m);
    }

    [Fact]
    public async Task RetainAsync_ConcurrentIdenticalRequests_ProduceOneRetainedCalculation()
    {
        using var fixture = new AssetBondValuationFixture();
        var original = await fixture.ValueAsync();

        var retained = await Task.WhenAll(
            CreateStore().RetainAssetPositionValuationAsync(original, Tenant, Company, Actor),
            CreateStore().RetainAssetPositionValuationAsync(original, Tenant, Company, Actor));

        retained.Select(item => item.VaultId).Distinct().Should().ContainSingle();
        retained.Select(item => item.DocumentId).Distinct().Should().ContainSingle();
        (await ListAsync(CreateStore())).Should().ContainSingle();
    }

    private FileEvidenceArtifactStore CreateStore()
        => new(_root, NullLogger<FileEvidenceArtifactStore>.Instance);

    private static Task<IReadOnlyList<RetainedAssetPositionValuationDto>> ListAsync(IEvidenceArtifactStore store)
        => store.ListAssetPositionValuationsAsync(AssetBondValuationFixture.SecurityId, AssetBondValuationFixture.PositionId,
            AssetBondValuationFixture.BookId, AssetBondValuationFixture.AccountId, Tenant, Company);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
