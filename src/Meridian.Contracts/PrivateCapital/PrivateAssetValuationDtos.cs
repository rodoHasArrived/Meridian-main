namespace Meridian.Contracts.PrivateCapital;

/// <summary>How long a private valuation speaks for the asset before it is flagged.</summary>
public static class PrivateAssetValuationPolicy
{
    /// <summary>A quarterly value has this long to be replaced by the next one.</summary>
    public const int StaleAfterDays = 100;

    /// <summary>The largest document kept behind one valuation.</summary>
    public const int MaxDocumentBytes = 10 * 1024 * 1024;

    /// <summary>Whole days since the valuation date. Entering an old value today does not make it new.</summary>
    public static int AgeInDays(DateOnly valuationDate, DateOnly today) => Math.Max(0, today.DayNumber - valuationDate.DayNumber);
}

/// <summary>What a private asset's latest valuation can be relied on for.</summary>
public static class PrivateAssetValuationStates
{
    /// <summary>Documented and no older than <see cref="PrivateAssetValuationPolicy.StaleAfterDays"/>.</summary>
    public const string Current = "Current";

    /// <summary>Documented but past the declared age. It stays in the total, flagged.</summary>
    public const string Stale = "Stale";

    /// <summary>Nobody has valued it. The value is unknown, not zero.</summary>
    public const string NoValuation = "NoValuation";

    /// <summary>The document behind the latest value is missing or altered, so the value is not counted.</summary>
    public const string DocumentUnavailable = "DocumentUnavailable";
}

/// <summary>One retained valuation. Amounts are exact decimal text; a row is never edited or removed.</summary>
public sealed record PrivateAssetValuationDto(
    Guid ValuationId, Guid PrivateAssetId, DateOnly ValuationDate, string Currency, string Value, string Method,
    string DocumentName, string DocumentContentType, long DocumentBytes, PrivateCapitalEvidence Document,
    string? Note, string RecordedBy, DateTimeOffset RecordedAtUtc,
    Guid? SupersedesValuationId = null, Guid? SupersededByValuationId = null);

/// <summary>A private asset, what its latest valuation is worth relying on, and every valuation it has had.</summary>
public sealed record PrivateAssetDto(
    Guid PrivateAssetId, string DisplayName, Guid OwnerId, string OwnerName, string State, bool IsInTotal,
    int? AgeDays, PrivateAssetValuationDto? Current, IReadOnlyList<PrivateAssetValuationDto> History);

public sealed record PrivateAssetOwnerDto(Guid OwnerId, string DisplayName);

/// <summary>The private assets of one household the caller may read. <see cref="WithheldCount"/> counts the others.</summary>
public sealed record PrivateAssetRegisterDto(
    Guid FamilyOfficeId, string BaseCurrency, DateOnly AsOfDate, int StaleAfterDays, int MaxDocumentBytes,
    IReadOnlyList<PrivateAssetDto> Assets, IReadOnlyList<PrivateAssetOwnerDto> Owners,
    int WithheldCount, bool CanRecord, bool CanAddAsset, string Attestation);

/// <summary>Repeating a <paramref name="ValuationId"/> with the same content records nothing new.</summary>
public sealed record RecordPrivateAssetValuationRequest(
    Guid ValuationId, string? ValuationDate, string? Currency, string? Value, string? Method,
    string? DocumentName, string? DocumentBase64, string? Note = null, Guid? SupersedesValuationId = null);

public sealed record AddPrivateAssetRequest(Guid PrivateAssetId, Guid OwnerId, string? DisplayName);
