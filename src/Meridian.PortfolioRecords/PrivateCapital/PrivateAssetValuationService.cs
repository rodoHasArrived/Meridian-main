using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Storage.FundAccounts;

namespace Meridian.PortfolioRecords.PrivateCapital;

/// <summary>Keeps the document behind a valuation and proves later that it is still the same one.</summary>
public interface IPrivateAssetValuationDocuments
{
    /// <summary>Retains the bytes once per valuation. A retry with the same bytes returns the same document.</summary>
    Task<PrivateCapitalEvidence> RetainAsync(PrivateCapitalScope scope, Guid privateAssetId, Guid valuationId,
        string fileName, string contentType, byte[] content, string actor, CancellationToken ct);

    /// <summary>The exact retained bytes, or null when they are missing or no longer match their digest.</summary>
    Task<byte[]?> OpenAsync(PrivateCapitalScope scope, PrivateCapitalEvidence document, CancellationToken ct);
}

/// <summary>One asset's valuations and what the latest one can be relied on for.</summary>
public sealed record PrivateAssetValuationStanding(
    string State, int? AgeDays, PrivateAssetValuationDto? Current, IReadOnlyList<PrivateAssetValuationDto> History)
{
    public static PrivateAssetValuationStanding None { get; } = new(PrivateAssetValuationStates.NoValuation, null, null, []);

    /// <summary>A stale value still counts, flagged. A value whose document cannot be shown does not.</summary>
    public bool CountsInTotal(string baseCurrency)
        => State is PrivateAssetValuationStates.Current or PrivateAssetValuationStates.Stale
            && string.Equals(Current?.Currency, baseCurrency?.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Dated values for assets no institution reports on. Every value carries its date, its method and a retained
/// document. Nothing here posts a journal, prices a security or is treated as an independent review.
/// </summary>
/// <remarks>
/// Rows are appended to the tenant and company partition of <see cref="IPrivateCapitalRecordStore"/>. A correction
/// is a new row naming the one it replaces. The document is retained before the row, so an interrupted request can
/// leave a document without a value but never a value without a document.
/// </remarks>
public sealed class PrivateAssetValuationService(
    IPrivateCapitalRecordStore store, IPrivateAssetValuationDocuments documents, TimeProvider? timeProvider = null)
{
    internal const string RecordKind = "private-asset-valuation";
    private const decimal MaximumValue = 1_000_000_000_000_000_000m;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The caller has already established that the asset exists and that the actor may value it.</summary>
    public async Task<PrivateAssetValuationDto> RecordAsync(PrivateCapitalScope scope, Guid privateAssetId, string actor,
        RecordPrivateAssetValuationRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new UnauthorizedAccessException("An authenticated operator is required.");
        ArgumentNullException.ThrowIfNull(request);
        if (privateAssetId == Guid.Empty || request.ValuationId == Guid.Empty || request.SupersedesValuationId == Guid.Empty)
            throw new ArgumentException("Asset and valuation identities are required.");

        var (content, contentType) = PrivateAssetDocumentFile.Read(request.DocumentName, request.DocumentBase64);
        var candidate = Normalize(privateAssetId, actor.Trim(), request, content, contentType);
        var retained = Read(await store.ReadAsync(scope, ct).ConfigureAwait(false));
        if (Replay(retained, candidate) is { } earlier)
            return earlier;
        RequireConsistent(retained, candidate);

        var document = await documents.RetainAsync(scope, privateAssetId, candidate.ValuationId, candidate.DocumentName,
            contentType, content, candidate.RecordedBy, ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(document.ContentHash, candidate.Document.ContentHash))
            throw new InvalidOperationException("The retained document does not match the uploaded file. Nothing was recorded.");
        candidate = candidate with { Document = document };

        var result = candidate;
        await store.AppendAsync(scope, records =>
        {
            var latest = Read(records);
            if (Replay(latest, candidate) is { } concurrent)
            {
                result = concurrent;
                return [];
            }
            RequireConsistent(latest, candidate);
            return [new PrivateCapitalStoredRecord(RecordKind, candidate.ValuationId, JsonSerializer.Serialize(candidate, Json))];
        }, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>Every requested asset, including the ones nobody has valued yet.</summary>
    public async Task<IReadOnlyDictionary<Guid, PrivateAssetValuationStanding>> ReadAsync(
        PrivateCapitalScope scope, IReadOnlyCollection<Guid> privateAssetIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(privateAssetIds);
        var byAsset = Read(await store.ReadAsync(scope, ct).ConfigureAwait(false)).ToLookup(static row => row.PrivateAssetId);
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var result = new Dictionary<Guid, PrivateAssetValuationStanding>();
        foreach (var id in privateAssetIds.Distinct())
        {
            var replacedBy = byAsset[id].Where(static row => row.SupersedesValuationId is not null)
                .ToDictionary(static row => row.SupersedesValuationId!.Value, static row => row.ValuationId);
            var history = byAsset[id]
                .Select(row => row with { SupersededByValuationId = replacedBy.TryGetValue(row.ValuationId, out var by) ? by : null })
                .OrderByDescending(static row => row.ValuationDate).ThenByDescending(static row => row.RecordedAtUtc)
                .ToArray();
            var current = history.FirstOrDefault(static row => row.SupersededByValuationId is null);
            if (current is null)
            {
                result[id] = PrivateAssetValuationStanding.None;
                continue;
            }

            var age = PrivateAssetValuationPolicy.AgeInDays(current.ValuationDate, today);
            var state = await documents.OpenAsync(scope, current.Document, ct).ConfigureAwait(false) is null
                ? PrivateAssetValuationStates.DocumentUnavailable
                : age > PrivateAssetValuationPolicy.StaleAfterDays ? PrivateAssetValuationStates.Stale : PrivateAssetValuationStates.Current;
            result[id] = new(state, age, current, history);
        }
        return result;
    }

    /// <summary>The document behind one valuation of this asset. Null content means it could not be verified.</summary>
    public async Task<(PrivateAssetValuationDto Valuation, byte[]? Content)?> OpenDocumentAsync(
        PrivateCapitalScope scope, Guid privateAssetId, Guid valuationId, CancellationToken ct = default)
    {
        var row = Read(await store.ReadAsync(scope, ct).ConfigureAwait(false))
            .FirstOrDefault(item => item.ValuationId == valuationId && item.PrivateAssetId == privateAssetId);
        return row is null ? null : (row, await documents.OpenAsync(scope, row.Document, ct).ConfigureAwait(false));
    }

    private PrivateAssetValuationDto Normalize(Guid privateAssetId, string actor, RecordPrivateAssetValuationRequest request,
        byte[] content, string contentType)
    {
        var date = DateOnly.ParseExact(PrivateCapitalRecordService.Date(request.ValuationDate, "Valuation date"), "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture);
        if (date > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new ArgumentException("The valuation date cannot be in the future.");
        if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(request.Currency, out var stated, out _)
            || !CurrencyCodeCatalog.TryNormalizeCurrent(stated, out var currency))
            throw new ArgumentException("Currency must be a current three-letter currency code.");
        var value = PrivateCapitalRecordService.Amount(request.Value, "Value")
            ?? throw new ArgumentException("A value is required. Enter 0 only when the asset is worth nothing.");
        if (decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture) >= MaximumValue)
            throw new ArgumentException("The value is too large to be totalled exactly.");
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : PrivateCapitalRecordService.RequiredText(request.Note, "Note", 1000);
        if (request.SupersedesValuationId is not null && note is null)
            throw new ArgumentException("A correction needs a note saying what was wrong.");
        return new(request.ValuationId, privateAssetId, date, currency, value,
            PrivateCapitalRecordService.RequiredText(request.Method, "Method", 200),
            PrivateAssetDocumentFile.SafeName(request.DocumentName), contentType, content.LongLength,
            new PrivateCapitalEvidence(string.Empty, string.Empty, Sha256Digest.Compute(content)),
            note, actor, _time.GetUtcNow(), request.SupersedesValuationId);
    }

    private static PrivateAssetValuationDto? Replay(IReadOnlyList<PrivateAssetValuationDto> retained, PrivateAssetValuationDto candidate)
    {
        if (retained.FirstOrDefault(row => row.ValuationId == candidate.ValuationId) is not { } existing)
            return null;
        var same = Sha256Digest.FixedEquals(existing.Document.ContentHash, candidate.Document.ContentHash)
            && existing == candidate with
            {
                Document = existing.Document,
                RecordedAtUtc = existing.RecordedAtUtc,
                RecordedBy = existing.RecordedBy
            };
        return same ? existing : throw new InvalidOperationException("This valuation identity is already recorded with different content.");
    }

    private static void RequireConsistent(IReadOnlyList<PrivateAssetValuationDto> retained, PrivateAssetValuationDto candidate)
    {
        var rows = retained.Where(row => row.PrivateAssetId == candidate.PrivateAssetId).ToArray();
        var replaced = rows.Select(static row => row.SupersedesValuationId).OfType<Guid>().ToHashSet();
        if (candidate.SupersedesValuationId is { } corrected)
        {
            if (rows.All(row => row.ValuationId != corrected))
                throw new ArgumentException("A correction must name a valuation of the same asset.");
            if (replaced.Contains(corrected))
                throw new InvalidOperationException("That valuation has already been corrected. Correct the newer one instead.");
        }
        if (rows.Any(row => row.ValuationDate == candidate.ValuationDate && !replaced.Contains(row.ValuationId)
            && row.ValuationId != candidate.SupersedesValuationId))
            throw new InvalidOperationException("This asset already has a valuation for that date. Correct that one instead.");
    }

    private static PrivateAssetValuationDto[] Read(IReadOnlyList<PrivateCapitalStoredRecord> records)
        => records.Where(static record => record.Kind == RecordKind)
            .Select(static record => JsonSerializer.Deserialize<PrivateAssetValuationDto>(record.Payload, Json)
                ?? throw new InvalidDataException("A retained private valuation could not be read."))
            .ToArray();
}
