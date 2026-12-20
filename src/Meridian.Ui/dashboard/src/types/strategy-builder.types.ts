// Wire contracts for the Strategy Builder endpoints (`/api/workstation/strategy/builder/*`).
// JSON is camelCase and enums are strings. The server rejects unknown properties on a
// definition, so `StrategyDefinition` lists exactly what may be sent.

export type StrategyOrderType = "Market" | "Limit";
export type StrategyLegSide = "Buy" | "Sell";

export interface StrategyOrderSettings {
  type: StrategyOrderType;
  limitOffsetBps: number;
}

export interface StrategyInstrument {
  alias: string;
  symbol: string;
  constants: Record<string, number>;
}

export interface StrategySeries {
  name: string;
  expression: string;
  economicInput?: { receiptSha256: string; nativeUnits: string; maxObservationAgeDays: number };
}

export interface StrategyBaseAllocation {
  instrument: string;
  weight: number;
}

export interface StrategyEntryFilter {
  reason: string;
  require: string;
}

export interface StrategyTradeLeg {
  instrument: string;
  side: StrategyLegSide;
  weight: number;
}

export interface StrategyExitCondition {
  reason: string;
  when: string;
}

export interface StrategyTradeRule {
  name: string;
  entry: string;
  filters: StrategyEntryFilter[];
  notional: string;
  legs: StrategyTradeLeg[];
  exits: StrategyExitCondition[];
  entryOrderWorkingDays: number;
  cooldownDays: number;
  /**
   * When true and the rule has sell legs, buy orders are placed only as the sells fill and are
   * sized by what those fills raised. Defaults to false on the server.
   */
  balanceLegs: boolean;
  entryOrder: StrategyOrderSettings;
  exitOrder: StrategyOrderSettings;
}

export interface StrategyRebalanceTarget {
  instrument: string;
  /** An expression, not a number. */
  weight: string;
}

export interface StrategyRebalance {
  name: string;
  when: string;
  everyDays: number;
  targets: StrategyRebalanceTarget[];
  tolerance: number;
  order: StrategyOrderSettings;
}

export interface StrategyHalt {
  reason: string;
  when: string;
  resumeAfterDays: number;
  closeOpenTrades: boolean;
}

export interface StrategyDataPolicy {
  maxStaleDays: number;
  resetWindowsOnGap: boolean;
  /**
   * When true, an instrument's price fields and dividend yield are missing on a day it prints no
   * bar, so a series combining instruments only has a value on days every one of them traded.
   */
  requireFreshPrices: boolean;
}

export interface StrategyDefinition {
  name: string;
  description: string;
  version: string;
  instruments: StrategyInstrument[];
  parameters: Record<string, number>;
  series: StrategySeries[];
  baseAllocations: StrategyBaseAllocation[];
  rules: StrategyTradeRule[];
  rebalances: StrategyRebalance[];
  halts: StrategyHalt[];
  data: StrategyDataPolicy;
  maxOpenTrades: number;
  allowShort: boolean;
}

export type StrategyDiagnosticSeverity = "Warning" | "Error";

export interface StrategyDefinitionDiagnostic {
  severity: StrategyDiagnosticSeverity;
  /** Addresses the definition, e.g. `rules[0].exits[1].when`; empty for the whole definition. */
  path: string;
  message: string;
}

export type StrategyInstrumentStatus = "Resolved" | "Inactive" | "NotFound" | "Unavailable";

export interface StrategyInstrumentDistribution {
  /** yyyy-MM-dd */
  exDate: string;
  amountPerShare: number;
}

/** What the Security Master holds for one declared instrument. Response-only: never sent back. */
export interface StrategyInstrumentCard {
  alias: string;
  symbol: string;
  status: StrategyInstrumentStatus;
  /** Recorded values, read in expressions as `Alias.name`. */
  referenceConstants: Record<string, number>;
  /** Recorded dates (yyyy-MM-dd), read in expressions as `Alias.days_to_name`. */
  referenceDates: Record<string, string>;
  distributions: StrategyInstrumentDistribution[];
  /** Corporate actions on record that the engine cannot apply. */
  unsupportedActions: string[];
  securityId: string | null;
  displayName: string | null;
  assetClass: string | null;
  classification: string | null;
  currency: string | null;
  issuer: string | null;
  exchange: string | null;
  country: string | null;
  dividendType: string | null;
  dividendFrequency: string | null;
  creditRating: string | null;
  identifiers: { kind: string; value: string }[];
}

export interface StrategyBuilderValidation {
  isRunnable: boolean;
  diagnostics: StrategyDefinitionDiagnostic[];
  /** False when no Security Master is configured: instruments are unchecked and carry no recorded terms. */
  securityMasterAvailable?: boolean;
  /** One per declared instrument, in declaration order; null or absent means unknown. */
  instruments?: StrategyInstrumentCard[] | null;
}

export interface StrategyBuilderFunctionParameter {
  name: string;
  description: string;
  optional: boolean;
  constant: boolean;
}

export interface StrategyBuilderCatalogFunction {
  name: string;
  category: string;
  signature: string;
  description: string;
  parameters: StrategyBuilderFunctionParameter[];
  /** May only be used inside a series expression. */
  seriesOnly: boolean;
}

export interface StrategyBuilderCatalogTerm {
  name: string;
  description: string;
}

export interface StrategyBuilderCatalog {
  functions: StrategyBuilderCatalogFunction[];
  fields: StrategyBuilderCatalogTerm[];
  variables: StrategyBuilderCatalogTerm[];
  operators: StrategyBuilderCatalogTerm[];
  /** Read as `Alias.name`; each exists only for instruments that have it on record. */
  referenceFields?: StrategyBuilderCatalogTerm[];
}

export interface StrategyBuilderExample {
  exampleId: string;
  title: string;
  summary: string;
  definition: StrategyDefinition;
}

export interface StrategyBuilderDefinitionSummary {
  definitionId: string;
  name: string;
  description: string;
  version: string;
  revision: string;
  updatedAt: string;
  updatedBy: string;
  symbols: string[];
  ruleCount: number;
}

export interface StrategyBuilderSavedDefinition {
  definitionId: string;
  revision: string;
  updatedAt: string;
  updatedBy: string;
  definition: StrategyDefinition;
}

export interface StrategyBuilderSaveRequest {
  definition: StrategyDefinition;
  definitionId?: string;
  /** Omit only when creating. */
  expectedRevision?: string;
}

export interface StrategyBuilderSaveResponse {
  saved: StrategyBuilderSavedDefinition;
  validation: StrategyBuilderValidation;
}

export interface StrategyBuilderCashEvent {
  symbol: string;
  /** yyyy-MM-dd */
  date: string;
  cashPerShare: number;
}

/**
 * `SecurityMaster`: unadjusted prices with the Security Master's confirmed dividends and splits,
 * plus any cash events supplied; a run whose window spans a split of a traded instrument is refused
 * unless the definition is only base allocations. `CashEventsOnly`: unadjusted prices with only the request's cash
 * events. `AdjustedPrices`: back-adjusted prices, no cash credited; cash events are refused.
 */
export type StrategyBuilderCorporateActionSource = "SecurityMaster" | "CashEventsOnly" | "AdjustedPrices";

export interface StrategyBuilderBacktestRequest {
  definition: StrategyDefinition;
  /** yyyy-MM-dd, inclusive. */
  from: string;
  /** yyyy-MM-dd, inclusive. */
  to: string;
  initialCash?: number;
  /** Fraction of a day's volume one order may fill; 0 removes the cap. */
  maxParticipationRate?: number;
  slippageBasisPoints?: number;
  commissionPerShare?: number;
  commissionMinimum?: number;
  cashEvents?: StrategyBuilderCashEvent[];
  /** Defaults to `SecurityMaster` on the server. */
  corporateActions?: StrategyBuilderCorporateActionSource;
  /** Refuse the run unless every instrument resolves in the Security Master. */
  requireSecurityMaster?: boolean;
  /**
   * When true (the server's default), an instrument with no Security Master dividends and no cash
   * events in the request takes its imported dividend history.
   */
  useStoredDividends?: boolean;
  /** Ask for `daily` in the response: every series value and close for every trading day, for charting. */
  includeDailySeries?: boolean;
  /** Read only bars stored from these sources; omitted reads every stored bar. */
  barSources?: string[];
  /**
   * Run only against this sealed research working set (`/api/storage/working-sets`). The run is
   * refused when the stored data no longer matches the seal or the set does not cover the run.
   */
  workingSetId?: string | null;
  /**
   * Name of one of the definition's series to split trades by: those entered while it was above
   * zero against those entered while it was not. A name that is not a series is refused with 400.
   */
  regimeSeries?: string | null;
}

export interface StrategyBuilderBacktestSummary {
  initialCapital: number;
  finalEquity: number;
  netPnl: number;
  /** Fraction of initial capital (0.15 = +15%). */
  totalReturn: number;
  /** Fraction of initial capital (0.15 = +15%). */
  annualizedReturn: number;
  sharpeRatio: number | null;
  /** Fraction of peak equity despite the name (0.15 = a 15% drawdown). */
  maxDrawdownPercent: number;
  totalTrades: number;
  /** Fraction of completed trades that won. */
  winRate: number | null;
  totalCommissions: number;
  cashEventIncome: number;
  fillCount: number;
  tradingDays: number;
}

export interface StrategyBuilderEquityPoint {
  date: string;
  equity: number;
  /** The same definition with its trade rules switched off; null or absent when no baseline was run. */
  baselineEquity?: number | null;
}

/**
 * Where a backtest's result came from. The baseline is the same definition with its trade rules
 * switched off (base allocation, rebalances and halts kept), over the same window and costs.
 */
export interface StrategyBuilderAttribution {
  netPnl: number;
  baselineNetPnl: number;
  /** `netPnl` less `baselineNetPnl`. */
  ruleContribution: number;
  /**
   * Sum of the closed trades' gain or loss against not having traded. It need not equal
   * `ruleContribution`: trades shift positions, which changes later income and price exposure.
   */
  closedTradePnl: number;
  cashEventIncome: number;
  baselineCashEventIncome: number;
  commissions: number;
  baselineCommissions: number;
}

/** `Exiting`: an exit condition fired and its closing orders are still filling. */
export type StrategyBuilderTradeStatus = "Open" | "Exiting" | "Closed";

export interface StrategyBuilderTradeLeg {
  instrument: string;
  symbol: string;
  side: StrategyLegSide;
  entryQuantity: number;
  entryNotional: number;
  exitQuantity: number;
  exitNotional: number;
  /** Commission on this leg's fills, entry and exit. */
  commission: number;
}

/** One trade opened by a rule, from the decision to enter to the last closing fill. */
export interface StrategyBuilderTrade {
  rule: string;
  status: StrategyBuilderTradeStatus;
  /** Day the rule decided to enter (yyyy-MM-dd). */
  entryDate: string;
  /** Day an exit condition fired. */
  exitDate: string | null;
  exitReason: string | null;
  /** Day the last closing order filled. */
  closedDate: string | null;
  /** Trading days from the entry decision to the exit decision. */
  holdingDays: number | null;
  /** Money the entry moved: the larger of what it sold and what it bought. */
  notional: number;
  /**
   * Gain or loss against not having traded, after commissions. Final once `status` is `Closed`;
   * otherwise marked at the latest close. Dividends while the trade was open are not included.
   */
  relativePnl: number | null;
  commissions: number;
  legs: StrategyBuilderTradeLeg[];
  /** `relativePnl` as a fraction of `notional`; null when either is missing or notional is zero. */
  return?: number | null;
}

export interface StrategyBuilderExitReasonStatistics {
  reason: string;
  trades: number;
  wins: number;
  relativePnl: number;
  /** Fraction of notional. */
  averageReturn: number | null;
}

/** Summary of a run's closed trades. Returns are fractions of notional; the win rate a fraction of closed trades. */
export interface StrategyBuilderTradeStatistics {
  closedTrades: number;
  /** Still open or still exiting when the run ended; excluded from the statistics. */
  unfinishedTrades: number;
  wins: number;
  winRate: number | null;
  totalRelativePnl: number;
  averageReturn: number | null;
  medianReturn: number | null;
  bestReturn: number | null;
  worstReturn: number | null;
  averageHoldingDays: number | null;
  totalCommissions: number;
  byExitReason: StrategyBuilderExitReasonStatistics[];
}

/** How complete and how trustworthy one instrument's price history was during a run. */
export interface StrategyBuilderInstrumentDataQuality {
  instrument: string;
  symbol: string;
  tradingDays: number;
  /** Days the instrument had a bar. */
  printedDays: number;
  /** Days it had no bar and its last price stood in for a current one. */
  carriedForwardDays: number;
  /** Days it had no bar and its last price was too old to use. */
  staleDays: number;
  daysBeforeFirstBar: number;
  /** Days it had a bar that traded no shares. */
  zeroVolumeDays: number;
  firstBar: string | null;
  lastBar: string | null;
  /** Fraction of closes that fall on a whole cent. */
  wholeCentCloseShare: number | null;
  /** Years whose closes so rarely fall on a whole cent that the prices are probably back-adjusted. */
  suspectAdjustedYears: number[];
}

export interface StrategyBuilderDataQualityReport {
  tradingDays: number;
  /** Days on which at least one instrument's price was carried forward. */
  daysWithCarriedPrice: number;
  instruments: StrategyBuilderInstrumentDataQuality[];
  /** Plain-language findings worth acting on before trusting the result; the response's `warnings` repeats them. */
  warnings: string[];
}

export interface StrategyBuilderFill {
  date: string;
  symbol: string;
  quantity: number;
  price: number;
  commission: number;
}

export type StrategyBuilderJournalAction =
  | "EstablishBase"
  | "Blocked"
  | "Enter"
  | "Exit"
  | "Rebalance"
  | "Halt"
  | "Resume";

export interface StrategyBuilderJournalEvent {
  rule: string | null;
  action: StrategyBuilderJournalAction;
  reason: string | null;
  notional: number | null;
}

export interface StrategyBuilderJournalDay {
  date: string;
  series: Record<string, number | null>;
  events: StrategyBuilderJournalEvent[];
}

/** Entry signals of one rule turned away for one reason. */
export interface StrategyBuilderBlockedSignals {
  /** The filter's reason, or a limit the engine applied (`max_open_trades`, `orders_working`, ...). */
  reason: string;
  /** Days it turned a signal away. */
  count: number;
}

/** What happened to one rule's entry signals over the run. */
export interface StrategyBuilderRuleSignals {
  rule: string;
  /** Signals that opened a trade. */
  entered: number;
  /** Most frequent first. */
  blocked: StrategyBuilderBlockedSignals[];
}

/** Every trading day of the run in columns: one value per day in each list. */
export interface StrategyBuilderDailySeries {
  /** yyyy-MM-dd */
  dates: string[];
  /** Each derived series' value per day, by series name; null where it could not be computed. */
  series: Record<string, Array<number | null>>;
  /** Each instrument's close per day, by alias; null on a day it printed no bar. */
  closes: Record<string, Array<number | null>>;
}

/** Returned with 200 when the run happened and with 400, in the same shape, when it did not. */
/** Receipt-bound economic evidence for the exact run, including unavailable sessions. */
export interface StrategyBuilderEconomicInputEvidence {
  seriesName: string;
  receiptSha256: string;
  nativeUnits: string;
  maxObservationAgeDays: number;
  connector: { connectionId: string; runtimeRevision: string; environment: string };
  admissionPolicy: string;
  tradingDays: number;
  unavailableDays: number;
  lastTradingDay?: string | null;
  admissionSha256: string;
}

export interface StrategyBuilderBacktestResponse {
  economicInputs?: StrategyBuilderEconomicInputEvidence[] | null;
  validation: StrategyBuilderValidation;
  summary?: StrategyBuilderBacktestSummary | null;
  equity?: StrategyBuilderEquityPoint[] | null;
  fills?: StrategyBuilderFill[] | null;
  journal?: StrategyBuilderJournalDay[] | null;
  seriesNames?: string[] | null;
  warnings?: string[] | null;
  error?: string | null;
  /** Headline results of the baseline run; null when the definition has no trade rules. */
  baseline?: StrategyBuilderBacktestSummary | null;
  /** Null when no baseline was run. */
  attribution?: StrategyBuilderAttribution | null;
  /** Every trade the rules opened, in entry order. */
  trades?: StrategyBuilderTrade[] | null;
  tradeStatistics?: StrategyBuilderTradeStatistics | null;
  dataQuality?: StrategyBuilderDataQualityReport | null;
  /** One entry per rule, in definition order; absent from a service that predates it. */
  signalBreakdown?: StrategyBuilderRuleSignals[] | null;
  /** Present only when the request set `includeDailySeries`. */
  daily?: StrategyBuilderDailySeries | null;
  /** How far the closed trades' average return can be told from zero; absent from a service that predates it. */
  tradeSignificance?: StrategyBuilderTradeSignificance | null;
  /** Closed trades by the regime they were entered in; null unless the request named a `regimeSeries`. */
  regimes?: StrategyBuilderRegimeResult[] | null;
  /** Which source each instrument's bars came from; null when the engine recorded none. */
  dataSources?: StrategyBuilderDataSource[] | null;
  /** The sealed research working set the run read; null when it read the data root as is. */
  workingSet?: ResearchWorkingSetEvidence | null;
}

/** The sealed research working set a run read, verified immediately before replay. */
export interface ResearchWorkingSetEvidence {
  workingSetId: string;
  name: string;
  /** SHA-256 over the sealed partitions' paths, sizes and hashes. */
  datasetIdentity: string;
  sealedAtUtc: string;
  verifiedAtUtc: string;
  partitionsVerified: number;
  /** Symbols with weekdays in the run's range that have no sealed partition. */
  coverageGaps: string[];
  /** `NotEstablished`: Meridian does not record the provider's licensing terms. */
  usageRights: string;
}

/** Whether the closed trades' average return is distinguishable from zero. Returns are fractions of notional. */
export interface StrategyBuilderTradeSignificance {
  closedTrades: number;
  meanReturn: number | null;
  standardError: number | null;
  tStatistic: number | null;
  /** Lower end of the 95% interval for the mean return. */
  meanReturnLow: number | null;
  /** Upper end of that interval. */
  meanReturnHigh: number | null;
  /** Share of resamples whose average was above zero. */
  shareOfResamplesPositive: number | null;
  /** One sentence saying what the figures support. */
  verdict: string;
}

/** Closed trades entered under one condition of the regime series. */
export interface StrategyBuilderRegimeResult {
  /** The condition, in words. */
  label: string;
  closedTrades: number;
  wins: number;
  tradePnl: number;
  /** Fraction of notional. */
  averageReturn: number | null;
}

/** How many of one instrument's bars a run read from one source. */
export interface StrategyBuilderDataSource {
  symbol: string;
  /** The provider or import the bars were stored from. */
  source: string;
  bars: number;
}

// --- Research studies (`/sweep`, `/walk-forward`, `/cost-sensitivity`) ---

/** What a study ranks runs by. Higher is always better. */
export type StrategyBuilderObjective =
  | "RuleContribution"
  | "NetPnl"
  | "TotalReturn"
  | "SharpeRatio"
  | "ClosedTradePnl"
  | "WinRate"
  | "ReturnOverDrawdown";

/** Values to try for one of the definition's named parameters. */
export interface StrategyBuilderParameterRange {
  name: string;
  values: number[];
}

/** One backtest inside a study. */
export interface StrategyBuilderResearchRun {
  /** Parameter values this run used, over the definition's own. */
  parameters: Record<string, number>;
  /** The value the study ranks by; null when it could not be computed. */
  objective?: number | null;
  summary?: StrategyBuilderBacktestSummary | null;
  /** Net result less the rules-off baseline; null without trade rules. */
  ruleContribution?: number | null;
  tradeStatistics?: StrategyBuilderTradeStatistics | null;
  /** Why the run produced no result. */
  error?: string | null;
  /** Sharpe ratio of the run's weekday returns; null when the returns are too few or do not vary. */
  returnStatistics?: StrategyBuilderReturnStatistics | null;
}

/**
 * Sharpe ratio measured on returns between weekday closes with no risk-free deduction. It differs
 * from the headline Sharpe ratio, which counts every calendar day and deducts a risk-free rate.
 */
export interface StrategyBuilderReturnStatistics {
  observations: number;
  sharpePerPeriod: number;
  annualizedSharpe: number;
  skewness: number;
  kurtosis: number;
  /** Probability the underlying Sharpe ratio is above zero, with no allowance for other runs tried. */
  probabilisticSharpe?: number | null;
  /** `OverBaseline`: the run's returns less those of the same definition with its trade rules off. */
  basis?: "Total" | "OverBaseline";
}

export type StrategyBuilderSelectionStatus = "Computed" | "SingleTrial" | "NotComputable";

/** How far choosing the best of many runs could explain its Sharpe ratio. Evidence about this sample, not a forecast. */
export interface StrategyBuilderSelectionEvidence {
  status: StrategyBuilderSelectionStatus;
  /** Runs of this study that produced a result. */
  trials: number;
  /** Earlier runs on the same data the request declared. */
  priorTrials: number;
  /** Index into `runs` of the run assessed. */
  selectedRun?: number | null;
  selected?: StrategyBuilderReturnStatistics | null;
  sharpeVarianceAcrossTrials?: number | null;
  /** Highest per-period Sharpe ratio expected from that many runs with no edge. */
  expectedMaximumSharpe?: number | null;
  expectedMaximumAnnualizedSharpe?: number | null;
  /** Probability the Sharpe ratio behind the selected run exceeds `expectedMaximumSharpe`. */
  deflatedSharpe?: number | null;
  /** Why nothing was computed. */
  reason?: string | null;
  /** The assumptions the figures rest on. */
  method?: string[] | null;
}

/**
 * How often the run chosen on one half of the window ranked at or below the median on the other
 * half (probability of backtest overfitting by combinatorially symmetric cross-validation).
 * Evidence about this sample, not a forecast.
 */
export interface StrategyBuilderOverfittingEvidence {
  status: StrategyBuilderSelectionStatus;
  /** Runs whose returns were compared. */
  trials: number;
  /** Runs with a result whose returns could not be compared. */
  runsLeftOut: number;
  basis?: "Total" | "OverBaseline" | null;
  partitions?: number | null;
  splits?: number | null;
  observations?: number | null;
  observationsLeftOut?: number | null;
  probabilityOfOverfitting?: number | null;
  probabilityOfOutOfSampleLoss?: number | null;
  medianLogit?: number | null;
  meanInSampleAnnualizedSharpe?: number | null;
  meanOutOfSampleAnnualizedSharpe?: number | null;
  reason?: string | null;
  method?: string[] | null;
}

/** A run one grid step from the best along one parameter, the others unchanged. */
export interface StrategyBuilderNeighbour {
  parameter: string;
  value: number;
  /** Index into `runs`. */
  run: number;
  objective?: number | null;
}

export interface StrategyBuilderParameterStability {
  neighbours: StrategyBuilderNeighbour[];
  worstNeighbourObjective?: number | null;
  /** Worst neighbour as a fraction of the best objective; null unless the best objective is positive. */
  worstRetention?: number | null;
  unscoredNeighbours: number;
}

export interface StrategyBuilderSweepRequest {
  backtest: StrategyBuilderBacktestRequest;
  parameters: StrategyBuilderParameterRange[];
  objective: StrategyBuilderObjective;
  /** Runs already tried on the same data before this study; counted with this study's own. */
  priorTrials?: number;
}

/** Returned with 200 when the sweep ran and with 400, in the same shape, when it was refused. */
export interface StrategyBuilderSweepResponse {
  validation: StrategyBuilderValidation;
  objective: StrategyBuilderObjective;
  /** One entry per combination, in grid order. */
  runs?: StrategyBuilderResearchRun[] | null;
  /** Index into `runs` of the highest objective. */
  bestRun?: number | null;
  warnings?: string[] | null;
  error?: string | null;
  /** Null when the study did not run. */
  selection?: StrategyBuilderSelectionEvidence | null;
  /** Null when no parameter had a neighbouring value. */
  stability?: StrategyBuilderParameterStability | null;
  /** Null when the study did not run, or from a server that does not measure it. */
  overfitting?: StrategyBuilderOverfittingEvidence | null;
}

export interface StrategyBuilderWalkForwardRequest {
  /** Its window is the whole span walked. */
  backtest: StrategyBuilderBacktestRequest;
  parameters: StrategyBuilderParameterRange[];
  /** Calendar days. */
  trainingDays: number;
  /** Calendar days. */
  testDays: number;
  /** Calendar days between windows; 0 means the test length. */
  stepDays: number;
  /** When true, every training period starts at the window's start. */
  anchoredTraining: boolean;
  objective: StrategyBuilderObjective;
}

/** One train-then-test step. Dates are yyyy-MM-dd. */
export interface StrategyBuilderWalkForwardWindow {
  index: number;
  trainFrom: string;
  trainTo: string;
  testFrom: string;
  testTo: string;
  /** The combination that scored best in training. */
  selectedParameters?: Record<string, number> | null;
  trainObjective?: number | null;
  /** The same combination run on the test period. */
  test?: StrategyBuilderResearchRun | null;
  trainRunsFailed: number;
  /** Why the window has no test result. */
  error?: string | null;
}

/** Compact server observations for both the current study and its retained revision. */
export interface StrategyBuilderWalkForwardObservation {
  index: number;
  trainFrom: string;
  trainTo: string;
  testFrom: string;
  testTo: string;
  selectedParameters: Record<string, number> | null;
  trainRunsFailed: number;
  trainObjective: number | null;
  testObjective: number | null;
  tradingDays: number | null;
  netPnl: number | null;
  ruleContribution: number | null;
  status: "NoSelection" | "TestFailed" | "NoTradingDays" | "MissingBaseline" | "Measured";
  result: number | null;
  withoutWindow: number | null;
}

export interface StrategyBuilderWalkForwardDiagnostics {
  basis: "RuleContribution" | "NetPnl";
  datasetIdentity: string | null;
  windows: StrategyBuilderWalkForwardObservation[];
  measuredWindows: number;
  positiveWindows: number;
  pairedObjectives: number;
  complete: boolean;
  total: number | null;
  strongestIndex: number | null;
  withoutStrongest: number | null;
  dependsOnStrongest: boolean;
}

export interface StrategyBuilderWalkForwardResponse {
  diagnostics?: StrategyBuilderWalkForwardDiagnostics | null;
  validation: StrategyBuilderValidation;
  objective: StrategyBuilderObjective;
  windows?: StrategyBuilderWalkForwardWindow[] | null;
  outOfSampleNetPnl?: number | null;
  outOfSampleRuleContribution?: number | null;
  outOfSampleClosedTrades: number;
  outOfSampleWinRate?: number | null;
  /** Average training score of the selected combinations. */
  meanTrainObjective?: number | null;
  /** Average test score of the same combinations. */
  meanTestObjective?: number | null;
  warnings?: string[] | null;
  error?: string | null;
}

export interface StrategyBuilderCostSensitivityRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** Levels to try; the server uses a default ladder when omitted. */
  slippageBasisPoints?: number[];
}

export interface StrategyBuilderCostRun {
  slippageBasisPoints: number;
  run: StrategyBuilderResearchRun;
}

export interface StrategyBuilderCostSensitivityResponse {
  validation: StrategyBuilderValidation;
  /** One entry per level, cheapest first. */
  runs?: StrategyBuilderCostRun[] | null;
  /**
   * Slippage at which the rules stop adding anything (or, without trade rules, at which the run
   * stops making money), interpolated between tested levels; null when no tested level crosses zero.
   */
  breakevenSlippageBasisPoints?: number | null;
  warnings?: string[] | null;
  error?: string | null;
}

// --- Source comparison (`/provider-sensitivity`) ---

export interface StrategyBuilderProviderSensitivityRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** How far two sources' closes may differ before the day counts as disputed. Server default 10. */
  priceToleranceBasisPoints?: number;
  /** Sources to compare; omitted compares every stored source. */
  sources?: string[];
}

export type StrategyBuilderProviderRunStatus = "Ran" | "IncompleteCoverage" | "Failed";

/** The backtest as run on one source's bars alone. */
export interface StrategyBuilderProviderRun {
  source: string;
  status: StrategyBuilderProviderRunStatus;
  /** Bars the source holds for each instrument in the window. */
  coverage: StrategyBuilderDataSource[];
  /** Instruments it holds no bars for; a source with any is not run. */
  missingSymbols: string[];
  summary?: StrategyBuilderBacktestSummary | null;
  ruleContribution?: number | null;
  entries?: number | null;
  closedTrades?: number | null;
  error?: string | null;
}

export interface StrategyBuilderProviderPriceDifference {
  alias: string;
  symbol: string;
  sharedDays: number;
  /** Shared days the closes differ by more than the tolerance. */
  disputedDays: number;
  onlyInFirst: number;
  onlyInSecond: number;
  largestDifferenceBasisPoints?: number | null;
  largestDifferenceDate?: string | null;
  firstClose?: number | null;
  secondClose?: number | null;
}

/** What the stored bars show on the day one source entered and the other did not. */
export type StrategyBuilderProviderDifferenceCause = "PriceDisputedThatDay" | "BarMissingThatDay" | "EarlierDifference";

export interface StrategyBuilderProviderEntryDifference {
  rule: string;
  entryDate: string;
  /** The source whose run made the trade. */
  takenBy: string;
  cause: StrategyBuilderProviderDifferenceCause;
  relativePnl?: number | null;
}

export interface StrategyBuilderEquityGap {
  date: string;
  firstEquity: number;
  secondEquity: number;
  difference: number;
}

/** Server comparison. Monetary gaps are second minus first. Drawdowns are fractions. */
export interface StrategyBuilderProviderImpact {
  sharedDates: number;
  firstOnlyDates: number;
  secondOnlyDates: number;
  ambiguousDates: number;
  firstRepeatedSessions: boolean;
  secondRepeatedSessions: boolean;
  differentDates: number;
  firstDifference: StrategyBuilderEquityGap | null;
  widestDifference: StrategyBuilderEquityGap | null;
  lastShared: StrategyBuilderEquityGap | null;
  firstMaxDrawdown: number | null;
  secondMaxDrawdown: number | null;
  firstFillCount: number;
  secondFillCount: number;
  differentFillDates: number | null;
  firstFillDifference: string | null;
  commissionDifference: number;
  beforeCommissionDifference: number;
  incomplete: boolean;
  needsReview: boolean;
}

export type StrategyBuilderProviderAgreement = "Identical" | "SameTradesDifferentResult" | "DifferentTrades";

/** Two sources' runs set against each other. Differences are the second less the first. */
export interface StrategyBuilderProviderComparison {
  impact?: StrategyBuilderProviderImpact | null;
  first: string;
  second: string;
  agreement: StrategyBuilderProviderAgreement;
  sharedEntries: number;
  onlyInFirst: number;
  onlyInSecond: number;
  exitDifferences: number;
  netPnlDifference: number;
  totalReturnDifference: number;
  netPnlSignDiffers: boolean;
  /** Null when either run has no rules-off baseline. */
  ruleContributionSignDiffers?: boolean | null;
  prices: StrategyBuilderProviderPriceDifference[];
  /** Trades one run entered and the other did not, earliest first; the server lists at most 200. */
  entryDifferences: StrategyBuilderProviderEntryDifference[];
}

export interface StrategyBuilderProviderSensitivityResponse {
  /** Found by the unrestricted replay, including on a source-selection refusal. */
  storedSources?: string[] | null;
  datasetIdentity?: string | null;
  validation: StrategyBuilderValidation;
  priceToleranceBasisPoints: number;
  /** The run on every stored bar, whatever its source. */
  asStored?: StrategyBuilderBacktestSummary | null;
  /** One row per source; absent when the study could not run. */
  runs?: StrategyBuilderProviderRun[] | null;
  comparisons?: StrategyBuilderProviderComparison[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

// --- Period and combination studies (`/periods`, `/combination`) ---

export type StrategyBuilderPeriodLength = "Month" | "Quarter" | "Year";

export interface StrategyBuilderPeriodRequest {
  backtest: StrategyBuilderBacktestRequest;
  period: StrategyBuilderPeriodLength;
}

/** What one calendar period of a run contributed. Dates are yyyy-MM-dd. */
export interface StrategyBuilderPeriodResult {
  /** Such as 2021, 2021-Q3 or 2021-07. */
  label: string;
  from: string;
  to: string;
  /** The run's window misses more than a week of the calendar period. */
  isPartial: boolean;
  startEquity: number;
  endEquity: number;
  netPnl: number;
  return?: number | null;
  /** Null when no rules-off baseline was run. */
  baselineNetPnl?: number | null;
  ruleContribution?: number | null;
  /** Largest fall from a high inside the period, as a fraction of that high. */
  maxDrawdownPercent: number;
  closedTrades: number;
  wins: number;
  closedTradePnl: number;
}

/** How a run's result is spread across its periods. */
export interface StrategyBuilderPeriodConcentration {
  /** The figure each period is judged by: what the rules added, or net result without trade rules. */
  measure: "RuleContribution" | "NetPnl";
  total: number;
  positivePeriods: number;
  /** Index into `periods`. */
  bestPeriod: number;
  worstPeriod: number;
  totalWithoutBest: number;
  /** The best period as a fraction of what the gaining periods made; null when none gained. */
  bestShareOfGains?: number | null;
}

export interface StrategyBuilderPeriodResponse {
  validation: StrategyBuilderValidation;
  period: StrategyBuilderPeriodLength;
  periods?: StrategyBuilderPeriodResult[] | null;
  concentration?: StrategyBuilderPeriodConcentration | null;
  warnings?: string[] | null;
  error?: string | null;
}

/** One strategy in a combination, run on `backtest.initialCash` of its own. */
export interface StrategyBuilderSleeve {
  /** The definition's name when omitted. Labels must differ. */
  label?: string;
  backtest: StrategyBuilderBacktestRequest;
}

export interface StrategyBuilderCombinationRequest {
  sleeves: StrategyBuilderSleeve[];
}

export interface StrategyBuilderSleeveResult {
  label: string;
  capital: number;
  capitalShare: number;
  symbols: string[];
  summary?: StrategyBuilderBacktestSummary | null;
  /** The sleeve's net result as a fraction of the combination's. */
  pnlShare?: number | null;
  annualizedVolatility?: number | null;
  returnStatistics?: StrategyBuilderReturnStatistics | null;
  /** Fraction of the combined return's variance the sleeve accounts for; the shares add to one. */
  riskShare?: number | null;
  maxDrawdownAmount?: number | null;
  carriedDays: number;
  /** Why the sleeve did not run. */
  error?: string | null;
}

export interface StrategyBuilderCombinedResult {
  initialCapital: number;
  finalEquity: number;
  netPnl: number;
  totalReturn: number;
  maxDrawdownAmount: number;
  maxDrawdownPercent: number;
  annualizedVolatility?: number | null;
  returnStatistics?: StrategyBuilderReturnStatistics | null;
  /** The sleeves' volatilities averaged by starting capital. */
  weightedSleeveVolatility?: number | null;
  /** `weightedSleeveVolatility` over `annualizedVolatility`; 1 means no risk was removed. */
  diversificationRatio?: number | null;
  sumOfSleeveDrawdowns: number;
  /** Combined drawdown over the sum of the sleeves' own; 1 means their worst stretches coincided. */
  drawdownOverlap?: number | null;
}

export interface StrategyBuilderSleeveCorrelation {
  /** Indexes into `sleeves`. */
  first: number;
  second: number;
  correlation?: number | null;
  observations: number;
}

export interface StrategyBuilderCombinedEquityPoint {
  date: string;
  equity: number;
  /** Each sleeve's value, in sleeve order. */
  sleeves: number[];
}

/** A symbol more than one sleeve names, and how often the sleeves traded it against each other. */
export interface StrategyBuilderSharedInstrument {
  symbol: string;
  sleeves: string[];
  offsettingDays: number;
  offsettingShares: number;
  offsettingNotional: number;
}

export interface StrategyBuilderCombinationResponse {
  validation: StrategyBuilderValidation;
  sleeves?: StrategyBuilderSleeveResult[] | null;
  /** Null when the study did not run. */
  combined?: StrategyBuilderCombinedResult | null;
  correlations?: StrategyBuilderSleeveCorrelation[] | null;
  equity?: StrategyBuilderCombinedEquityPoint[] | null;
  sharedInstruments?: StrategyBuilderSharedInstrument[] | null;
  /** The assumptions the figures rest on. */
  method?: string[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

// --- Placebo study (`/placebo`) ---

export interface StrategyBuilderPlaceboRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** Random-timing portfolios to draw, 100 to 5000; the service defaults to 1000. */
  draws?: number;
  /** Seed of the draws; the same seed and run give the same figures. */
  seed?: number;
}

export type StrategyBuilderPlaceboReading = "BeatsRandomTiming" | "Inconclusive" | "WorseThanRandomTiming";

export type StrategyBuilderPlaceboActualPosition = "WithinRange" | "BelowRange" | "AboveRange";

export interface StrategyBuilderPlaceboBin {
  lower: number;
  upper: number;
  count: number;
}

/** Every return is a fraction per trade, from close to close and before costs. */
export interface StrategyBuilderPlaceboResult {
  tradesCompared: number;
  /** Closed trades left out because they could not be priced close to close; never counted as zero. */
  excludedTrades: number;
  sessions: number;
  draws: number;
  seed: number;
  actualMeanReturn: number;
  /** The engine's mean return per trade at its fills, after costs. For reference; not part of the comparison. */
  realizedNetMeanReturn?: number | null;
  placeboMeanReturn: number;
  placeboMedian: number;
  placeboP05: number;
  placeboP95: number;
  placeboStandardDeviation: number;
  /** Actual less the random-timing mean: what is left after the instruments' own drift. */
  timingContribution: number;
  drawsAtOrAboveActual: number;
  drawsAtOrBelowActual: number;
  /** One-sided, (drawsAtOrAboveActual + 1) / (draws + 1). */
  pValue: number;
  lowerTailPValue: number;
  histogram: StrategyBuilderPlaceboBin[];
  actualPosition: StrategyBuilderPlaceboActualPosition;
  /** Null when the actual lies outside the range of the draws. */
  actualBin?: number | null;
  reading: StrategyBuilderPlaceboReading;
  reason: string;
}

export interface StrategyBuilderPlaceboResponse {
  validation: StrategyBuilderValidation;
  /** Null when the study did not run. */
  result?: StrategyBuilderPlaceboResult | null;
  /** The assumptions the figures rest on. */
  method?: string[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

// --- Imported dividend histories (`/dividends`) ---

/** One line of the list of recorded dividend histories. */
export interface StrategyBuilderDividendSummary {
  symbol: string;
  count: number;
  /** Earliest ex-date (yyyy-MM-dd). */
  first: string | null;
  /** Latest ex-date (yyyy-MM-dd). */
  last: string | null;
  updatedAt: string;
  updatedBy: string;
}

/** Cash dividends recorded for one symbol, oldest first. */
export interface StrategyBuilderDividendHistory {
  symbol: string;
  updatedAt: string;
  updatedBy: string;
  dividends: StrategyInstrumentDistribution[];
}

/** A history to record: CSV text, rows, or both. An import replaces the symbol's whole history. */
export interface StrategyBuilderDividendImportRequest {
  csv?: string;
  dividends?: StrategyInstrumentDistribution[];
}

/** Returned with 200 when recorded and with 400, in the same shape, when refused. */
export interface StrategyBuilderDividendImportResult {
  /** What is now stored; null when the import was refused. */
  history: StrategyBuilderDividendHistory | null;
  /** Why it was refused, one entry per problem. */
  errors: string[];
}

// --- Scans (`/scan/universe`, `/scan/signals`, `/scan/pairs`, `/scan/symbols`) ---

/** One assignment of symbols to the definition's instrument aliases. */
export interface StrategyBuilderScanCandidate {
  /** Symbol for each alias the definition declares. */
  symbols: Record<string, string>;
  /** Name shown for the candidate; the symbols joined when omitted. */
  label?: string | null;
}

/**
 * What a scan tries a definition on. Explicit candidates win; otherwise candidates are generated
 * from the symbols: every symbol for a one-instrument definition, every unordered pair for a
 * two-instrument one. At most 300 candidates.
 */
export interface StrategyBuilderScanUniverse {
  candidates?: StrategyBuilderScanCandidate[] | null;
  symbols?: string[] | null;
  /** Generate from every symbol with stored daily bars in the window. */
  allStoredSymbols?: boolean;
}

export interface StrategyBuilderUniverseScanRequest {
  /** Its definition is the template; its window and costs apply to every candidate. */
  backtest: StrategyBuilderBacktestRequest;
  universe: StrategyBuilderScanUniverse;
  objective: StrategyBuilderObjective;
}

export interface StrategyBuilderUniverseScanRow {
  label: string;
  symbols: Record<string, string>;
  /** The result scored by the objective, or the reason it did not run. Its `parameters` are empty. */
  run: StrategyBuilderResearchRun;
  /** Share of trading days the least-covered instrument printed a bar. */
  coverage?: number | null;
  dataWarnings: number;
  economicInputs?: StrategyBuilderEconomicInputEvidence[] | null;
}

/** Returned with 200 when the scan ran and with 400, in the same shape, when it was refused. */
export interface StrategyBuilderUniverseScanResponse {
  validation: StrategyBuilderValidation;
  objective: StrategyBuilderObjective;
  /** Best first; candidates that did not run last. */
  rows?: StrategyBuilderUniverseScanRow[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

/** Where a rule stands on a candidate's latest day. */
export type StrategyBuilderSignalState = "Entered" | "Blocked" | "InTrade" | "Quiet";

export interface StrategyBuilderSignalScanRequest {
  definition: StrategyDefinition;
  universe: StrategyBuilderScanUniverse;
  /** yyyy-MM-dd; today on the server when omitted. */
  asOf?: string | null;
  /** Calendar days replayed before that date so rolling series are warm; 1 to 3660. */
  lookbackDays: number;
}

export interface StrategyBuilderRuleSignal {
  rule: string;
  state: StrategyBuilderSignalState;
  /** Why a signal was blocked. */
  reason?: string | null;
  /** Most recent day in the lookback the entry condition held, traded or not. */
  lastSignalDate?: string | null;
}

export interface StrategyBuilderSignalScanRow {
  label: string;
  symbols: Record<string, string>;
  /** Latest trading day evaluated; earlier than the scan date when data stops short. */
  lastBarDate?: string | null;
  /** Each series' value on that day. */
  series?: Record<string, number | null> | null;
  rules?: StrategyBuilderRuleSignal[] | null;
  economicInputs?: StrategyBuilderEconomicInputEvidence[] | null;
  /** Why the candidate could not be evaluated. */
  error?: string | null;
}

/** Returned with 200 when the scan ran and with 400, in the same shape, when it was refused. */
export interface StrategyBuilderSignalScanResponse {
  validation: StrategyBuilderValidation;
  asOf?: string | null;
  /** Signalling first, then blocked, in a trade, quiet and failed. */
  rows?: StrategyBuilderSignalScanRow[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

export interface StrategyBuilderPair {
  a: string;
  b: string;
}

export interface StrategyBuilderPairStatisticsRequest {
  from: string;
  to: string;
  pairs?: StrategyBuilderPair[];
  /** Symbols to form every unordered pair from, when no pairs are listed. */
  symbols?: string[];
  /** Trading days each statistic looks back over; 3 to 5000. */
  window: number;
  /** The spread, written with instruments `A` and `B`. */
  spreadExpression: string;
  /** Count only days both instruments traded. */
  requireFreshPrices: boolean;
}

export interface StrategyBuilderPairStatisticsRow {
  a: string;
  b: string;
  lastDate?: string | null;
  observations: number;
  /** Share of the window's days on which both printed volume. */
  bothTradedShare?: number | null;
  spread?: number | null;
  spreadMean?: number | null;
  spreadStdev?: number | null;
  spreadZ?: number | null;
  /** Mean-reversion half-life in trading days; null when the spread is not mean-reverting. */
  halfLifeDays?: number | null;
  returnCorrelation?: number | null;
  medianDollarVolumeA?: number | null;
  medianDollarVolumeB?: number | null;
  error?: string | null;
}

/** Returned with 200 when it ran and with 400 (carrying only `error`) when it was refused. */
export interface StrategyBuilderPairStatisticsResponse {
  /** Fastest mean reversion first; pairs without a half-life after those. */
  rows?: StrategyBuilderPairStatisticsRow[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

// --- Saved scans (`/saved-scans`) ---

export interface StrategyBuilderSaveScanRequest {
  name?: string;
  /** Its `asOf` is not kept: a saved scan is run as of a date given each time. */
  scan: StrategyBuilderSignalScanRequest;
}

/** One rule signalling (entered or blocked) for one candidate. */
export interface StrategyBuilderScanSignal {
  label: string;
  rule: string;
  state: StrategyBuilderSignalState;
  reason?: string | null;
}

export interface StrategyBuilderScanRunRecord {
  ranAt: string;
  /** yyyy-MM-dd */
  asOf: string;
  signals: StrategyBuilderScanSignal[];
}

export interface StrategyBuilderSavedScan {
  scanId: string;
  name: string;
  savedAt: string;
  savedBy: string;
  scan: StrategyBuilderSignalScanRequest;
  /** Null until it has been run. */
  lastRun?: StrategyBuilderScanRunRecord | null;
}

/** What running a saved scan returned, against its previous run. */
export interface StrategyBuilderSavedScanRun {
  saved: StrategyBuilderSavedScan;
  result: StrategyBuilderSignalScanResponse;
  /** Signals present now that were not at the previous run; every signal on a first run. */
  newSignals: StrategyBuilderScanSignal[];
  /** Signals present at the previous run that are gone. */
  endedSignals: StrategyBuilderScanSignal[];
  hadPreviousRun: boolean;
}

// --- Retained research: thesis, evidence per revision, re-runs and the readiness review ---

/** Why a strategy is expected to work, written down before the research is read. */
export interface StrategyBuilderThesis {
  rationale: string;
  expectedEdge: string;
  /** The result that would mean the idea is wrong and should be dropped. */
  falsificationCriterion: string;
  benchmark?: string | null;
  horizon?: string | null;
}

export interface StrategyBuilderThesisRevision {
  /** 1 for the first thesis recorded; earlier versions are kept. */
  sequence: number;
  thesis: StrategyBuilderThesis;
  recordedAt: string;
  recordedBy: string;
  definitionRevision?: string | null;
}

export type StrategyBuilderEvidenceKind = "Backtest" | "WalkForward" | "CostSensitivity" | "Sweep" | "SourceAgreement";

/** Window, capital and costs of retained research. It never carries a definition: the saved one is used. */
export type StrategyBuilderEvidenceAssumptions = Omit<StrategyBuilderBacktestRequest, "definition"> & { definition?: null };

export interface StrategyBuilderBacktestEvidence {
  summary: StrategyBuilderBacktestSummary;
  baseline?: StrategyBuilderBacktestSummary | null;
  attribution?: StrategyBuilderAttribution | null;
  tradeStatistics?: StrategyBuilderTradeStatistics | null;
  dataQualityWarnings: string[];
  /** Hash of the daily equity and fills; equal only when a re-run produced the same result. */
  outcomeFingerprint: string;
}

export interface StrategyBuilderWalkForwardEvidence {
  diagnostics?: StrategyBuilderWalkForwardDiagnostics | null;
  trainingDays: number;
  testDays: number;
  stepDays: number;
  anchoredTraining: boolean;
  objective: StrategyBuilderObjective;
  parameters: StrategyBuilderParameterRange[];
  windows: number;
  windowsScored: number;
  outOfSampleNetPnl?: number | null;
  outOfSampleRuleContribution?: number | null;
  outOfSampleClosedTrades: number;
  outOfSampleWinRate?: number | null;
  meanTrainObjective?: number | null;
  meanTestObjective?: number | null;
}

export interface StrategyBuilderCostLevel {
  slippageBasisPoints: number;
  ruleContribution?: number | null;
  netPnl?: number | null;
}

export interface StrategyBuilderCostEvidence {
  levels: StrategyBuilderCostLevel[];
  /** Null when the rules' contribution does not cross zero within the levels tested. */
  breakevenSlippageBasisPoints?: number | null;
}

export interface StrategyBuilderSweepEvidence {
  objective: StrategyBuilderObjective;
  parameters: StrategyBuilderParameterRange[];
  runs: number;
  runsFailed: number;
  priorTrials: number;
  selectedParameters?: Record<string, number> | null;
  selectedObjective?: number | null;
  selection?: StrategyBuilderSelectionEvidence | null;
  worstRetention?: number | null;
}

/** One source's run in a retained source comparison. Figures are null unless the run happened. */
export interface StrategyBuilderSourceRunEvidence {
  source: string;
  status: StrategyBuilderProviderRunStatus;
  netPnl?: number | null;
  totalReturn?: number | null;
  entries?: number | null;
  closedTrades?: number | null;
  /** Null when no rules-off baseline was run. */
  ruleContribution?: number | null;
}

/** Two sources' runs set against each other. Differences are the second less the first; day counts are summed over the instruments. */
export interface StrategyBuilderSourcePairEvidence {
  impact?: StrategyBuilderProviderImpact | null;
  first: string;
  second: string;
  agreement: StrategyBuilderProviderAgreement;
  sharedEntries: number;
  onlyInFirst: number;
  onlyInSecond: number;
  exitDifferences: number;
  netPnlDifference: number;
  totalReturnDifference: number;
  netPnlSignDiffers: boolean;
  /** Null when either run has no baseline. */
  ruleContributionSignDiffers?: boolean | null;
  sharedDays: number;
  disputedDays: number;
  daysOnlyInFirst: number;
  daysOnlyInSecond: number;
  /** Null when the two sources share no day. */
  largestDifferenceBasisPoints?: number | null;
}

/** What a retained source comparison found: counts and signs, without the per-trade and per-instrument lists. */
export interface StrategyBuilderSourceEvidence {
  datasetIdentity?: string | null;
  priceToleranceBasisPoints: number;
  /** One row per source. Fewer than two that ran means there was nothing to compare. */
  sources: StrategyBuilderSourceRunEvidence[];
  comparisons: StrategyBuilderSourcePairEvidence[];
  /** Every stored source, compared or not. A stored source missing from `sources` was left out. */
  storedSources?: string[] | null;
}

/** Research the server ran on a saved definition and kept. Written once and never changed. */
export interface StrategyBuilderEvidenceRecord {
  evidenceId: string;
  definitionId: string;
  /** Content hash of the definition evaluated. */
  definitionRevision: string;
  economicFingerprint: string;
  kind: StrategyBuilderEvidenceKind;
  recordedAt: string;
  recordedBy: string;
  assumptions: StrategyBuilderEvidenceAssumptions;
  warnings: string[];
  /** The definition as evaluated; omitted from lists. */
  definition?: StrategyDefinition | null;
  note?: string | null;
  backtest?: StrategyBuilderBacktestEvidence | null;
  walkForward?: StrategyBuilderWalkForwardEvidence | null;
  costSensitivity?: StrategyBuilderCostEvidence | null;
  sweep?: StrategyBuilderSweepEvidence | null;
  sourceAgreement?: StrategyBuilderSourceEvidence | null;
}

export type StrategyBuilderReproductionOutcome = "Reproduced" | "Diverged" | "CouldNotRun";

/** A later re-run of a retained backtest, kept beside the evidence it checked. */
export interface StrategyBuilderReproductionCheck {
  checkId: string;
  evidenceId: string;
  checkedAt: string;
  checkedBy: string;
  outcome: StrategyBuilderReproductionOutcome;
  detail: string;
  recordedNetPnl?: number | null;
  observedNetPnl?: number | null;
  recordedFillCount?: number | null;
  observedFillCount?: number | null;
}

export type StrategyBuilderEvidenceApplicability = "Current" | "LabelOnlyDifference" | "Superseded" | "DefinitionMissing";

export interface StrategyBuilderEvidenceEntry {
  record: StrategyBuilderEvidenceRecord;
  applicability: StrategyBuilderEvidenceApplicability;
  latestCheck?: StrategyBuilderReproductionCheck | null;
  /** The last re-run that completed and compared results; a later failed attempt does not replace it. */
  latestConclusiveCheck?: StrategyBuilderReproductionCheck | null;
}

export type StrategyBuilderReadinessStatus = "Satisfied" | "Missing" | "Stale" | "ReviewRequired" | "NotApplicable";

export interface StrategyBuilderReadinessRequirement {
  id: string;
  title: string;
  /** The review is incomplete while a mandatory requirement is missing or stale. */
  mandatory: boolean;
  status: StrategyBuilderReadinessStatus;
  detail: string;
  evidenceIds: string[];
}

export type StrategyBuilderReadinessOutcome = "EvidenceComplete" | "FindingsToReview" | "EvidenceIncomplete" | "DefinitionMissing";

export interface StrategyDefinitionChange {
  area: string;
  detail: string;
  /** False when only the name, description or version label changed. */
  economic: boolean;
}

/** Whether the saved revision has the research evidence expected. It approves nothing and grants no authority to trade. */
export interface StrategyBuilderReadinessReview {
  outcome: StrategyBuilderReadinessOutcome;
  assessedAt: string;
  maxEvidenceAgeDays: number;
  requirements: StrategyBuilderReadinessRequirement[];
  supersededEvidence: number;
  supersededRevision?: string | null;
  changesSinceSupersededRevision?: StrategyDefinitionChange[] | null;
  /** Statement of what the review does not do; shown verbatim. */
  authority: string;
}

export interface StrategyBuilderResearchFile {
  definitionId: string;
  /** Null when the definition has been deleted. */
  currentRevision?: string | null;
  thesis?: StrategyBuilderThesisRevision | null;
  thesisHistory: StrategyBuilderThesisRevision[];
  /** Newest first. */
  evidence: StrategyBuilderEvidenceEntry[];
  review: StrategyBuilderReadinessReview;
  unreadableRecords: number;
}

/** Asks the server to run research on the saved definition and keep the result. */
export interface StrategyBuilderRecordEvidenceRequest {
  kind: StrategyBuilderEvidenceKind;
  /** Revision the researcher is looking at; refused when the saved definition has moved on. */
  expectedRevision: string;
  backtest: Omit<StrategyBuilderBacktestRequest, "definition">;
  parameters?: StrategyBuilderParameterRange[];
  objective?: StrategyBuilderObjective;
  priorTrials?: number;
  trainingDays?: number;
  testDays?: number;
  stepDays?: number;
  anchoredTraining?: boolean;
  slippageBasisPoints?: number[];
  note?: string;
  /** For a source comparison: how far two closes may differ before the day counts as disputed. The study's default when omitted. */
  priceToleranceBasisPoints?: number;
  /** For a source comparison: the sources to compare; every stored source when omitted. */
  sources?: string[];
}

export type StrategyBuilderEvidenceStatus = "Recorded" | "NotFound" | "RevisionConflict" | "Refused" | "LimitReached";

export interface StrategyBuilderEvidenceResult {
  status: StrategyBuilderEvidenceStatus;
  error?: string | null;
  /** On a revision conflict, the revision now saved. */
  currentRevision?: string | null;
  evidence?: StrategyBuilderEvidenceRecord | null;
  thesis?: StrategyBuilderThesisRevision | null;
  check?: StrategyBuilderReproductionCheck | null;
}

// --- Discovery: screens, comparisons and research populations ---

export type StrategyBuilderDiscoveryMetric =
  | "TotalReturn"
  | "AnnualizedVolatility"
  | "MaxDrawdown"
  | "DistanceFromHigh"
  | "MedianDollarVolume"
  | "TradedDayShare"
  | "LastClose"
  | "TrailingDividendYield"
  | "ReportedFact";
/** Shape of a reported period: fiscal year, fiscal quarter, or a balance at one date. */
export type EdgarReportingPeriod = "Annual" | "Quarterly" | "Instant";

/** Which issuer-reported EDGAR value a `ReportedFact` term reads. Nothing is converted or substituted. */
export interface StrategyBuilderDiscoveryFact {
  concept: string;
  /** Reported unit, e.g. "USD" or "USD/shares"; the threshold is in this unit. */
  unit: string;
  period?: EdgarReportingPeriod;
  taxonomy?: string;
  /** Days the latest period may have ended before the screen date; 456 annual / 200 otherwise when omitted. */
  maxPeriodAgeDays?: number | null;
}

/** The filing a reported value was read from. */
export interface StrategyBuilderDiscoveryReportedEvidence {
  cik: string;
  datasetId: string;
  form?: string | null;
  accessionNumber?: string | null;
  filedDate?: string | null;
  periodStart?: string | null;
  periodEnd: string;
  fiscalYear?: number | null;
  fiscalPeriod?: string | null;
}
export type StrategyBuilderDiscoveryPriceBasis = "AsTraded" | "Adjusted";
export type StrategyBuilderDiscoveryComparison = "AtLeast" | "AtMost" | "Between";
export type StrategyBuilderDiscoveryMissingPolicy = "Exclude" | "KeepAsUnverified";
export type StrategyBuilderDiscoveryDirection = "HigherIsBetter" | "LowerIsBetter";
export type StrategyBuilderDiscoveryStatus = "Qualifies" | "Incomplete" | "Fails" | "NoData";
export type StrategyBuilderDiscoveryOutcome = "Met" | "NotMet" | "Unknown";
export type StrategyBuilderDiscoveryIdentity = "Resolved" | "NotFound" | "Unavailable";
export type StrategyBuilderHistoricalPriceBasis = "Unknown" | "Raw" | "SplitAdjusted" | "DividendAdjusted" | "FullyAdjusted";

export interface StrategyBuilderDiscoveryCriterion {
  metric: StrategyBuilderDiscoveryMetric;
  comparison: StrategyBuilderDiscoveryComparison;
  value: number;
  upperValue?: number | null;
  /** Stored bars the metric looks back over; ignored by single-day metrics. */
  window?: number;
  /** Required for currency-denominated metrics; other currencies are not converted. */
  currency?: string | null;
  /** Required for `ReportedFact`, not allowed otherwise. */
  fact?: StrategyBuilderDiscoveryFact | null;
}

export interface StrategyBuilderDiscoveryRankTerm {
  metric: StrategyBuilderDiscoveryMetric;
  direction?: StrategyBuilderDiscoveryDirection;
  weight?: number;
  window?: number;
  currency?: string | null;
  fact?: StrategyBuilderDiscoveryFact | null;
}

export interface StrategyBuilderDiscoveryRestrictions {
  permittedCurrencies?: string[] | null;
  permittedAssetClasses?: string[] | null;
  excludedIssuers?: string[] | null;
  excludedSymbols?: string[] | null;
}

export interface StrategyBuilderDiscoveryRequest {
  symbols?: string[] | null;
  allStoredSymbols?: boolean;
  /** yyyy-MM-dd; no bar after it is read. Today on the server when omitted. */
  asOf?: string | null;
  priceBasis?: StrategyBuilderDiscoveryPriceBasis;
  barSource?: string | null;
  criteria?: StrategyBuilderDiscoveryCriterion[] | null;
  ranking?: StrategyBuilderDiscoveryRankTerm[] | null;
  missingData?: StrategyBuilderDiscoveryMissingPolicy;
  restrictions?: StrategyBuilderDiscoveryRestrictions | null;
  staleAfterDays?: number;
}

export interface StrategyBuilderDiscoveryMetricValue {
  metric: StrategyBuilderDiscoveryMetric;
  window?: number | null;
  value?: number | null;
  /** "fraction" or a currency code. */
  unit: string;
  basis?: string | null;
  unavailable?: string | null;
  fact?: StrategyBuilderDiscoveryFact | null;
  reported?: StrategyBuilderDiscoveryReportedEvidence | null;
}

export interface StrategyBuilderDiscoveryCriterionResult {
  criterion: number;
  description: string;
  outcome: StrategyBuilderDiscoveryOutcome;
  value?: number | null;
  reason?: string | null;
  /** For reported values: the filing the compared value was read from. */
  evidence?: string | null;
}

export interface StrategyBuilderDiscoveryContribution {
  description: string;
  value: number;
  percentile: number;
  weight: number;
  points: number;
}

export interface StrategyBuilderDiscoveryRank {
  position?: number | null;
  score?: number | null;
  contributions: StrategyBuilderDiscoveryContribution[];
  unranked?: string | null;
}

export interface StrategyBuilderDiscoveryDataQuality {
  firstBar?: string | null;
  lastBar?: string | null;
  bars: number;
  daysStale?: number | null;
  sources: string[];
  priceBases: StrategyBuilderHistoricalPriceBasis[];
  revisedSessions: number;
  findings: string[];
}

export interface StrategyBuilderDiscoveryRow {
  symbol: string;
  identityKey: string;
  identity: StrategyBuilderDiscoveryIdentity;
  status: StrategyBuilderDiscoveryStatus;
  shortlisted: boolean;
  metrics: StrategyBuilderDiscoveryMetricValue[];
  criteria: StrategyBuilderDiscoveryCriterionResult[];
  restrictions: string[];
  rank: StrategyBuilderDiscoveryRank;
  quality: StrategyBuilderDiscoveryDataQuality;
  securityId?: string | null;
  name?: string | null;
  assetClass?: string | null;
  currency?: string | null;
  issuer?: string | null;
}

export interface StrategyBuilderDiscoveryResponse {
  asOf: string;
  priceBasis: StrategyBuilderDiscoveryPriceBasis;
  barSource?: string | null;
  missingData: StrategyBuilderDiscoveryMissingPolicy;
  criteriaHash: string;
  rows?: StrategyBuilderDiscoveryRow[] | null;
  shortlist?: string[] | null;
  complete: boolean;
  warnings?: string[] | null;
  limitations?: string[] | null;
  error?: string | null;
}

export interface StrategyBuilderDiscoveryMembershipChange {
  identityKey: string;
  symbol: string;
  explanation: string[];
}

export type StrategyBuilderDiscoveryRunTrigger = "Manual" | "Scheduled";

/** One run, or failed attempt, in a saved screen's history. */
export interface StrategyBuilderDiscoveryRunHistoryEntry {
  ranAt: string;
  asOf: string;
  trigger: StrategyBuilderDiscoveryRunTrigger;
  criteriaHash?: string | null;
  shortlisted: number;
  complete: boolean;
  firstRun: boolean;
  entered: StrategyBuilderDiscoveryMembershipChange[];
  left: StrategyBuilderDiscoveryMembershipChange[];
  unresolved: StrategyBuilderDiscoveryMembershipChange[];
  error?: string | null;
}

export interface StrategyBuilderDiscoveryMonitor {
  tenantId: string;
  companyId: string;
  enabledBy: string;
  enabledAt: string;
}

export interface StrategyBuilderDiscoverySavedScreen {
  screenId: string;
  name: string;
  savedAt: string;
  savedBy: string;
  screen: StrategyBuilderDiscoveryRequest;
  lastRun?: { ranAt: string; asOf: string; criteriaHash: string } | null;
  monitor?: StrategyBuilderDiscoveryMonitor | null;
  history?: StrategyBuilderDiscoveryRunHistoryEntry[] | null;
  reviewedThrough?: string | null;
  reviewedBy?: string | null;
}

export interface StrategyBuilderDiscoverySavedRun {
  saved: StrategyBuilderDiscoverySavedScreen;
  result: StrategyBuilderDiscoveryResponse;
  entered: StrategyBuilderDiscoveryMembershipChange[];
  left: StrategyBuilderDiscoveryMembershipChange[];
  unresolved: StrategyBuilderDiscoveryMembershipChange[];
  hadPreviousRun: boolean;
  previousAsOf?: string | null;
}

export interface StrategyBuilderPopulationMember {
  identityKey: string;
  symbol: string;
  securityId?: string | null;
  status: StrategyBuilderDiscoveryStatus;
  rankPosition?: number | null;
  metrics: StrategyBuilderDiscoveryMetricValue[];
}

export interface StrategyBuilderPopulationMemberStability {
  identityKey: string;
  symbol: string;
  stability: StrategyBuilderDiscoveryStability;
  differences: string[];
}

/** The source cross-check kept with a population when it was frozen. */
export interface StrategyBuilderPopulationSourceCheck {
  asOf: string;
  criteriaHash: string;
  sources: string[];
  members: StrategyBuilderPopulationMemberStability[];
  warnings: string[];
}

export interface StrategyBuilderResearchPopulation {
  populationId: string;
  name: string;
  createdAt: string;
  createdBy: string;
  screen: StrategyBuilderDiscoveryRequest;
  criteriaHash: string;
  members: StrategyBuilderPopulationMember[];
  contentHash: string;
  limitations: string[];
  sourceCheck?: StrategyBuilderPopulationSourceCheck | null;
}

export interface StrategyBuilderPopulationScanRequest {
  backtest: StrategyBuilderBacktestRequest;
  objective?: StrategyBuilderObjective;
  /** Check members' as-traded history against the backtest window first and leave out those not ready, with reasons. */
  excludeNotReady?: boolean;
  /** Bars the readiness check requires before the window's first day. */
  warmupBars?: number;
}

/** Whether a population member's stored history can support research over a window. */
export type StrategyBuilderReadinessVerdict = "Ready" | "Limited" | "NotReady";
export type StrategyBuilderReadinessEffect = "Note" | "Limits" | "Blocks";

export interface StrategyBuilderPopulationReadinessRequest {
  from: string;
  to: string;
  warmupBars?: number;
  priceBasis?: StrategyBuilderDiscoveryPriceBasis;
  barSource?: string | null;
  edgeToleranceDays?: number;
  minSessionCoverage?: number;
  maxGapDays?: number;
}

export interface StrategyBuilderReadinessFinding {
  code: string;
  effect: StrategyBuilderReadinessEffect;
  detail: string;
}

export interface StrategyBuilderPopulationMemberReadiness {
  identityKey: string;
  symbol: string;
  securityId?: string | null;
  verdict: StrategyBuilderReadinessVerdict;
  findings: StrategyBuilderReadinessFinding[];
  firstBar?: string | null;
  lastBar?: string | null;
  barsInWindow: number;
  warmupBarsAvailable: number;
  sessionCoverage?: number | null;
  longestGapDays?: number | null;
  sources: string[];
  priceBases: StrategyBuilderHistoricalPriceBasis[];
}

export interface StrategyBuilderPopulationReadinessResponse {
  populationId: string;
  contentHash: string;
  request: StrategyBuilderPopulationReadinessRequest;
  referenceSessions: number;
  members?: StrategyBuilderPopulationMemberReadiness[] | null;
  ready: number;
  limited: number;
  notReady: number;
  complete: boolean;
  warnings?: string[] | null;
  limitations?: string[] | null;
  error?: string | null;
}

export interface StrategyBuilderPopulationScanResponse {
  populationId: string;
  contentHash: string;
  scan: StrategyBuilderUniverseScanResponse;
  excluded: { identityKey: string; symbol: string; reason: string }[];
}

export interface StrategyBuilderDiscoveryCompareRequest {
  symbols: string[];
  asOf?: string | null;
  window?: number;
  priceBasis?: StrategyBuilderDiscoveryPriceBasis;
  barSource?: string | null;
}

export interface StrategyBuilderDiscoveryCompareSeries {
  symbol: string;
  identityKey: string;
  currency?: string | null;
  growth?: number[] | null;
  metrics: StrategyBuilderDiscoveryMetricValue[];
  quality: StrategyBuilderDiscoveryDataQuality;
  error?: string | null;
}

export interface StrategyBuilderDiscoveryCompareResponse {
  dates?: string[] | null;
  series?: StrategyBuilderDiscoveryCompareSeries[] | null;
  warnings?: string[] | null;
  error?: string | null;
}

export type StrategyBuilderDiscoveryStability =
  | "ShortlistedUnderEverySource"
  | "ShortlistedUnderNoSource"
  | "DependsOnSource"
  | "OneSourceOnly"
  | "NotCovered";

/** Screens once per stored source to see whether the shortlist depends on the provider read. */
export interface StrategyBuilderDiscoveryStabilityRequest {
  screen: StrategyBuilderDiscoveryRequest;
  /** Two to four sources; every source storing the candidates' bars when omitted. */
  sources?: string[] | null;
}

export interface StrategyBuilderDiscoverySourceStanding {
  source: string;
  covered: boolean;
  status: StrategyBuilderDiscoveryRow["status"];
  shortlisted: boolean;
  rankPosition?: number | null;
}

export interface StrategyBuilderDiscoveryStabilityRow {
  symbol: string;
  identityKey: string;
  stability: StrategyBuilderDiscoveryStability;
  standings: StrategyBuilderDiscoverySourceStanding[];
  differences: string[];
}

export interface StrategyBuilderDiscoveryStabilityResponse {
  asOf: string;
  criteriaHash: string;
  sources: string[];
  rows?: StrategyBuilderDiscoveryStabilityRow[] | null;
  stableShortlist?: string[] | null;
  complete: boolean;
  warnings?: string[] | null;
  error?: string | null;
}

export type StrategyBuilderDiscoveryHoldingMatch = "NotHeld" | "SameSecurity" | "TickerOnly";

/** Relates screened candidates to current holdings; informational only. */
export interface StrategyBuilderDiscoveryPortfolioRequest {
  symbols: string[];
  asOf?: string | null;
  /** Share of gross exposure (0 to 1) at or above which a candidate's issuer is flagged. */
  maxIssuerShare?: number | null;
  flagHeldPositions?: boolean;
}

export interface StrategyBuilderDiscoveryPortfolioRow {
  symbol: string;
  identityKey: string;
  issuer?: string | null;
  match: StrategyBuilderDiscoveryHoldingMatch;
  heldNetQuantity: number;
  heldGrossExposure?: number | null;
  heldShareOfGross?: number | null;
  issuerGrossExposure?: number | null;
  issuerShareOfGross?: number | null;
  issuerHoldings: string[];
  flags: string[];
  notes: string[];
}

export interface StrategyBuilderDiscoveryPortfolioResponse {
  holdingsReadAt: string;
  grossExposure?: number | null;
  exposureCurrency?: string | null;
  holdingsRead: number;
  rows?: StrategyBuilderDiscoveryPortfolioRow[] | null;
  limitations?: string[] | null;
  error?: string | null;
}
