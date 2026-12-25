using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// How a source file expresses the side and magnitude of each journal line. There is no default:
/// a profile must state the convention because the same signed number means opposite things in
/// different general ledgers.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<JournalFileAmountConventionDto>))]
public enum JournalFileAmountConventionDto
{
    /// <summary>Separate non-negative debit and credit columns; exactly one is non-zero per line.</summary>
    DebitCreditColumns = 0,

    /// <summary>One signed amount column where a positive value is a debit and a negative value a credit.</summary>
    SignedAmountDebitPositive = 1,

    /// <summary>One signed amount column where a positive value is a credit and a negative value a debit.</summary>
    SignedAmountCreditPositive = 2
}

/// <summary>Decimal notation used by the amount cells. Thousands separators are never accepted.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JournalFileDecimalStyleDto>))]
public enum JournalFileDecimalStyleDto
{
    /// <summary><c>1234.56</c></summary>
    PointDecimal = 0,

    /// <summary><c>1234,56</c> (the file must then use a semicolon delimiter).</summary>
    CommaDecimal = 1
}

/// <summary>One explicit external-account to Meridian chart-path mapping. Accounts are never matched by similarity.</summary>
public sealed record JournalFileAccountMappingDto(string ExternalAccount, string AccountPath);

/// <summary>
/// A reusable, versioned description of one external general ledger's journal-line file
/// (<c>journal-file-profile.v1</c>). It contains column names, explicit conventions and an account
/// map only; it never contains expressions or code. Any change to it changes its fingerprint, which
/// invalidates earlier previews.
/// </summary>
public sealed record JournalFileImportProfileDto(
    string ProfileId,
    int Revision,
    string SourceNamespace,
    string JournalIdColumn,
    string AccountingDateColumn,
    string AccountColumn,
    JournalFileAmountConventionDto AmountConvention,
    IReadOnlyList<string> DateFormats,
    IReadOnlyList<JournalFileAccountMappingDto> AccountMappings,
    string? DebitColumn = null,
    string? CreditColumn = null,
    string? AmountColumn = null,
    string? CurrencyColumn = null,
    string? FixedCurrency = null,
    string? JournalMemoColumn = null,
    string? LineMemoColumn = null,
    char Delimiter = ',',
    JournalFileDecimalStyleDto DecimalStyle = JournalFileDecimalStyleDto.PointDecimal,
    string? SchemaVersionColumn = null,
    string? RequiredSchemaVersion = null,
    string? DisplayName = null)
{
    public const string ContractVersion = "journal-file-profile.v1";
}

/// <summary>
/// Requests a read-only staged preview of a journal-line file against one fund, legal entity and
/// ledger book. None of these is inferred from the file.
/// </summary>
public sealed record PreviewJournalFileImportRequestDto(
    string FundProfileId,
    Guid LedgerBookId,
    string EntityId,
    AccountingBasisKindDto AccountingBasis,
    JournalFileImportProfileDto Profile,
    string FileName,
    string ContentBase64,
    string Actor,
    string? TenantId = null,
    string? CompanyId = null);

/// <summary>
/// Creates governed workbench drafts for the new journals of a previewed file. Acceptance is bound
/// to the exact preview fingerprint: a changed file, profile, book or retained draft population
/// requires a new preview.
/// </summary>
public sealed record AcceptJournalFileImportRequestDto(
    PreviewJournalFileImportRequestDto Preview,
    string ExpectedPreviewFingerprint,
    IReadOnlyList<string>? ExternalJournalIds = null);

/// <summary>How one source journal relates to what Meridian already retains for the same source identity.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JournalFileJournalDispositionDto>))]
public enum JournalFileJournalDispositionDto
{
    /// <summary>No retained draft carries this source identity; acceptance would create a draft.</summary>
    New = 0,

    /// <summary>A retained draft carries this source identity with identical content; nothing is created.</summary>
    Duplicate = 1,

    /// <summary>
    /// A retained draft carries this source identity with different content. The original is kept;
    /// the change must be made through the workbench's governed correction lifecycle.
    /// </summary>
    Correction = 2,

    /// <summary>The journal failed file, mapping or accounting validation and cannot be accepted.</summary>
    Invalid = 3
}

public sealed record JournalFileImportIssueDto(
    string Code,
    string Message,
    int? RowNumber = null,
    string? ExternalJournalId = null,
    string? Column = null);

public sealed record JournalFileImportLineDto(
    int RowNumber,
    string ExternalAccount,
    string? AccountPath,
    AccountingTemplateLineSideDto Side,
    decimal Amount,
    string? Memo);

public sealed record JournalFileImportJournalDto(
    string ExternalJournalId,
    string SourceIdentity,
    JournalFileJournalDispositionDto Disposition,
    DateOnly? AccountingDate,
    string? Currency,
    decimal? TotalDebits,
    decimal? TotalCredits,
    string ContentSha256,
    Guid ProposedJournalEntryId,
    IReadOnlyList<JournalFileImportLineDto> Lines,
    IReadOnlyList<JournalFileImportIssueDto> Issues,
    string? Memo = null,
    Guid? RetainedJournalEntryId = null,
    string? RetainedContentSha256 = null,
    string? RetainedStatus = null);

/// <summary>
/// Native-currency control totals. Totals for different currencies are never added together. A
/// population whose journals agree in count but differ in amount shows the difference here.
/// Journals without one resolved currency are excluded and counted in
/// <see cref="JournalFileImportPreviewDto.UnresolvedCurrencyJournalCount"/>.
/// </summary>
public sealed record JournalFileImportCurrencyTotalDto(
    string Currency,
    int JournalCount,
    decimal SourceDebits,
    decimal SourceCredits,
    decimal NewDebits,
    decimal DuplicateDebits,
    decimal CorrectionDebits,
    decimal InvalidDebits);

public sealed record JournalFileImportPreviewDto(
    string PreviewFingerprint,
    string FileSha256,
    string ProfileFingerprint,
    string ProfileId,
    int ProfileRevision,
    string SourceNamespace,
    bool SchemaCompatible,
    int DataRowCount,
    IReadOnlyList<JournalFileImportJournalDto> Journals,
    IReadOnlyList<JournalFileImportIssueDto> FileIssues,
    IReadOnlyList<JournalFileImportCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<string> UnmappedAccounts,
    IReadOnlyList<string> NotCarriedColumns,
    string RejectedRowsCsv,
    DateTimeOffset GeneratedAtUtc,
    int UnresolvedCurrencyJournalCount = 0)
{
    public const string ContractVersion = "journal-file-preview.v1";

    /// <summary>True when this exact profile revision is retained on the server.</summary>
    public bool ProfileRetained { get; init; }

    /// <summary>How the file was read, such as which worksheet of a workbook.</summary>
    public IReadOnlyList<string> SourceNotes { get; init; } = [];

    /// <summary>New journals that were already imported, unchanged, under another source namespace.</summary>
    public IReadOnlyList<JournalFileImportPossibleDuplicateDto> PossibleDuplicates { get; init; } = [];

    public int NewCount => Journals.Count(journal => journal.Disposition == JournalFileJournalDispositionDto.New);

    public int DuplicateCount => Journals.Count(journal => journal.Disposition == JournalFileJournalDispositionDto.Duplicate);

    public int CorrectionCount => Journals.Count(journal => journal.Disposition == JournalFileJournalDispositionDto.Correction);

    public int InvalidCount => Journals.Count(journal => journal.Disposition == JournalFileJournalDispositionDto.Invalid);
}

public sealed record JournalFileImportCreatedDraftDto(string ExternalJournalId, Guid JournalEntryId, int Version);

/// <summary>
/// The result of an acceptance. Created drafts are in <c>Draft</c> status and still require the
/// workbench's maker-checker approval before anything is posted to the ledger.
/// </summary>
public sealed record JournalFileImportReceiptDto(
    string ReceiptId,
    string PreviewFingerprint,
    string FileSha256,
    string ProfileFingerprint,
    string SourceNamespace,
    string FundProfileId,
    Guid LedgerBookId,
    string Actor,
    DateTimeOffset AcceptedAtUtc,
    IReadOnlyList<JournalFileImportCreatedDraftDto> CreatedDrafts,
    IReadOnlyList<string> SkippedDuplicates,
    IReadOnlyList<string> UnappliedCorrections,
    IReadOnlyList<string> RejectedJournals,
    IReadOnlyList<string> NotSelected,
    IReadOnlyList<JournalFileImportCurrencyTotalDto> CurrencyTotals)
{
    /// <summary>True when this receipt can be read again from the server; see <see cref="JournalFileImportReceiptRecordDto"/>.</summary>
    public bool Retained { get; init; }
}
