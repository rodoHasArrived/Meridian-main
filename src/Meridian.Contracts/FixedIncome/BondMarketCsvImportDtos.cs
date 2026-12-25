using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Reads bond market inputs (quotes, evaluated prices, fixings, index levels, factors and ratings)
/// from CSV text delivered by a source Meridian has no connector for. The source is stated once for
/// the file; the file's own SHA-256 becomes every row's source evidence. With
/// <paramref name="Commit"/> false nothing is retained and the result says what would be. A commit
/// that gives <paramref name="ExpectedFileSha256"/> (the digest a check returned) stores only that
/// file: any other text is refused.
/// </summary>
public sealed record BondMarketCsvImportRequest(string Csv, string ProviderId, string SourceName, string EvidenceReference, bool Commit = false,
    string? ExpectedFileSha256 = null);

/// <summary>One refused cell or row. <paramref name="Row"/> counts records from 1, the header included; null concerns the whole file.</summary>
public sealed record BondMarketCsvIssueDto(int? Row, string Message);

[JsonConverter(typeof(JsonStringEnumConverter<BondMarketCsvRowStatus>))]
public enum BondMarketCsvRowStatus
{
    /// <summary>Not retained yet; a commit stores it.</summary>
    New,

    /// <summary>A higher revision of an observation already retained; a commit stores it and the earlier revision stays readable.</summary>
    Correction,

    /// <summary>The same observation, revision and facts are already retained; a commit stores nothing for it.</summary>
    AlreadyRetained
}

/// <summary>One read row as it would be retained. A rating has no numeric value; a numeric observation has no rating.</summary>
public sealed record BondMarketCsvRowDto(int Row, BondMarketCsvRowStatus Status, BondMarketObservationKind Kind, string SeriesKey,
    DateOnly EconomicDate, BondMarketValueUnit Unit, decimal? Value, string? Rating, Guid? SecurityId, string? Currency,
    string ObservationKey, long Revision);

/// <summary>
/// What the file holds. <paramref name="Accepted"/> is false when any row is refused: the file is
/// then refused as a whole and nothing is retained, so a partly read price file is never offered as
/// complete. <paramref name="Committed"/> is true only when a commit was asked for and stored.
/// <paramref name="AppendedCount"/> is what the store wrote; it is zero for a preview and for a file
/// whose rows were all retained already.
/// </summary>
public sealed record BondMarketCsvImportResult(bool Accepted, bool Committed, int Rows, int NewCount, int CorrectionCount,
    int AlreadyRetainedCount, int AppendedCount, string? FileSha256, IReadOnlyList<BondMarketCsvIssueDto> Errors,
    IReadOnlyList<BondMarketCsvIssueDto> Warnings, IReadOnlyList<BondMarketCsvRowDto> PreviewRows, int PreviewRowsOmitted);
