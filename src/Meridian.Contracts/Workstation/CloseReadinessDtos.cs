namespace Meridian.Contracts.Workstation;

/// <summary>The explicitly selected subject of a close decision. No dimension is inferred from a workflow.</summary>
public sealed record CloseReadinessScopeDto(
    string? FundProfileId,
    Guid? LedgerBookId,
    Guid? FundAccountId,
    string? EntityId,
    string? PeriodId);

/// <summary>Authoritative book/account/entity membership, including a token for the retained source snapshot.</summary>
public sealed record CloseReadinessSubjectDto(
    CloseReadinessScopeDto Scope,
    string Status,
    DateTimeOffset EvaluatedAtUtc,
    string EvidenceVersion,
    IReadOnlyList<string> RecordIds);

/// <summary>
/// Resolves the subject information needed to evaluate readiness for a scoped accounting close.
/// </summary>
public interface ICloseReadinessSubjectSource
{
    Task<CloseReadinessSubjectDto?> GetSubjectAsync(CloseReadinessScopeDto scope, CancellationToken ct = default);
}

/// <summary>Authoritative membership for a single period lock covering more than one account.</summary>
public interface ISharedBookCloseSource
{
    Task<IReadOnlyList<CloseReadinessSubjectDto>?> GetMembersAsync(
        Meridian.Contracts.Ledger.LedgerBookDto book, Meridian.Contracts.Ledger.LedgerPeriodDto period, CancellationToken ct);

    /// <summary>Returns the reviewed revision only when the package still covers the current book journal.</summary>
    Task<string?> GetReportRevisionAsync(OperationsContinuityWorkflowDto workflow,
        string? tenantId, string? companyId, CancellationToken ct);
}

/// <summary>A contributor's retained records and evaluation posture for the selected close scope.</summary>
public sealed record CloseReadinessContributionDto(
    string ContributorId,
    string Owner,
    string Status,
    DateTimeOffset? EvaluatedAtUtc,
    IReadOnlyList<string> RecordIds);

public sealed record CloseReadinessBlockerDto(
    string Code,
    string ContributorId,
    string Type,
    int Count,
    string Severity,
    string Owner,
    string Message,
    IReadOnlyList<string> RecordIds);

/// <summary>Shared server-owned close decision; incomplete evidence is always blocking.</summary>
public sealed record CloseReadinessProjectionDto(
    CloseReadinessScopeDto Scope,
    DateTimeOffset EvaluatedAtUtc,
    string Status,
    bool IsComplete,
    bool IsReadyToClose,
    IReadOnlyList<CloseReadinessContributionDto> Contributors,
    IReadOnlyList<CloseReadinessBlockerDto> Blockers)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Ledger.IntercompanyObligationMonitorDto? IntercompanyAdvisories { get; init; }

    /// <summary>Server-computed revision of the applicable financial controls, for the exact scope.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FinancialEvidenceVersion { get; init; }
}

/// <summary>
/// The result of an active intercompany confirmation close policy for one close scope: a contributor status
/// (<c>Ready</c>, <c>Blocked</c> or <c>Unavailable</c>), the records behind it and an operator-readable reason.
/// </summary>
public sealed record IntercompanyConfirmationCloseGateResultDto(string Status, IReadOnlyList<string> Records, string Message,
    Guid PolicyId, long PolicyVersion);

/// <summary>
/// Opt-in close blocking from reciprocal balance confirmation (ADR-032). Returns null when the scope's book has no
/// active confirmation close policy, so close readiness is unchanged; otherwise the policy's contributor result.
/// </summary>
public interface IIntercompanyConfirmationCloseGate
{
    Task<IntercompanyConfirmationCloseGateResultDto?> EvaluateAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct = default);
}

/// <summary>Optional context that never participates in the authoritative close decision.</summary>
public interface IIntercompanyCloseAdvisorySource
{
    Task<Meridian.Contracts.Ledger.IntercompanyObligationMonitorDto> GetAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct = default);
}

/// <summary>
/// Additional scope-bound financial checks evaluated for both publication and period lock.
/// Return null only when the check is inapplicable. A required source that cannot be read
/// must return Unavailable or throw. Record IDs include the immutable versions evaluated.
/// </summary>
public interface IFinancialCloseContributor
{
    string ContributorId { get; }
    string Owner { get; }
    /// <summary>Book controls run once. All other controls must evaluate every covered account independently.</summary>
    bool AppliesToWholeBook => false;
    Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct);
}

/// <summary>Stable evidence for a single control. Evaluation time is excluded from replay comparisons.</summary>
public sealed record FinancialCloseCheckDto(
    string Status, DateTimeOffset EvaluatedAtUtc, IReadOnlyList<string> RecordIds, string? Message = null);
