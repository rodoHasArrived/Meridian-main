using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// What discounts an arrangement: one pinned Discount curve plus a credit spread. The spread is stated
/// even when zero, with where it came from, because the arrangement itself carries no market price.
/// </summary>
/// <remarks>
/// <para><c>CreditSpreadBps</c>: Continuously compounded zero-rate spread over ACT/365 years.</para>
/// </remarks>
public sealed record ArrangementDiscountBasis(
    [property: JsonRequired] CashFlowCurvePin DiscountCurve,
    [property: JsonRequired] decimal CreditSpreadBps,
    [property: JsonRequired] string CreditSpreadSource);

/// <remarks>
/// <para><c>CurvePins</c>: Forward curves for floating resets after the valuation date, as in the preview.</para>
/// <para><c>KeyRateTenorsYears</c>: Whole-year key-rate vertices; fixed-rate arrangements only.</para>
/// </remarks>
public sealed record ArrangementValuationRequest(
    FinancialArrangementDefinition Definition,
    [property: JsonRequired] DateOnly ValuationDate,
    [property: JsonRequired] ArrangementDiscountBasis Basis,
    DateTimeOffset? KnowledgeCutoff = null,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null,
    IReadOnlyList<int>? KeyRateTenorsYears = null);

public sealed record ArrangementValuationLine(DateOnly Date, ArrangementCashFlowComponent Component, string ComponentId, decimal Amount, decimal DiscountFactor, decimal PresentValue);

public sealed record ArrangementCurveReference(string CurveKey, Guid CurveVersionId, long Version, DateOnly AsOf, string ContentSha256);

public sealed record ArrangementKeyRate(string Tenor, DateOnly Date, decimal Dv01);

/// <summary>
/// Sensitivities of the discounted value. DV01 and spread DV01 are the value lost per +1bp, so they are
/// positive for a fixed-rate lender and negative for the borrower.
/// </summary>
public sealed record ArrangementRiskMeasures(
    decimal Dv01, decimal SpreadDv01, decimal? EffectiveDuration, decimal? SpreadDuration, decimal? Convexity,
    decimal ValueUp100, decimal ValueDown100, IReadOnlyList<ArrangementKeyRate> KeyRates);

/// <summary>
/// A discounted value of contractual cash after the valuation date, signed for the perspective.
/// <see cref="IsCompleteEstimate"/> is false whenever something with value is left out, so an option-free
/// number is never presented as the whole fair value.
/// </summary>
public sealed record ArrangementValuation(
    string DefinitionHash, string Name, string Currency, DateOnly ValuationDate,
    decimal? Value, decimal? AccruedInterest, decimal? CleanValue, decimal? OutstandingPrincipal, decimal? CleanPricePercentOfOutstanding,
    decimal CashDueOnValuationDate, decimal UndrawnCommitment,
    ArrangementCurveReference? DiscountCurve, decimal CreditSpreadBps, string CreditSpreadSource,
    IReadOnlyList<string> ExcludedValue, IReadOnlyList<ArrangementValuationLine> Lines, ArrangementRiskMeasures? Risk,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics, string Methodology)
{
    public bool IsCalculated => Value is not null;
    public bool IsCompleteEstimate => IsCalculated && ExcludedValue.Count == 0;
    /// <summary>The credit spread is a caller's assertion without retained market evidence.</summary>
    public bool UsesUnobservableInputs => true;
    public bool IsHypothetical => true;
    public bool IsPostable => false;
}

public sealed record ArrangementRiskRequest(IReadOnlyList<ArrangementValuationRequest> Arrangements);

/// <summary>Principal due in one calendar year and its share of all principal scheduled after the valuation date, including later draws and capitalized interest.</summary>
public sealed record ArrangementMaturityBucket(int Year, decimal Principal, decimal SharePercent);

/// <summary>Lender and borrower arrangements net in value and sensitivity; exposures are never netted.</summary>
public sealed record ArrangementCurrencyRisk(
    string Currency, decimal NetValue, decimal NetDv01, decimal NetSpreadDv01, decimal LentOutstanding, decimal BorrowedOutstanding, decimal UndrawnCommitmentToLend,
    decimal? LargestLendingSharePercent, IReadOnlyList<ArrangementMaturityBucket> LendingMaturities, IReadOnlyList<ArrangementMaturityBucket> BorrowingMaturities);

public sealed record ArrangementPortfolioRisk(
    IReadOnlyList<ArrangementValuation> Arrangements, IReadOnlyList<ArrangementCurrencyRisk> Currencies,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics, string Methodology)
{
    public bool IsComplete => Arrangements.Count > 0 && Arrangements.All(a => a.IsCompleteEstimate) && Diagnostics.Count == 0;
}

/// <summary>A hypothetical arrangement laid over one currency of a retained account forecast.</summary>
public sealed record ArrangementCurrencyOverlay(
    string Currency, decimal MinimumCashThreshold, decimal HypotheticalReceipts, decimal HypotheticalPayments,
    PortfolioCashLiquidityDto Forecast, PortfolioCashLiquidityDto WithArrangements, decimal AdditionalFundingChange,
    IReadOnlyList<ArrangementObligationLine> Lines);

/// <summary>Transient. The retained forecast is not changed, and nothing here is expected or settled cash.</summary>
public sealed record ArrangementCashOverlay(
    string Method, string SnapshotId, DateOnly AsOfDate, DateOnly Through,
    IReadOnlyList<ArrangementCurrencyOverlay> Currencies, IReadOnlyList<ArrangementLadderSource> Arrangements,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool ChangesForecast => false;
    public bool IsPaymentInstruction => false;
}

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementFeeTreatment>))]
public enum ArrangementFeeTreatment
{
    /// <summary>Part of the effective yield: deferred and recognized over the loan's life.</summary>
    EffectiveInterest,
    /// <summary>Recognized as fee income or expense when due.</summary>
    AsIncurred
}

public sealed record ArrangementFeeElection(string FeeId, [property: JsonRequired] ArrangementFeeTreatment Treatment);

/// <summary>
/// The accounting choices a schedule needs. Every fee is elected explicitly and the governing policy is
/// named; Meridian neither chooses nor approves either here.
/// </summary>
public sealed record ArrangementAccountingRequest(
    FinancialArrangementDefinition Definition,
    [property: JsonRequired] string PolicyReference,
    IReadOnlyList<ArrangementFeeElection>? FeeElections = null);

/// <summary>One accrual period at amortized cost. Income is the periodic yield on the opening carrying amount, to within the rounding of the two balances.</summary>
public sealed record ArrangementAmortizedCostRow(
    DateOnly PeriodStart, DateOnly PeriodEnd, decimal OpeningCarryingAmount, decimal EffectiveInterest, decimal ContractualInterest,
    decimal Amortization, decimal CashReceived, decimal ClosingCarryingAmount, decimal ContractualPrincipal, decimal UnamortizedDeferral);

/// <param name="AccountRole">A role registered in the chart of accounts, or <c>UnamortizedDeferral</c>, which has none.</param>
/// <param name="HasRegisteredRole">Whether the ledger already defines the role.</param>
public sealed record ArrangementEntryLine(string AccountRole, decimal Debit, decimal Credit, bool HasRegisteredRole);

public sealed record ArrangementIllustrativeEntry(DateOnly Date, string Description, IReadOnlyList<ArrangementEntryLine> Lines)
{
    public bool Balances => Lines.Sum(l => l.Debit) == Lines.Sum(l => l.Credit);
}

/// <summary>
/// An amortized-cost schedule and illustrative entries. It is preparation material: no journal, accrual
/// or policy record is created, and <see cref="Unresolved"/> lists what a real posting would still need.
/// </summary>
public sealed record ArrangementAccountingPreview(
    string DefinitionHash, string PolicyReference, decimal? NominalAnnualYield, decimal? InitialCarryingAmount,
    decimal TotalEffectiveInterest, decimal TotalContractualInterest, decimal TotalAmortization, decimal FeesAsIncurred,
    IReadOnlyList<ArrangementAmortizedCostRow> Schedule, IReadOnlyList<ArrangementIllustrativeEntry> Entries,
    IReadOnlyList<string> Unresolved, IReadOnlyList<ArrangementDiagnostic> Diagnostics, string Methodology)
{
    public bool IsCalculated => InitialCarryingAmount is not null;
    public bool IsHypothetical => true;
    public bool IsPostable => false;
}
