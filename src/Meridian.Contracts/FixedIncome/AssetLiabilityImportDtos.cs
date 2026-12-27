using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Reads a liability profile from CSV text. The profile identity, source and assumptions are stated by the user;
/// <paramref name="DefaultCurrency"/> applies only when the file has no currency column. Nothing is retained.
/// </summary>
public sealed record AlmLiabilityCsvImportRequest(string Csv, string ProfileId, string Name, string Version, string Source,
    IReadOnlyList<string>? Assumptions = null, string? DefaultCurrency = null);

/// <summary>One refused cell or row. <paramref name="Row"/> counts records from 1, the header included; null concerns the whole file.</summary>
public sealed record AlmLiabilityCsvIssueDto(int? Row, string Message);

/// <summary>
/// The read profile, or null with <paramref name="Errors"/>: a file with any error is refused as a whole, so a partial
/// liability population is never offered as complete.
/// </summary>
public sealed record AlmLiabilityCsvImportResult(AlmLiabilityProfileDto? Profile, int Rows, IReadOnlyList<AlmLiabilityCsvIssueDto> Errors,
    IReadOnlyList<AlmLiabilityCsvIssueDto> Warnings, AlmFinancingCheckDto? FinancingCheck);

[JsonConverter(typeof(JsonStringEnumConverter<AlmFinancingRecordKind>))]
public enum AlmFinancingRecordKind
{
    /// <summary>An outstanding expected payment in the account's retained cash forecasts.</summary>
    AccountCashForecast,

    /// <summary>An approved intercompany loan borrowed by the account's legal entity. It records no principal.</summary>
    IntercompanyLoan
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmFinancingMatchStrength>))]
public enum AlmFinancingMatchStrength
{
    /// <summary>Same currency, date and amount.</summary>
    Likely,

    /// <summary>Partly the same; the reason says what was and was not compared.</summary>
    Possible
}

/// <summary>A liability that may repeat an obligation Meridian already records. It is a prompt to review, never a correction.</summary>
public sealed record AlmFinancingMatchDto(string FlowId, DateOnly PaymentDate, string Currency, decimal? Amount,
    AlmFinancingMatchStrength Strength, AlmFinancingRecordKind RecordKind, string RecordId, string RecordName,
    DateOnly? RecordDate, decimal? RecordAmount, string Reason);

/// <summary>Whether one record source could be compared. An unchecked source never means that no duplicate exists.</summary>
public sealed record AlmFinancingSourceDto(AlmFinancingRecordKind Kind, bool Checked, int RecordsCompared, string Detail);

/// <summary>
/// A comparison at <paramref name="CheckedAt"/> limited to records the caller may read. It is computed on request and
/// not retained, because another reader of the same run may not have access to the same agreements.
/// </summary>
public sealed record AlmFinancingCheckDto(string MethodologyVersion, DateTimeOffset CheckedAt,
    IReadOnlyList<AlmFinancingSourceDto> Sources, IReadOnlyList<AlmFinancingMatchDto> Matches, int MatchesOmitted = 0);
