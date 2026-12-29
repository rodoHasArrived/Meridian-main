using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// A Security Master bond offered as a purchase candidate for a dedicated funding proposal.
/// <paramref name="CleanPricePer100"/> is the stated purchase price assumption; when null the shared
/// bond model's own price selection applies and is reported. <paramref name="MaxFace"/> caps the face
/// that may be proposed (for example the amount realistically available).
/// </summary>
public sealed record AlmDedicationCandidateDto(Guid SecurityId, decimal? CleanPricePer100 = null, decimal? MaxFace = null);

/// <summary>
/// Find the minimum new money, and the bonds to buy with it at the analysis start, so that one
/// currency's liabilities are met on every payment date with the minimum reserve kept, given the
/// account's accepted holdings and settled opening cash. The mandate limits are hard constraints:
/// when they cannot all hold the result is <see cref="AlmDedicationStatus.Infeasible"/> and nothing is
/// proposed. New money not invested is held as cash, so without <c>MaxNewMoney</c> (the funding actually
/// available) the liabilities can always be met; cost and concentration limits then change the mix, not
/// feasibility. The result is an analytical proposal with no order authority.
/// </summary>
public sealed record AssetLiabilityDedicationRequest(BondCalculationContext Context, AlmLiabilityProfileDto Liabilities,
    string Currency, IReadOnlyList<AlmOpeningLiquidityDto> OpeningLiquidity, IReadOnlyList<AlmDedicationCandidateDto> Candidates,
    DateOnly HorizonEnd, bool IncludeExistingHoldings = true, decimal? MaxPurchaseCost = null,
    decimal? MaxIssuerCostShare = null, decimal? MaxSecurityCostShare = null, decimal? LotFace = null, decimal? MaxNewMoney = null)
{
    public string? RunId { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmDedicationStatus>))]
public enum AlmDedicationStatus
{
    /// <summary>A verified minimum-new-money purchase set satisfies every constraint.</summary>
    Proposed,

    /// <summary>Existing holdings and opening cash already meet every payment and the reserve; nothing is proposed.</summary>
    AlreadyFunded,

    /// <summary>The stated mandate limits cannot all hold. Nothing is proposed and no limit was relaxed.</summary>
    Infeasible,

    /// <summary>Required evidence (a liability amount, the holdings population or a schedule) is missing.</summary>
    Unavailable
}

/// <summary>Why a candidate was or was not eligible, with the price and schedule evidence used.</summary>
public sealed record AlmDedicationCandidateEvaluationDto(Guid SecurityId, string? Issuer, DateOnly? FinalPaymentDate,
    decimal? CostPer100, string PriceSource, bool Eligible, string? ExclusionReason);

/// <summary>One proposed purchase. Cost includes accrued interest and fees from the shared bond model.</summary>
public sealed record AlmDedicationPurchaseDto(Guid SecurityId, string? Issuer, decimal Face, decimal Cost, decimal CostShare);

/// <summary>
/// One dated row of a funding ledger in the request currency. Existing receipts come from accepted
/// holdings; proposed receipts from the proposal; closing cash is end-of-day after payments.
/// </summary>
public sealed record AlmDedicationLedgerRowDto(DateOnly Date, decimal LiabilityPayments, decimal ExistingReceipts,
    decimal ProposedReceipts, decimal PurchaseCost, decimal NewMoney, decimal ClosingCash, decimal Shortfall);

/// <summary>Solver provenance for a solved proposal or infeasibility finding.</summary>
public sealed record AlmDedicationSolverDto(string Name, string RuntimeVersion, string Status);

public sealed record AssetLiabilityDedicationResult(string RunId, string MethodologyVersion, AccountCashForecastScopeDto Scope,
    BondCalculationContext Context, string Currency, DateOnly AnalysisStart, DateOnly HorizonEnd, Guid? HoldingsBatchId,
    string? HoldingsContentHash, string LiabilityProfileId, string LiabilityProfileVersion, string LiabilityProfileContentSha256,
    AlmDedicationStatus Status, decimal? OpeningCash, decimal MinimumReserve, decimal? NewMoney, decimal? TotalPurchaseCost,
    IReadOnlyList<AlmDedicationPurchaseDto> Purchases, IReadOnlyList<AlmDedicationCandidateEvaluationDto> Candidates,
    IReadOnlyList<AlmDedicationLedgerRowDto> CurrentLedger, DateOnly? CurrentFirstShortfallDate, decimal? CurrentLargestShortfall,
    IReadOnlyList<AlmDedicationLedgerRowDto> ProposedLedger, AlmDedicationSolverDto? Solver, IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Assumptions, IReadOnlyList<string> Limitations, IReadOnlyList<string> Issues, DateTimeOffset GeneratedAt);

public sealed record AssetLiabilityDedicationSnapshotDto(AssetLiabilityDedicationRequest Request, AssetLiabilityDedicationResult Result);

/// <summary>A retained proposal summarized for history browsing.</summary>
public sealed record AssetLiabilityDedicationRunSummaryDto(string RunId, DateTimeOffset GeneratedAt, DateOnly AnalysisStart,
    string Currency, string LiabilityProfileId, string LiabilityProfileVersion, AlmDedicationStatus Status, decimal? NewMoney,
    decimal? TotalPurchaseCost, DateOnly? CurrentFirstShortfallDate);

public interface IAssetLiabilityDedicationService
{
    Task<AssetLiabilityDedicationResult> ProposeAsync(AccountCashForecastScopeDto scope, AssetLiabilityDedicationRequest request,
        CancellationToken ct = default);
}
