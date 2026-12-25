using System.Text.Json.Serialization;

namespace Meridian.Contracts.AccountingSystem;

/// <summary>
/// The Meridian-native, versioned trial-balance exchange contract (<c>meridian.trial-balance</c> v1).
/// One CSV row is one account balance in one native currency for one entity scope and one as-of date.
/// The file is external evidence for reconciliation only: accepting it never posts to the Meridian ledger.
/// </summary>
public static class TrialBalanceFileSchema
{
    public const string SchemaId = "meridian.trial-balance";
    public const int SchemaVersion = 1;
    public const string ProviderId = "trial-balance-file";
    public const string ProviderDisplayName = "Trial balance file (meridian.trial-balance v1)";

    public const string SchemaVersionField = "schema_version";
    public const string AccountCode = "account_code";
    public const string AccountName = "account_name";
    public const string AccountType = "account_type";
    public const string Currency = "currency";
    public const string Debit = "debit";
    public const string Credit = "credit";
    public const string Balance = "balance";
    public const string AsOfDate = "as_of_date";
    public const string ExternalAccountId = "external_account_id";
    public const string SourceRecordId = "source_record_id";

    /// <summary>Columns written by the canonical export, in order.</summary>
    public static readonly IReadOnlyList<string> CanonicalColumns =
    [
        SchemaVersionField, AccountCode, AccountName, AccountType, Currency, Debit, Credit, AsOfDate,
        ExternalAccountId, SourceRecordId
    ];

    /// <summary>Every field a column map may bind to a source header.</summary>
    public static readonly IReadOnlyList<string> MappableFields =
    [
        SchemaVersionField, AccountCode, AccountName, AccountType, Currency, Debit, Credit, Balance, AsOfDate,
        ExternalAccountId, SourceRecordId
    ];

    /// <summary>Account types the contract accepts. They are stated by the source, never inferred from names.</summary>
    public static readonly IReadOnlyList<string> AccountTypes = ["Asset", "Liability", "Equity", "Revenue", "Expense"];
}

/// <summary>How the source states which side of the ledger a balance sits on.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrialBalanceFileSignConventionDto>))]
public enum TrialBalanceFileSignConventionDto
{
    /// <summary>Separate non-negative <c>debit</c> and <c>credit</c> columns; a blank cell is absent, not zero.</summary>
    DebitCreditColumns,

    /// <summary>One signed <c>balance</c> column; positive is a debit balance.</summary>
    SignedBalanceDebitPositive,

    /// <summary>One signed <c>balance</c> column; positive is a credit balance.</summary>
    SignedBalanceCreditPositive
}

/// <summary>What the balances in the file measure. Stated by the operator, never inferred.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrialBalanceFileBalanceScopeDto>))]
public enum TrialBalanceFileBalanceScopeDto
{
    /// <summary>
    /// Cumulative balances at period end: balance-sheet accounts from inception, revenue and expense
    /// accounts from the fiscal-year start (earlier results rolled into retained earnings).
    /// </summary>
    CumulativeBalances,

    /// <summary>Gross activity between period start and period end only.</summary>
    PeriodActivity
}

[JsonConverter(typeof(JsonStringEnumConverter<TrialBalanceFileIssueSeverityDto>))]
public enum TrialBalanceFileIssueSeverityDto
{
    Error,
    Warning
}

/// <summary>How a staged file relates to the trial balance already retained for the same scope.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrialBalanceFileClassificationDto>))]
public enum TrialBalanceFileClassificationDto
{
    /// <summary>No trial-balance file has been accepted for this scope.</summary>
    New,

    /// <summary>The same content and interpretation is already the retained trial balance; accepting is a no-op.</summary>
    Unchanged,

    /// <summary>The scope already has a different accepted file; accepting supersedes it and keeps the original receipt.</summary>
    Revision
}

/// <summary>A file plus every interpretation decision needed to read it. Nothing here is inferred later.</summary>
public sealed record TrialBalanceFileRequestDto(
    string FileName,
    string Content,
    string FundProfileId,
    Guid? LedgerBookId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    TrialBalanceFileBalanceScopeDto BalanceScope,
    TrialBalanceFileSignConventionDto SignConvention = TrialBalanceFileSignConventionDto.DebitCreditColumns,
    DateOnly? FiscalYearStart = null,
    string? RetainedEarningsAccountCode = null,
    IReadOnlyDictionary<string, string>? ColumnMap = null,
    string? SourceSystem = null,
    string? TenantId = null,
    string? CompanyId = null)
{
    /// <summary>
    /// The bytes of an Excel workbook (.xlsx), sent instead of <see cref="Content"/>, which stays empty.
    /// The first visible worksheet is read; a formula is refused, never evaluated.
    /// </summary>
    public string? WorkbookBase64 { get; init; }
}

public sealed record TrialBalanceFileAcceptRequestDto(
    TrialBalanceFileRequestDto File,
    string PreviewToken,
    string Actor);

public sealed record TrialBalanceFileIssueDto(
    string Code,
    TrialBalanceFileIssueSeverityDto Severity,
    string Message,
    int? RowNumber = null,
    string? Field = null);

/// <summary>One accepted row. Debit and credit are the source's own sides after the declared sign convention.</summary>
public sealed record TrialBalanceFileRowDto(
    int RowNumber,
    string ExternalAccountId,
    string AccountCode,
    string AccountName,
    string AccountType,
    string Currency,
    decimal Debit,
    decimal Credit,
    string? SourceRecordId = null);

/// <summary>Totals are kept per native currency and are never summed across currencies.</summary>
public sealed record TrialBalanceFileCurrencyTotalDto(
    string Currency,
    int RowCount,
    decimal Debit,
    decimal Credit,
    decimal Difference,
    bool Balanced);

/// <summary>
/// A read-only staging result. <see cref="PreviewToken"/> binds the exact bytes, interpretation and
/// destination scope; acceptance with any other content, column map or scope is refused.
/// </summary>
public sealed record TrialBalanceFilePreviewDto(
    string SchemaId,
    int SchemaVersion,
    string ProviderId,
    string FundProfileId,
    Guid? LedgerBookId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    TrialBalanceFileBalanceScopeDto BalanceScope,
    TrialBalanceFileSignConventionDto SignConvention,
    string ContentSha256,
    string InterpretationSha256,
    string PreviewToken,
    bool CanAccept,
    TrialBalanceFileClassificationDto Classification,
    string? RetainedContentSha256,
    int SourceRowCount,
    int RejectedRowCount,
    IReadOnlyList<TrialBalanceFileRowDto> Rows,
    IReadOnlyList<TrialBalanceFileCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<TrialBalanceFileIssueDto> Issues);

/// <summary>Durable evidence of one accepted file, retained even after a later revision supersedes it.</summary>
public sealed record TrialBalanceFileReceiptDto(
    string ReceiptId,
    string ImportId,
    string FundProfileId,
    Guid? LedgerBookId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    TrialBalanceFileBalanceScopeDto BalanceScope,
    TrialBalanceFileSignConventionDto SignConvention,
    string FileName,
    string? SourceSystem,
    string ContentSha256,
    string InterpretationSha256,
    string PreviewToken,
    string Actor,
    DateTimeOffset AcceptedAtUtc,
    TrialBalanceFileClassificationDto Classification,
    string? SupersedesContentSha256,
    IReadOnlyList<TrialBalanceFileRowDto> Rows,
    IReadOnlyList<TrialBalanceFileCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<TrialBalanceFileIssueDto> Warnings,
    string? TenantId = null,
    string? CompanyId = null)
{
    /// <summary>Fiscal-year start the file was read with. Null for period activity and for receipts retained before this field existed.</summary>
    public DateOnly? FiscalYearStart { get; init; }

    /// <summary>Retained-earnings account the file was read with, when one was stated.</summary>
    public string? RetainedEarningsAccountCode { get; init; }

    /// <summary>Contract field to source column, as accepted. Null for receipts retained before this field existed.</summary>
    public IReadOnlyDictionary<string, string>? ColumnMap { get; init; }
}

public sealed record TrialBalanceFileAcceptResultDto(
    TrialBalanceFileReceiptDto Receipt,
    AccountingSystemImportDetailDto Import,
    bool AlreadyAccepted);

/// <summary>Meridian's own posted balances written in the v1 contract, with the scope it was computed for.</summary>
public sealed record TrialBalanceFileExportDto(
    string SchemaId,
    int SchemaVersion,
    string FundProfileId,
    Guid LedgerBookId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    TrialBalanceFileBalanceScopeDto BalanceScope,
    string Currency,
    string FileName,
    string Content,
    string ContentSha256,
    int RowCount,
    IReadOnlyList<TrialBalanceFileCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<string> Limitations)
{
    /// <summary>The same rows as Parquet, when the request asked for it. Import reads the CSV only.</summary>
    public TrialBalanceFileParquetDto? Parquet { get; init; }
}

/// <summary>The v1 rows with exact DECIMAL amounts and unescaped text.</summary>
public sealed record TrialBalanceFileParquetDto(string FileName, string ContentBase64, string ContentSha256);

/// <summary>Which posted Meridian balances to write in the v1 contract.</summary>
public sealed record TrialBalanceFileExportRequestDto(
    string FundProfileId,
    Guid LedgerBookId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    TrialBalanceFileBalanceScopeDto BalanceScope,
    DateOnly? FiscalYearStart = null,
    string? RetainedEarningsAccountCode = null,
    string? TenantId = null,
    string? CompanyId = null,
    bool IncludeParquet = false);
