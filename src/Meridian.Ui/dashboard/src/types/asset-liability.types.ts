import type { BondCalculationContext, BondDecimal } from "./bond-analytics.types";
import type { FinancialArrangementDefinition } from "./financial-arrangement.types";

/** Account asset-liability analysis contracts for current and retained runs. Economic measures only; nothing here is an accounting or regulatory amount. */
export type AlmLiabilityBasis = "Contractual" | "Projected";
export type AlmBucketFrequency = "Monthly" | "Quarterly" | "Annual";
export type AlmCheckStatus = "Met" | "NotMet" | "Unavailable";

export interface AlmLiabilityCashFlow { flowId: string; paymentDate: string; currency: string; amount: BondDecimal | null; basis: AlmLiabilityBasis; category: string; note?: string | null }
export interface AlmLiabilityProfile { profileId: string; name: string; version: string; source: string; assumptions: string[]; flows: AlmLiabilityCashFlow[] }
export interface AlmOpeningLiquidity { currency: string; amount: BondDecimal; source: string; minimumReserve?: BondDecimal }
export interface AlmLiabilityDiscount { curveId?: string | null; curveVersionId?: string | null; flatAnnualEffectiveRate?: BondDecimal | null; currency?: string | null; assumptionLabel?: string | null }

export interface AssetLiabilityAnalysisRequest {
  context: BondCalculationContext; liabilities: AlmLiabilityProfile | null; arrangementDefinition?: FinancialArrangementDefinition; openingLiquidity: AlmOpeningLiquidity[]; liabilityDiscount: AlmLiabilityDiscount | null;
  horizonEnd: string; buckets: AlmBucketFrequency; parallelShiftBps: BondDecimal; steepeningPillars?: Array<{ date: string; shiftBps: BondDecimal }>;
  dv01MatchTolerancePercent: BondDecimal; runId?: string;
  /** Whole-year key-rate tenors; omitted uses 1, 2, 5, 10, 20 and 30 years, an empty list skips the profile. */
  keyRateTenorsYears?: number[];
  /** Declared hypothetical reinvestment rates, at most one per currency. */
  reinvestment?: AlmReinvestmentAssumption[];
  /** Named hypothetical funding stresses re-run on the contractual ladder only. */
  fundingStresses?: AlmFundingStress[];
  /** Widens every holding's calibrated credit spread while the liability basis stays fixed. */
  assetSpreadWideningBps?: BondDecimal;
  /** Bases for liabilities in other currencies, at most one per currency. */
  additionalLiabilityDiscounts?: AlmLiabilityDiscount[];
}

/** Breaking points of one contractual funding ladder. Each tolerance changes one input alone. */
export interface AlmHoldingReliance { securityId: string; receiptsInHorizon: BondDecimal; toleratedLossPercent: BondDecimal; firstShortfallDate: string | null; largestShortfall: BondDecimal | null; isCritical: boolean }
export interface AlmFundingResilience {
  methodologyVersion: string; currency: string; status: "Funded" | "AlreadyShort" | "Unavailable"; headroom: BondDecimal | null; tightestDate: string | null;
  holdings: AlmHoldingReliance[]; notes: string[]; fundedWithoutReceipts?: boolean | null; toleratedReceiptDelayDays?: number | null; toleratedProjectedIncreasePercent?: BondDecimal | null;
}

export interface AlmFundingStress {
  name: string; projectedLiabilityIncreasePercent?: BondDecimal; projectedLiabilityAccelerationDays?: number;
  assetReceiptDelayDays?: number; defaultedSecurityIds?: string[] | null; excludeForecastReceipts?: boolean;
}
export interface AlmStressMovement {
  scenario: string; currency: string; flowId: string; securityId: string | null; basis: string;
  paymentDate: string; originalEffectiveDate: string; stressedEffectiveDate: string | null;
  originalAmount: BondDecimal | null; stressedAmount: BondDecimal | null; reason: string;
}
export interface AlmRetainedFunding {
  currency: string; minimumReserve: BondDecimal; requiredFunding: BondDecimal; assumptions: string;
  observations: Array<{ date: string; reserveRelativeBalance: BondDecimal; increment: BondDecimal; requiredToDate: BondDecimal }>;
  receipts: Array<{ securityId: string; paymentDate: string; amount: BondDecimal; isForecast: boolean;
    requiredWithoutReceipt: BondDecimal; additionalRequirement: BondDecimal }>;
}
export interface AlmFundingStressCurrency {
  retainedFunding?: AlmRetainedFunding | null;
  movements?: AlmStressMovement[] | null;
  reserveBreachEpisodes?: AlmReserveBreachEpisode[] | null;
  currency: string; isComplete: boolean; closingLiquidity: BondDecimal | null; firstShortfallDate: string | null; largestShortfall: BondDecimal | null;
  closingLiquidityChange: BondDecimal | null; newShortfall: boolean | null; receiptsRemoved: number; receiptsPushedBeyondHorizon: number;
  liabilityFlowsStressed: number; issues: string[];
}
export interface AlmFundingStressResult { methodologyVersion: string; definition: AlmFundingStress; currencies: AlmFundingStressCurrency[]; notes: string[] }

export interface AlmReinvestmentAssumption { currency: string; annualEffectiveRate: BondDecimal; label: string }
export interface AlmKeyRateExposure { tenor: string; date: string; assetDv01: BondDecimal | null; liabilityDv01: BondDecimal | null; netDv01: BondDecimal | null }
export interface AlmReinvestmentOutcome { label: string; annualEffectiveRate: BondDecimal; reinvestmentIncome: BondDecimal | null; closingLiquidity: BondDecimal | null; firstShortfallDate: string | null; largestShortfall: BondDecimal | null; fundingDependsOnReinvestment: boolean | null }

export interface AlmAssetCashFlow {
  securityId: string;
  paymentDate: string;
  currency: string;
  interest: BondDecimal;
  principal: BondDecimal;
  isForecast: boolean;
}

export interface AlmLadderBucket { start: string; end: string; assetContractualReceipts: BondDecimal; assetForecastReceipts: BondDecimal; knownLiabilityPayments: BondDecimal; unavailableLiabilityFlows: number; netFlow: BondDecimal | null; closingLiquidity: BondDecimal | null; belowMinimum: boolean; reinvestmentIncome?: BondDecimal | null; reinvestedClosingLiquidity?: BondDecimal | null }
export interface AlmReserveBreachEpisode {
  breachDate: string;
  worstShortfall: BondDecimal;
  worstShortfallDate: string;
  recoveryDate: string | null;
  status: "Recovered" | "Open" | "Indeterminate";
}

export interface AlmCurrencyLadder { retainedFunding?: AlmRetainedFunding | null; reserveBreachEpisodes?: AlmReserveBreachEpisode[] | null; currency: string; openingLiquidity: BondDecimal | null; buckets: AlmLadderBucket[]; firstShortfallDate?: string | null; firstShortfallBucketEnd: string | null; largestShortfall: BondDecimal | null; closingLiquidity: BondDecimal | null; liabilityFlowsBeyondHorizon: number; isComplete: boolean; issues: string[]; reinvestment?: AlmReinvestmentOutcome | null }
export interface AlmScenario { scenario: string; assetValue: BondDecimal | null; liabilityValue: BondDecimal | null; surplus: BondDecimal | null; surplusChange: BondDecimal | null }
export interface AlmEconomicPosition {
  currency: string; assetValue: BondDecimal | null; liabilityValue: BondDecimal | null; surplus: BondDecimal | null; fundingRatio: BondDecimal | null;
  assetDv01: BondDecimal | null; liabilityDv01: BondDecimal | null; netDv01: BondDecimal | null; assetDuration: BondDecimal | null; liabilityDuration: BondDecimal | null;
  durationGap: BondDecimal | null; firstOrderSurplusChange: BondDecimal | null; scenarios: AlmScenario[]; isComplete: boolean; issues: string[];
  keyRates?: AlmKeyRateExposure[] | null;
  /** Absent before alm-analysis-v5. */
  settledCash?: BondDecimal | null; surplusIncludingCash?: BondDecimal | null; fundingRatioIncludingCash?: BondDecimal | null;
  assetConvexity?: BondDecimal | null; liabilityConvexity?: BondDecimal | null; symmetricShockSurplusChange?: BondDecimal | null;
}
export interface AlmImmunizationCheck { currency: string; condition: string; status: AlmCheckStatus; detail: string }
export interface AlmDiscountBasis { kind: string; currency: string; description: string; curveId: string | null; curveVersionId: string | null; curveContentSha256: string | null; curveAsOf: string | null; flatAnnualEffectiveRate: BondDecimal | null }
export interface AlmLiabilityValuationFlow { flowId: string; paymentDate: string; currency: string; amount: BondDecimal | null; basis: AlmLiabilityBasis; discountFactor: BondDecimal | null; presentValue: BondDecimal | null; issue: string | null }

export interface AssetLiabilityAnalysisResult {
  runId: string; methodologyVersion: string; scope: { tenantId: string; companyId: string; accountId: string; bookId: string; baseCurrency: string };
  context: BondCalculationContext; analysisStart: string; horizonEnd: string; holdingsBatchId: string | null; holdingsContentHash: string | null;
  liabilityProfileId: string; liabilityProfileVersion: string; liabilityProfileContentSha256: string; liabilityDiscount: AlmDiscountBasis | null;
  assets: Array<{ securityId: string; currency: string; signedOriginalFace?: BondDecimal; presentValue: BondDecimal | null; dv01: BondDecimal | null; hasEmbeddedOptionality: boolean; cashFlowsUnavailable?: boolean; cashFlows?: AlmAssetCashFlow[]; isCurveDiscounted: boolean; issues: string[] }>;
  liabilities: AlmLiabilityValuationFlow[]; ladders: AlmCurrencyLadder[]; economicPositions: AlmEconomicPosition[]; immunization: AlmImmunizationCheck[];
  arrangementLiability?: { definitionHash: string; profile: AlmLiabilityProfile };
  fundingStresses?: AlmFundingStressResult[] | null;
  additionalLiabilityDiscounts?: AlmDiscountBasis[] | null;
  /** Absent on runs retained before breaking points were calculated. */
  fundingResilience?: AlmFundingResilience[] | null;
  limitations: string[]; issues: string[]; isComplete: boolean; generatedAt: string;
}

export interface AlmCurrencyHeadline { fundingHeadroom?: BondDecimal | null; currency: string; surplus: BondDecimal | null; fundingRatio: BondDecimal | null; netDv01: BondDecimal | null; firstShortfallBucketEnd: string | null; largestShortfall: BondDecimal | null }
export interface AssetLiabilityRunSummary { runId: string; generatedAt: string; analysisStart: string; liabilityProfileId: string; liabilityProfileVersion: string; liabilityProfileContentSha256: string; isComplete: boolean; currencies: AlmCurrencyHeadline[] }
export type AlmSurplusEffectKind = "HoldingsChange" | "AssetRevaluation" | "SettledCash" | "LiabilitiesDue" | "LiabilityRevision" | "LiabilityTimePassage" | "LiabilityDiscountBasis" | "Rounding";
export interface AlmSurplusAttribution {
  methodologyVersion: string; currency: string; isAvailable: boolean; includesSettledCash: boolean;
  surplusBase: BondDecimal | null; surplusCompare: BondDecimal | null; change: BondDecimal | null;
  effects: Array<{ effect: AlmSurplusEffectKind; amount: BondDecimal; detail: string }>; notes: string[];
}
export interface AssetLiabilityRunComparison {
  surplusAttribution?: AlmSurplusAttribution[] | null;
  baseRunId: string; compareRunId: string; holdingsChanged: boolean; liabilityProfileChanged: boolean; discountBasisChanged: boolean; economicDateChanged: boolean;
  currencies: Array<{ fundingHeadroomBase?: BondDecimal | null; fundingHeadroomCompare?: BondDecimal | null; currency: string; surplusBase: BondDecimal | null; surplusCompare: BondDecimal | null; surplusChange: BondDecimal | null; fundingRatioBase: BondDecimal | null; fundingRatioCompare: BondDecimal | null; netDv01Base: BondDecimal | null; netDv01Compare: BondDecimal | null; largestShortfallBase: BondDecimal | null; largestShortfallCompare: BondDecimal | null }>;
  notes: string[];
}

/** Dedicated funding proposal: minimum new money and the bonds to buy with it, under hard mandate limits. Analytical only; it carries no order authority. */
export type AlmDedicationStatus = "Proposed" | "AlreadyFunded" | "Infeasible" | "Unavailable";
export interface AlmDedicationCandidate { securityId: string; cleanPricePer100?: BondDecimal | null; maxFace?: BondDecimal | null }
export interface AssetLiabilityDedicationRequest {
  context: BondCalculationContext; liabilities: AlmLiabilityProfile; currency: string; openingLiquidity: AlmOpeningLiquidity[];
  candidates: AlmDedicationCandidate[]; horizonEnd: string; includeExistingHoldings: boolean; maxPurchaseCost?: BondDecimal | null;
  maxIssuerCostShare?: BondDecimal | null; maxSecurityCostShare?: BondDecimal | null; lotFace?: BondDecimal | null; maxNewMoney?: BondDecimal | null; runId?: string;
}
export interface AlmDedicationLedgerRow { date: string; liabilityPayments: BondDecimal; existingReceipts: BondDecimal; proposedReceipts: BondDecimal; purchaseCost: BondDecimal; newMoney: BondDecimal; closingCash: BondDecimal; shortfall: BondDecimal }
export interface AssetLiabilityDedicationResult {
  runId: string; methodologyVersion: string; scope: AssetLiabilityAnalysisResult["scope"]; context: BondCalculationContext; currency: string;
  analysisStart: string; horizonEnd: string; holdingsBatchId: string | null; holdingsContentHash: string | null;
  liabilityProfileId: string; liabilityProfileVersion: string; liabilityProfileContentSha256: string; status: AlmDedicationStatus;
  openingCash: BondDecimal | null; minimumReserve: BondDecimal; newMoney: BondDecimal | null; totalPurchaseCost: BondDecimal | null;
  purchases: Array<{ securityId: string; issuer: string | null; face: BondDecimal; cost: BondDecimal; costShare: BondDecimal }>;
  candidates: Array<{ securityId: string; issuer: string | null; finalPaymentDate: string | null; costPer100: BondDecimal | null; priceSource: string; eligible: boolean; exclusionReason: string | null }>;
  currentLedger: AlmDedicationLedgerRow[]; currentFirstShortfallDate: string | null; currentLargestShortfall: BondDecimal | null;
  proposedLedger: AlmDedicationLedgerRow[]; solver: { name: string; runtimeVersion: string; status: string } | null;
  diagnostics: string[]; assumptions: string[]; limitations: string[]; issues: string[]; generatedAt: string;
}
export interface AssetLiabilityDedicationRunSummary { runId: string; generatedAt: string; analysisStart: string; currency: string; liabilityProfileId: string; liabilityProfileVersion: string; status: AlmDedicationStatus; newMoney: BondDecimal | null; totalPurchaseCost: BondDecimal | null; currentFirstShortfallDate: string | null }

/** Hypothetical portfolio alternatives against one retained run. They carry no order authority and never change the base run. */
export type AlmExerciseKind = "Call" | "Put";
export interface AlmAlternativeTrade { securityId: string; faceChange: BondDecimal; cleanPricePer100: BondDecimal; transactionCost?: BondDecimal }
export interface AlmExerciseAssumption { securityId: string; kind: AlmExerciseKind; exerciseDate: string }
export interface AlmCashContribution { currency: string; amount: BondDecimal; source: string }
export interface AlmPortfolioAlternative { name: string; trades: AlmAlternativeTrade[]; exercises?: AlmExerciseAssumption[] | null; contributions?: AlmCashContribution[] | null }
export interface AssetLiabilityAlternativesRequest { baseRunId: string; alternatives: AlmPortfolioAlternative[]; runId?: string }
export interface AlmAlternativeMeasures {
  /** Absent before alm-alternatives-v2. */
  fundingHeadroom?: BondDecimal | null;
  settledCash: BondDecimal | null; surplusIncludingCash: BondDecimal | null; fundingRatioIncludingCash: BondDecimal | null; netDv01: BondDecimal | null;
  largestNetKeyRateDv01: BondDecimal | null; durationGap: BondDecimal | null; closingLiquidity: BondDecimal | null; firstShortfallDate: string | null; largestShortfall: BondDecimal | null;
}
export type AlmAlternativeMeasure = "FundingShortfall" | "FundingHeadroom" | "SurplusIncludingCash" | "ParallelRateExposure" | "KeyRateExposure";
export type AlmEffectDirection = "Improved" | "Unchanged" | "Worsened" | "Unavailable";
export interface AlmAlternativeCurrency {
  currency: string; base: AlmAlternativeMeasures; alternative: AlmAlternativeMeasures;
  effects: Array<{ measure: AlmAlternativeMeasure; direction: AlmEffectDirection; change: BondDecimal | null }>;
}
export interface AlmAlternativeResult {
  fundingStressComparisons?: Array<{
    methodologyVersion: string; definition: AlmFundingStress; currency: string; isComplete: boolean;
    baseInitialFunding?: BondDecimal | null; alternativeInitialFunding?: BondDecimal | null;
    baseFullFundingDate?: string | null; alternativeFullFundingDate?: string | null;
    baseRequiredFunding?: BondDecimal | null; alternativeRequiredFunding?: BondDecimal | null; requiredFundingChange?: BondDecimal | null;
    baseClosing: BondDecimal | null; alternativeClosing: BondDecimal | null;
    baseFirstShortfall: string | null; alternativeFirstShortfall: string | null; issues: string[];
  }> | null;
  definition: AlmPortfolioAlternative; status: "Evaluated" | "Unavailable"; isComplete: boolean;
  trades: Array<{ securityId: string; currency: string; faceBefore: BondDecimal; faceAfter: BondDecimal; accruedInterest: BondDecimal; dirtyConsideration: BondDecimal; transactionCost: BondDecimal; cashChange: BondDecimal }>;
  exercises: Array<{ securityId: string; kind: AlmExerciseKind; exerciseDate: string; redemptionPrice: BondDecimal; redemptionCash: BondDecimal; interestForgone: BondDecimal; latestNoticeDate: string | null }>;
  currencies: AlmAlternativeCurrency[];
  checkChanges: Array<{ currency: string; condition: string; base: AlmCheckStatus | null; alternative: AlmCheckStatus | null; detail: string }>;
  economicPositions: AlmEconomicPosition[]; ladders: AlmCurrencyLadder[]; immunization: AlmImmunizationCheck[]; issues: string[]; notes: string[];
}
export interface AssetLiabilityAlternativesResult {
  runId: string; methodologyVersion: string; analysisMethodologyVersion: string; scope: AssetLiabilityAnalysisResult["scope"]; baseRunId: string; baseGeneratedAt: string;
  analysisStart: string; horizonEnd: string; holdingsBatchId: string | null; holdingsContentHash: string | null; liabilityProfileId: string; liabilityProfileVersion: string;
  liabilityProfileContentSha256: string; alternatives: AlmAlternativeResult[]; limitations: string[]; generatedAt: string;
}
export interface AssetLiabilityAlternativesRunSummary { runId: string; generatedAt: string; baseRunId: string; analysisStart: string; alternatives: string[] }

/** Liability profile CSV reading and the duplicate-financing check. Neither retains anything or changes a liability. */
export interface AlmLiabilityCsvImportRequest { csv: string; profileId: string; name: string; version: string; source: string; assumptions?: string[]; defaultCurrency?: string }
export interface AlmLiabilityCsvIssue { row: number | null; message: string }
export type AlmFinancingRecordKind = "AccountCashForecast" | "IntercompanyLoan";
export interface AlmFinancingMatch {
  flowId: string; paymentDate: string; currency: string; amount: BondDecimal | null; strength: "Likely" | "Possible"; recordKind: AlmFinancingRecordKind;
  recordId: string; recordName: string; recordDate: string | null; recordAmount: BondDecimal | null; reason: string;
}
export interface AlmFinancingCheck {
  methodologyVersion: string; checkedAt: string; sources: Array<{ kind: AlmFinancingRecordKind; checked: boolean; recordsCompared: number; detail: string }>;
  matches: AlmFinancingMatch[]; matchesOmitted: number;
}
export interface AlmLiabilityCsvImportResult { profile: AlmLiabilityProfile | null; rows: number; errors: AlmLiabilityCsvIssue[]; warnings: AlmLiabilityCsvIssue[]; financingCheck: AlmFinancingCheck | null }
