/** Shared bond analytics read contract. Monetary results are per 100 face; rates are annual fractions. */
export type BondDecimal = number | string;
export type BondYieldConvention = "NominalPeriodic" | "AnnualEffective" | "Simple";
export type BondCalculationVersion = "bond-analytics-v1" | "bond-analytics-v2" | "bond-analytics-v3";

export interface BondExerciseScenario {
  kind: string;
  exerciseDate: string;
  redemptionPrice: BondDecimal;
  yield: BondDecimal;
  latestNoticeDate?: string | null;
  earliestNoticeDate?: string | null;
}

export interface BondCalculationContext {
  asOf: string;
  settlementDate?: string | null;
  knownAt?: string | null;
  securityVersion?: number | null;
  observedFixingReceiptIds?: string[] | null;
  curves?: Array<{
    role: string;
    curveId: string;
    curveVersionId: string;
  }> | null;
}

export interface BondCalculationInput {
  kind: string;
  key: string;
  version?: number | null;
  contentSha256?: string | null;
  versionId?: string | null;
  asOf?: string | null;
  recordedAt?: string | null;
}

export interface BondAnalyticsResult {
  securityId: string;
  currency: string;
  modelVersion: string;
  context: BondCalculationContext;
  yieldConvention?: BondYieldConvention | null;
  cleanPrice: BondDecimal | null;
  dirtyPrice: BondDecimal | null;
  accruedInterest: BondDecimal | null;
  yieldToMaturity: BondDecimal | null;
  currentYield: BondDecimal | null;
  macaulayDuration: BondDecimal | null;
  modifiedDuration: BondDecimal | null;
  convexity: BondDecimal | null;
  dv01: BondDecimal | null;
  /** Dirty-price change per 100 face for +1 bp coupon spread at unchanged projected-flow yield. */
  spreadDv01?: BondDecimal | null;
  /** Present only when the query requested an independent check on an unblocked result. */
  independentCheck?: BondPricingIndependentCheck | null;
  /** Schedule-level re-derivation from declared terms; present only with the same opt-in flag. */
  independentScheduleCheck?: BondScheduleIndependentCheck | null;
  yieldToWorst: BondDecimal | null;
  maturityDate?: string | null;
  governingYieldScenarios?: Array<{ kind: string; date: string; yield: BondDecimal }> | null;
  redemptionScenarios?: BondExerciseScenario[];
  yieldToWorstScenarios?: BondExerciseScenario[];
  cashFlows: Array<{
    flowId: string;
    paymentDate: string;
    accrualStart: string;
    accrualEnd: string;
    interest: BondDecimal;
    principal: BondDecimal;
    timeInYears: BondDecimal;
    /** Server-selected fixing evidence; absent for v1/v2. Index and coupon rates are annual fractions. */
    floatingCoupon?: {
      resetDate: string;
      isObserved: boolean;
      indexName: string;
      indexRate: BondDecimal;
      spreadBps: BondDecimal;
      couponRate: BondDecimal;
      source: string;
    } | null;
  }>;
  exerciseYields: Array<{
    kind: string;
    exerciseDate: string;
    redemptionPrice: BondDecimal;
    yield: BondDecimal;
    latestNoticeDate?: string | null;
    earliestNoticeDate?: string | null;
  }>;
  inputs: BondCalculationInput[];
  blockers: Array<{ code: string; reason: string }>;
  capabilities: Array<{
    operation: string;
    supported: boolean;
    reason?: string | null;
  }>;
  diagnostics: string[];
  isBlocked: boolean;
}

export type BondPricingIndependentCheckStatus = "Agreed" | "Diverged" | "NotComparable" | "Unavailable";

/** Opt-in second-engine re-derivation of the pricing kernel. Advisory only; Meridian figures stay authoritative. */
export interface BondPricingIndependentCheck {
  status: BondPricingIndependentCheckStatus;
  engine: string;
  engineVersion?: string | null;
  meridianModelVersion: string;
  method: string;
  comparisons: Array<{
    measure: string;
    meridian: BondDecimal;
    independent: BondDecimal;
    absoluteDifference: BondDecimal;
    tolerance: BondDecimal;
    withinTolerance: boolean;
  }>;
  reason?: string | null;
  scope: string;
}

/** One remaining payment date; a side that lacks the date has null values and never matches. */
export interface BondScheduleFlowComparison {
  meridianPaymentDate?: string | null;
  independentPaymentDate?: string | null;
  meridianInterest?: BondDecimal | null;
  independentInterest?: BondDecimal | null;
  meridianPrincipal?: BondDecimal | null;
  independentPrincipal?: BondDecimal | null;
  tolerance: BondDecimal;
  matches: boolean;
}

/** One remaining floating reset; a side that did not resolve it has null values and never matches. Rates are annual fractions. */
export interface BondScheduleFloatingCouponComparison {
  resetDate: string;
  meridianObserved?: boolean | null;
  independentObserved?: boolean | null;
  meridianIndexRate?: BondDecimal | null;
  independentIndexRate?: BondDecimal | null;
  meridianCouponRate?: BondDecimal | null;
  independentCouponRate?: BondDecimal | null;
  /** Basis points. */
  meridianSpreadBps?: BondDecimal | null;
  independentSpreadBps?: BondDecimal | null;
  tolerance: BondDecimal;
  matches: boolean;
}

export interface BondScheduleIndependentCheck {
  status: BondPricingIndependentCheckStatus;
  engine: string;
  engineVersion?: string | null;
  method: string;
  comparisons: BondPricingIndependentCheck["comparisons"];
  cashFlows: BondScheduleFlowComparison[];
  /** Present only for floating bonds. */
  floatingCoupons?: BondScheduleFloatingCouponComparison[] | null;
  reason?: string | null;
  scope: string;
}

export interface BondAnalyticsQuery {
  asOf: string;
  settlementDate: string;
  calculationVersion?: BondCalculationVersion;
  knownAt?: string;
  securityVersion?: string;
  cleanPrice?: string;
  yield?: string;
  yieldConvention?: BondYieldConvention;
  selectionReceiptId?: string;
  priceAccountId?: string;
  observedFixingReceiptIds?: string;
  /** "true" asks the host to re-derive the pricing measures with its registered independent engine. */
  independentCheck?: "true";
}

/** Exact retained provider observation and immutable operator-choice receipt. */
export interface BondRetainedObservation {
  securityId: string;
  selectedSource: string;
  goldenCopyPrice: BondDecimal;
  priceAsOf: string;
  selectionReceiptId: string;
  isStaleFallback: boolean;
  daysStale?: number | null;
  unit: string;
  quotation?: {
    basis: "Unspecified" | "Clean" | "Dirty";
    convention: "Unspecified" | "Per100Face" | "CurrencyPerUnit";
    status: "Unspecified" | "Bid" | "Ask" | "Mid" | "Evaluated" | "Trade";
    settlementDate: string;
    settlementBasis: string;
  } | null;
}
