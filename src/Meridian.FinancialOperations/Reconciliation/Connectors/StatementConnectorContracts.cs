using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Describes a statement connector so operators can discover what formats can be imported
/// and whether the connector can fetch statements remotely in addition to accepting files.
/// </summary>
public sealed record StatementConnectorDescriptor(
    string ConnectorId,
    string DisplayName,
    IReadOnlyList<string> FileExtensions,
    bool SupportsFileImport,
    bool SupportsRemoteFetch,
    bool RequiresMappingProfile,
    string? DefaultProfileId);

/// <summary>
/// A statement source handed to a connector: either an operator upload or the retained
/// document produced by a remote fetch.
/// </summary>
public sealed record StatementSourceDocument(
    string FileName,
    ReadOnlyMemory<byte> Content,
    string? MappingProfileId = null,
    string? ExternalAccountId = null)
{
    public string? StatementSelector { get; init; }
    public DateOnly? BankStatementDate { get; init; }
    public string? ExpectedBankCurrency { get; init; }

    /// <summary>
    /// Reads a minor-unit currency (<c>GBp</c>) as imports did before it was refused, so a source that is
    /// already retained resolves to its retained result. Callers must prove that the result exists before
    /// they use this reading. A new import never sets it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RetainedReplay { get; init; }
}

public enum StatementMappingConfidence
{
    Exact,
    Alias,
    Fuzzy,
    Unmapped
}

/// <summary>How a detected source column was mapped to a canonical statement field.</summary>
public sealed record StatementColumnMapping(
    string SourceColumn,
    StatementCanonicalField? CanonicalField,
    StatementMappingConfidence Confidence,
    decimal Score,
    string Rationale);

/// <summary>
/// A parse/mapping diagnostic. Severity is "Error", "Warning", or "Info"; only Error
/// severities block a commit.
/// </summary>
public sealed record StatementParseIssue(
    string Code,
    string Severity,
    int? RowNumber,
    string? Field,
    string Message)
{
    public const string ErrorSeverity = "Error";
    public const string WarningSeverity = "Warning";
    public const string InfoSeverity = "Info";

    public static StatementParseIssue Error(string code, string message, int? rowNumber = null, string? field = null) =>
        new(code, ErrorSeverity, rowNumber, field, message);

    public static StatementParseIssue Warning(string code, string message, int? rowNumber = null, string? field = null) =>
        new(code, WarningSeverity, rowNumber, field, message);

    public static StatementParseIssue Info(string code, string message, int? rowNumber = null, string? field = null) =>
        new(code, InfoSeverity, rowNumber, field, message);
}

/// <summary>
/// Which booked balance a statement connector emits as its <see cref="StatementRecordKind.CashBalance"/> row.
/// Reconciliation runs always use <see cref="Closing"/>; <see cref="Opening"/> is an explicit opt-in used only
/// by shadow-mode onboarding to read the incumbent's opening booked balance (camt.053 OPBD, BAI2 010 only).
/// </summary>
public enum StatementBalanceRole
{
    Closing,
    Opening
}

/// <summary>
/// The kind of statement data a canonical record carries. Mirrors the Domain
/// <c>StatementRowKind</c> taxonomy so mixed statements (positions + transactions +
/// cash + fees + dividends) classify identically across every connector.
/// </summary>
public enum StatementRecordKind
{
    Position,
    CashBalance,
    Transaction,
    Fee,
    Dividend
}

/// <summary>
/// What a position row says about its instrument. Null means the statement did not say.
/// </summary>
/// <param name="AssetClass">A Security Master asset class name.</param>
/// <param name="PrincipalFactor">Share of a bond's face that is still outstanding, or its inflation adjustment.</param>
/// <param name="AccruedInterest">Signed like the quantity, in the row's currency.</param>
public sealed record StatementInstrumentTerms(
    string? AssetClass,
    string? Name = null,
    string? Cusip = null,
    string? Isin = null,
    decimal? ContractMultiplier = null,
    DateOnly? Expiration = null,
    decimal? PrincipalFactor = null,
    decimal? AccruedInterest = null);

/// <summary>
/// One canonical statement row as produced by a connector; rendered deterministically to
/// the canonical CSV artifact on commit.
/// </summary>
public sealed record StatementCanonicalRecord(
    StatementRecordKind Kind,
    string Account,
    string Symbol,
    decimal Quantity,
    decimal Price,
    decimal CashAmount,
    string ActivityType,
    DateOnly TradeDate,
    DateOnly? SettlementDate = null,
    string? Currency = null,
    decimal? FeesCommission = null,
    string? ExternalTransactionId = null,
    string? ActivityCategory = null,
    string? ActivitySubtype = null,
    string? ProviderActivityCode = null,
    string? RelatedTransactionId = null,
    string? OrderId = null,
    string? Description = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SecurityId { get; init; }
    /// <summary>Broker-reported net realized gain after acquisition and selling costs, in statement currency.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ReportedRealizedGain { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReceiptAllocations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObligationKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ProjectedCashFlowId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BankStatementSourceRowDto? BankSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Ledger.ActivityJournalPreview? JournalPreview { get; init; }

    /// <summary>
    /// Read from the source each time and never retained with the row, so retained evidence keeps its form
    /// and statements imported before this was read supply it too.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StatementInstrumentTerms? Instrument { get; init; }

    // The declaration's amount measures the receivable. Only settlement moves cash.
    // Never alter the original signed amount used for accrual, audit or replay.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDividendDeclaration => Kind == StatementRecordKind.Dividend &&
        string.Equals(ProviderActivityCode?.Trim(), "dividend-declaration", StringComparison.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal CashMovement => IsDividendDeclaration ? 0m : CashAmount;
}

/// <summary>
/// Structural fingerprint of a parsed source used for format-drift detection: when a
/// custodian silently changes its export layout, the column set diff surfaces before
/// rows are mapped incorrectly.
/// </summary>
public sealed record StatementFormatFingerprint(
    string Sha256,
    IReadOnlyList<string> NormalizedColumns,
    string Delimiter);

public sealed record StatementParseResult(
    string ConnectorId,
    string? ProfileId,
    IReadOnlyList<string> DetectedColumns,
    IReadOnlyList<StatementColumnMapping> ColumnMappings,
    IReadOnlyList<StatementCanonicalRecord> Records,
    IReadOnlyList<StatementParseIssue> Issues,
    StatementFormatFingerprint Fingerprint,
    IReadOnlyList<BrokerageAccountSnapshotDto>? AccountSnapshots = null,
    IReadOnlyList<BrokerageActivityEventDto>? ActivityEvents = null,
    IReadOnlyList<BrokerageActivityCursorDto>? ActivityCursors = null,
    IReadOnlyList<BrokerageTaxLotSnapshotDto>? TaxLots = null,
    IReadOnlyList<BrokerageBorrowPositionSnapshotDto>? BorrowPositions = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutedMappingFingerprint { get; init; }
    public BankStatementPreviewDto? BankStatement { get; init; }
    public IReadOnlyDictionary<int, int> BankDuplicates { get; init; } = new Dictionary<int, int>();

    public IReadOnlyList<StatementChoiceDto> StatementChoices { get; init; } = [];
    public StatementChoiceDto? SelectedStatement { get; init; }

    // Only complete, mapped CSV rows carry physical-line lineage. A structural error can
    // truncate parsing, so it must never qualify as a row-level quarantine.
    internal IReadOnlyList<int> CsvSourceLines { get; init; } = [];
    internal IReadOnlyDictionary<int, string?> CsvRejectedAccounts { get; init; } = new Dictionary<int, string?>();
    public DateOnly? ReportedStart { get; init; }
    public DateOnly? ReportedEnd { get; init; }

    public bool HasErrors => Issues.Any(static issue =>
        string.Equals(issue.Severity, StatementParseIssue.ErrorSeverity, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every row this parse retains, canonical and evidence-only alike. The record cap was applied to
    /// <see cref="Records"/> alone, which five sibling collections bypass entirely - a connector can
    /// return one canonical row and hundreds of thousands of tax lots, borrow positions, account
    /// snapshots, activity events or cursors, stay under the cap, and still have every one of them
    /// serialized into the retained canonical-evidence artifact.
    ///
    /// Bounding this total at the service is what makes the cap a property of the seam rather than of
    /// whichever loops a connector author remembered to guard. Per-connector guards still matter, because
    /// they refuse before the allocation happens rather than after; this is the backstop none of them can
    /// leave open, including connectors written later.
    /// </summary>
    public int TotalRetainedRows =>
        Records.Count
        + (AccountSnapshots?.Count ?? 0)
        + (ActivityEvents?.Count ?? 0)
        + (ActivityCursors?.Count ?? 0)
        + (TaxLots?.Count ?? 0)
        + (BorrowPositions?.Count ?? 0);
}

/// <summary>
/// Additive canonical evidence retained beside the reconciliation CSV. The CSV remains the
/// stable row-ingestion contract; this sidecar preserves account, cursor, options, borrow,
/// and tax-lot detail without flattening missing values into zeroes.
/// </summary>
/// <param name="FundAccountId">
/// The ownership-checked fund account the import was committed for. Readers that expose this
/// evidence across tenants scope it by this owner; evidence retained before it was recorded has
/// no owner and is shown to no tenant.
/// </param>
public sealed record StatementCanonicalEvidenceArtifact(
    string ConnectorId,
    string? ProfileId,
    DateTimeOffset RetainedAtUtc,
    StatementFormatFingerprint Fingerprint,
    IReadOnlyList<StatementCanonicalRecord> Records,
    IReadOnlyList<BrokerageAccountSnapshotDto> AccountSnapshots,
    IReadOnlyList<BrokerageActivityEventDto> ActivityEvents,
    IReadOnlyList<BrokerageActivityCursorDto> ActivityCursors,
    IReadOnlyList<BrokerageTaxLotSnapshotDto> TaxLots,
    IReadOnlyList<BrokerageBorrowPositionSnapshotDto> BorrowPositions,
    string? FundAccountId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StatementChoiceDto? SelectedStatement { get; init; }
    public DateOnly? ReportedStart { get; init; }
    public DateOnly? ReportedEnd { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BankStatementPreviewDto? BankStatement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutedMappingFingerprint { get; init; }
}

/// <summary>Strength of the evidence used to select a parser. Only one strongest match is eligible.</summary>
public enum StatementDocumentMatch
{
    None = 0,
    Fallback = 1,
    Extension = 2,
    Structure = 3
}

/// <summary>
/// Parses a source statement document into normalized statement entities and parse issues.
/// </summary>
public interface IStatementConnector
{
    StatementConnectorDescriptor Descriptor { get; }

    /// <summary>Extension and content sniffing; used for connector auto-detection.</summary>
    bool CanHandle(StatementSourceDocument document);

    /// <summary>
    /// Inspect a bounded prefix without parsing or committing. Existing connectors are
    /// treated as extension matches until they declare stronger structural evidence.
    /// </summary>
    StatementDocumentMatch Match(StatementSourceDocument document) =>
        CanHandle(document) ? StatementDocumentMatch.Extension : StatementDocumentMatch.None;

    Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default);
}

/// <summary>Which remote datasets a fetch-capable connector should pull.</summary>
[Flags]
public enum StatementFetchDatasets
{
    Activity = 1,
    Positions = 2,
    All = Activity | Positions
}

/// <summary>
/// Requests remote statement data. When <see cref="UntilExclusive"/> is set, the connector must
/// enforce the exact half-open window or fail closed.
/// </summary>
public sealed record StatementFetchRequest(
    string ConnectorId,
    string ExternalAccountId,
    DateTimeOffset? Since = null,
    string? MappingProfileId = null,
    StatementFetchDatasets Datasets = StatementFetchDatasets.All,
    DateTimeOffset? UntilExclusive = null);

/// <summary>
/// A connector that can pull statements from a remote source. Fetch yields a retained
/// document that <see cref="IStatementConnector.ParseAsync"/> then consumes, keeping a
/// single parse path and raw evidence for every import regardless of origin.
/// A connector must not silently ignore <see cref="StatementFetchRequest.UntilExclusive"/>.
/// </summary>
public interface IFetchingStatementConnector : IStatementConnector
{
    Task<StatementSourceDocument> FetchAsync(StatementFetchRequest request, CancellationToken ct = default);
}

/// <summary>
/// Maps canonical activity types (position, cash, cashbalance, trade, fee, dividend, div)
/// to record kinds with the same semantics as the downstream reconciliation row classifier,
/// so every connector buckets mixed-kind statements identically.
/// </summary>
public static class StatementRecordKindResolver
{
    public static StatementRecordKind Resolve(string canonicalActivityType)
    {
        if (canonicalActivityType.Equals("position", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRecordKind.Position;
        }

        if (canonicalActivityType.Equals("cash", StringComparison.OrdinalIgnoreCase)
            || canonicalActivityType.Equals("cashbalance", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRecordKind.CashBalance;
        }

        if (canonicalActivityType.Equals("fee", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRecordKind.Fee;
        }

        if (canonicalActivityType.Equals("dividend", StringComparison.OrdinalIgnoreCase)
            || canonicalActivityType.Equals("div", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRecordKind.Dividend;
        }

        return StatementRecordKind.Transaction;
    }
}
