namespace Meridian.Contracts.Workstation;

/// <summary>Independent sources. A current journal reference is never a historical booking verdict.</summary>
public sealed record StrategyAccountingEvidenceDto(
    string RunId, string StrategyId, string RunMode, Guid AccountId, string? ArtifactId,
    string? AsOf, string? ObservationId, string? ActivationId, int? Sequence,
    IReadOnlyList<StrategyEvidenceCoverage> Coverage, IReadOnlyList<StrategyAttemptEvidence> Orders,
    IReadOnlyList<StrategyJournalReference> CurrentRunJournals, string? NextCursor)
{
    public IReadOnlyList<StrategyCommissionEvidence> CurrentCommissions { get; init; } = [];
    public IReadOnlyList<StrategyStatementAllocation> StatementAllocations { get; init; } = [];
}

/// <summary>Current, uncorrected synthetic USD share postings. Null attempt means run context only.</summary>
public sealed record StrategyCommissionEvidence(
    Guid FillId, Guid BookId, Guid PeriodId, Guid TradeJournalId, Guid? CommissionJournalId,
    string? OrderId, string? AttemptId, string Handoff, DateTimeOffset? LastAttempt,
    string TradeShares, string? FullyBookedShares, string Currency,
    string ExpectedCommission, string PostedCommission, string OutstandingCommission,
    string? ExpectedCash, string JournalCash);

public sealed record StrategyEvidenceCoverage(
    string Source, string Status, string Reason, DateTimeOffset Started, DateTimeOffset Ended);

public sealed record StrategyAttemptEvidence(
    string OrderId, string AttemptId, string Environment, string Symbol, string Side, string Status,
    string Ordered, string? Executed, string? PotentiallyWorking, string? Cancelled,
    string AdmissionEventId, DateTimeOffset RecordedAt, IReadOnlyList<StrategyExecutionEvidence> Fills,
    IReadOnlyList<string> Obligations);

public sealed record StrategyExecutionEvidence(
    Guid? FillId, string EventId, DateTimeOffset RecordedAt, DateTimeOffset OccurredAt,
    string Quantity, string? Unit, string? Price, string? Multiplier, string? Commission, string? Fees,
    Guid? SecurityId, string BookingStatus)
{
    /// <summary>Current retained handoff, independent of historical execution and effective booking.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StrategyCurrentHandoffEvidence? CurrentHandoff { get; init; }
}

public sealed record StrategyCurrentHandoffEvidence(string Status, Guid BookId, Guid PeriodId,
    DateTimeOffset AcceptedAt, DateTimeOffset? AcknowledgedAt, IReadOnlyList<Guid> ConfirmedJournalIds,
    string? OutstandingCommission, string? Currency);

/// <summary>Attribution to this run only. No implied attribution to an individual order attempt.</summary>
public sealed record StrategyJournalReference(
    Guid BookId, Guid PeriodId, Guid JournalId, Guid FillId, string? Activity,
    DateTimeOffset CreatedAt, DateTimeOffset OccurredAt, DateOnly? EffectiveDate);

/// <summary>One retained statement row against one journal component. Never a fill settlement verdict.</summary>
public sealed record StrategyStatementAllocation(
    string StatementRunId, string ArtifactSha256, DateTimeOffset CompletedAt, string? MatchGroupId,
    string RowReference, string RuleId, string Tier, string? BreakId, string? CaseId, Guid BookId, Guid PeriodId, Guid JournalId,
    Guid FillId, string OrderId, string AttemptId, string Component, string Currency,
    string LedgerAmount, string StatementAmount, string LedgerMinusStatement, string? Tolerance);
