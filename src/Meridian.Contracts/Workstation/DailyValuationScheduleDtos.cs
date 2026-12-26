using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>Operator-visible state of a configured daily valuation schedule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DailyValuationScheduleStateDto>))]
public enum DailyValuationScheduleStateDto
{
    NotConfigured = 0,
    Scheduled = 1,
    Running = 2,
    DraftReady = 3,
    NoAdjustment = 4,
    Blocked = 5,
    Failed = 6,
    Posted = 7
}

/// <summary>
/// An audited decision that one held security is valued by another method, so the daily mark skips it.
/// It is accepted only for a security the daily mark refuses, never for one with a missing or stale
/// mark. A null account covers every account. The server stamps who authorized it and when.
/// </summary>
public sealed record DailyValuationExclusionDto(
    Guid SecurityId,
    string? FinancialAccountId,
    string Rationale,
    string EvidenceReference,
    string? AuthorizedBy = null,
    DateTimeOffset? AuthorizedAtUtc = null);

/// <summary>
/// The value another method gave one excluded holding on one valuation date, confirmed with the batch
/// approval. It supports the close and posts nothing. The server stamps who confirmed it and when.
/// </summary>
/// <param name="ValuationDate">Must be the date of the retained valuation run, so an old value cannot confirm a new run.</param>
/// <param name="MarketValue">Signed total value of the holding in <paramref name="Currency"/>.</param>
public sealed record DailyValuationHoldingConfirmationDto(
    Guid SecurityId,
    string? FinancialAccountId,
    DateOnly ValuationDate,
    decimal MarketValue,
    string Currency,
    string EvidenceReference,
    string? ConfirmedBy = null,
    DateTimeOffset? ConfirmedAtUtc = null);

/// <summary>A held position the latest daily valuation did not mark, under an authorized exclusion.</summary>
/// <param name="Reason">Why the daily mark refuses the instrument.</param>
/// <param name="Rationale">The operator's reason for excluding it.</param>
public sealed record DailyValuationExcludedHoldingDto(
    string Symbol,
    Guid SecurityId,
    string? FinancialAccountId,
    string? AssetClass,
    decimal Quantity,
    string Reason,
    string Rationale,
    string EvidenceReference,
    string? AuthorizedBy,
    DateTimeOffset? AuthorizedAtUtc)
{
    private const int NamedSymbols = 10;

    /// <summary>The holding's confirmed value for this run; null while the close still waits for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DailyValuationHoldingConfirmationDto? Confirmation { get; init; }

    /// <summary>
    /// The one sentence that marks a batch as partial, with the count and symbols of what it leaves
    /// out; empty when the batch covers every holding.
    /// </summary>
    public static string DescribePartialCoverage(IReadOnlyList<DailyValuationExcludedHoldingDto> excluded)
    {
        if (excluded.Count == 0)
            return "";
        var symbols = excluded.Select(static holding => holding.Symbol).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var more = symbols.Length > NamedSymbols ? $" and {symbols.Length - NamedSymbols} more" : "";
        var confirmed = excluded.Count(static holding => holding.Confirmation is not null);
        var values = confirmed > 0 ? $" {confirmed} of {excluded.Count} value(s) confirmed from other evidence." : "";
        return $"Partial batch: {excluded.Count} holding(s) are valued elsewhere and are not marked here: {string.Join(", ", symbols.Take(NamedSymbols))}{more}.{values}";
    }
}

/// <summary>
/// Shared close-cockpit projection for scheduled daily valuation work.
/// </summary>
public sealed record DailyValuationScheduleStatusDto(
    string? ScheduleId,
    string? FundProfileId,
    Guid? LedgerBookId,
    Guid? PeriodId,
    bool IsConfigured,
    bool IsEnabled,
    DateTimeOffset? NextRunAtUtc,
    DateTimeOffset? LastRunAtUtc,
    DailyValuationScheduleStateDto State,
    string Summary,
    Guid? JournalEntryId,
    IReadOnlyList<OperationsEvidenceLinkDto> EvidenceLinks,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<Guid>? JournalEntryIds = null,
    string? BatchCorrelationId = null,
    string? EntityId = null,
    string? TenantId = null,
    string? CompanyId = null)
{
    /// <summary>
    /// Every governed draft in the latest valuation batch. <see cref="JournalEntryId"/> remains
    /// the first-entry compatibility alias for older clients.
    /// </summary>
    public IReadOnlyList<Guid> JournalEntryIds { get; init; } = JournalEntryIds ?? [];

    /// <summary>
    /// Holdings the latest run left unmarked under an authorized exclusion. While any exist, the batch
    /// is partial, and the valuation part of the close stays open until each has a confirmed value.
    /// </summary>
    public IReadOnlyList<DailyValuationExcludedHoldingDto> ExcludedHoldings { get; init; } = [];
}

/// <summary>
/// One human-governed command that submits, approves, and posts every draft in the latest daily
/// valuation batch. The server derives the batch members from the retained schedule; callers
/// cannot replace the journal-entry set.
/// </summary>
public sealed record DailyValuationBatchLifecycleRequestDto(
    string ScheduleId,
    string FundProfileId,
    string Actor,
    string Notes,
    IReadOnlyList<string>? EvidenceLinks = null,
    string? TenantId = null,
    string? CompanyId = null,
    // Defaults to AutomationAssistant, not HumanOperator. This batch approves and posts journal
    // entries, and the workbench service gates those on OperationsOriginGuard.RequireHumanOperator
    // -- so a permissive default would let an un-derived origin satisfy the very control that
    // exists to require a human, which is the shape #2673 was filed for. Failing closed means a
    // caller that does not derive the origin is refused rather than waved through.
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.AutomationAssistant)
{
    public IReadOnlyList<string> EvidenceLinks { get; init; } = EvidenceLinks ?? [];

    /// <summary>
    /// Values for holdings the batch leaves out. Any number can be sent, with the approval or in a later
    /// call; a run that marked nothing has no drafts and takes confirmations alone.
    /// </summary>
    public IReadOnlyList<DailyValuationHoldingConfirmationDto> HoldingConfirmations { get; init; } = [];
}

/// <summary>Result of one governed daily-valuation batch lifecycle command.</summary>
public sealed record DailyValuationBatchLifecycleResultDto(
    string ScheduleId,
    string BatchCorrelationId,
    bool IsComplete,
    IReadOnlyList<Guid> JournalEntryIds,
    IReadOnlyList<Guid> PostedJournalEntryIds,
    IReadOnlyList<string>? Blockers = null)
{
    public IReadOnlyList<string> Blockers { get; init; } = Blockers ?? [];

    /// <summary>
    /// What the batch leaves unmarked, with each confirmed value. <see cref="IsComplete"/> speaks only for
    /// the drafts; the close also waits for every holding here to have a confirmation.
    /// </summary>
    public IReadOnlyList<DailyValuationExcludedHoldingDto> ExcludedHoldings { get; init; } = [];
}

/// <summary>
/// Read-only scheduler projection consumed by close-cockpit surfaces without taking
/// a dependency on the workstation scheduler implementation.
/// </summary>
public interface IDailyValuationScheduleStatusSource
{
    Task<DailyValuationScheduleStatusDto> GetStatusAsync(
        string? fundProfileId,
        Guid? ledgerBookId,
        string? periodId,
        CancellationToken ct = default,
        string? entityId = null,
        string? tenantId = null,
        string? companyId = null);
}
