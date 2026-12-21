namespace Meridian.Contracts.Workstation;

/// <summary>Provider-reported margin side by side with a non-authoritative Meridian estimate.</summary>
public sealed record MarginControlAccountDto(
    string ProviderId = default!,
    string AccountId = default!,
    DateTimeOffset AsOf = default,
    string SnapshotPhase = default!,
    string CertificationState = default!,
    string Currency = default!,
    string MarginRegime = default!,
    decimal Cash = default,
    decimal Equity = default,
    decimal BuyingPower = default,
    decimal? ProviderInitialMargin = null,
    decimal? ProviderMaintenanceMargin = null,
    decimal? ProviderExcessLiquidity = null,
    decimal? ProviderMarginLoan = null,
    string ShadowModelName = default!,
    decimal? ShadowInitialMargin = null,
    decimal? ShadowMaintenanceMargin = null,
    decimal? ShadowExcessLiquidity = null,
    decimal? MaintenanceVariance = null,
    string RiskLevel = default!,
    bool? ActivityComplete = null,
    IReadOnlyList<string> Restrictions = default!,
    IReadOnlyList<MarginPositionContributionDto> PositionContributions = default!,
    int OptionLifecycleEventCount = default,
    int BorrowPositionCount = default,
    int TaxLotCount = default,
    string EvidencePath = default!,
    string? CertifiedBy = null,
    DateTimeOffset? CertifiedAtUtc = null,
    string? CertificationNote = null,
    MarginBorrowFinancingDto? BorrowFinancing = null,
    MarginCertificationReadinessDto? CertificationReadiness = null);

/// <summary>
/// Whether the server would accept an end-of-day certification of this exact account snapshot now,
/// and if not, the first prerequisite that blocks it. Computed by the same rule the certification
/// command enforces, so workstations show the server's decision instead of inferring one from
/// <see cref="MarginControlAccountDto.CertificationState"/> or <see cref="MarginControlAccountDto.RiskLevel"/>.
/// </summary>
/// <remarks>
/// Readiness is a preview, not an authorization: the certification command re-reads the evidence and
/// re-applies the rule, and still requires the caller's mutation permission and a note.
/// </remarks>
/// <param name="CanCertify">True only when an end-of-day certification with a note would be accepted.</param>
/// <param name="Code">One of the <see cref="MarginCertificationReadinessCodes"/> values.</param>
/// <param name="Reason">Plain-language statement of the decision.</param>
/// <param name="NextStep">What the operator should do next; empty when nothing is required.</param>
public sealed record MarginCertificationReadinessDto(
    bool CanCertify = default,
    string Code = default!,
    string Reason = default!,
    string NextStep = default!);

/// <summary>Stable readiness codes shared by the server, the browser and the desktop workstation.</summary>
public static class MarginCertificationReadinessCodes
{
    public const string Ready = "Ready";
    public const string AlreadyCertified = "AlreadyCertified";
    public const string IntradayProvisional = "IntradayProvisional";
    public const string StaleEvidence = "StaleEvidence";
    public const string IncompleteActivity = "IncompleteActivity";
    public const string CriticalProviderCondition = "CriticalProviderCondition";
}

/// <summary>
/// Provider-reported securities-borrow state for one account: what the shorts cost to carry, the
/// collateral posted against them, and which borrows are recalled or missing.
/// </summary>
/// <remarks>
/// Every figure is the provider's own. A total is null when any contributing row omitted the figure
/// or was reported in a currency other than <see cref="Currency"/>, so an unreported cost is never
/// shown as a zero cost. Nothing here is an accrual, a ledger entry or an instruction to buy in.
/// </remarks>
/// <param name="Currency">The single currency the borrow rows were reported in; <see cref="MarginPositionCurrencies.Mixed"/> when they disagree; null when there are no rows.</param>
/// <param name="ReportedDailyBorrowCost">Sum of the provider's per-day borrow cost; null unless every row reported one in <see cref="Currency"/>.</param>
/// <param name="ReportedBorrowCollateral">Sum of the collateral the provider reported against the borrows; null unless every row reported it in <see cref="Currency"/>.</param>
/// <param name="UnpricedBorrowCount">Borrow rows with no reported daily cost.</param>
/// <param name="ShortSymbolsWithoutBorrow">Short positions with no matching borrow row in the same evidence.</param>
/// <param name="ProviderReportsBorrows">True when the evidence carried any borrow row for the account, so an absent row is meaningful rather than an unreported section.</param>
public sealed record MarginBorrowFinancingDto(
    string? Currency = null,
    int BorrowPositionCount = default,
    decimal? ReportedDailyBorrowCost = null,
    decimal? ReportedBorrowCollateral = null,
    int UnpricedBorrowCount = default,
    IReadOnlyList<string> ShortSymbolsWithoutBorrow = default!,
    IReadOnlyList<MarginBorrowRecallDto> RecallsAndUnavailable = default!,
    bool ProviderReportsBorrows = default);

/// <summary>A borrow the provider reported as recalled, due for recall, unavailable or still needing a locate.</summary>
/// <param name="Urgency">"Due" when recalled or the recall date is on or before the snapshot date; "Upcoming" when it falls within the notice window; "Unavailable" for an unavailable or unlocated borrow.</param>
public sealed record MarginBorrowRecallDto(
    string Symbol = default!,
    decimal Quantity = default,
    string Status = default!,
    DateOnly? RecallDate = null,
    string Urgency = default!);

/// <param name="Currency">
/// Currency the provider reported the position in, upper-cased; null when no row carried one and
/// <see cref="MarginPositionCurrencies.Mixed"/> when the symbol's rows disagree.
/// </param>
public sealed record MarginPositionContributionDto(
    string Symbol = default!,
    decimal Quantity = default,
    decimal MarketValue = default,
    decimal ShadowInitialMargin = default,
    decimal ShadowMaintenanceMargin = default,
    string? BorrowStatus = null,
    decimal? BorrowRate = null,
    int TaxLotCount = default,
    int OptionLifecycleEventCount = default,
    string? SecurityId = null,
    string? SecurityMasterSource = null,
    string? Currency = null);

public sealed record MarginControlPrimeSummaryDto(
    string ProviderId = default!,
    int AccountCount = default,
    decimal? TotalEquity = null,
    decimal? ProviderMaintenanceMargin = null,
    decimal? ProviderExcessLiquidity = null,
    int CriticalAccountCount = default,
    string? Currency = null);

public sealed record MarginControlAlertDto(
    string Severity = default!,
    string ProviderId = default!,
    string AccountId = default!,
    string Code = default!,
    string Message = default!,
    string SuggestedAction = default!);

public sealed record MarginControlCenterDto(
    DateTimeOffset GeneratedAtUtc = default,
    IReadOnlyList<MarginControlAccountDto> Accounts = default!,
    IReadOnlyList<MarginControlPrimeSummaryDto> PrimeSummaries = default!,
    IReadOnlyList<MarginControlAlertDto> Alerts = default!,
    int ProviderCount = default,
    int AccountCount = default,
    int ProvisionalAccountCount = default,
    int EndOfDayCertificationCandidateCount = default,
    string AuthorityNote = default!,
    string NextAction = default!,
    int CertificationReadyAccountCount = default);

public sealed record MarginCertificationRequestDto(
    string ProviderId = default!,
    string AccountId = default!,
    DateTimeOffset AsOf = default,
    string EvidencePath = default!,
    string Note = default!);

public sealed record MarginCertificationResultDto(
    string ProviderId = default!,
    string AccountId = default!,
    DateTimeOffset AsOf = default,
    string EvidencePath = default!,
    string CertifiedBy = default!,
    DateTimeOffset CertifiedAtUtc = default,
    string Note = default!,
    string Status = default!);

public static class MarginPositionCurrencies
{
    /// <summary>The position's rows were reported in more than one currency.</summary>
    public const string Mixed = "MIXED";
}
