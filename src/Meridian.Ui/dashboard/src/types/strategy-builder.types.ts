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
 * plus any cash events supplied. `CashEventsOnly`: unadjusted prices with only the request's cash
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

/** Returned with 200 when the run happened and with 400, in the same shape, when it did not. */
export interface StrategyBuilderBacktestResponse {
  validation: StrategyBuilderValidation;
  summary?: StrategyBuilderBacktestSummary | null;
  equity?: StrategyBuilderEquityPoint[] | null;
  fills?: StrategyBuilderFill[] | null;
  journal?: StrategyBuilderJournalDay[] | null;
  seriesNames?: string[] | null;
  warnings?: string[] | null;
  error?: string | null;
}
