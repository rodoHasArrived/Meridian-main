using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The unit a definition states its rates, spreads, floors, caps, fixings and percentage fees in.
/// It is required whenever any rate is present: a bare <c>5</c> is never read as either 5% or 500%.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementRateUnit>))]
public enum ArrangementRateUnit { Fraction, Percent, BasisPoints }

/// <summary>How principal is returned. Each kind maps onto an existing engine amortization.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementRepaymentKind>))]
public enum ArrangementRepaymentKind { Bullet, EqualPrincipal, LevelPayment, InterestOnlyThenEqualPrincipal, ExplicitSchedule }

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementFeeKind>))]
public enum ArrangementFeeKind
{
    /// <summary>Charged once on the start date.</summary>
    Upfront,
    /// <summary>A fixed charge on every interest payment date.</summary>
    PeriodicFixed,
    /// <summary>Charged once on the final payment date.</summary>
    Exit,
    /// <summary>Annual charge on the undrawn commitment. Calculable only with <see cref="FinancialArrangementDefinition.DelayedDraw"/> terms, which supply the undrawn balance.</summary>
    Commitment,
    /// <summary>Annual charge on the contractual balance at the start of each loan accrual period.</summary>
    AnnualOpeningBalance,
    /// <summary>Charged on the date of every stated draw. Delayed-draw templates only.</summary>
    PerDraw,
    /// <summary>Charged on the date of every stated commitment reduction. Commitment that merely expires undrawn is not a reduction, so it is never charged.</summary>
    PerCancellation
}

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementFeeBasis>))]
public enum ArrangementFeeBasis
{
    FixedAmount,
    PercentOfOriginalPrincipal,
    AnnualRateOnLoanAccrualPeriods,
    /// <summary>Annual rate on the daily undrawn commitment, using the loan's accrual periods, day count and payment dates.</summary>
    AnnualRateOnUndrawnCommitment,
    /// <summary>Percent of the total commitment, drawn or not. Delayed-draw templates only.</summary>
    PercentOfCommitment,
    /// <summary>Percent of the amount drawn or cancelled on the event date. <see cref="ArrangementFeeKind.PerDraw"/> and <see cref="ArrangementFeeKind.PerCancellation"/> only.</summary>
    PercentOfEventAmount
}

/// <summary>Lender receives contractual cash; borrower pays it. Signs on every line follow this.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementPerspective>))]
public enum ArrangementPerspective { Lender, Borrower }

/// <summary>
/// What a stated floor or cap bounds. <see cref="AllInRate"/> bounds reference plus spread.
/// <see cref="ReferenceRate"/> bounds the reference rate alone, before the spread is added, as a
/// benchmark floor in a loan agreement does. The two give different interest whenever the bound is
/// reached, so the basis is always stated rather than inferred.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementFloorCapBasis>))]
public enum ArrangementFloorCapBasis { AllInRate, ReferenceRate }

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementDiagnosticSeverity>))]
public enum ArrangementDiagnosticSeverity { Info, Warning, Unsupported, Error }

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementSupportLevel>))]
public enum ArrangementSupportLevel { Supported, Partial, Unsupported, NotApplicable }

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementCashFlowComponent>))]
public enum ArrangementCashFlowComponent
{
    Interest,
    CapitalizedInterest,
    Principal,
    Fee,
    /// <summary>Call or put price above par (negative below par) paid on a hypothetical redemption. Only call and put scenarios produce it.</summary>
    RedemptionPremium,
    /// <summary>Principal the lender advances to the borrower under a delayed-draw schedule. It flows against the payment components and is never part of total payments.</summary>
    Drawdown
}

/// <summary>
/// A portable, versioned, hypothetical financial arrangement built from a supported template. It is
/// a structured economic description only: not a legal agreement, not a Security Master record, and
/// never a source of transaction or posting authority.
/// </summary>
/// <remarks>
/// <para><c>TemplateId</c>: One of <see cref="FinancialArrangementTemplates"/>.</para>
/// <para><c>PaymentMonths</c>: Interest cadence in months; zero is a single period from start to maturity.</para>
/// <para><c>RateUnit</c>: Unit of every rate-like number in the definition; required when any is present.</para>
/// <para><c>FixedRate</c>: Fixed contractual rate in <paramref name="RateUnit"/>; fixed templates only.</para>
/// <para><c>RateRevisions</c>: Effective-dated contractual rate revisions (amendments) in <paramref name="RateUnit"/>.</para>
/// </remarks>
public sealed record FinancialArrangementDefinition(
    string TemplateId,
    string Name,
    string Currency,
    DateOnly StartDate,
    DateOnly MaturityDate,
    decimal Principal,
    int PaymentMonths,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DayCountConvention>))] DayCountConvention DayCount,
    ArrangementRateUnit? RateUnit,
    ArrangementRepaymentTerms Repayment,
    decimal? FixedRate = null,
    ArrangementFloatingRateTerms? Floating = null,
    IReadOnlyList<ArrangementFee>? Fees = null,
    IReadOnlyList<ArrangementCallProvision>? Calls = null,
    IReadOnlyList<ArrangementRateRevision>? RateRevisions = null,
    ScheduleConventionTerms? Conventions = null,
    ArrangementPerspective Perspective = ArrangementPerspective.Lender,
    int SchemaVersion = FinancialArrangementVersions.Schema)
{
    /// <summary>
    /// The borrower's contractual right to repay principal early, with its optional early-repayment
    /// fee. Absent means no prepayment right is stated, so no prepayment scenario is calculated.
    /// Omitted from JSON when absent, so existing definitions keep their hashes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementPrepaymentTerms? Prepayment { get; init; }

    /// <summary>
    /// Payment-in-kind terms: the stated share of each period's interest is added to principal at the
    /// accrual end instead of being paid in cash. Absent means all interest is paid in cash. Omitted
    /// from JSON when absent, so existing definitions keep their hashes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementCapitalizedInterestTerms? CapitalizedInterest { get; init; }

    /// <summary>
    /// Holder put rights: the lender may require early redemption. Absent means no put is stated.
    /// Omitted from JSON when absent, so existing definitions keep their hashes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArrangementPutProvision>? Puts { get; init; }

    /// <summary>
    /// Delayed-draw terms. When stated, <c>Principal</c> is the total commitment and principal is
    /// advanced only on the listed draw dates. Absent means the whole principal is advanced on the
    /// start date. Omitted from JSON when absent, so existing definitions keep their hashes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementDelayedDrawTerms? DelayedDraw { get; init; }
}

/// <summary>
/// A non-revolving commitment drawn in stated amounts. <paramref name="Draws"/> is the assumed draw
/// schedule: drawing is the borrower's election, so a draw after the as-of date is an assumption, not
/// an obligation. A draw may be dated from the start date through
/// <paramref name="CommitmentTerminationDate"/> inclusive; anything still undrawn then expires, and a
/// commitment fee accrues up to but excluding that date. Repaid principal cannot be drawn again.
/// </summary>
public sealed record ArrangementDelayedDrawTerms(
    [property: JsonRequired] DateOnly CommitmentTerminationDate,
    IReadOnlyList<ArrangementDraw> Draws)
{
    /// <summary>
    /// Stated permanent reductions of the undrawn commitment before it terminates. Omitted from JSON when
    /// absent, so definitions without a reduction keep their hashes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArrangementCommitmentReduction>? Reductions { get; init; }
}

/// <summary>
/// A permanent cancellation of <paramref name="Amount"/> of the undrawn commitment from
/// <paramref name="Date"/>. It moves no cash and never changes the outstanding balance; it lowers what
/// can still be drawn and the base of a commitment fee. <paramref name="Reason"/> records whether the
/// agreement schedules it or the borrower elects it.
/// </summary>
public sealed record ArrangementCommitmentReduction(DateOnly Date, [property: JsonRequired] decimal Amount, string Reason);

/// <summary>An assumed advance of <paramref name="Amount"/> principal, accruing interest from <paramref name="Date"/>.</summary>
public sealed record ArrangementDraw(DateOnly Date, [property: JsonRequired] decimal Amount);

/// <summary>
/// A fixed payment-in-kind (PIK) election. <paramref name="CapitalizedSharePercent"/> is the percent of
/// every period's contractual interest that capitalizes (greater than 0, at most 100); the remainder is
/// paid in cash. The unit is fixed in the name so the share is never read as a fraction. A
/// borrower-elected toggle between cash and PIK is not represented.
/// </summary>
public sealed record ArrangementCapitalizedInterestTerms([property: JsonRequired] decimal CapitalizedSharePercent);

/// <summary>
/// A voluntary prepayment right exercisable on scheduled payment dates. <paramref name="FeeRate"/> is an
/// early-repayment fee on the prepaid principal in the definition's rate unit; absent means no fee is
/// charged. The right is retained on the definition; a prepayment is never assumed.
/// </summary>
/// <remarks>
/// <para><c>FeeId</c>: Identifier of the fee line; defaults to <see cref="DefaultFeeId"/> when a fee rate is stated.</para>
/// </remarks>
public sealed record ArrangementPrepaymentTerms(decimal? FeeRate = null, string? FeeId = null)
{
    public const string DefaultFeeId = "prepayment-fee";

    [JsonIgnore]
    public string EffectiveFeeId => string.IsNullOrWhiteSpace(FeeId) ? DefaultFeeId : FeeId.Trim();
}

/// <remarks>
/// <para><c>Spread</c>: Contractual spread over the reference rate in the definition's rate unit.</para>
/// <para><c>Fixings</c>: Observed reference-rate fixings, each with its provenance.</para>
/// <para><c>SpreadSteps</c>: Contractual spread changes (for example a margin step-up), each effective
/// from an accrual period start. Written only when stated, so existing definitions keep their hash.</para>
/// </remarks>
public sealed record ArrangementFloatingRateTerms(
    string IndexName,
    decimal Spread,
    decimal? Floor = null,
    decimal? Cap = null,
    ArrangementFloorCapBasis FloorCapBasis = ArrangementFloorCapBasis.AllInRate,
    IReadOnlyList<ArrangementRateFixing>? Fixings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ArrangementSpreadStep>? SpreadSteps = null)
{
    /// <summary>
    /// Dated replacements of the floor and cap, on the same stated basis and each effective from an
    /// accrual period start. Written only when stated, so existing definitions keep their hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArrangementBoundStep>? BoundSteps { get; init; }
}

/// <summary>
/// The complete floor and cap from <paramref name="EffectiveDate"/>, in the definition's rate unit and on
/// its stated basis. An absent floor or cap no longer applies; neither carries over from before.
/// </summary>
public sealed record ArrangementBoundStep(DateOnly EffectiveDate, decimal? Floor, decimal? Cap, string Reason);

/// <summary>
/// A contractual spread effective from <paramref name="EffectiveDate"/>, which must be an accrual period
/// start, until the next step. <paramref name="Spread"/> is in the definition's rate unit.
/// <paramref name="Reason"/> records why the spread changes (for example the step-up clause).
/// </summary>
public sealed record ArrangementSpreadStep(DateOnly EffectiveDate, decimal Spread, string Reason);

/// <summary>An observed reference-rate fixing. <paramref name="Source"/> is required provenance.</summary>
public sealed record ArrangementRateFixing(DateOnly ResetDate, decimal Rate, string Source);

/// <remarks>
/// <para><c>InterestOnlyPeriods</c>: Leading periods with no principal; required for <see cref="ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal"/>. With delayed draws, the first repayment must fall after the commitment terminates, and the installments repay the total drawn.</para>
/// <para><c>Schedule</c>: Explicit principal repayments; any residual is a balloon at maturity.</para>
/// </remarks>
public sealed record ArrangementRepaymentTerms(
    ArrangementRepaymentKind Kind,
    int? InterestOnlyPeriods = null,
    IReadOnlyList<StructuredPrincipalScheduleEntry>? Schedule = null)
{
    /// <summary>
    /// The formula an explicit schedule was amended from, so a later amendment can recast it again. It never
    /// changes cash. Written only by an amendment, so other definitions keep their hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementRecastFormula? RecastFormula { get; init; }
}

/// <param name="Kind">Equal principal, level payment, or interest-only periods followed by equal principal.</param>
/// <param name="InterestOnlyPeriods">Interest-only periods counted from the start date, for that kind only.</param>
public sealed record ArrangementRecastFormula(ArrangementRepaymentKind Kind, int? InterestOnlyPeriods = null);

/// <remarks>
/// <para><c>Amount</c>: A currency amount for <see cref="ArrangementFeeBasis.FixedAmount"/>; a rate in the definition's unit for either percentage basis. <see cref="ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods"/> explicitly elects the loan's accrual periods, day count and payment dates.</para>
/// </remarks>
public sealed record ArrangementFee(string FeeId, ArrangementFeeKind Kind, ArrangementFeeBasis Basis, [property: JsonRequired] decimal Amount)
{
    /// <summary>
    /// Dated replacements of <c>Amount</c>, on the same kind and basis. A charge that accrues or recurs by
    /// period changes from an accrual period start; an exit or event fee uses the amount in force on its
    /// own date. Written only when stated, so existing definitions keep their hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArrangementFeeStep>? Steps { get; init; }
}

/// <summary>A new fee amount or rate from <paramref name="EffectiveDate"/>; zero ends the charge.</summary>
public sealed record ArrangementFeeStep(DateOnly EffectiveDate, [property: JsonRequired] decimal Amount, string Reason);

/// <summary>
/// An issuer call exercisable on each coupon payment date from <paramref name="FirstCallDate"/>
/// (Bermudan), at a clean price in percent of par. A call right is retained and its eligible dates
/// reported; it is never assumed exercised.
/// </summary>
public sealed record ArrangementCallProvision(DateOnly FirstCallDate, decimal CleanPricePercentOfPar);

/// <summary>
/// A holder (lender) put exercisable on each coupon payment date from <paramref name="FirstPutDate"/>
/// (Bermudan) at a clean price in percent of par. The right is retained and its eligible dates are
/// reported; it is never assumed exercised. A price below par yields a negative redemption premium
/// (a redemption discount) in a put scenario.
/// </summary>
public sealed record ArrangementPutProvision(DateOnly FirstPutDate, decimal CleanPricePercentOfPar);

/// <summary>A contractual rate revision effective from <paramref name="EffectiveDate"/>.</summary>
public sealed record ArrangementRateRevision(DateOnly EffectiveDate, decimal Rate, string Reason);

public sealed record ArrangementDiagnostic(string Code, ArrangementDiagnosticSeverity Severity, string Field, string Message);

public sealed record ArrangementCapability(string Capability, ArrangementSupportLevel Level, string Reason);

/// <summary>A supported template: which components it accepts and what downstream it does and does not support.</summary>
public sealed record FinancialArrangementTemplateDescriptor(
    string TemplateId,
    string Title,
    string Description,
    bool FloatingRate,
    IReadOnlyList<ArrangementRepaymentKind> Repayments,
    IReadOnlyList<ArrangementFeeKind> CalculableFees,
    bool AllowsCalls,
    IReadOnlyList<string> Limitations)
{
    /// <summary>Whether the template accepts a voluntary prepayment right and its early-repayment fee.</summary>
    public bool AllowsPrepayment { get; init; }

    /// <summary>Whether the template accepts payment-in-kind (capitalized) interest with bullet repayment.</summary>
    public bool AllowsCapitalizedInterest { get; init; }

    /// <summary>Whether the template accepts holder put rights.</summary>
    public bool AllowsPuts { get; init; }

    /// <summary>Whether principal is a commitment advanced on a stated draw schedule. Such a template requires delayed-draw terms; every other template refuses them.</summary>
    public bool UsesDelayedDraw { get; init; }
}

/// <summary>
/// One contractual amount by component. <paramref name="Amount"/> is signed for the perspective
/// (lender positive, borrower negative). Capitalized interest adds to principal and is not cash.
/// </summary>
public sealed record ArrangementCashFlowLine(
    DateOnly Date,
    ArrangementCashFlowComponent Component,
    string ComponentId,
    decimal Amount,
    DateOnly? AccrualStart,
    DateOnly? AccrualEnd,
    decimal? OpeningBalance,
    decimal? ClosingBalance,
    string RateBasis)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementFeeAccrual? FeeAccrual { get; init; }
}

public sealed record ArrangementFeeAccrual(
    string PeriodId, decimal AnnualRate, ArrangementRateUnit RateUnit,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DayCountConvention>))] DayCountConvention DayCount,
    decimal YearFraction)
{
    /// <summary>Day-count-weighted average undrawn commitment over <c>YearFraction</c>; commitment fees only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AverageUndrawn { get; init; }
}

/// <summary>Net payments by component from the as-of date. Reverse flows reduce the corresponding totals.</summary>
public sealed record ArrangementCashFlowTotals(
    decimal Interest,
    decimal CapitalizedInterest,
    decimal Principal,
    decimal Fees,
    decimal TotalPayments,
    decimal FinalBalance,
    decimal? WeightedAverageLifeYears,
    DateOnly? FirstPaymentDate,
    DateOnly? LastPaymentDate)
{
    /// <summary>
    /// Net call premium in view; included in <see cref="TotalPayments"/>. Zero, and omitted from JSON,
    /// for every projection that does not select a hypothetical call.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal RedemptionPremium { get; init; }

    /// <summary>
    /// Principal advanced in view under a delayed-draw schedule. Not a payment, so not included in
    /// <see cref="TotalPayments"/>. Zero, and omitted from JSON, without delayed-draw terms.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal Drawdowns { get; init; }
}

/// <summary>
/// A calculated hypothetical arrangement. Nothing here is persisted, posted or executed:
/// <see cref="IsHypothetical"/> is always true and <see cref="IsPostable"/> and
/// <see cref="GrantsTransactionAuthority"/> are always false.
/// </summary>
public sealed record FinancialArrangementPreview(
    FinancialArrangementDefinition Definition,
    string DefinitionHash,
    DateOnly AsOfDate,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics,
    IReadOnlyList<ArrangementCapability> Capabilities,
    IReadOnlyList<ArrangementCashFlowLine> CashFlows,
    ArrangementCashFlowTotals? Totals,
    ContractualCashFlowContract? Contract,
    ContractualCashFlowResult? EngineResult,
    IReadOnlyList<string> Assumptions)
{
    /// <summary>How the commitment is used, period by period; present only for a calculated delayed-draw arrangement.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementCommitmentUtilization? Commitment { get; init; }

    public bool IsHypothetical => true;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
    public bool IsValid => Diagnostics.All(d => d.Severity is not (ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
    public bool IsCalculated => IsValid && EngineResult is { IsCalculated: true };
}

/// <remarks>
/// <para><c>AsOfDate</c>: Lines on or after this date are shown; defaults to the start date (full life).</para>
/// <para><c>CurvePins</c>: Governed forward curves for resets after the as-of date; keyed by the floating index name.</para>
/// </remarks>
public sealed record FinancialArrangementPreviewRequest(
    FinancialArrangementDefinition Definition,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    StructuredCashFlowScenario RateScenario = StructuredCashFlowScenario.Base,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <remarks>
/// <para><c>DiscountRate</c>: Optional single annual-compounded analytical discount rate in <paramref name="DiscountRateUnit"/>.</para>
/// </remarks>
public sealed record FinancialArrangementComparisonRequest(
    IReadOnlyList<FinancialArrangementDefinition> Alternatives,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null,
    StructuredCashFlowScenario RateScenario = StructuredCashFlowScenario.Base,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <remarks>
/// <para><c>EffectiveAnnualCost</c>: The annual-compounded rate (Act/365F) equating net proceeds on the start date (principal less start-date fees) with the later contractual payments. Only for a full-life view.</para>
/// </remarks>
public sealed record ArrangementComparisonRow(
    string Name,
    string TemplateId,
    string DefinitionHash,
    bool Calculated,
    ArrangementCashFlowTotals? Totals,
    decimal? PresentValue,
    decimal? EffectiveAnnualCost,
    decimal? TotalPaymentsDelta,
    decimal? InterestDelta,
    decimal? FeesDelta,
    decimal? PresentValueDelta,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics,
    IReadOnlyList<CashFlowCalculationBlocker> Blockers);

public sealed record FinancialArrangementComparison(
    string? Currency,
    ArrangementPerspective? Perspective,
    DateOnly? AsOfDate,
    decimal? DiscountRateFraction,
    string Methodology,
    IReadOnlyList<ArrangementComparisonRow> Rows,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsFairValue => false;
}

/// <summary>An effective-dated amendment. It is previewed, never applied to any record.</summary>
/// <remarks>
/// <para><c>NewRate</c>: New fixed rate in the original definition's rate unit.</para>
/// </remarks>
/// <remarks>
/// <para><c>NewRate</c>: A new fixed rate in the definition's rate unit; fixed-rate templates only.</para>
/// <para><c>NewMaturityDate</c>: A new maturity; bullet repayment only.</para>
/// <para><c>NewSpread</c>: A new spread over the reference rate in the definition's rate unit; floating templates only. The effective date must be an accrual period start.</para>
/// <para><c>CancelCommitment</c>: Undrawn commitment permanently cancelled on the effective date; delayed-draw templates only.</para>
/// </remarks>
public sealed record ArrangementAmendment(
    DateOnly EffectiveDate,
    string Reason,
    decimal? NewRate = null,
    DateOnly? NewMaturityDate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? NewSpread = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CancelCommitment = null)
{
    /// <summary>A new amount for one existing fee; its kind and basis do not change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementFeeAmendment? NewFee { get; init; }

    /// <summary>The complete new floor and cap of a floating arrangement, on its stated basis.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementBoundsAmendment? NewBounds { get; init; }

    /// <summary>
    /// How remaining principal is repaid after a maturity or rate change. Required to change the maturity
    /// of an amortizing arrangement, because the agreement decides it; never inferred.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArrangementReamortization? Reamortization { get; init; }

    /// <summary>Whether two submissions state the same change, comparing listed installments by value.</summary>
    internal bool SameTermsAs(ArrangementAmendment other)
        => this with { Reamortization = null } == other with { Reamortization = null }
            && Reamortization?.Election == other.Reamortization?.Election
            && (Reamortization?.Installments ?? []).SequenceEqual(other.Reamortization?.Installments ?? []);
}

public sealed record ArrangementFeeAmendment(string FeeId, [property: JsonRequired] decimal Amount);

/// <summary>An absent floor or cap is removed. The two replace whatever was in force.</summary>
public sealed record ArrangementBoundsAmendment(decimal? Floor, decimal? Cap);

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementReamortizationElection>))]
public enum ArrangementReamortizationElection
{
    /// <summary>Scheduled principal stays as it was; whatever is unpaid at the new maturity is a balloon.</summary>
    PreserveInstallments,
    /// <summary>Outstanding principal is spread again over the remaining payment dates by the arrangement's own formula.</summary>
    RecastInstallments,
    /// <summary>The amendment lists the remaining installments; anything unlisted is a balloon at maturity.</summary>
    StateInstallments
}

/// <param name="Election">The agreement's treatment of remaining principal.</param>
/// <param name="Installments">Principal repayments after the effective date; <see cref="ArrangementReamortizationElection.StateInstallments"/> only.</param>
public sealed record ArrangementReamortization(
    [property: JsonRequired] ArrangementReamortizationElection Election,
    IReadOnlyList<StructuredPrincipalScheduleEntry>? Installments = null);

/// <remarks>
/// <para><c>AsOfDate</c>: Lines on or after this date are shown; defaults to the start date (full life). It cannot follow the effective date, because the amendment would then change cash that is not in view.</para>
/// <para><c>CurvePins</c>: Governed forward curves for floating resets after the as-of date, exactly as in the preview.</para>
/// </remarks>
public sealed record FinancialArrangementAmendmentRequest(
    FinancialArrangementDefinition Original,
    ArrangementAmendment Amendment,
    DateTimeOffset? KnowledgeCutoff = null,
    DateOnly? AsOfDate = null,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

public sealed record ArrangementCashDelta(DateOnly Date, ArrangementCashFlowComponent Component, decimal Original, decimal Amended)
{
    public decimal Delta => Amended - Original;
}

/// <summary>
/// The original revision stays inspectable and unchanged; the amended revision is a new definition.
/// <see cref="HistoryPreserved"/> proves every line in view before the effective date is identical, and
/// that nothing a later as-of date hides has moved: fixed terms compare every amount, floating terms
/// the schedule dates.
/// Amendments never adjust accounting: <see cref="AccountingImpact"/> states that explicitly.
/// </summary>
public sealed record FinancialArrangementAmendmentPreview(
    FinancialArrangementPreview Original,
    FinancialArrangementPreview? Amended,
    ArrangementAmendment Amendment,
    bool HistoryPreserved,
    IReadOnlyList<ArrangementCashDelta> Deltas,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics,
    string AccountingImpact)
{
    public bool IsHypothetical => true;
    public bool IsApplied => false;
}

public static class FinancialArrangementVersions
{
    public const int Schema = 1;
    public const string OpeningBalanceFee = "financial-arrangement-opening-balance-fee-v1";
    public const string Builder = "financial-arrangement-builder-v1";
    public const string PrepaymentScenario = "financial-arrangement-prepayment-scenario-v1";
    public const string BreakEven = "financial-arrangement-break-even-v1";
    public const string PutScenario = "financial-arrangement-put-scenario-v1";
    public const string DelayedDraw = "financial-arrangement-delayed-draw-v1";
    public const string RateShiftGrid = "financial-arrangement-rate-shift-grid-v1";
}
