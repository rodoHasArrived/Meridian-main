using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Shared.Evidence;

/// <summary>A server-retained dependency. No position quantities, amounts or account identifiers leave the vault.</summary>
public sealed record BondValuationRevisionUse(string CalculationId, Guid LedgerBookId, string? AccountingBasis,
    DateOnly ValuationDate, string Status, Guid PriceReceiptId, DateTimeOffset PriceAsOf);

public sealed partial class FileEvidenceArtifactStore
{
    // This is a locator, never an access grant. The path contains no tenant, company or account names.
    private string ValuationRevisionDirectory(Guid securityId, long version, string tenantId, string companyId)
        => Path.Combine(_rootDirectory, "_valuation-revisions", Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
            new { tenantId, companyId, securityId, version })));

    // A book can move to another node before its first posting. Derive the partition from
    // the original book on write and the currently authorized book on read.
    private static string ValuationBookScope(LedgerBookDto book)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            book.LedgerBookId,
            book.FundProfileId,
            book.FundStructureNodeKind,
            book.FundStructureNodeId
        }));

    private async Task IndexValuationRevisionAsync(RetainedAssetPositionValuationDto retained, string tenantId,
        string companyId, CancellationToken ct)
    {
        var result = retained.Result;
        if (PinnedBondBook(result) is not { } book)
            return;

        var directory = ValuationRevisionDirectory(result.SecurityId, result.BondExplanation!.SecurityVersion, tenantId, companyId);
        var path = Path.Combine(directory, result.LedgerBookId.ToString("N"), ValuationBookScope(book), retained.CalculationId + ".ref");
        // Retrying the original idempotent intake after an interruption repairs this single locator.
        await AtomicFileWriter.WriteAsync(path, retained.VaultId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BondValuationRevisionUse>> FindBondValuationsByRevisionAsync(
        Guid securityId, long version, string tenantId, string companyId, Func<Guid, Task<LedgerBookDto?>> resolveReadableBookAsync,
        int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(resolveReadableBookAsync);
        if (securityId == Guid.Empty || version < 1 || limit < 1
            || !TenantReadPredicate.IsResolvedTenant(tenantId) || !TenantReadPredicate.IsResolvedTenant(companyId))
            throw new ArgumentException("An exact security revision, tenant, company and positive result limit are required.");

        var directory = ValuationRevisionDirectory(securityId, version, tenantId, companyId);
        if (!Directory.Exists(directory))
            return [];

        var uses = new List<BondValuationRevisionUse>();
        foreach (var book in Directory.EnumerateDirectories(directory))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(book), "N", out var bookId) || bookId == Guid.Empty
                || bookId.ToString("N") != Path.GetFileName(book))
                throw new InvalidDataException("The valuation book reference is invalid.");
            // Resolve current ownership and scoped permission before reading even one locator in this book.
            var current = await resolveReadableBookAsync(bookId).ConfigureAwait(false);
            if (current is null || current.LedgerBookId != bookId || current.FundStructureNodeId == Guid.Empty
                || string.IsNullOrWhiteSpace(current.FundProfileId))
                continue;
            var scope = ValuationBookScope(current);
            var partition = Path.Combine(book, scope);
            if (!Directory.Exists(partition))
                continue;
            foreach (var path in Directory.EnumerateFiles(partition, "*.ref"))
            {
                ct.ThrowIfCancellationRequested();
                var calculationId = Path.GetFileNameWithoutExtension(path);
                if (!Sha256Digest.IsCanonical(calculationId) || new FileInfo(path).Length is <= 0 or > 256)
                    throw new InvalidDataException("The retained valuation reference is invalid.");
                var vaultId = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                var identity = await TryGetVaultIdentityAsync(vaultId, tenantId, companyId, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The retained valuation cannot be verified.");
                var retained = await ReadVerifiedValuationForBookAsync(identity, securityId, bookId, tenantId,
                    companyId, calculationId, ct).ConfigureAwait(false);
                var result = retained.Result;
                if (result.BondExplanation?.SecurityVersion != version || PinnedBondBook(result) is not { } pinned
                    || ValuationBookScope(pinned) != scope)
                    throw new InvalidDataException("The retained valuation no longer matches its scope and revision.");
                uses.Add(new(retained.CalculationId, bookId, result.AccountingBasis, result.ValuationDate, result.Status,
                    result.SelectionReceiptId!.Value, result.ObservedAsOf!.Value));
                if (uses.Count == limit)
                    return uses;
            }
        }
        return uses;
    }

    // The server intake and complete calculation identity were verified on both paths. Require
    // agreement between the input list, the retained snapshots and the calculation's own pins.
    // SecurityTermsContentSha256 covers the original token text. Do not re-hash the
    // normalized JSON snapshot as though it were the original input.
    private static LedgerBookDto? PinnedBondBook(AssetPositionMarketValuationDto result)
    {
        if (result.Status is not ("Ready" or "Partial") || result.MarketValue is null
            || result.BondExplanation is not { SecurityVersion: > 0, InputEvidence: { ValueKind: JsonValueKind.Object } inputs } explanation
            || !Sha256Digest.IsCanonical(explanation.SecurityTermsContentSha256)
            || !Sha256Digest.IsCanonical(explanation.PriceSelectionContentSha256)
            || string.IsNullOrWhiteSpace(result.FundProfileId) || result.SelectionReceiptId is not { } receiptId || receiptId == Guid.Empty
            || result.ObservedAsOf is null || result.KnowledgeAsOf is null
            || result.Inputs.Where(pin => pin.Kind == "SecurityTerms").ToArray() is not [var terms]
            || terms.Id != result.SecurityId || terms.Version != explanation.SecurityVersion
            || result.Inputs.Where(pin => pin.Kind == "PriceSelectionReceipt").ToArray() is not [var price]
            || price.Id != receiptId || price.AsOf != result.ObservedAsOf || price.RecordedAt != result.KnowledgeAsOf
            || !inputs.TryGetProperty("security", out var security) || !inputs.TryGetProperty("priceSelection", out var selection)
            || !inputs.TryGetProperty("book", out var book) || book.ValueKind != JsonValueKind.Object
            || security.ValueKind != JsonValueKind.Object || selection.ValueKind != JsonValueKind.Object)
            return null;

        var options = AssetPositionValuationIdentity.JsonOptions;
        var bookSnapshot = book.Deserialize<LedgerBookDto>(options);
        if (bookSnapshot is null || bookSnapshot.LedgerBookId != result.LedgerBookId
            || bookSnapshot.FundProfileId != result.FundProfileId || bookSnapshot.FundStructureNodeId == Guid.Empty
            || !Enum.IsDefined(bookSnapshot.FundStructureNodeKind))
            return null;
        var securitySnapshot = security.Deserialize<SecurityDetailDto>(options);
        var priceSnapshot = selection.Deserialize<SecurityPriceGoldenCopyDto>(options);
        return securitySnapshot?.SecurityId == result.SecurityId && securitySnapshot.Version == explanation.SecurityVersion
            && priceSnapshot?.SecurityId == result.SecurityId && priceSnapshot.SelectionReceiptId == receiptId
            && priceSnapshot.PriceAsOf == result.ObservedAsOf && priceSnapshot.KnowledgeAsOf == result.KnowledgeAsOf
            && Sha256Digest.FixedEquals(explanation.PriceSelectionContentSha256,
                Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(priceSnapshot, options)))
            ? bookSnapshot : null;
    }
}
