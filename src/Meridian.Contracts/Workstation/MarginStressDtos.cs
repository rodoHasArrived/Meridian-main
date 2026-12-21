using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// A per-symbol relative price change that replaces the scenario's uniform equity shock for
/// that symbol. Percent of the baseline market value; -20 means a 20% fall.
/// </summary>
public sealed record MarginStressSymbolShockDto(
    string Symbol = default!,
    decimal PriceChangePercent = default);

/// <summary>
/// One hypothetical scenario applied to retained brokerage account baselines. Every figure is
/// an assumption chosen by the operator; none of it is observed market data.
/// </summary>
/// <param name="Name">Operator label for the scenario.</param>
/// <param name="EquityPriceChangePercent">
/// Uniform relative price change applied to every linear position, in percent (-20 = 20% fall).
/// Must be greater than -100.
/// </param>
/// <param name="SymbolShocks">Per-symbol overrides of the uniform change.</param>
/// <param name="LongMaintenanceRatePercent">
/// Replaces the regime's long maintenance rate (Reg T 25%, portfolio margin 12%) in percent of
/// absolute market value. A modeled assumption, never a broker requirement.
/// </param>
/// <param name="ShortMaintenanceRatePercent">Replaces the regime's short maintenance rate.</param>
/// <param name="BaseFinancingRatePercent">Annual simple rate the margin loan carries today (assumption).</param>
/// <param name="StressedFinancingRatePercent">Annual simple rate under the scenario (assumption).</param>
/// <param name="HorizonDays">Days of financing accrued at the stressed level.</param>
/// <param name="DayCountBasis">360 or 365.</param>
public sealed record MarginStressScenarioDto(
    string Name = default!,
    decimal EquityPriceChangePercent = default,
    IReadOnlyList<MarginStressSymbolShockDto>? SymbolShocks = null,
    decimal? LongMaintenanceRatePercent = null,
    decimal? ShortMaintenanceRatePercent = null,
    decimal? BaseFinancingRatePercent = null,
    decimal? StressedFinancingRatePercent = null,
    int HorizonDays = 30,
    int DayCountBasis = 360);

/// <summary>Runs one or more scenarios against the same set of account baselines.</summary>
/// <param name="Scenarios">One to eight scenarios, evaluated against identical baselines so they compare.</param>
/// <param name="Accounts">Optional provider/account filter; empty means every visible account.</param>
/// <param name="Retain">Retain the run (inputs, assumptions, model identity and results) for later inspection.</param>
/// <param name="Note">Optional operator note retained with the run.</param>
/// <param name="Proposals">
/// Optional hypothetical account adjustments (up to four) evaluated against the same scenarios
/// and baselines, so a proposed change can be compared with the current position before any
/// separately governed action. A proposal never becomes an order, transfer or borrowing.
/// </param>
/// <param name="SourceRunId">
/// Optional retained run whose complete frozen baseline set is reused, without reading current
/// account evidence. Cannot be combined with Accounts. Revised assumptions use the current,
/// explicitly compatible model and produce a new run; the source is never rewritten.
/// </param>
public sealed record MarginStressRunRequestDto(
    IReadOnlyList<MarginStressScenarioDto> Scenarios = default!,
    IReadOnlyList<MarginStressAccountSelectorDto>? Accounts = null,
    bool Retain = false,
    string? Note = null,
    IReadOnlyList<MarginStressProposalDto>? Proposals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceRunId = null);

/// <summary>Kinds of hypothetical account adjustment a stress proposal can contain.</summary>
public static class MarginStressAdjustmentKinds
{
    /// <summary>Hypothetical cash added in the account currency. It repays any margin loan first.</summary>
    public const string CashDeposit = "CashDeposit";
    /// <summary>Hypothetical cash removed. Beyond positive reported cash it is assumed to be borrowed.</summary>
    public const string CashWithdrawal = "CashWithdrawal";
    /// <summary>Sell (long) or cover (short) a percentage of a revalued position at its reported value.</summary>
    public const string ReducePosition = "ReducePosition";
    /// <summary>Buy (positive amount) or short (negative amount) a linear position at a stated market value.</summary>
    public const string AddPosition = "AddPosition";

    public static IReadOnlyList<string> All { get; } = [CashDeposit, CashWithdrawal, ReducePosition, AddPosition];
}

/// <summary>One hypothetical adjustment to an account baseline.</summary>
/// <param name="Kind">One of <see cref="MarginStressAdjustmentKinds"/>.</param>
/// <param name="Amount">
/// Cash kinds: a positive amount in the account currency. AddPosition: the signed market value
/// added in the account currency (negative opens or adds to a short).
/// </param>
/// <param name="Symbol">Position kinds: the symbol adjusted.</param>
/// <param name="ReducePercent">ReducePosition: percent of the reported position removed, above 0 and at most 100.</param>
public sealed record MarginStressAdjustmentDto(
    string Kind = default!,
    decimal? Amount = null,
    string? Symbol = null,
    decimal? ReducePercent = null);

/// <summary>
/// A named set of hypothetical adjustments to one account, evaluated against every scenario in
/// the run. It is analysis input only and grants no authority to trade, borrow or move cash.
/// </summary>
public sealed record MarginStressProposalDto(
    string Name = default!,
    string ProviderId = default!,
    string AccountId = default!,
    IReadOnlyList<MarginStressAdjustmentDto> Adjustments = default!);

public sealed record MarginStressAccountSelectorDto(
    string ProviderId = default!,
    string AccountId = default!);

/// <summary>How a baseline position is treated by the linear stress model.</summary>
public static class MarginStressPositionTreatments
{
    /// <summary>Revalued linearly: stressed value = baseline value x (1 + change).</summary>
    public const string Linear = "Linear";
    /// <summary>An option (OCC symbol); its nonlinear value is not modeled and stays at baseline.</summary>
    public const string OptionNotModeled = "OptionNotModeled";
    /// <summary>Reported in a currency other than the account's; no conversion is assumed.</summary>
    public const string ForeignCurrencyNotModeled = "ForeignCurrencyNotModeled";
    /// <summary>A non-zero quantity with no reported market value; its value is unknown, not zero.</summary>
    public const string Unvalued = "Unvalued";
}

/// <summary>One position of an account baseline as the stress model sees it.</summary>
public sealed record MarginStressBaselinePositionDto(
    string Symbol = default!,
    decimal Quantity = default,
    decimal? MarketValue = null,
    string? Currency = null,
    string Treatment = default!);

/// <summary>
/// The retained account evidence a run was evaluated against. The fingerprint is a SHA-256 of
/// exactly the inputs the model reads, so a later run can tell whether the evidence changed.
/// </summary>
public sealed record MarginStressBaselineDto(
    string ProviderId = default!,
    string AccountId = default!,
    string Currency = default!,
    DateTimeOffset AsOf = default,
    string EvidencePath = default!,
    string MarginRegime = default!,
    decimal ReportedEquity = default,
    decimal ReportedCash = default,
    decimal? ProviderMarginLoan = null,
    decimal? ProviderMaintenanceMargin = null,
    decimal? ProviderExcessLiquidity = null,
    IReadOnlyList<MarginStressBaselinePositionDto> Positions = default!,
    string Fingerprint = default!);

/// <summary>Hypothetical effect of a scenario on one position.</summary>
public sealed record MarginStressPositionResultDto(
    string Symbol = default!,
    string Treatment = default!,
    decimal? BaselineMarketValue = null,
    decimal? PriceChangePercent = null,
    decimal? StressedMarketValue = null,
    decimal? ValueChange = null,
    decimal? StressedModeledMaintenance = null);

/// <summary>
/// Hypothetical effect of a scenario on one account. Modeled figures are Meridian estimates from
/// a simplified linear model and are never broker requirements or liquidation levels.
/// </summary>
public sealed record MarginStressAccountResultDto(
    string ProviderId = default!,
    string AccountId = default!,
    string Currency = default!,
    string Coverage = default!,
    decimal BaselineEquity = default,
    decimal StressedEquity = default,
    decimal EquityChange = default,
    decimal? EquityChangePercent = null,
    decimal? BaselineGrossLeverage = null,
    decimal? StressedGrossLeverage = null,
    decimal? BaselineModeledMaintenance = null,
    decimal? StressedModeledMaintenance = null,
    decimal? BaselineModeledHeadroom = null,
    decimal? StressedModeledHeadroom = null,
    bool? ModeledBreach = null,
    decimal? MarginLoan = null,
    decimal? HorizonFinancingCostAtBaseRate = null,
    decimal? HorizonFinancingCostAtStressedRate = null,
    decimal? IncrementalFinancingCost = null,
    decimal? StressedHeadroomAfterFinancing = null,
    string ReverseStressStatus = default!,
    decimal? UniformPriceChangeToZeroHeadroomPercent = null,
    decimal? MaximumFinancingRatePercentBeforeZeroHeadroom = null,
    decimal NotModeledMarketValue = default,
    int NotModeledPositionCount = default,
    IReadOnlyList<MarginStressPositionResultDto> Positions = default!,
    IReadOnlyList<string> Warnings = default!,
    MarginStressCureDto? Cure = null);

/// <summary>
/// The smallest modeled change that brings scenario headroom back to zero, solved exactly within
/// the linear model (model version 3 and later; absent on older retained runs).
/// </summary>
/// <param name="Basis">
/// <c>AfterFinancing</c> when the scenario's horizon financing cost is known and included,
/// otherwise <c>BeforeFinancing</c>; <c>Unavailable</c> when modeled headroom is unavailable.
/// </param>
/// <param name="HeadroomDeficit">How far the basis headroom is below zero; zero when it is not.</param>
/// <param name="CashDepositToRestoreHeadroom">
/// Hypothetical cash deposit, repaying the loan first, that restores zero basis headroom.
/// </param>
/// <param name="LongReductionStatus">
/// <c>NoDeficit</c>, <c>Solved</c>, <c>ExceedsLongHoldings</c>, <c>ReductionDoesNotHelp</c>,
/// <c>NoLinearLongs</c>, <c>PrecisionUnrepresentable</c> (a cure exists but no percentage at six
/// decimals reaches it, because selling past full loan repayment lowers headroom) or <c>Unavailable</c>.
/// </param>
/// <param name="ProRataLongReductionPercent">
/// Percent of every revalued long sold beforehand, at reported value with proceeds repaying the
/// loan, at which this scenario's basis headroom is zero.
/// </param>
/// <param name="LongValueToSell">Reported market value that reduction sells, in the account currency.</param>
public sealed record MarginStressCureDto(
    string Basis = default!,
    decimal? HeadroomDeficit = null,
    decimal? CashDepositToRestoreHeadroom = null,
    string LongReductionStatus = default!,
    decimal? ProRataLongReductionPercent = null,
    decimal? LongValueToSell = null);

/// <summary>
/// A proposal evaluated under one scenario beside the current account. Changes are proposed
/// minus current; positive headroom change means more modeled headroom.
/// </summary>
public sealed record MarginStressProposalComparisonDto(
    string ScenarioName = default!,
    MarginStressAccountResultDto Proposed = default!,
    bool? CurrentModeledBreach = null,
    bool? ProposedModeledBreach = null,
    decimal StressedEquityChange = default,
    decimal? StressedHeadroomChange = null,
    decimal? HeadroomAfterFinancingChange = null,
    decimal? StressedFinancingCostChange = null,
    decimal? UniformMoveToZeroHeadroomChangePoints = null);

/// <summary>
/// The hypothetical baseline a proposal produces and its outcome under every scenario. The
/// adjusted baseline is never account evidence: its provider margin figures are cleared because
/// they describe the reported account, not the proposal.
/// </summary>
public sealed record MarginStressProposalResultDto(
    MarginStressProposalDto Proposal = default!,
    string SourceFingerprint = default!,
    MarginStressBaselineDto AdjustedBaseline = default!,
    IReadOnlyList<string> AppliedAdjustments = default!,
    IReadOnlyList<MarginStressProposalComparisonDto> Comparisons = default!,
    IReadOnlyList<string> Warnings = default!);

/// <summary>Accounts reporting in one currency, totalled only within that currency.</summary>
public sealed record MarginStressCurrencyTotalDto(
    string Currency = default!,
    int AccountCount = default,
    int CompleteCoverageAccountCount = default,
    decimal BaselineEquity = default,
    decimal StressedEquity = default,
    decimal EquityChange = default,
    int ModeledBreachCount = default,
    int HeadroomUnavailableCount = default);

public sealed record MarginStressScenarioResultDto(
    MarginStressScenarioDto Scenario = default!,
    IReadOnlyList<MarginStressAccountResultDto> Accounts = default!,
    IReadOnlyList<MarginStressCurrencyTotalDto> CurrencyTotals = default!);

/// <summary>
/// One evaluation: the baselines, the scenarios as evaluated, the model that evaluated them and
/// the hypothetical results. A retained run is written once and never rewritten.
/// </summary>
public sealed record MarginStressRunDto(
    string RunId = default!,
    DateTimeOffset ExecutedAtUtc = default,
    string? ExecutedBy = null,
    string ModelId = default!,
    string ModelVersion = default!,
    bool Retained = default,
    string? Note = null,
    IReadOnlyList<MarginStressBaselineDto> Baselines = default!,
    IReadOnlyList<MarginStressScenarioResultDto> Scenarios = default!,
    IReadOnlyList<string> Methodology = default!,
    IReadOnlyList<string> Limitations = default!,
    string AuthorityNote = default!,
    IReadOnlyList<MarginStressProposalResultDto>? Proposals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceRunId = null);

/// <summary>Index row for a retained run.</summary>
public sealed record MarginStressRunSummaryDto(
    string RunId = default!,
    DateTimeOffset ExecutedAtUtc = default,
    string? ExecutedBy = null,
    string ModelVersion = default!,
    string? Note = null,
    IReadOnlyList<string> ScenarioNames = default!,
    int AccountCount = default,
    int ModeledBreachCount = default,
    int ProposalCount = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceRunId = null);

/// <summary>
/// Result of re-evaluating a retained run: from its own retained baselines with the current
/// model, and against the account evidence retained now.
/// </summary>
public sealed record MarginStressRunVerificationDto(
    string RunId = default!,
    string RetainedModelVersion = default!,
    string CurrentModelVersion = default!,
    string ReproductionStatus = default!,
    IReadOnlyList<string> Differences = default!,
    IReadOnlyList<MarginStressBaselineDriftDto> BaselineDrift = default!);

/// <summary>Whether an account's evidence today still matches the baseline a run used.</summary>
public sealed record MarginStressBaselineDriftDto(
    string ProviderId = default!,
    string AccountId = default!,
    string Status = default!,
    string RetainedFingerprint = default!,
    string? CurrentFingerprint = null,
    DateTimeOffset RetainedAsOf = default,
    DateTimeOffset? CurrentAsOf = null);
