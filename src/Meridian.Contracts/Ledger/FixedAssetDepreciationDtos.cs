namespace Meridian.Contracts.Ledger;

/// <summary>
/// One ledger book's fixed assets, the schedules that depreciate them and the runs so far. Amounts
/// come from the registered terms; the register does not post an asset's purchase or disposal.
/// </summary>
/// <param name="SchedulingIssue">Why schedules and runs cannot be read, when they cannot. The assets are still listed.</param>
/// <param name="CanSetUpScheduling">The caller may provision recurring journals on a host that never had them.</param>
public sealed record FixedAssetWorkbenchDto(
    string FundProfileId,
    Guid LedgerBookId,
    string Currency,
    bool CanManage,
    bool CanSetUpScheduling,
    string? SchedulingIssue,
    IReadOnlyList<FixedAssetPositionDto> Assets,
    IReadOnlyList<DepreciationScheduleDto> Schedules,
    IReadOnlyList<DepreciationRunDto> Runs);

/// <param name="RecordedBefore">Depreciation stated as already in the ledger when the asset was registered.</param>
/// <param name="Posted">Depreciation charged by runs whose journal is posted.</param>
/// <param name="AwaitingPosting">Depreciation charged by runs whose journal is still in review or correction.</param>
/// <param name="NetBookValue">Cost less recorded and posted depreciation.</param>
/// <param name="ChargedAfterRetirement">Depreciation drafted for periods after the retirement date; it needs a correcting journal.</param>
/// <param name="Issue">What stops this asset, and so its whole book, from being depreciated.</param>
public sealed record FixedAssetPositionDto(
    Guid AssetId,
    string DisplayName,
    string Currency,
    decimal Cost,
    decimal SalvageValue,
    DateOnly InServiceDate,
    int UsefulLifeMonths,
    string Method,
    decimal DecliningBalanceFactor,
    DateOnly? DepreciatedThrough,
    DateOnly? RetiredOn,
    decimal RecordedBefore,
    decimal Posted,
    decimal AwaitingPosting,
    decimal Withdrawn,
    decimal NetBookValue,
    decimal Remaining,
    decimal ChargedAfterRetirement,
    string? Issue,
    string RegisteredBy,
    DateTimeOffset RegisteredAtUtc,
    string EvidenceUri,
    IReadOnlyList<FixedAssetRevisionDto> Revisions);

public sealed record FixedAssetRevisionDto(string RegisteredBy, DateTimeOffset RegisteredAtUtc, string EvidenceUri,
    DateOnly? RetiredOn, DateOnly? DepreciatedThrough);

public sealed record DepreciationScheduleDto(string ScheduleId, int Version, string EntityId, string Cadence,
    DateOnly FirstRunOn, DateOnly? EndsOn, bool MonthEnd, string CreatedBy, DateTimeOffset CreatedAtUtc);

/// <param name="State">The retained occurrence state: Claimed, Drafted, Blocked, DefinitionChanged or NoDraftRequired.</param>
public sealed record DepreciationRunDto(string OccurrenceId, string ScheduleId, DateOnly EffectiveDate, string State,
    decimal Amount, int AssetCount, Guid? JournalEntryId, string? JournalStatus, string? PeriodId, string? Reason,
    string? LockOwner, string? ReopenPath);

public sealed record DepreciationPreviewDto(string Fingerprint, string Currency, string ScheduleId,
    IReadOnlyList<DepreciationPreviewRunDto> Runs);

/// <param name="EarlierAmount">The part of <paramref name="Amount"/> for periods before this run's window that no run charged.</param>
/// <param name="Blocker">Why this run would not draft, or null.</param>
/// <param name="PeriodMissing">No accounting period covers the date yet. A later run can still become possible.</param>
public sealed record DepreciationPreviewRunDto(DateOnly EffectiveDate, DateOnly? WindowStart, decimal Amount, decimal EarlierAmount,
    string? Blocker, bool PeriodMissing, IReadOnlyList<DepreciationPreviewAssetDto> Assets);

public sealed record DepreciationPreviewAssetDto(Guid AssetId, string DisplayName, decimal Amount, decimal EarlierAmount, int Periods);
