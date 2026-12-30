using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>An exact account balance and its retained journal-line population in a generated report.</summary>
public sealed record ReportLedgerAmountBindingDto(
    string AmountId,
    string Label,
    decimal Amount,
    string Currency,
    LedgerAmountScopeDto Scope,
    IReadOnlyList<Guid> JournalEntryIds,
    IReadOnlyList<Guid> LedgerEntryIds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubjectId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSnapshotHash { get; init; }

    /// <summary>
    /// Server-owned answer to whether the current caller may open this amount's proof. Set only on
    /// API responses; retained bindings leave it null, and clients treat an absent value as denied.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ProofAvailable { get; init; }

    /// <summary>Exact decimal for the response. Omitted from retained bindings.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AmountText { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AmountPassportReferenceDto? AmountPassport { get; init; }

    /// <summary>
    /// The statement row this amount reproduces, set only on API responses. Retained bindings leave it
    /// null so the certified population bytes are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportAmountStatementRowDto? StatementRow { get; init; }

    /// <summary>
    /// The retained comparative prior-period amount for the same statement row, measure and
    /// population, set only on API responses. Null when the run retained no comparison period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ComparativeAmountId { get; init; }
}

/// <summary>
/// Identifies the statement-control row behind a retained report amount. ComparisonPeriodId is set
/// for comparative (prior-period) rows; CapitalInvestorId is set for per-investor Partners' Capital rows.
/// </summary>
public sealed record ReportAmountStatementRowDto(
    string Statement,
    string RowKey,
    string Measure,
    string? ComparisonPeriodId = null,
    string? CapitalInvestorId = null);
