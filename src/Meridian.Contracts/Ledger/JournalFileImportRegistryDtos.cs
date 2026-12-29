using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// One retained revision of a journal import profile. Revisions are append-only: a change is saved as
/// the next revision, so the profile a draft's evidence names can always be read again.
/// </summary>
public sealed record JournalFileImportProfileRecordDto(
    JournalFileImportProfileDto Profile,
    string ProfileFingerprint,
    string SavedBy,
    DateTimeOffset SavedAtUtc);

/// <summary>The current revision of each profile saved for a fund.</summary>
/// <param name="Profiles">Current revisions, by profile id.</param>
/// <param name="Unreadable">Saved profiles whose retained history failed its check and is not offered.</param>
public sealed record JournalFileImportProfileListDto(
    IReadOnlyList<JournalFileImportProfileRecordDto> Profiles,
    int Unreadable);

/// <summary>
/// Saves the next revision of a profile. <paramref name="ExpectedRevision"/> is the revision the
/// change was based on (0 for a new profile); a different current revision is refused. The server
/// numbers the revision and ignores the one inside <paramref name="Profile"/>.
/// </summary>
public sealed record SaveJournalFileImportProfileRequestDto(
    string FundProfileId,
    JournalFileImportProfileDto Profile,
    int ExpectedRevision,
    string? Actor = null);

/// <summary>Asks what columns a ledger file has. The file is read, not retained or interpreted.</summary>
/// <param name="ContentBase64">The file bytes.</param>
/// <param name="Delimiter">Column separator to read a text file with; proposed from the header when omitted.</param>
public sealed record InspectLedgerFileRequestDto(string ContentBase64, string? Delimiter = null);

/// <summary>A ledger file's columns and first rows, so columns can be matched without opening the file elsewhere.</summary>
/// <param name="Format"><c>DelimitedText</c> or <c>Workbook</c>.</param>
/// <param name="Delimiter">The separator used; null for a workbook.</param>
/// <param name="Columns">Header names in file order.</param>
/// <param name="SampleRows">The first data rows as text, dates written yyyy-MM-dd.</param>
/// <param name="Notes">How the file was read, such as which worksheet.</param>
/// <param name="Problem">Why the file could not be read; null when it was.</param>
public sealed record LedgerFileLayoutDto(
    string Format,
    string? Delimiter,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> SampleRows,
    IReadOnlyList<string> Notes,
    string? Problem = null)
{
    /// <summary>Columns whose headings match a known name for a field. The operator confirms each one.</summary>
    public IReadOnlyList<LedgerColumnSuggestionDto> Suggestions { get; init; } = [];
}

/// <summary>The columns that could hold one field. More than one means the operator must choose between them.</summary>
/// <param name="Field">The profile or contract field, as its file format names it.</param>
/// <param name="Columns">Matching headings, exactly as the file writes them. Never empty.</param>
public sealed record LedgerColumnSuggestionDto(string Field, IReadOnlyList<string> Columns);

/// <summary>How far an acceptance got.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JournalFileImportReceiptStateDto>))]
public enum JournalFileImportReceiptStateDto
{
    /// <summary>
    /// Drafts were being created and no outcome was recorded. If it is not running now, the process stopped:
    /// some of the planned drafts may exist.
    /// </summary>
    Started = 0,

    /// <summary>Every planned draft was created.</summary>
    Completed = 1,

    /// <summary>Creation stopped at an error. <see cref="JournalFileImportReceiptRecordDto.CreatedDrafts"/> lists the drafts found afterwards.</summary>
    Interrupted = 2
}

/// <summary>
/// What is retained about one acceptance. It is written before the first draft is created and again
/// with the outcome, so an interrupted import leaves evidence too. It carries the whole profile the
/// file was read with. It proves what was imported as drafts, never that anything was posted. If one
/// operator sends the same acceptance twice at once, both receipts name the same drafts.
/// </summary>
public sealed record JournalFileImportReceiptRecordDto(
    string ReceiptId,
    JournalFileImportReceiptStateDto State,
    string FundProfileId,
    Guid LedgerBookId,
    string EntityId,
    AccountingBasisKindDto AccountingBasis,
    string FileName,
    string FileSha256,
    string PreviewFingerprint,
    JournalFileImportProfileDto Profile,
    string ProfileFingerprint,
    string Actor,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    IReadOnlyList<string> PlannedJournals,
    IReadOnlyList<JournalFileImportCreatedDraftDto> CreatedDrafts,
    IReadOnlyList<string> SkippedDuplicates,
    IReadOnlyList<string> UnappliedCorrections,
    IReadOnlyList<string> RejectedJournals,
    IReadOnlyList<string> NotSelected,
    IReadOnlyList<JournalFileImportCurrencyTotalDto> CurrencyTotals,
    string? EvidenceHash = null);

/// <summary>Retained acceptances, newest first.</summary>
/// <param name="Receipts">The receipts read.</param>
/// <param name="Truncated">Older receipts exist beyond the limit.</param>
/// <param name="Unreadable">Receipts whose content hash check failed and that are not shown.</param>
public sealed record JournalFileImportReceiptListDto(
    IReadOnlyList<JournalFileImportReceiptRecordDto> Receipts,
    bool Truncated,
    int Unreadable);

/// <summary>
/// A journal marked New whose number and content are identical to a draft imported under a different
/// source namespace. Importing it would record the same journal twice.
/// </summary>
public sealed record JournalFileImportPossibleDuplicateDto(
    string ExternalJournalId,
    Guid RetainedJournalEntryId,
    string RetainedSourceNamespace);
