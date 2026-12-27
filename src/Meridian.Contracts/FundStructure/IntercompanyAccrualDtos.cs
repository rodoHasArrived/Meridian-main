using System.Text.Json.Serialization;

namespace Meridian.Contracts.FundStructure;

/// <summary>Interpretation identity of the governed accrual calculation; a rule change needs a new version.</summary>
public static class IntercompanyAccrualRules
{
    public const string RuleVersion = "intercompany-accrual-v1";
    /// <summary>
    /// v1 plus periodic compounding: each schedule period's base is posted principal plus the accrued-interest
    /// balance posted on the loan-interest profile at the period start, once every earlier day has a posted accrual.
    /// </summary>
    public const string CompoundingRuleVersion = "intercompany-accrual-v3";
    /// <summary>
    /// v1 plus floating-rate simple interest: each schedule period uses the approved fixing of its declared index,
    /// observed the declared lag before the period start, plus the declared spread. v1 windows stay v1.
    /// </summary>
    public const string FloatingRuleVersion = "intercompany-accrual-v2";
    /// <summary>
    /// v2 with a declared index floor or cap: each period's approved fixing is held inside
    /// <c>[IndexFloor, IndexCap]</c> before the spread is added. v2 windows without a floor or cap stay v2.
    /// </summary>
    public const string BoundedFloatingRuleVersion = "intercompany-accrual-v4";
    public static bool IsSupported(string? ruleVersion) => ruleVersion is RuleVersion or FloatingRuleVersion or CompoundingRuleVersion
        or BoundedFloatingRuleVersion;
    /// <summary>Rules whose slices each carry an approved fixing.</summary>
    public static bool IsFloating(string? ruleVersion) => ruleVersion is FloatingRuleVersion or BoundedFloatingRuleVersion;

    /// <summary>The index rate a pinned fixing contributes after its declared floor and cap.</summary>
    public static decimal BoundedIndexRate(decimal indexRate, decimal? floor, decimal? cap)
    {
        var rate = floor is { } low && indexRate < low ? low : indexRate;
        return cap is { } high && rate > high ? high : rate;
    }

    /// <summary>The annual rate a pinned floating slice earns: bounded index plus spread.</summary>
    public static decimal AnnualRate(IntercompanyAccrualFixingPinDto pin)
        => BoundedIndexRate(pin.IndexRate, pin.IndexFloor, pin.IndexCap) + pin.SpreadBps / 10_000m;
    public const string StatusReady = "Ready";
    public const string StatusUnavailable = "Unavailable";
    /// <summary>A single request never spans more than one year of daily authority resolution.</summary>
    public const int MaximumWindowDays = 366;
}

/// <summary>One approved accounting-profile revision and its pinned legal revision over <c>[From, To)</c>.</summary>
public sealed record IntercompanyAccrualAuthoritySegment(DateOnly From, DateOnly To,
    Guid AccountingArrangementId, Guid AccountingArrangementRevisionId, IntercompanyAgreementRevisionDto LegalRevision);

/// <summary>Outstanding principal over <c>[From, To)</c> with the retained source that established it.</summary>
public sealed record IntercompanyAccrualPrincipalSegmentDto(DateOnly From, DateOnly To,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Principal,
    string EvidenceReference);

/// <summary>Server-resolved facts only; no caller-supplied rate, day count or amount participates.</summary>
public sealed record IntercompanyAccrualComputationInput(DateOnly AccrualFrom, DateOnly AccrualTo,
    IReadOnlyList<IntercompanyAccrualAuthoritySegment> Authority,
    IReadOnlyList<IntercompanyAccrualPrincipalSegmentDto> Principal)
{
    /// <summary>Compounding loans: posted accrued-interest balance of the loan-interest profile by day, from the schedule start.</summary>
    public IReadOnlyList<IntercompanyAccrualPrincipalSegmentDto> AccruedInterest { get; init; } = [];
    /// <summary>Compounding loans: windows of posted, unreversed accruals of the loan-interest profile in this book.</summary>
    public IReadOnlyList<IntercompanyAccrualWindowDto> PostedAccrualWindows { get; init; } = [];
    /// <summary>Compounding loans: effective date of the first posted principal movement, where accrual coverage must start.</summary>
    public DateOnly? FirstPrincipalDate { get; init; }
    /// <summary>Approved rate fixings the server resolved for the declared indices; never caller-supplied.</summary>
    public IReadOnlyList<IntercompanyApprovedRateFixingDto> Fixings { get; init; } = [];
}

/// <summary>One posted accrual's half-open window.</summary>
public sealed record IntercompanyAccrualWindowDto(DateOnly From, DateOnly To);

/// <summary>
/// The approved fixing that set one floating slice's rate: <c>AnnualRate = IndexRate + SpreadBps / 10,000</c>, with
/// <c>IndexRate</c> first held inside a declared floor and cap under rule v4.
/// </summary>
public sealed record IntercompanyAccrualFixingPinDto(Guid FixingId, string IndexReference, DateOnly FixingDate,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal IndexRate,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal SpreadBps,
    int FixingLagBusinessDays, string ValueDigest)
{
    /// <summary>Rule v4 only: the declared index floor applied to <see cref="IndexRate"/>. Absent under v2.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public decimal? IndexFloor { get; init; }

    /// <summary>Rule v4 only: the declared index cap applied to <see cref="IndexRate"/>. Absent under v2.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public decimal? IndexCap { get; init; }
}

/// <summary>One homogeneous slice: one legal revision, one profile revision, one schedule period, one principal.</summary>
public sealed record IntercompanyAccrualSliceDto(int Sequence, DateOnly From, DateOnly To,
    Guid AccountingArrangementRevisionId, int AgreementVersion, string AgreementPayloadHash, int SchedulePeriodSequence,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Principal,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal AnnualRate,
    string DayCount,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal YearFraction,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal UnroundedAmount,
    string PrincipalEvidenceReference)
{
    /// <summary>
    /// Compounding slices only (rule v3): the posted accrued interest added to principal at the period start. The
    /// slice earns <c>(Principal + CompoundedInterest) x AnnualRate x YearFraction</c>. Absent on simple slices.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public decimal? CompoundedInterest { get; init; }
    /// <summary>Floating slices only (rule v2). Absent on fixed slices, so v1 evidence keeps its exact text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IntercompanyAccrualFixingPinDto? Fixing { get; init; }
}

public sealed record IntercompanyAccrualCalendarPinDto(string CalendarId, string ContentHash);

/// <summary>
/// A calculated amount is a proposal input, never a posting. <c>Unavailable</c> carries no amount: a partial
/// window, an undeclared term or a missing authority is refused rather than estimated.
/// </summary>
public sealed record IntercompanyAccrualPreviewDto(string Status, string RuleVersion, Guid? AgreementId, string? Currency,
    DateOnly AccrualFrom, DateOnly AccrualTo,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? Amount,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? UnroundedAmount,
    string KernelVersion, IReadOnlyList<IntercompanyAccrualCalendarPinDto> Calendars,
    IReadOnlyList<IntercompanyAccrualSliceDto> Slices, IReadOnlyList<string> Diagnostics)
{
    [JsonIgnore] public bool IsReady => Status == IntercompanyAccrualRules.StatusReady;
}

/// <summary>Pure amount calculation over server-resolved legal, profile and principal facts.</summary>
public interface IIntercompanyAccrualPreviewService
{
    IntercompanyAccrualPreviewDto Preview(IntercompanyAccrualComputationInput input);
}
