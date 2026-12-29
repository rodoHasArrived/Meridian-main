using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Workstation;

/// <summary>Explicit bank-specific conventions on a versioned CSV mapping.</summary>
public sealed record BankStatementMappingOptionsDto(
    int Version = 1,
    string Encoding = "utf-8",
    string SignConvention = "CreditPositive");

public sealed record BankStatementSourceRowDto(
    int RowNumber,
    int Sequence,
    string? Reference,
    string? Counterparty,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? RunningBalance,
    DateOnly? StatementDate,
    int Revision,
    string RowDigest);

/// <summary>Counts are exhaustive. Totals cover only unique valid movements, in a single account currency.</summary>
public sealed record BankStatementPreviewDto(
    string ProfileId, int ProfileVersion, string ProfileDigest, string SourceDigest, string NormalizedDigest,
    DateOnly? StatementDate, int Revision, string? Currency, int Received, int Accepted, int Duplicates, int Rejected,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Inflows,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Outflows,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? ClosingBalance,
    bool DriftDetected);

public sealed record BankStatementUploadPreviewDto(
    string? PreviewId, Guid AccountId, BankStatementPreviewDto? Summary,
    IReadOnlyList<BankStatementLineDto> SampleLines, IReadOnlyList<DataUploadValidationIssueDto> Issues);
