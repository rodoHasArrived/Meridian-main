using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Instruments.AssetOperations;
using Meridian.Contracts.Integrity;

namespace Meridian.Strategies.Services;

/// <summary>Generates accounting events and issues from Security Master evidence for a requested period.</summary>
public interface ISecurityMasterAccountingEventService
{
    SecurityMasterAccountingEventResult Generate(SecurityMasterAccountingEventRequest request);
}

/// <summary>Builds period accounting-event requests from strategy, Security Master, and asset-operations evidence.</summary>
public interface ISecurityMasterAccountingEventSourceAdapter
{
    Task<SecurityMasterAccountingEventRequest?> BuildRequestAsync(
        StrategyRunDetail detail,
        ReconciliationRunRequest request,
        CancellationToken ct = default);
}

/// <summary>Accounting dates use the UTC calendar interval [PeriodStart, PeriodEnd).</summary>
public sealed record SecurityMasterAccountingEventRequest(
    string RunId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<SecurityMasterAccountingSecurity> Securities,
    IReadOnlyList<SecurityMasterAccountingPosition> Positions,
    IReadOnlyList<SecurityFactorObservation>? FactorSchedule = null,
    IReadOnlyList<SecurityActualCashActivity>? ActualActivity = null,
    decimal AmountTolerance = 0.01m)
{
    public bool StrictHistoricalPreview { get; init; }

    /// <summary>Accounts for which a missing match cannot establish missing cash.</summary>
    public IReadOnlyDictionary<string, string>? UnavailableCashAccounts { get; init; }
    public IReadOnlyList<SecurityAccountingTermsCoverage> TermsCoverage { get; init; } = [];

    /// <summary>Retained input coverage failures, even when no safe position can be calculated.</summary>
    public IReadOnlyList<SecurityMasterAccountingIssueDto> SourceCoverageIssues { get; init; } = [];
}

public sealed record SecurityMasterAccountingSecurity(
    Guid SecurityId,
    string Symbol,
    string AssetClass,
    string Currency,
    SecurityFixedIncomeTerms? FixedIncomeTerms = null,
    SecurityAccountingRule? AccountingRule = null)
{
    /// <summary>
    /// ADR-034: the valid-time period of the terms this record was read from, when the source adapter
    /// read period-correct terms. Null when the terms are the latest recorded ones.
    /// </summary>
    public SecurityAccountingTermsValidity? TermsValidity { get; init; }

    public AccountingTermsHistory? TermsHistory { get; init; }
    public long? SourceVersion { get; init; }
}

/// <summary>
/// Which valid-time terms an accrual used (ADR-034). The accrual reads the terms valid on the last day of
/// the period (<c>PeriodEnd</c> is exclusive); <see cref="ChangedWithinPeriodAt"/> is set when different economics applied earlier in the
/// same period, which the single-terms accrual does not split.
/// </summary>
public sealed record SecurityAccountingTermsValidity(
    long StreamVersion,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    DateTimeOffset? ChangedWithinPeriodAt);

public sealed record SecurityFixedIncomeTerms(
    decimal? CouponRate,
    string? CouponType,
    string? DayCountConvention,
    int? PaymentFrequencyPerYear,
    DateOnly? IssueDate = null,
    DateOnly? DatedDate = null,
    DateOnly? FirstCouponDate = null,
    DateOnly? NextCouponDate = null,
    DateOnly? MaturityDate = null,
    DateOnly? AccrualStartDate = null,
    decimal? CurrentFactor = null,
    decimal? OriginalFace = null,
    decimal? CurrentFace = null,
    bool RequiresFactorSchedule = false)
{
    /// <summary>
    /// The unit the record itself declares for <see cref="CouponRate"/> (its
    /// <c>scheduleConventions.couponRateUnit</c>), or <see langword="null"/> when it declares none.
    /// </summary>
    public RateUnit? CouponRateUnit { get; init; }

    /// <summary>
    /// The catalog asset class whose rate-field defaults (<see cref="SecurityRateFieldUnits"/>) apply to
    /// <see cref="CouponRate"/>; <see langword="null"/> reads the security's accounting asset class.
    /// </summary>
    public string? TermsAssetClass { get; init; }

    /// <summary>True for an interest-only or principal-only strip, which no expected-event rule supports.</summary>
    public bool IsStrip { get; init; }
}

public sealed record SecurityAccountingRule(
    string AccountingClassification,
    string ReportingBasis,
    string AccruedInterestReceivableAccount = "Accrued Interest Receivable",
    string CouponIncomeAccount = "Coupon Income",
    string CashAccount = "Cash",
    string PrincipalAccount = "Securities");

public sealed record SecurityMasterAccountingPosition(
    string Symbol,
    Guid? SecurityId,
    string AccountId,
    decimal ParAmount,
    decimal? CarryingPrice = null,
    Guid? PositionId = null,
    long PositionVersion = 1)
{
    /// <summary>Source-native conventions when the adapter supplied quantity rather than explicit par.</summary>
    public SecurityLotUnitKind? SourceQuantityUnit { get; init; }
    public decimal? SourceQuantityMultiplier { get; init; }
    public string? SourceQuantityCurrency { get; init; }
    /// <summary>
    /// The durable book position's ORIGINAL face, when it differs from the current outstanding
    /// balance. Factor paydowns are computed against original face (factors are relative to it),
    /// while coupon accruals bill the current balance in <see cref="ParAmount"/> — folding the
    /// original face into ParAmount would overstate expected interest by the paid-down portion.
    /// </summary>
    public decimal? OriginalFaceAmount { get; init; }

    /// <summary>Current open face by acquisition date, or retained journal movements in face units.</summary>
    public IReadOnlyList<StrategyFaceChange>? FaceChanges { get; init; }

    /// <summary>
    /// True when the source position is a SHORT exposure. <see cref="ParAmount"/> always carries
    /// the absolute magnitude, so without this flag a short would be indistinguishable from a
    /// long holding and would generate long-side income and receivable events for a liability.
    /// </summary>
    public bool IsShort { get; init; }

    // Populated after grouping native positions. A retained payment is account-specific.
    internal AccountingCouponSchedule? CouponSchedule { get; init; }
}

/// <summary>
/// One reconciliation-period factor OBSERVATION for a factor-based security: the prior→current
/// factor pair with its source and evidence lineage, as expected paydown generation consumes it.
/// This is deliberately NOT a factor-schedule term shape — the canonical dated factor schedule is
/// <see cref="Meridian.FSharp.Domain.FactorScheduleEntry"/> on <c>StructuredCreditTerms</c>
/// (declared as <c>factorScheduleEntries</c> and read by <c>StructuredCashFlowTermsResolver</c>);
/// the source adapter derives these observations FROM that canonical schedule, pairing each factor
/// with its ordered predecessor and attaching provenance/evidence. Formerly named
/// <c>SecurityFactorScheduleEntry</c>, which misread as a third, incompatible schedule shape.
/// </summary>
public sealed record SecurityFactorObservation(
    Guid SecurityId,
    DateOnly AsOfDate,
    decimal PriorFactor,
    decimal CurrentFactor,
    string Source,
    string? EvidenceLink = null,
    string? SourceContentHash = null);

internal sealed record FactorScheduleCoverageIssue(string Code, Func<string, string> Message)
{
    public static FactorScheduleCoverageIssue Missing { get; } = new(
        "FACTOR_SCHEDULE_MISSING",
        symbol => $"Security '{symbol}' is factor-based and requires a factor schedule before expected principal paydowns can be generated.");

    public static FactorScheduleCoverageIssue Stale { get; } = new(
        "FACTOR_STALE",
        symbol => $"Security '{symbol}' factor schedule does not include a current-period factor for expected principal paydown generation.");
}

public sealed record SecurityActualCashActivity(
    string SourceName,
    string? ExternalTransactionId,
    string AccountId,
    Guid? SecurityId,
    string? Symbol,
    decimal CashAmount,
    decimal PrincipalAmount,
    decimal IncomeAmount,
    DateOnly PayDate,
    string Classification,
    string? EvidenceLink = null)
{
    /// <summary>Null only for legacy inputs that were supplied in the expected denomination.</summary>
    public string? Currency { get; init; }
}

public sealed record SecurityMasterAccountingEventResult(
    IReadOnlyList<ExpectedAccountingEventDto> ExpectedEvents,
    IReadOnlyList<AccrualCalculationResultDto> AccrualCalculations,
    IReadOnlyList<ExpectedJournalPreviewDto> JournalPreviews,
    IReadOnlyList<SecurityMasterAccountingIssueDto> Issues)
{
    public IReadOnlyList<SecurityAccountingTermsCoverage> TermsCoverage { get; init; } = [];
    public int UnsupportedHistoricalPreviewCount => TermsCoverage.Count(static row => !row.SupportsSingleTermsPreview);
    public IReadOnlyList<AccrualComparisonDto> AccrualComparisons { get; init; } = [];
}

/// <summary>Positive observations and account-specific limits on interpreting their absence.</summary>
public sealed record SecurityActualCashEvidence(IReadOnlyList<SecurityActualCashActivity> Rows,
    IReadOnlyDictionary<string, string> UnavailableAccounts);

public interface ICoveredSecurityActualCashActivitySource : ISecurityActualCashActivitySource
{
    /// <summary>Both calendar dates are inclusive, as for GetActualActivityAsync.</summary>
    Task<SecurityActualCashEvidence> GetEvidenceAsync(IReadOnlyList<SecurityMasterAccountingPosition> positions,
        DateOnly periodStart, DateOnly periodEnd, CancellationToken ct = default);
}

/// <summary>
/// Supplies the cash a provider, custodian or statement actually reported for held securities, so
/// expected coupon and paydown events are judged against evidence instead of always reading as
/// missing.
/// </summary>
public interface ISecurityActualCashActivitySource
{
    /// <summary>
    /// Returns income and principal cash reported for <paramref name="positions"/> with a pay date
    /// inside <paramref name="periodStart"/>..<paramref name="periodEnd"/> (inclusive). Rows the
    /// source cannot attribute to a held security and account are omitted, never guessed.
    /// </summary>
    Task<IReadOnlyList<SecurityActualCashActivity>> GetActualActivityAsync(
        IReadOnlyList<SecurityMasterAccountingPosition> positions,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct = default);
}

/// <summary>Generates Security Master accounting projections and related validation issues for a reporting period.</summary>
public sealed partial class SecurityMasterAccountingEventService : ISecurityMasterAccountingEventService
{
    /// <summary>Issue code when a security's economics changed in valid time inside the accrual period.</summary>
    public const string SecurityTermsChangedInPeriodCode = "SM_TERMS_CHANGED_IN_PERIOD";

    private readonly IFactorPaydownProjectionService _factorPaydownProjector;

    public SecurityMasterAccountingEventService(IFactorPaydownProjectionService? factorPaydownProjector = null)
    {
        _factorPaydownProjector = factorPaydownProjector ?? new FactorPaydownProjectionService();
    }

    public SecurityMasterAccountingEventResult Generate(SecurityMasterAccountingEventRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PeriodEnd < request.PeriodStart)
        {
            throw new ArgumentException("Period end must be on or after period start.", nameof(request));
        }

        var securities = request.Securities.ToDictionary(static security => security.SecurityId);
        var securitiesBySymbol = request.Securities
            .Where(static security => !string.IsNullOrWhiteSpace(security.Symbol))
            .GroupBy(static security => security.Symbol.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() == 1)
            .ToDictionary(static group => group.Key, static group => group.Single(), StringComparer.OrdinalIgnoreCase);

        var events = new List<ExpectedAccountingEventDto>();
        var accruals = new List<AccrualCalculationResultDto>();
        var comparisons = new List<AccrualComparisonDto>();
        var previews = new List<ExpectedJournalPreviewDto>();
        var issues = new List<SecurityMasterAccountingIssueDto>(request.SourceCoverageIssues);

        var exclusiveEnd = new DateTimeOffset(request.PeriodEnd.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var coverage = request.TermsCoverage
            .Where(row => row.PeriodStart == request.PeriodStart && row.PeriodEnd == request.PeriodEnd)
            .ToDictionary(static row => row.SecurityId);

        foreach (var position in request.Positions)
        {
            // SHORT positions fail closed BEFORE any generation: the position magnitudes are
            // absolute, so running a short through the long-side generators would manufacture
            // positive interest-income, coupon-receipt, and principal-receipt events for what is
            // actually a liability. Until short-liability accounting exists, the short surfaces
            // as an explicit completeness break instead of silently booking long-side events.
            if (position.IsShort)
            {
                issues.Add(CreateIssue(
                    "SM_SHORT_POSITION_UNSUPPORTED",
                    "security-master",
                    position.Symbol,
                    position.AccountId,
                    $"Position '{position.Symbol}' is a short exposure; short-liability accounting is not supported by the Security Master accounting-event slice, so no expected events were generated.",
                    ReconciliationBreakSeverity.High));
                continue;
            }

            var security = ResolveSecurity(position, securities, securitiesBySymbol);
            var id = position.SecurityId ?? security?.SecurityId;
            var evidence = id is Guid key ? coverage.GetValueOrDefault(key) : null;
            if (id is Guid heldId && (evidence is null ||
                (evidence.SupportsSingleTermsPreview && !MatchesValidity(evidence, security?.TermsValidity, exclusiveEnd))))
            {
                evidence = new(heldId, request.PeriodStart, request.PeriodEnd, SecurityTermsHistoryStatus.Unknown, null, false);
                coverage[heldId] = evidence;
            }

            if (request.StrictHistoricalPreview && evidence?.SupportsSingleTermsPreview != true)
            {
                var reason = evidence?.ChangedWithinPeriodAt is { } change
                    ? $"Economics changed at {change:O}."
                    : $"History is {evidence?.History ?? SecurityTermsHistoryStatus.Unknown}.";
                if (evidence?.UsedCompatibilityFallback == true)
                    reason += " The current projection is a compatibility fallback.";
                issues.Add(CreateIssue("SM_HISTORICAL_TERMS_UNSUPPORTED", "security-master",
                    position.Symbol, position.AccountId,
                    $"Withheld preview for security '{id}' (source version {evidence?.SourceVersion?.ToString() ?? "unknown"}) " +
                    $"for [{request.PeriodStart:yyyy-MM-dd}, {request.PeriodEnd:yyyy-MM-dd}). {reason}",
                    ReconciliationBreakSeverity.High));
                continue;
            }

            if (security is null)
            {
                issues.Add(CreateIssue(
                    "SECURITY_ACCOUNTING_RULE_MISSING",
                    "security-master",
                    position.Symbol,
                    position.AccountId,
                    $"Position '{position.Symbol}' cannot generate expected accounting events because no unique Security Master accounting record was found.",
                    ReconciliationBreakSeverity.High));
                continue;
            }

            if (!IsFixedIncome(security.AssetClass))
            {
                issues.Add(CreateIssue(
                    "SM_UNSUPPORTED_ACCOUNTING_INSTRUMENT",
                    "security-master",
                    security.Symbol,
                    position.AccountId,
                    $"Security '{security.Symbol}' asset class '{security.AssetClass}' is not supported by the first Security Master accounting-event slice.",
                    ReconciliationBreakSeverity.Info));
                continue;
            }

            if (position.SourceQuantityUnit is not null &&
                (position.SourceQuantityUnit != SecurityLotUnitKind.FaceValue || position.SourceQuantityMultiplier != 1m
                    || !string.Equals(position.SourceQuantityCurrency, security.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(CreateIssue("SM_RECON_POSITION_QUANTITY_UNAVAILABLE", "reconciliation-position-coverage",
                    position.Symbol, position.AccountId,
                    "Fixed-income expectations require retained face-value units, multiplier one and matching currency; no source-unit or FX conversion was requested.",
                    ReconciliationBreakSeverity.High));
                continue;
            }

            if (security.AccountingRule is null)
            {
                issues.Add(CreateIssue(
                    "SECURITY_ACCOUNTING_RULE_MISSING",
                    "security-master",
                    security.Symbol,
                    position.AccountId,
                    $"Security '{security.Symbol}' is missing an accounting rule for journal preview generation.",
                    ReconciliationBreakSeverity.High));
            }

            // A strip receives only one of the two legs the rules below generate: a coupon for a
            // principal-only strip, or a factor paydown for an interest-only one, would be invented.
            if (security.FixedIncomeTerms?.IsStrip == true)
            {
                issues.Add(CreateIssue(
                    StructuredCreditStripUnsupportedCode,
                    "security-master",
                    security.Symbol,
                    position.AccountId,
                    $"Security '{security.Symbol}': {SecurityStructuredCreditSupport.StripReason} No coupon or paydown was generated.",
                    ReconciliationBreakSeverity.High));
                continue;
            }

            // Coupon-coverage completeness gates COUPON accrual generation only. Factor paydowns
            // are principal events driven by the factor schedule alone: a canonical
            // StructuredCredit legitimately carries no coupon rate, day count, or payment
            // frequency in its economic terms, and skipping its paydowns for missing accrual
            // inputs would silently drop principal events (and posting candidates) the record's
            // retained factor evidence fully supports. The coverage issues still surface.
            var coverageIssues = ValidateFixedIncomeCoverage(security, position.AccountId);
            issues.AddRange(coverageIssues);
            if (security.TermsValidity?.ChangedWithinPeriodAt is { } changedAt)
            {
                // ADR-034: the accrual reads the terms valid at period end. Different economics applied
                // before the change, and this slice does not split one period across two sets of terms,
                // so the reviewer is told rather than the earlier days being silently re-rated.
                issues.Add(CreateIssue(
                    SecurityTermsChangedInPeriodCode,
                    "security-master",
                    security.Symbol,
                    position.AccountId,
                    $"Security '{security.Symbol}' terms changed in valid time on {changedAt:yyyy-MM-dd}, inside the period {request.PeriodStart:yyyy-MM-dd}–{request.PeriodEnd:yyyy-MM-dd}; the accrual uses the terms valid at period end (version {security.TermsValidity.StreamVersion}) for the whole period.",
                    ReconciliationBreakSeverity.Medium));
            }
            var previousCount = accruals.Count;
            if (!coverageIssues.Any(static issue => issue.Severity >= ReconciliationBreakSeverity.High))
            {
                GenerateFixedCouponEvents(request, security, position, events, accruals, previews, issues);
            }

            if (security.TermsHistory is { Change: not AccrualChangeKind.Unchanged } history)
            {
                var comparison = CompareAccrual(request, security, position, history,
                    accruals.Count > previousCount ? accruals[^1] : null);
                comparisons.Add(comparison);
                if (comparison.ReviewReason is { } reason)
                    issues.Add(CreateIssue("SM_ACCRUAL_COMPARISON_REVIEW", "security-master", security.Symbol,
                        position.AccountId, reason, ReconciliationBreakSeverity.Medium));
            }

            if (RequiresFactorSchedule(security) &&
                GetFactorScheduleCoverageStatus(request, security.SecurityId) is { } factorScheduleStatus)
            {
                issues.Add(CreateIssue(
                    factorScheduleStatus.Code,
                    "security-master",
                    security.Symbol,
                    position.AccountId,
                    factorScheduleStatus.Message(security.Symbol),
                    ReconciliationBreakSeverity.High));
                continue;
            }

            GenerateFactorPaydownEvents(request, security, position, events, previews, issues);
        }

        ReconcileActualActivity(request, events, issues);

        return new SecurityMasterAccountingEventResult(
            events,
            accruals,
            previews,
            issues
                .DistinctBy(static issue => $"{issue.Code}|{issue.Source}|{issue.Symbol}|{issue.AccountId}|{issue.Reason}", StringComparer.OrdinalIgnoreCase)
                .ToArray())
        {
            AccrualComparisons = comparisons,
            TermsCoverage = coverage.Values.ToArray()
        };
    }

    // Identifier-only revisions can start inside the period. The timeline assessment supplies
    // continuity, while the final segment must govern the instant just before the exclusive end.
    private static bool MatchesValidity(SecurityAccountingTermsCoverage evidence,
        SecurityAccountingTermsValidity? validity, DateTimeOffset exclusiveEnd)
        => validity is { ChangedWithinPeriodAt: null } &&
            validity.StreamVersion == evidence.SourceVersion && validity.ValidFrom < exclusiveEnd &&
            (validity.ValidTo is null || validity.ValidTo >= exclusiveEnd);

    private static SecurityMasterAccountingSecurity? ResolveSecurity(
        SecurityMasterAccountingPosition position,
        IReadOnlyDictionary<Guid, SecurityMasterAccountingSecurity> securities,
        IReadOnlyDictionary<string, SecurityMasterAccountingSecurity> securitiesBySymbol)
    {
        if (position.SecurityId is Guid securityId)
        {
            // An IDENTIFIED position resolves by id or not at all: falling back to the symbol map
            // when the id has no accounting record would borrow ANOTHER security's terms and
            // accounting rule whenever two listings share a ticker — generating incorrect accruals
            // instead of the SECURITY_ACCOUNTING_RULE_MISSING completeness break the caller records.
            return securities.TryGetValue(securityId, out var securityById) ? securityById : null;
        }

        return securitiesBySymbol.TryGetValue(position.Symbol.Trim(), out var securityBySymbol) ? securityBySymbol : null;
    }

    /// <summary>
    /// The gate for this first accounting slice: a security is inside it when the catalog resolves
    /// its declared class — canonical name, registered vendor alias (MBS, ABS, CertificateOfDeposit…)
    /// or the coarse FixedIncome taxonomy — to one of the <see cref="SecurityAccountingInstrumentClasses"/>.
    /// The canonical producer (<c>SecurityMasterAccountingEventSourceAdapter</c>) already emits only
    /// those values; asking the same catalog here keeps the read tolerance for other adapters'
    /// spellings without a second list of names that can drift from it. A class the catalog leaves
    /// outside the slice (DirectLoan, whatever its alias) is reported as unsupported rather than
    /// accrued as if it were a bond.
    /// </summary>
    private static bool IsFixedIncome(string assetClass) =>
        SecurityAssetClassCatalog.ResolveAccountingInstrumentClass(assetClass) is not null;

    private static bool RequiresFactorSchedule(SecurityMasterAccountingSecurity security)
    {
        var terms = security.FixedIncomeTerms;
        if (terms is null)
        {
            return false;
        }

        if (terms.RequiresFactorSchedule)
        {
            return true;
        }

        if (terms.CurrentFactor is decimal currentFactor && currentFactor < 1m)
        {
            return true;
        }

        return terms.OriginalFace is decimal originalFace &&
            terms.CurrentFace is decimal currentFace &&
            originalFace > 0m &&
            currentFace < originalFace;
    }

    private static FactorScheduleCoverageIssue? GetFactorScheduleCoverageStatus(
        SecurityMasterAccountingEventRequest request,
        Guid securityId)
    {
        var entries = (request.FactorSchedule ?? Array.Empty<SecurityFactorObservation>())
            .Where(entry => entry.SecurityId == securityId)
            .ToArray();
        if (entries.Length == 0)
        {
            return FactorScheduleCoverageIssue.Missing;
        }

        // Period end is EXCLUSIVE (the production adapter supplies the next month's first day,
        // matching the coupon window), so a month-boundary observation counts toward exactly one
        // period's coverage.
        var hasPeriodFactor = entries.Any(entry =>
            entry.AsOfDate >= request.PeriodStart &&
            entry.AsOfDate < request.PeriodEnd);
        if (hasPeriodFactor)
        {
            return null;
        }

        var latestFactor = entries.Max(static entry => entry.AsOfDate);
        return latestFactor < request.PeriodStart
            ? FactorScheduleCoverageIssue.Stale
            : FactorScheduleCoverageIssue.Missing;
    }

    private static IReadOnlyList<SecurityMasterAccountingIssueDto> ValidateFixedIncomeCoverage(
        SecurityMasterAccountingSecurity security,
        string accountId)
    {
        var issues = new List<SecurityMasterAccountingIssueDto>();
        var terms = security.FixedIncomeTerms;
        if (terms is null)
        {
            issues.Add(CreateIssue(
                "SM_ACCOUNTING_TERMS_INCOMPLETE",
                "security-master",
                security.Symbol,
                accountId,
                $"Security '{security.Symbol}' is missing fixed-income accounting terms.",
                ReconciliationBreakSeverity.High));
            return issues;
        }

        if (string.IsNullOrWhiteSpace(terms.CouponType))
        {
            issues.Add(CreateIssue("SM_COUPON_TERMS_MISSING", "security-master", security.Symbol, accountId, $"Security '{security.Symbol}' is missing coupon type.", ReconciliationBreakSeverity.High));
        }

        // Review A3: the coupon structure dispatches through the declared disposition table. A
        // structure the table blocks (Floating without resets, Step, InflationLinked, or one it does
        // not list) raises its typed issue; none passes coverage and then generates a silent zero.
        if (!string.IsNullOrWhiteSpace(terms.CouponType)
            && SecurityEconomicDispositions.ForCouponStructure(SecurityEconomicDispositions.AccountingAccrual, terms.CouponType)
                is { Kind: SecurityEconomicDispositionKind.Blocked } blocked)
        {
            issues.Add(CreateIssue(
                blocked.Code!,
                "security-master",
                security.Symbol,
                accountId,
                $"Security '{security.Symbol}' {blocked.Reason} No coupon accrual or receipt was generated.",
                ReconciliationBreakSeverity.High));
        }

        if (terms.CouponRate is null && terms.CouponType?.Equals("ZeroCoupon", StringComparison.OrdinalIgnoreCase) != true)
        {
            issues.Add(CreateIssue("SM_COUPON_TERMS_MISSING", "security-master", security.Symbol, accountId, $"Security '{security.Symbol}' is missing coupon rate.", ReconciliationBreakSeverity.High));
        }

        // A fixed coupon posts only under a declared unit (review D10, slice 4): an undeclared legacy
        // rate is refused with its reason instead of posting an amount guessed from its magnitude.
        if (terms.CouponRate is { } couponRate
            && terms.CouponType?.Equals("Fixed", StringComparison.OrdinalIgnoreCase) == true
            && ResolveCouponRate(security, couponRate) is var (resolution, field)
            && !resolution.TryGetFraction(out _))
        {
            issues.Add(CreateIssue(
                resolution is RateUnitResolution.OutOfRange ? "SM_COUPON_RATE_OUT_OF_RANGE" : "SM_COUPON_RATE_UNIT_UNDECLARED",
                "security-master",
                security.Symbol,
                accountId,
                $"Security '{security.Symbol}': {RateUnitNormalizer.DescribeRefusal(resolution, terms.TermsAssetClass ?? security.AssetClass, field)} No coupon accrual or receipt was generated.",
                ReconciliationBreakSeverity.High));
        }

        if (terms.CouponRate is { } signedCoupon
            && terms.CouponType?.Equals("Fixed", StringComparison.OrdinalIgnoreCase) == true
            && ResolveCouponRate(security, signedCoupon).Resolution.TryGetFraction(out var fraction)
            && fraction < 0m)
        {
            issues.Add(CreateIssue(SecurityInterestSupport.NegativeInterestUnsupported, "security-master",
                security.Symbol, accountId, SecurityInterestSupport.NegativeInterestReason,
                ReconciliationBreakSeverity.High));
        }

        if (string.IsNullOrWhiteSpace(terms.DayCountConvention))
        {
            issues.Add(CreateIssue("SM_DAY_COUNT_MISSING", "security-master", security.Symbol, accountId, $"Security '{security.Symbol}' is missing day-count convention.", ReconciliationBreakSeverity.High));
        }

        if (terms.PaymentFrequencyPerYear is null or <= 0)
        {
            issues.Add(CreateIssue("SM_PAYMENT_FREQUENCY_MISSING", "security-master", security.Symbol, accountId, $"Security '{security.Symbol}' is missing payment frequency.", ReconciliationBreakSeverity.High));
        }

        if (string.IsNullOrWhiteSpace(security.AccountingRule?.AccountingClassification))
        {
            issues.Add(CreateIssue("SM_ACCOUNTING_CLASSIFICATION_MISSING", "security-master", security.Symbol, accountId, $"Security '{security.Symbol}' is missing accounting classification.", ReconciliationBreakSeverity.High));
        }

        return issues;
    }

    /// <summary>Issue code for an interest-only or principal-only strip, which generates no events.</summary>
    public const string StructuredCreditStripUnsupportedCode = "SM_STRUCTURED_CREDIT_STRIP_UNSUPPORTED";

    /// <summary>Issue code for a declared coupon structure that expected-accrual generation cannot handle.</summary>
    public const string CouponStructureUnsupported = SecurityEconomicDispositions.CouponStructureUnsupported;

    private static void GenerateFixedCouponEvents(
        SecurityMasterAccountingEventRequest request,
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        List<ExpectedAccountingEventDto> events,
        List<AccrualCalculationResultDto> accruals,
        List<ExpectedJournalPreviewDto> previews,
        List<SecurityMasterAccountingIssueDto> issues)
    {
        var terms = security.FixedIncomeTerms!;
        if (terms.CouponType?.Equals("Fixed", StringComparison.OrdinalIgnoreCase) != true)
        {
            return;
        }

        if (!ResolveCouponRate(security, terms.CouponRate!.Value).Resolution.TryGetFraction(out var annualRate))
            return;

        var start = Max(request.PeriodStart, terms.AccrualStartDate ?? terms.DatedDate ?? terms.IssueDate ?? request.PeriodStart);
        var end = terms.MaturityDate is DateOnly maturity ? Min(request.PeriodEnd, maturity) : request.PeriodEnd;
        var context = new DayCountPeriodContext([], terms.PaymentFrequencyPerYear, TerminationDate: terms.MaturityDate);
        if (position.FaceChanges is { } changes && !RequiresFactorSchedule(security))
        {
            GenerateHeldAccruals(request, security, position, events, accruals, previews, issues, changes,
                start, end, context, annualRate);
            // The coupon entitlement belongs to the position, not to each accrual interval.
            GenerateCouponCash(request, security, position, annualRate, events, previews, issues);
            return;
        }
        string? reason = null;
        if (!DayCountConventions.TryParseTerm(terms.DayCountConvention, out var convention)
            || !DayCountConventions.TryFraction(convention, start, end, context, out var fraction, out reason))
        {
            // A workflow-verified cash amount already reflects the complete bond
            // schedule. A separate monthly fraction can still lack reference periods.
            if (position.CouponSchedule is not null)
                GenerateCouponCash(request, security, position, annualRate, events, previews, issues);
            issues.Add(CreateIssue("SM_DAY_COUNT_UNSUPPORTED", "security-master", security.Symbol, position.AccountId,
                $"Cannot apply day count '{terms.DayCountConvention}'. {reason ?? "Use a declared contractual convention."}",
                ReconciliationBreakSeverity.High));
            return;
        }

        // A payment falling on the first of the month can cover the preceding
        // period, even at maturity when no new interest accrues this month.
        if (end > start)
            GenerateAccrual(request, security, position, events, accruals, previews, start, end, convention, annualRate, fraction);
        GenerateCouponCash(request, security, position, annualRate, events, previews, issues);
    }

    private static void GenerateAccrual(SecurityMasterAccountingEventRequest request, SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position, List<ExpectedAccountingEventDto> events,
        List<AccrualCalculationResultDto> accruals, List<ExpectedJournalPreviewDto> previews,
        DateOnly start, DateOnly end, DayCountConvention convention, decimal annualRate, decimal fraction)
    {
        var terms = security.FixedIncomeTerms!;
        var accrualDays = convention == DayCountConvention.ThirtyE360Isda
            ? DayCountConventions.ThirtyE360IsdaDays(start, end, end == terms.MaturityDate)
            : DayCountConventions.Days(convention, start, end);
        var accruedAmount = RoundMoney(position.ParAmount * annualRate * fraction, security.Currency);
        if (accruedAmount <= 0m)
            return;

        var snapshot = CreateSnapshot(request, security, position, priorFactor: null, currentFactor: terms.CurrentFactor);
        var eventId = BuildDeterministicId("accrual", snapshot.SourceHash);
        var accrual = new AccrualCalculationResultDto(
            eventId,
            security.SecurityId,
            security.Symbol,
            position.AccountId,
            start,
            end,
            accrualDays,
            fraction,
            accruedAmount,
            security.Currency,
            snapshot);
        accruals.Add(accrual);

        var accrualEvent = CreateExpectedEvent(
            eventId,
            ExpectedAccountingEventKindDto.AccrueInterestIncome,
            security,
            position,
            end,
            accruedAmount,
            principalAmount: 0m,
            incomeAmount: accruedAmount,
            snapshot);
        events.Add(accrualEvent);
        previews.Add(CreateInterestAccrualPreview(security, position, accrualEvent));
    }

    private static void GenerateCouponCash(SecurityMasterAccountingEventRequest request,
        SecurityMasterAccountingSecurity security, SecurityMasterAccountingPosition position, decimal annualRate,
        List<ExpectedAccountingEventDto> events, List<ExpectedJournalPreviewDto> previews, List<SecurityMasterAccountingIssueDto> issues)
    {
        var terms = security.FixedIncomeTerms!;
        if (position.CouponSchedule is { } schedule)
        {
            if (schedule.IssueCode is { } code)
            {
                issues.Add(CreateIssue(code, "security-master", security.Symbol, position.AccountId,
                    schedule.Reason!, ReconciliationBreakSeverity.High));
                return;
            }
            foreach (var payment in schedule.Payments)
                Add(payment);
        }
        else if (terms.NextCouponDate is { } date)
        {
            // Compatibility for callers supplying an explicit regular coupon date. The
            // production adapter uses exact scheduled interest, including irregular stubs.
            Add(new(date, position.ParAmount * annualRate / terms.PaymentFrequencyPerYear!.Value, []));
        }

        void Add(AccountingCouponPayment payment)
        {
            if (payment.PaymentDate < request.PeriodStart || payment.PaymentDate >= request.PeriodEnd)
                return;
            var amount = RoundMoney(payment.Amount, security.Currency);
            if (amount <= 0m)
                return;
            var snapshot = CreateSnapshot(request, security, position, null, terms.CurrentFactor, payment);
            var eventId = BuildDeterministicId("coupon", snapshot.SourceHash, payment.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var expected = CreateExpectedEvent(eventId, ExpectedAccountingEventKindDto.ReceiveCashInterest,
                security, position, payment.PaymentDate, amount, 0m, amount, snapshot) with
            { EvidenceLinks = payment.Evidence };
            events.Add(expected);
            previews.Add(CreateCouponCashPreview(security, position, expected));
        }
    }

    private void GenerateFactorPaydownEvents(
        SecurityMasterAccountingEventRequest request,
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        List<ExpectedAccountingEventDto> events,
        List<ExpectedJournalPreviewDto> previews,
        List<SecurityMasterAccountingIssueDto> issues)
    {
        // UNCHANGED observations (prior == current) are factor COVERAGE, not paydowns: no
        // principal moved, so there is nothing to project, post, or attribute — and therefore no
        // durable position identity to demand. They are filtered BEFORE the identity precondition
        // so a period whose only observation is an unchanged factor does not fail closed on
        // FACTOR_PAYDOWN_POSITION_REQUIRED for an event that does not exist. (Handing an unchanged
        // row to the projector would also fail closed on the evidence requirement when the
        // schedule carries no optional evidence pointer.)
        // Period end is EXCLUSIVE, matching the coupon window and the production adapter's
        // schedule trim: an adapter that supplies the full retained schedule must not have a
        // next-month-first-day row generate the same paydown in both adjacent runs.
        var factors = (request.FactorSchedule ?? Array.Empty<SecurityFactorObservation>())
            .Where(entry => entry.SecurityId == security.SecurityId && entry.AsOfDate >= request.PeriodStart && entry.AsOfDate < request.PeriodEnd)
            .Where(static entry => entry.CurrentFactor != entry.PriorFactor)
            .OrderBy(static entry => entry.AsOfDate)
            .ToArray();
        var positionId = position.PositionId.GetValueOrDefault();
        if (factors.Length > 0 && positionId == Guid.Empty)
        {
            issues.Add(CreateIssue(
                "FACTOR_PAYDOWN_POSITION_REQUIRED",
                "security-master",
                security.Symbol,
                position.AccountId,
                "Factor-paydown events require a durable Asset Operations book-position identity.",
                ReconciliationBreakSeverity.High));
            return;
        }

        var projectedPositionVersion = position.PositionVersion;
        foreach (var factor in factors)
        {
            var projection = _factorPaydownProjector.Project(new FactorPaydownProjectionRequest(
                security.SecurityId,
                positionId,
                projectedPositionVersion,
                projectedPositionVersion,
                // Paydowns are relative to ORIGINAL face; ParAmount carries the current
                // outstanding balance that coupon accruals bill.
                position.OriginalFaceAmount ?? position.ParAmount,
                factor.PriorFactor,
                factor.CurrentFactor,
                security.Currency,
                factor.AsOfDate,
                new DateTimeOffset(factor.AsOfDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                "SecurityMaster",
                FormattableString.Invariant($"{security.SecurityId:N}:{factor.AsOfDate:yyyy-MM-dd}"),
                factor.SourceContentHash ?? string.Empty,
                string.IsNullOrWhiteSpace(factor.EvidenceLink) ? [] : [factor.EvidenceLink]));
            if (!projection.ProducesPostingCandidate)
            {
                foreach (var projectionIssue in projection.Issues)
                {
                    issues.Add(CreateIssue(
                        projectionIssue.Code.Replace('-', '_').Replace('.', '_').ToUpperInvariant(),
                        "security-master",
                        security.Symbol,
                        position.AccountId,
                        projectionIssue.Message,
                        ReconciliationBreakSeverity.High));
                }

                continue;
            }

            var snapshot = CreateSnapshot(request, security, position with { PositionVersion = projectedPositionVersion },
                factor.PriorFactor, factor.CurrentFactor, factor: factor);
            projectedPositionVersion = projection.EconomicState!.Version;
            var economicEvent = projection.EconomicEvent!;
            var expectedPrincipal = projection.PrincipalPaydown!.Value;
            var expectedEvent = CreateExpectedEvent(
                economicEvent.EventId.ToString("N"),
                ExpectedAccountingEventKindDto.RecognizePrincipalPaydown,
                security,
                position,
                factor.AsOfDate,
                expectedPrincipal,
                principalAmount: expectedPrincipal,
                incomeAmount: 0m,
                snapshot,
                provenanceSuffix: $"factor-source:{factor.Source};factor-evidence:{factor.EvidenceLink}") with
            {
                IdempotencyKey = $"{security.SecurityId:N}:{positionId:N}:{economicEvent.EventId:N}",
                EconomicEvent = economicEvent,
                ProjectionLineage = projection.Lineage,
                EvidenceLinks = economicEvent.EvidenceLinks
            };
            events.Add(expectedEvent);
            // The journal preview needs the security's accounting rule for its ledger accounts;
            // without one the EXPECTED paydown event still surfaces (the retained factor evidence
            // fully supports the principal event itself) alongside the already-recorded
            // SECURITY_ACCOUNTING_RULE_MISSING issue, but no preview is fabricated from a missing
            // classification — previously this dereferenced the absent rule and crashed the run.
            if (security.AccountingRule is not null)
            {
                previews.Add(CreatePrincipalPaydownPreview(security, position, expectedEvent));
            }
        }
    }

    private static IReadOnlyList<SecurityActualCashActivity> ResolvePeriodCash(
        SecurityMasterAccountingEventRequest request,
        IReadOnlyList<ExpectedAccountingEventDto> expectedCashEvents)
    {
        var rows = (request.ActualActivity ?? [])
            .Where(row => row.PayDate >= request.PeriodStart && row.PayDate < request.PeriodEnd)
            .ToArray();
        if (!rows.Any(static row => row.SecurityId is null))
        {
            return rows;
        }

        // Count securities, not events. Repeated expectations for one security are unambiguous.
        // Leave unresolved occurrences in source order for the unmatched-activity review.
        static (DateOnly, string?, string?) Key(DateOnly date, string? account, string? symbol)
            => (date, account?.ToUpperInvariant(), symbol?.Trim().ToUpperInvariant());

        var identities = new Dictionary<(DateOnly Date, string? Account, string? Symbol), Guid?>();
        foreach (var expected in expectedCashEvents)
        {
            var key = Key(expected.EventDate, expected.AccountId, expected.Symbol);
            if (!identities.TryAdd(key, expected.SecurityId) && identities[key] != expected.SecurityId)
            {
                identities[key] = null;
            }
        }

        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.SecurityId is null && !string.IsNullOrWhiteSpace(row.AccountId) && !string.IsNullOrWhiteSpace(row.Symbol) &&
                identities.GetValueOrDefault(Key(row.PayDate, row.AccountId, row.Symbol)) is Guid id)
            {
                rows[i] = row with { SecurityId = id };
            }
        }

        return rows;
    }

    private static void ReconcileActualActivity(
        SecurityMasterAccountingEventRequest request,
        IReadOnlyList<ExpectedAccountingEventDto> expectedEvents,
        List<SecurityMasterAccountingIssueDto> issues)
    {
        var expectedCashEvents = expectedEvents
            .Where(static item => item.EventKind is ExpectedAccountingEventKindDto.ReceiveCashInterest or ExpectedAccountingEventKindDto.RecognizePrincipalPaydown)
            .ToArray();
        var actualRows = ResolvePeriodCash(request, expectedCashEvents);
        var scheduledCoupons = request.Positions.Where(p => p.CouponSchedule?.Payments.Count > 0)
            .Select(p => (p.SecurityId, Account: p.AccountId.ToUpperInvariant())).ToHashSet();
        var expectedPrincipal = expectedCashEvents.Where(e => e.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown)
            .Select(e => (e.SecurityId, Account: e.AccountId.ToUpperInvariant(), e.EventDate)).ToHashSet();

        // Avoid building indexes for small scans. Repeated identical expectations can
        // share the same ordered occurrences, even when their classifications differ.
        var index = expectedCashEvents.Length >= 8 && actualRows.Count >= 16
            ? new CashActivityIndex(actualRows)
            : null;

        foreach (var expected in expectedCashEvents)
        {
            var candidates = index is null
                ? actualRows.Where(actual => IsSameCashEvent(expected, actual)).ToArray()
                : index.Match(expected);
            var unavailable = request.UnavailableCashAccounts?.GetValueOrDefault(expected.AccountId);
            if (candidates.Length == 0)
            {
                if (request.ActualActivity is null || unavailable is not null)
                {
                    issues.Add(CreateIssue("SM_ACTUAL_CASH_UNAVAILABLE", "actual-activity", expected.Symbol, expected.AccountId,
                        $"Cannot verify {expected.EventKind} for {expected.SecurityId} on {expected.EventDate:yyyy-MM-dd}. {unavailable ?? "No cash activity source was available."}",
                        ReconciliationBreakSeverity.High, expected.ExpectedAmount, actualAmount: null));
                    continue;
                }
                issues.Add(CreateIssue(
                    expected.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown ? "FACTOR_PAYDOWN_EXTERNAL_CASH_MISSING" : "ACCRUAL_ACTUAL_EVENT_MISSING",
                    "actual-activity",
                    expected.Symbol,
                    expected.AccountId,
                    $"Expected {expected.EventKind} for '{expected.Symbol}' ({expected.SecurityId}) on {expected.EventDate:yyyy-MM-dd} " +
                    "has no matching provider, custodian, bank, statement, or ledger activity.",
                    ReconciliationBreakSeverity.High,
                    expected.ExpectedAmount,
                    actualAmount: null));
                continue;
            }

            if (candidates.Any(row => row.Currency is { } currency &&
                !string.Equals(currency.Trim(), expected.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(CreateIssue("SM_ACTUAL_CASH_CURRENCY_MISMATCH", "actual-activity", expected.Symbol, expected.AccountId,
                    $"Observed cash on {expected.EventDate:yyyy-MM-dd} has an unknown or different currency. Expected {expected.Currency}. No FX conversion was assumed.",
                    ReconciliationBreakSeverity.High, expected.ExpectedAmount, actualAmount: null));
                continue;
            }

            var hasSameKind = false;
            decimal actualAmount = 0m;
            foreach (var actual in candidates)
            {
                if (MatchesExpectedKind(expected, actual))
                {
                    hasSameKind = true;
                    actualAmount += ResolveComparableAmount(actual, expected);
                }
            }

            var expectedAmount = expected.PrincipalAmount > 0m ? expected.PrincipalAmount : expected.IncomeAmount;

            // A co-dated redemption is separate from the coupon. The bond preview
            // establishes interest entitlement only and cannot verify principal.
            if (expected.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest
                && scheduledCoupons.Contains((expected.SecurityId, expected.AccountId.ToUpperInvariant()))
                && candidates.Any(IsPrincipalActivity)
                && !expectedPrincipal.Contains((expected.SecurityId, expected.AccountId.ToUpperInvariant(), expected.EventDate)))
            {
                issues.Add(CreateIssue("SM_PRINCIPAL_CASH_UNVERIFIED", "actual-activity", expected.Symbol, expected.AccountId,
                    $"A separate principal payment on {expected.EventDate:yyyy-MM-dd} requires redemption or paydown evidence.",
                    ReconciliationBreakSeverity.High));
            }

            if (unavailable is not null && (!hasSameKind || Math.Abs(actualAmount - expectedAmount) > request.AmountTolerance))
            {
                issues.Add(CreateIssue("SM_ACTUAL_CASH_UNAVAILABLE", "actual-activity", expected.Symbol, expected.AccountId,
                    $"Observed cash is incomplete on {expected.EventDate:yyyy-MM-dd}. {unavailable}",
                    ReconciliationBreakSeverity.High, expectedAmount, hasSameKind ? actualAmount : null));
                continue;
            }
            if (!hasSameKind)
            {
                issues.Add(CreateIssue(
                    expected.PrincipalAmount > 0m ? "FACTOR_PAYDOWN_CLASSIFICATION_MISMATCH" : "ACCRUAL_CLASSIFICATION_MISMATCH",
                    "actual-activity",
                    expected.Symbol,
                    expected.AccountId,
                    expected.PrincipalAmount > 0m
                        ? $"Factor paydown for '{expected.Symbol}' is expected as principal at par, but actual activity classifies cash as income."
                        : $"Coupon cash for '{expected.Symbol}' is expected as income, but actual activity classifies cash as principal.",
                    ReconciliationBreakSeverity.High,
                    expectedAmount,
                    candidates.Sum(static actual => actual.CashAmount)));
                continue;
            }

            if (Math.Abs(actualAmount - expectedAmount) > request.AmountTolerance)
            {
                issues.Add(CreateIssue(
                    expected.PrincipalAmount > 0m ? "FACTOR_PAYDOWN_AMOUNT_MISMATCH" : "ACCRUAL_AMOUNT_MISMATCH",
                    "actual-activity",
                    expected.Symbol,
                    expected.AccountId,
                    $"Actual activity for '{expected.Symbol}' differs from the Security Master expected amount.",
                    ReconciliationBreakSeverity.High,
                    expectedAmount,
                    actualAmount));
            }
        }

        for (var i = 0; i < actualRows.Count; i++)
        {
            var actual = actualRows[i];
            var hasExpected = index?.Matched[i] ??
                expectedCashEvents.Any(expected => IsSameCashEvent(expected, actual));
            if (hasExpected)
            {
                continue;
            }

            var code = actual.PrincipalAmount > 0m
                ? "FACTOR_REDUCTION_UNRECONCILED"
                : "ACCRUAL_EXPECTED_EVENT_MISSING";
            // Keep each occurrence distinct through issue deduplication, even without a transaction ID.
            var identity = actual.SecurityId is Guid id ? $"security {id}" : "unresolved symbol";
            issues.Add(new SecurityMasterAccountingIssueDto(
                code,
                actual.SourceName,
                actual.Symbol ?? actual.SecurityId?.ToString("N") ?? "unknown",
                actual.AccountId,
                $"Actual activity '{actual.ExternalTransactionId ?? actual.SourceName}' on {actual.PayDate:yyyy-MM-dd} " +
                $"({identity}, period row {i + 1}) has no Security Master expected accounting event.",
                ReconciliationBreakSeverity.Medium,
                actual.EvidenceLink ?? "/workstation/data/security-master",
                ActualAmount: actual.CashAmount));
        }
    }

    private sealed class CashActivityIndex
    {
        private readonly IReadOnlyList<SecurityActualCashActivity> _rows;
        private readonly Dictionary<DateOnly, Dictionary<string, Dictionary<Guid, List<int>>>> _days = [];
        private ExpectedAccountingEventDto? _previous;
        private SecurityActualCashActivity[] _candidates = [];

        public bool[] Matched { get; }

        public CashActivityIndex(IReadOnlyList<SecurityActualCashActivity> rows)
        {
            _rows = rows;
            Matched = new bool[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.SecurityId is not Guid id)
                {
                    continue;
                }

                if (!_days.TryGetValue(row.PayDate, out var day))
                {
                    _days[row.PayDate] = day = new(StringComparer.OrdinalIgnoreCase);
                }

                var account = row.AccountId ?? string.Empty;
                if (!day.TryGetValue(account, out var bucket))
                {
                    day[account] = bucket = [];
                }

                if (!bucket.TryGetValue(id, out var positions))
                {
                    bucket[id] = positions = [];
                }

                // Symbol-only rows already have a unique ID or remain unmatched.
                positions.Add(i);
            }
        }

        public SecurityActualCashActivity[] Match(ExpectedAccountingEventDto expected)
        {
            if (_previous is { } last && last.SecurityId == expected.SecurityId &&
                last.Symbol == expected.Symbol && last.AccountId == expected.AccountId &&
                last.EventDate == expected.EventDate)
            {
                return _candidates;
            }

            if (!_days.TryGetValue(expected.EventDate, out var day) ||
                !day.TryGetValue(expected.AccountId ?? string.Empty, out var bucket) ||
                !bucket.TryGetValue(expected.SecurityId, out var positions))
            {
                return [];
            }

            var matches = new List<SecurityActualCashActivity>(positions.Count);
            foreach (var position in positions)
            {
                if (IsSameCashEvent(expected, _rows[position]))
                {
                    Matched[position] = true;
                    matches.Add(_rows[position]);
                }
            }

            _previous = expected;
            return _candidates = matches.ToArray();
        }
    }

    private static bool IsSameCashEvent(ExpectedAccountingEventDto expected, SecurityActualCashActivity actual)
        => actual.SecurityId == expected.SecurityId
           && string.Equals(expected.AccountId, actual.AccountId, StringComparison.OrdinalIgnoreCase)
           && actual.PayDate == expected.EventDate;

    private static bool MatchesExpectedKind(ExpectedAccountingEventDto expected, SecurityActualCashActivity actual)
        => expected.PrincipalAmount > 0m
            ? IsPrincipalActivity(actual)
            : IsIncomeActivity(actual);

    private static bool IsPrincipalActivity(SecurityActualCashActivity actual)
        => actual.PrincipalAmount > 0m ||
           string.Equals(actual.Classification, "Principal", StringComparison.OrdinalIgnoreCase);

    private static bool IsIncomeActivity(SecurityActualCashActivity actual)
        => actual.IncomeAmount > 0m ||
           string.Equals(actual.Classification, "Income", StringComparison.OrdinalIgnoreCase);

    private static decimal ResolveComparableAmount(SecurityActualCashActivity actual, ExpectedAccountingEventDto expected)
        => expected.PrincipalAmount > 0m
            ? actual.PrincipalAmount != 0m ? actual.PrincipalAmount : actual.CashAmount
            : actual.IncomeAmount != 0m ? actual.IncomeAmount : actual.CashAmount;

    private static ExpectedAccountingEventDto CreateExpectedEvent(
        string eventId,
        ExpectedAccountingEventKindDto kind,
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        DateOnly eventDate,
        decimal expectedAmount,
        decimal principalAmount,
        decimal incomeAmount,
        AccrualInputSnapshotDto snapshot,
        string? provenanceSuffix = null)
    {
        var idempotencyKey = FormattableString.Invariant($"{security.SecurityId:N}:{position.AccountId}:{eventDate:yyyyMMdd}:{kind}:{snapshot.SourceHash}");
        var provenance = string.IsNullOrWhiteSpace(provenanceSuffix)
            ? $"security-master:{security.SecurityId:N};snapshot:{snapshot.SourceHash}"
            : $"security-master:{security.SecurityId:N};snapshot:{snapshot.SourceHash};{provenanceSuffix}";

        return new ExpectedAccountingEventDto(
            eventId,
            kind,
            security.SecurityId,
            security.Symbol,
            position.AccountId,
            eventDate,
            expectedAmount,
            principalAmount,
            incomeAmount,
            security.Currency,
            idempotencyKey,
            provenance,
            snapshot);
    }

    private static ExpectedJournalPreviewDto CreateInterestAccrualPreview(
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        ExpectedAccountingEventDto expectedEvent)
    {
        var rule = security.AccountingRule!;
        return CreatePreview(
            expectedEvent,
            $"Accrue interest income for {security.Symbol}",
            [
                new ExpectedJournalPreviewLineDto(rule.AccruedInterestReceivableAccount, "Asset", security.Symbol, expectedEvent.IncomeAmount, 0m),
                new ExpectedJournalPreviewLineDto(rule.CouponIncomeAccount, "Revenue", security.Symbol, 0m, expectedEvent.IncomeAmount)
            ]);
    }

    private static ExpectedJournalPreviewDto CreateCouponCashPreview(
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        ExpectedAccountingEventDto expectedEvent)
    {
        var rule = security.AccountingRule!;
        return CreatePreview(
            expectedEvent,
            $"Receive coupon cash for {security.Symbol}",
            [
                new ExpectedJournalPreviewLineDto(rule.CashAccount, "Asset", null, expectedEvent.IncomeAmount, 0m),
                new ExpectedJournalPreviewLineDto(rule.AccruedInterestReceivableAccount, "Asset", security.Symbol, 0m, expectedEvent.IncomeAmount)
            ]);
    }

    private static ExpectedJournalPreviewDto CreatePrincipalPaydownPreview(
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        ExpectedAccountingEventDto expectedEvent)
    {
        var rule = security.AccountingRule!;
        return CreatePreview(
            expectedEvent,
            $"Recognize factor principal paydown for {security.Symbol}",
            [
                new ExpectedJournalPreviewLineDto(rule.CashAccount, "Asset", null, expectedEvent.PrincipalAmount, 0m),
                new ExpectedJournalPreviewLineDto(rule.PrincipalAccount, "Asset", security.Symbol, 0m, expectedEvent.PrincipalAmount)
            ]);
    }

    private static ExpectedJournalPreviewDto CreatePreview(
        ExpectedAccountingEventDto expectedEvent,
        string description,
        IReadOnlyList<ExpectedJournalPreviewLineDto> lines)
    {
        var totalDebits = lines.Sum(static line => line.Debit);
        var totalCredits = lines.Sum(static line => line.Credit);
        return new ExpectedJournalPreviewDto(
            BuildDeterministicId("journal-preview", expectedEvent.IdempotencyKey),
            expectedEvent.EventId,
            description,
            expectedEvent.EventDate,
            Math.Abs(totalDebits - totalCredits) <= LedgerToleranceConstants.Balance,
            RequiresOperatorApproval: true,
            expectedEvent.IdempotencyKey,
            lines);
    }

    private static AccrualInputSnapshotDto CreateSnapshot(
        SecurityMasterAccountingEventRequest request,
        SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position,
        decimal? priorFactor,
        decimal? currentFactor,
        AccountingCouponPayment? payment = null,
        SecurityFactorObservation? factor = null)
    {
        var terms = security.FixedIncomeTerms;
        const string model = "security-accounting-input-v2";
        var version = security.TermsValidity?.StreamVersion ?? security.SourceVersion;
        // An ordered, null-preserving JSON tuple avoids delimiter collisions, culture
        // differences and rounding inputs to ten decimals before computing identity.
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartArray();
            void Field(object? value) => writer.WriteStringValue(value switch
            {
                null => (string?)null,
                DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset instant => instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                decimal amount => amount.ToString("G29", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            });
            Field(model);
            Field(request.RunId);
            Field(request.PeriodStart);
            Field(request.PeriodEnd);
            Field(security.SecurityId);
            Field(security.Symbol);
            Field(security.AssetClass);
            Field(security.Currency);
            Field(version);
            Field(security.TermsValidity?.ValidFrom);
            Field(security.TermsValidity?.ValidTo);
            Field(security.AccountingRule?.AccountingClassification);
            Field(security.AccountingRule?.ReportingBasis);
            Field(position.AccountId);
            Field(position.PositionId);
            Field(position.PositionVersion);
            Field(position.ParAmount);
            Field(position.OriginalFaceAmount);
            Field(position.SourceQuantityUnit);
            Field(position.SourceQuantityMultiplier);
            Field(position.SourceQuantityCurrency);
            Field(terms?.TermsAssetClass);
            Field(terms?.CouponRate);
            Field(terms?.CouponRateUnit);
            Field(terms?.CouponType);
            Field(terms?.DayCountConvention);
            Field(terms?.PaymentFrequencyPerYear);
            Field(terms?.IssueDate);
            Field(terms?.DatedDate);
            Field(terms?.AccrualStartDate);
            Field(terms?.MaturityDate);
            Field(priorFactor);
            Field(currentFactor);
            Field(factor?.AsOfDate);
            Field(factor?.Source);
            Field(factor?.SourceContentHash);
            Field(factor?.EvidenceLink);
            Field(payment?.PaymentDate);
            Field(payment?.Amount);
            foreach (var evidence in payment?.Evidence ?? [])
                Field(evidence);
            writer.WriteEndArray();
        }

        return new AccrualInputSnapshotDto(
            security.SecurityId,
            security.Symbol,
            position.AccountId,
            request.PeriodStart,
            request.PeriodEnd,
            position.ParAmount,
            terms?.CouponRate,
            terms?.CouponType,
            terms?.DayCountConvention,
            terms?.PaymentFrequencyPerYear,
            priorFactor,
            currentFactor,
            Sha256Digest.Compute(bytes.ToArray()))
        {
            InputVersion = model,
            SecurityVersion = version,
            PositionId = position.PositionId,
            PositionVersion = position.PositionId is null ? null : position.PositionVersion,
            CouponRateUnit = terms?.CouponRateUnit,
            Currency = security.Currency
        };
    }

    private static SecurityMasterAccountingIssueDto CreateIssue(
        string code,
        string source,
        string symbol,
        string? accountId,
        string reason,
        ReconciliationBreakSeverity severity,
        decimal? expectedAmount = null,
        decimal? actualAmount = null) =>
        new(code, source, symbol, accountId, reason, severity, "/workstation/data/security-master", expectedAmount, actualAmount);

    /// <summary>
    /// Reads the coupon through <see cref="RateUnitNormalizer"/>: the record's declared unit, then the
    /// coupon field's declared default for the terms' catalog class. Magnitude never selects a unit.
    /// </summary>
    private static (RateUnitResolution Resolution, string Field) ResolveCouponRate(SecurityMasterAccountingSecurity security, decimal couponRate)
    {
        var terms = security.FixedIncomeTerms!;
        var assetClass = terms.TermsAssetClass ?? security.AssetClass;
        var field = SecurityRateFieldUnits.CouponFieldKey(assetClass);
        return (RateUnitNormalizer.Normalize(assetClass, field, couponRate, terms.CouponRateUnit), field);
    }

    /// <summary>
    /// Rounds an expected accrual or coupon to the security currency's minor unit, so a JPY coupon
    /// is expected in whole yen (as the custodian pays it) rather than to a cent that can never
    /// settle and would raise a spurious reconciliation break.
    /// </summary>
    private static decimal RoundMoney(decimal value, string? currency) => LedgerCurrencyRounding.RoundCurrency(value, currency ?? string.Empty);

    private static DateOnly Min(DateOnly left, DateOnly right) => left <= right ? left : right;

    private static DateOnly Max(DateOnly left, DateOnly right) => left >= right ? left : right;

    private static string BuildDeterministicId(params string[] parts) => Hash(string.Join("|", parts))[..32].ToLowerInvariant();

    private static string Hash(string value)
    {
        return Sha256Digest.ComputeUtf8(value);
    }
}
