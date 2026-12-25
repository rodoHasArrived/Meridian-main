import type { StrategyRunMonitoringFinding } from "./strategy-run-monitoring";

// Read models for the strategy intervention preview (Trading) and the research comparison (Strategy).

/** "observed" holds rows, "observed-empty" is a measured zero, "unavailable" is unknown and never zero. */
export type StrategyInterventionReadState = "observed" | "observed-empty" | "unavailable";

export interface StrategyInterventionOrder {
  orderId: string;
  symbol: string;
  side: string;
  type: string;
  quantity: number;
  filledQuantity: number;
  remainingQuantity: number;
  limitPrice: number | null;
  stopPrice: number | null;
  status: string;
  createdAt: string;
}

export interface StrategyInterventionEffect {
  code: string;
  applies: "will" | "will-not" | "blocks";
  text: string;
}

export interface StrategyInterventionPreview {
  strategyId: string;
  action: "pause" | "stop";
  observedAt: string;
  status: string;
  runId: string | null;
  runMode: "Paper" | "Live" | "Backtest" | null;
  commandAccepted: boolean;
  commandRefusal: string | null;
  workingOrders: {
    state: StrategyInterventionReadState;
    count: number | null;
    partiallyFilledCount: number | null;
    withheldCount: number | null;
    otherRunCount: number | null;
    orders: StrategyInterventionOrder[];
    detail: string;
  };
  positions: {
    state: StrategyInterventionReadState;
    count: number | null;
    rowsWithheld: boolean;
    positions: Array<{ symbol: string; quantity: number }>;
    detail: string;
  };
  authorization: {
    state: "not-applicable" | "unavailable" | "Active" | "Blocked" | "Expired" | "Revoked";
    detail: string;
  };
  effects: StrategyInterventionEffect[];
  warnings: string[];
  /** The run's orders held for risk approval. Absent from a service that predates the reading. */
  approvalQueue?: StrategyInterventionApprovalQueue | null;
}

export interface StrategyInterventionHeldOrder {
  clientOrderId: string | null;
  symbol: string;
  side: string;
  type: string;
  quantity: number;
  limitPrice: number | null;
  /** PendingApproval, Approved or BeingSent. */
  status: string;
  reason: string;
  parkedAt: string;
}

/** Orders the risk gate holds for the current run. They are not in the order book. */
export interface StrategyInterventionApprovalQueue {
  state: StrategyInterventionReadState;
  count: number | null;
  awaitingDecisionCount: number | null;
  approvedNotSentCount: number | null;
  /** Orders whose approved release is in progress; they can no longer be withdrawn. */
  beingSentCount: number | null;
  withheldCount: number | null;
  otherRunCount: number | null;
  orders: StrategyInterventionHeldOrder[];
  detail: string;
}

export type StrategyRunResearchComparisonStatus =
  | "compared"
  | "not-a-deployed-run"
  | "no-research-run"
  | "observed-result-unavailable"
  | "research-result-unavailable";

export type StrategyRunBehaviourUnit = "per-day" | "fraction-of-capital-per-day" | "currency" | "bps" | "fraction";

export type StrategyRunBehaviourReading =
  | "within-range"
  | "above-range"
  | "below-range"
  | "small-sample"
  | "not-judged"
  | "unavailable";

export interface StrategyRunBehaviourWindow {
  from: string;
  to: string;
  weekdays: number;
  initialCapital: number;
  fillCount: number | null;
  tradedNotional: number | null;
}

export interface StrategyRunBehaviourMeasure {
  code: string;
  label: string;
  unit: StrategyRunBehaviourUnit;
  research: number | null;
  observed: number | null;
  /** Observed divided by research. */
  ratio: number | null;
  /** Lowest observed value read as within range, in the measure's unit. */
  lowerBound: number | null;
  /** Highest observed value read as within range, in the measure's unit. */
  upperBound: number | null;
  reading: StrategyRunBehaviourReading;
  detail: string;
}

export interface StrategyRunResearchComparison {
  runId: string;
  runMode: string;
  researchRunId: string | null;
  status: StrategyRunResearchComparisonStatus;
  summary: string;
  observed: StrategyRunBehaviourWindow | null;
  research: StrategyRunBehaviourWindow | null;
  observedStrategyArtifactId: string | null;
  researchStrategyArtifactId: string | null;
  sameStrategyVersion: boolean | null;
  measures: StrategyRunBehaviourMeasure[];
  notes: string[];
  method: string;
}

export type StrategyRevisionEvidenceStanding =
  | "same-version"
  | "same-inputs-resaved"
  | "to-produce-again"
  | "held-by-both"
  | "held-by-target-only"
  | "not-held"
  | "unavailable";

export interface StrategyRevisionEvidenceItem {
  runId: string;
  promotionId: string | null;
  recordedAt: string;
  detail: string;
  /** Present state of a live authorization; null for every other kind. */
  state: string | null;
}

export interface StrategyRevisionEvidenceLine {
  kind: string;
  label: string;
  standing: StrategyRevisionEvidenceStanding;
  /** Null when the source could not be read. Unknown is never shown as zero. */
  baseCount: number | null;
  targetCount: number | null;
  base: StrategyRevisionEvidenceItem[];
  target: StrategyRevisionEvidenceItem[];
  detail: string;
}

export interface StrategyRevisionAssessment {
  runId: string;
  status: "compared" | "unversioned" | "no-comparison";
  baseArtifactId: string | null;
  baseLabel: string;
  targetArtifactId: string | null;
  targetLabel: string;
  isIdentical: boolean;
  approvalReusable: boolean;
  summary: string;
  changedInputs: string[];
  evidence: StrategyRevisionEvidenceLine[];
  unattributedRunCount: number | null;
  otherVersionRunCount: number | null;
  /** Approvals that could not be assigned to a version in the caller's scope; null when the history was not read. */
  unassignedApprovalCount: number | null;
  notes: string[];
  authorityStatement: string;
}

export type StrategyRunPortfolioStudyStatus = "studied" | "result-unavailable" | "mixed-currency" | "no-common-window";

export type StrategyRunPortfolioReading = "measured" | "small-sample" | "unavailable";

export interface StrategyRunPortfolioStudyRequest {
  runIds: string[];
  /** Capital to assume for a run in place of the capital it ran with. */
  allocations?: { runId: string; capital: number }[];
  /** Cash the runs would share, in the runs' currency. */
  sharedCash?: number | null;
}

export interface StrategyRunPortfolioWithout {
  netChange: number;
  maxDrawdownAmount: number;
  peakCashDrawn: number | null;
  datesOverSharedCash: number | null;
}

export interface StrategyRunPortfolioMember {
  runId: string;
  strategyId: string;
  strategyName: string;
  runMode: string;
  strategyArtifactId: string | null;
  usable: boolean;
  detail: string;
  retainedFrom: string | null;
  retainedTo: string | null;
  retainedCapital: number | null;
  studyCapital: number | null;
  scale: number | null;
  ownDates: number;
  carriedDates: number;
  startValue: number | null;
  endValue: number | null;
  /** Fraction of the run's value on the first shared date. */
  return: number | null;
  maxDrawdownAmount: number | null;
  maxDrawdownFraction: number | null;
  dailyVolatility: number | null;
  startWeight: number | null;
  riskShare: number | null;
  peakCashDrawn: number | null;
  peakCashDrawnDate: string | null;
  /** The other runs added without this one; absent on older responses and when nothing was combined. */
  without?: StrategyRunPortfolioWithout | null;
}

export interface StrategyRunPortfolioCombined {
  startValue: number;
  endValue: number;
  netChange: number;
  return: number | null;
  maxDrawdownAmount: number;
  maxDrawdownFraction: number;
  sumOfRunMaxDrawdowns: number;
  dailyVolatility: number | null;
  worstDate: string | null;
  worstDateChange: number | null;
}

export interface StrategyRunPortfolioPair {
  firstRunId: string;
  secondRunId: string;
  sharedReturns: number;
  correlation: number | null;
  datesBothFell: number;
  reading: StrategyRunPortfolioReading;
}

export interface StrategyRunPortfolioCash {
  reading: StrategyRunPortfolioReading;
  detail: string;
  totalStudyCapital: number;
  peakCombinedCashDrawn: number | null;
  peakDate: string | null;
  sumOfRunPeaks: number | null;
  sharedCash: number | null;
  /** Null when no shared cash was given, which is not the same as none exceeded. */
  datesOverSharedCash: number | null;
  firstDateOverSharedCash: string | null;
  largestShortfall: number | null;
}

export interface StrategyRunPortfolioSymbolOverlap {
  symbol: string;
  runIds: string[];
  datesHeldTogether: number;
  datesOpposed: number;
  firstDate: string;
  lastDate: string;
}

export interface StrategyRunPortfolioEquityPoint {
  date: string;
  combined: number;
  /** Each run's value on the date, in the order of the study's runs. */
  runValues: number[];
}

export interface StrategyRunPortfolioStudy {
  status: StrategyRunPortfolioStudyStatus;
  summary: string;
  currency: string | null;
  from: string | null;
  to: string | null;
  commonDates: number;
  runs: StrategyRunPortfolioMember[];
  combined: StrategyRunPortfolioCombined | null;
  pairs: StrategyRunPortfolioPair[];
  cash: StrategyRunPortfolioCash | null;
  symbolOverlapCount: number;
  symbolOverlaps: StrategyRunPortfolioSymbolOverlap[];
  equity: StrategyRunPortfolioEquityPoint[];
  notes: string[];
  method: string;
  /** Absent on older servers or when the study cannot be formed. */
  empiricalTail?: StrategyRunPortfolioTail | null;
}

export interface StrategyRunPortfolioTail {
  reading: "unavailable" | "small-sample" | "measured";
  fifthPercentile: number | null;
  observationCount: number;
  excludedCount: number;
  currencyExcludedCount?: number;
  minIntervalDays: number | null;
  maxIntervalDays: number | null;
}

export type StrategyRunReviewConclusion =
  | "supports-next-stage"
  | "continue-observing"
  | "reassess-research"
  | "do-not-proceed";

export type StrategyRunReviewStanding = "none" | "current" | "superseded" | "stale";

/** One measure as the comparison with research read it when a review was recorded. */
export interface StrategyRunReviewMeasure {
  code: string;
  label: string;
  unit: StrategyRunBehaviourUnit;
  research: number | null;
  observed: number | null;
  reading: StrategyRunBehaviourReading;
}

/** A retained review of a paper or live run. Never edited; a later review is a new record. */
export interface StrategyRunReview {
  reviewId: string;
  sequence: number;
  runId: string;
  runMode: string;
  strategyId: string;
  strategyArtifactId: string | null;
  researchRunId: string | null;
  researchStrategyArtifactId: string | null;
  sameStrategyVersion: boolean | null;
  conclusion: StrategyRunReviewConclusion;
  rationale: string;
  reviewedBy: string;
  reviewedAt: string;
  resultRecordedAt: string | null;
  comparisonStatus: StrategyRunResearchComparisonStatus;
  comparisonSummary: string;
  measures: StrategyRunReviewMeasure[];
  acknowledgedMeasures: string[];
  fingerprint: string;
}

/** The reviews retained for a run and whether the latest still describes it. */
export interface StrategyRunReviewHistory {
  runId: string;
  runMode: string;
  standing: StrategyRunReviewStanding;
  standingDetail: string;
  /** Sent back when recording, so a review is never recorded on figures the reviewer did not read. */
  currentFingerprint: string;
  currentComparison: StrategyRunResearchComparison;
  measuresToAcknowledge: string[];
  canSupportNextStage: boolean;
  supportBlockers: string[];
  changedSinceReview: string[];
  /** The reference a live promotion can cite; null unless the latest review supports and is current. */
  promotionEvidenceReference: string | null;
  holdsLivePromotion: boolean;
  livePromotionHoldReason: string | null;
  /** Stored records that cannot be read or no longer match their identifier. Any holds a live promotion. */
  unreadableRecordCount: number;
  reviews: StrategyRunReview[];
  authorityStatement: string;
}

export interface RecordStrategyRunReviewRequest {
  conclusion: StrategyRunReviewConclusion;
  rationale: string;
  researchRunId?: string | null;
  acknowledgedMeasures?: string[];
  expectedFingerprint?: string;
}

export interface StrategyRunReviewResult {
  status: "recorded" | "refused" | "conflict";
  message: string;
  review: StrategyRunReview | null;
  currentFingerprint: string | null;
}

export type StrategyRunReviewQueueState =
  | "adverse-review"
  | "review-superseded"
  | "awaiting-review"
  | "review-stale"
  | "observing"
  | "running-attention"
  | "running-review-due";

export type StrategyRunReviewFollowUpStatus = "none" | "research-since" | "deployed-since";

/** What was started for the strategy after a review concluded against a run. A later run does not by itself answer the review. */
export interface StrategyRunReviewFollowUp {
  status: StrategyRunReviewFollowUpStatus;
  detail: string;
  researchRunId: string | null;
  researchStrategyArtifactId: string | null;
  /** Null when there is no later backtest or either run retained no strategy version. */
  researchUsesDifferentVersion: boolean | null;
  deployedRunId: string | null;
}

/** One paper or live run that needs a reviewer's attention. */
export interface StrategyRunReviewQueueItem {
  itemId: string;
  runId: string;
  runMode: string;
  strategyId: string;
  strategyName: string;
  strategyArtifactId: string | null;
  fundAccountId: string | null;
  startedAt: string;
  endedAt: string | null;
  resultRetained: boolean;
  state: StrategyRunReviewQueueState;
  /** Orders a reviewer's attention. It is not a risk measure. */
  urgency: "act" | "review" | "information";
  reason: string;
  nextStep: string;
  latestReviewId: string | null;
  latestConclusion: StrategyRunReviewConclusion | null;
  latestReviewedBy: string | null;
  latestReviewedAt: string | null;
  changedSinceReview: string[];
  holdsLivePromotion: boolean;
  descendantLiveRunIds: string[];
  earlierUnreviewedRunCount: number;
  followUp: StrategyRunReviewFollowUp | null;
  /** For a run with no recorded end, the monitoring findings that ask for attention. */
  runningFindings?: StrategyRunMonitoringFinding[] | null;
  conditionSince?: string | null;
}

/** How every paper and live run visible to the caller was read. The other counts add up to deployedRuns. */
export interface StrategyRunReviewQueueCounts {
  deployedRuns: number;
  notEnded: number;
  adverseReview: number;
  reviewSuperseded: number;
  awaitingReview: number;
  reviewStale: number;
  observing: number;
  reviewedCurrent: number;
  earlierUnreviewed: number;
  /** Open runs whose monitoring reading asks for attention. Absent from hosts that do not read it. */
  runningAttention?: number;
  /** Unreviewed runs open longer than the age limit asked for. */
  runningReviewDue?: number;
}

/** The paper and live runs that need a reviewer, most pressing first. Reading it changes nothing. */
export interface StrategyRunReviewQueue {
  asOf: string;
  maxAgeDays: number | null;
  items: StrategyRunReviewQueueItem[];
  totalItemCount: number;
  counts: StrategyRunReviewQueueCounts;
  /** Set when retained reviews cannot be relied on; every live promotion is held while it is. */
  storeUnreadableReason: string | null;
  method: string;
  authorityStatement: string;
}
