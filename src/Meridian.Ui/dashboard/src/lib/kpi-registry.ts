import { hasTradingOrders } from "./trading-book-availability";
import { describeLiveHoldingsSource } from "@/lib/position-source";
import { isFinancialValue } from "@/lib/financial-value";
import { formatFinancialValue } from "@/lib/financial-value-format";
import type {
  AccountingWorkspaceResponse,
  DataWorkspaceResponse,
  FinancialRecordExplorerDto,
  MetricSnapshot,
  PortfolioWorkspaceResponse,
  StrategyWorkspaceResponse,
  SystemOverviewResponse,
  TradingWorkspaceResponse,
  WorkstationFinancialValueDto
} from "@/types";
import type { WorkstationCrossScreenCounts } from "@/types/cross-screen-counts";
import { countOpenOrders, countOpenBreaks, formatProviderHealth, selectSharedProviderHealth } from "@/lib/cross-screen-counts";

/** Read models are inputs, never competing fallbacks for the same figure. */
export interface KpiReadModels {
  portfolio?: PortfolioWorkspaceResponse | null;
  portfolioExplorer?: FinancialRecordExplorerDto | null;
  trading?: TradingWorkspaceResponse | null;
  overview?: SystemOverviewResponse | null;
  strategy?: StrategyWorkspaceResponse | null;
  data?: DataWorkspaceResponse | null;
  accounting?: AccountingWorkspaceResponse | null;
  crossScreenCounts?: WorkstationCrossScreenCounts | null;
}

export type KpiScope = Readonly<Record<string, string | null | undefined>>;
export type KpiStatus = "available" | "empty" | "unavailable";
type Owner = keyof KpiReadModels;
type Tone = MetricSnapshot["tone"];

interface ComputedKpi {
  value: string;
  delta: string;
  tone: Tone;
  status: KpiStatus;
  raw: string | number | null;
  currency: string | null;
  evidence?: Partial<MetricSnapshot>;
}

export interface KpiDefinition {
  readonly label: string;
  readonly owner: Owner;
  readonly computation: string;
  readonly scopeDimensions: readonly string[];
  readonly currencyRule: string;
  readonly compute: (models: KpiReadModels) => ComputedKpi;
}

const unavailable = (reason = "Source data unavailable"): ComputedKpi => ({
  value: "Unavailable", delta: reason, tone: "warning", status: "unavailable", raw: null, currency: null
});
const scalar = (value: string | number, tone: Tone = "default", delta = ""): ComputedKpi => ({
  value: String(value), delta, tone, status: "available", raw: value, currency: null
});

export interface Money { units: bigint; scale: number; currency: string }
const symbolCurrencies: Record<string, string> = { "$": "USD", "€": "EUR", "£": "GBP" };
const currencySymbols: Record<string, string> = { USD: "$", EUR: "€", GBP: "£" };

/** The workstation's dollar-formatted API contract denotes USD. Bare numbers do not. */
export function parseKpiMoney(value: string): Money | null {
  let text = value?.trim().replace(/−/g, "-");
  if (!text) return null;
  const parentheses = text.startsWith("(") && text.endsWith(")");
  if (parentheses) text = text.slice(1, -1).trim();
  const match = /^([+-]?)\s*(USD|EUR|GBP|CAD|AUD|CHF|JPY|NZD|HKD|SGD|CNY|SEK|NOK|DKK|INR|BRL|ZAR|\$|€|£)\s*([+-]?)\s*((?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{1,18})?)$/.exec(text);
  if (!match || (match[1] && match[3]) || (parentheses && (match[1] || match[3]))) return null;
  const currency = symbolCurrencies[match[2]] ?? match[2];
  const [whole, fraction = ""] = match[4].replace(/,/g, "").split(".");
  const negative = parentheses || (match[1] || match[3]) === "-";
  return { units: BigInt(`${whole}${fraction}`) * (negative ? -1n : 1n), scale: fraction.length, currency };
}

export function positionMoney(value: string, suppliedCurrency?: string | null): Money | null {
  const currency = suppliedCurrency?.trim().toUpperCase();
  if (!currency) return parseKpiMoney(value);
  if (!/^[A-Z]{3}$/.test(currency)) return null;
  const parsed = parseKpiMoney(value);
  if (!parsed) return parseKpiMoney(`${currency} ${value}`);
  // A producer's explicit ISO denomination outranks the generic dollar display convention.
  // An explicitly conflicting code (or an unambiguous euro/pound symbol) remains invalid.
  const genericDollar = /^[()+\-\s]*\$/.test(value.trim());
  if (parsed.currency !== currency && !genericDollar) return null;
  return { ...parsed, currency };
}

export function decimalText({ units, scale }: Pick<Money, "units" | "scale">): string {
  const negative = units < 0n;
  const digits = (negative ? -units : units).toString().padStart(scale + 1, "0");
  const whole = scale ? digits.slice(0, -scale) : digits;
  const fraction = scale ? digits.slice(-scale).replace(/0+$/, "") : "";
  return `${negative ? "-" : ""}${whole}${fraction ? `.${fraction}` : ""}`;
}

/** One display format for every holdings amount: headline totals and per-holding values alike. */
export function formatKpiMoney(money: Money, signed = false, alwaysCents = false): string {
  const decimal = decimalText(money);
  const negative = decimal.startsWith("-");
  const [whole, fraction] = decimal.replace(/^-/, "").split(".");
  const amount = `${whole.replace(/\B(?=(\d{3})+(?!\d))/g, ",")}${fraction || alwaysCents ? `.${(fraction ?? "").padEnd(2, "0")}` : ""}`;
  const prefix = currencySymbols[money.currency] ?? `${money.currency} `;
  return `${negative ? "-" : signed ? "+" : ""}${prefix}${amount}`;
}

// The host owns both the amount and its population. In particular a holdings row may
// have retained P&L but no usable mark. Never reconstruct one metric from the other.
function portfolioAmount(
  models: KpiReadModels, id: string, acceptedBases: readonly string[], signed = false
): ComputedKpi {
  const portfolio = models.portfolio;
  if (!Array.isArray(portfolio?.positions)) return unavailable("Portfolio unavailable");
  const cards = portfolio.metrics?.filter(card => card.id === id) ?? [];
  const card = cards.length === 1 ? cards[0] : null;
  return financialAmount(card, acceptedBases, signed);
}

/**
 * A zero amount over a book the host confirmed holds nothing. The figure says so instead of
 * printing a zero whose currency no holding could supply. An unknown count, or a missing amount,
 * never reaches this: both stay unavailable.
 */
function isEmptyBookAmount(value: WorkstationFinancialValueDto): boolean {
  if (value.availability !== "Complete" || value.totalCount !== 0 || /[1-9]/.test(value.exactValue ?? "")) return false;
  // Net P&L also carries realized results, so a zero with a known currency is still a figure.
  return value.basis !== "RealizedPlusUnrealizedPnl" || !value.currency;
}

const financialBasisLabels: Record<string, string> = {
  GrossMarketValue: "Gross market value", GrossExposure: "Gross exposure", BookValue: "Book value",
  MarkedPnl: "Marked P&L", MarkedAndRetainedPnl: "Marked and retained P&L", UnrealizedPnl: "Unrealized P&L",
  RealizedPlusUnrealizedPnl: "Realized and unrealized P&L", Cash: "Cash"
};

function financialAmount(card: MetricSnapshot | null, acceptedBases: readonly string[], signed: boolean): ComputedKpi {
  const value = card?.financialValue;
  if (!card || !isFinancialValue(value) || !value.basis || !acceptedBases.includes(value.basis)) {
    return unavailable("Exact portfolio value unavailable");
  }
  if (value.exactValue == null) return unavailable(value.unavailableReason || "Awaiting valuation");
  if (isEmptyBookAmount(value)) {
    return {
      value: "No positions", delta: "", tone: "default", status: "available", raw: value.exactValue, currency: value.currency ?? null,
      evidence: { ...card, basis: financialBasisLabels[value.basis], asOf: value.observedAtUtc }
    };
  }
  const { coveredCount, totalCount } = value;
  const coverage = coveredCount != null && totalCount != null && coveredCount < totalCount;
  const stale = value.availability === "Stale";
  const delta = [
    coverage ? `${coveredCount} of ${totalCount} holdings valued` : "",
    stale ? value.observedAtUtc ? `Stale · observed ${value.observedAtUtc}` : "Stale · observation time unavailable" : ""
  ].filter(Boolean).join(" · ");
  const negative = value.exactValue.startsWith("-") && /[1-9]/.test(value.exactValue);
  return {
    value: formatFinancialValue(value, "money", { signed, separateCaption: true }),
    raw: value.exactValue, currency: value.currency ?? null, delta, status: "available",
    tone: stale || coverage || !value.currency ? "warning" : signed ? negative ? "danger" : "success" : "default",
    evidence: {
      ...card, basis: financialBasisLabels[value.basis], asOf: value.observedAtUtc,
      freshness: stale ? "stale" : coverage || !value.observedAtUtc ? "unverified" : card.freshness
    }
  };
}

function portfolioCount({ portfolio }: KpiReadModels): ComputedKpi {
  if (!Array.isArray(portfolio?.positions)) return unavailable("Portfolio unavailable");
  const counts = portfolio.metrics?.filter(card => card.id === "portfolio-open-positions") ?? [];
  const count = counts[0]?.financialValue;
  // Older verified reads supply rows only. An explicit unavailable population takes
  // priority over an empty array, which is also how a denied book is transported.
  if (counts.length && (counts.length !== 1 || !isFinancialValue(count) || count.basis !== "PositionCount" ||
      count.availability !== "Complete" || count.exactValue !== String(portfolio.positions.length))) {
    return unavailable("Position count unavailable");
  }
  return scalar(portfolio.positions.length, portfolio.positions.length ? "success" : "default", describeLiveHoldingsSource(portfolio.fundAccountId).label);
}

function sourceMetric(owner: "trading" | "strategy" | "data" | "accounting" | "portfolio", label: string, aliases: readonly string[], currency: boolean | "compact-usd" = false): KpiDefinition {
  return {
    label, owner,
    computation: `Read the owner's metric ${aliases.join(" / ")} without page-local recalculation.`,
    scopeDimensions: ["source", "account"],
    currencyRule: currency === "compact-usd" ? "Owner supplies a rounded compact USD estimate ($, k, M); retain its display and USD denomination without treating it as an exact amount." : currency ? "Preserve the owner's explicit denomination and display; never convert or infer a bare amount." : "Not a monetary figure.",
    compute: (models) => {
      const metrics = models[owner]?.metrics;
      if (!metrics) return unavailable();
      if (owner === "trading" && aliases.includes("fills") && !hasTradingOrders(models.trading)) {
        return unavailable("Recent fills unavailable");
      }
      const matches = metrics.filter((metric) => aliases.includes(metric.id));
      if (matches.length === 0) return unavailable("Figure not supplied by its source data");
      if (owner === "trading" && currency === true && matches.some(metric => metric.financialValue != null)) {
        const basis = aliases[0] === "trading-net-pnl" ? "RealizedPlusUnrealizedPnl"
          : aliases[0] === "trading-cash" ? "Cash" : "BookValue";
        return financialAmount(matches.length === 1 ? matches[0] : null, [basis], basis === "RealizedPlusUnrealizedPnl");
      }
      if (new Set(matches.map((metric) => metric.value)).size > 1) return unavailable("Conflicting values in its source data");
      const metric = matches[0];
      if (!metric.value?.trim() || ["—", "Unavailable"].includes(metric.value.trim())) return unavailable(metric.delta || "Value not supplied");
      const money = currency === true ? parseKpiMoney(metric.value) : null;
      if (currency === true && !money) return unavailable("Currency or value not supplied");
      if (currency === "compact-usd" && !/^\$\d+(?:\.\d+)?[kM]?$/.test(metric.value.trim())) return unavailable("Compact USD estimate not supplied");
      return { value: metric.value, delta: metric.delta, tone: metric.tone, status: "available", raw: money ? decimalText(money) : metric.value, currency: currency === "compact-usd" ? "USD" : money?.currency ?? null, evidence: metric };
    }
  };
}

function retainedSummary(label: string, aliases: readonly string[], currency = false): KpiDefinition {
  return {
    label, owner: "portfolioExplorer", computation: `Read retained explorer summary ${aliases.join(" / ")}; never substitute live holdings.`,
    scopeDimensions: ["source", "account", "run", "asOf", "recordSource"],
    currencyRule: currency ? "Retain the summary's explicit currency; market value is not exposure." : "Not a monetary figure.",
    compute: ({ portfolioExplorer }) => {
      if (!portfolioExplorer) return unavailable();
      if (portfolioExplorer.isBlocked) return unavailable(portfolioExplorer.blockedReason || "Retained records blocked");
      if (retainedScopeFields.some((names) => readRetainedScopeField(portfolioExplorer, names).ambiguous)) return unavailable("Retained source scope is ambiguous");
      const summary = portfolioExplorer.summaryItems.filter((item) => aliases.includes(item.label.trim().toLowerCase()));
      if (summary.length !== 1) return unavailable("Retained summary unavailable or ambiguous");
      const item = summary[0];
      const money = currency ? parseKpiMoney(item.value) : null;
      if (currency && !money) return unavailable("Retained currency or value not supplied");
      return { ...scalar(item.value, "default", "Retained run records"), raw: money ? decimalText(money) : item.value, currency: money?.currency ?? null };
    }
  };
}

const holdingDimensions = ["source", "account"] as const;
const holdingCurrencyRule = "Use the currency and valuation coverage supplied for this exact amount. Never infer USD or convert currencies.";

function crossScreenProviders(models: KpiReadModels): ComputedKpi {
  const providers = selectSharedProviderHealth(models.crossScreenCounts, models.data?.providers);
  if (!providers) return unavailable("Provider health count unavailable");
  return scalar(formatProviderHealth(providers), providers.total > 0 && providers.healthy === providers.total ? "success" : "warning");
}

const providerDefinition: KpiDefinition = {
  label: "Providers healthy", owner: "crossScreenCounts",
  computation: "Healthy providers out of every listed provider, from the shared cross-screen count; use the Data provider list only when the shared count is absent. Never use separately counted overview cards.",
  scopeDimensions: holdingDimensions, currencyRule: "Not a monetary figure.", compute: crossScreenProviders
};

const dataProviderDefinition: KpiDefinition = {
  ...providerDefinition,
  computation: "The same figure as Today and Settings: healthy providers out of every provider in use, from the shared cross-screen count. The loaded Data list is counted only when the shared count is withheld (no provider permission), and then covers only the providers visible to the viewer."
};

function crossScreenOpenOrders(models: KpiReadModels): ComputedKpi {
  const orders = hasTradingOrders(models.trading) ? models.trading?.openOrders : null;
  const count = countOpenOrders(orders) ?? models.crossScreenCounts?.openOrders?.count;
  if (count == null) return unavailable("Open-order count unavailable");
  const evidence = orders ? models.trading?.metrics?.find((metric) => ["orders", "open-orders", "trading-open-orders"].includes(metric.id)) : undefined;
  return { ...scalar(count), evidence };
}

function crossScreenOpenBreaks(models: KpiReadModels): ComputedKpi {
  const count = models.accounting?.workspace?.openBreaks ?? countOpenBreaks(models.accounting?.breakQueue) ?? models.crossScreenCounts?.openBreaks?.count;
  if (count == null) return unavailable("Open-break count unavailable");
  const caption = models.accounting?.metrics?.find((metric) => metric.id === "open-breaks" || metric.id === "breaks");
  // The producer's history travels with the figure only when it ends on the same count shown here;
  // the count may come from another source, and a line ending elsewhere would contradict it.
  const lastHistoryValue = caption?.history?.at(-1)?.value;
  const history = lastHistoryValue === count ? { history: caption?.history, historyBasis: caption?.historyBasis } : {};
  return {
    ...scalar(count, count === 0 ? "success" : "warning", caption?.delta ?? ""),
    evidence: { baseline: caption?.baseline, comparisonPeriod: caption?.comparisonPeriod, ...history }
  };
}

export const KPI_REGISTRY = {
  "portfolio.total-exposure": {
    label: "Total exposure", owner: "portfolio", computation: "Read gross exposure and the count of priced holdings from Portfolio.",
    scopeDimensions: holdingDimensions, currencyRule: holdingCurrencyRule, compute: (models: KpiReadModels) => portfolioAmount(models, "portfolio-total-exposure", ["GrossMarketValue", "GrossExposure"])
  },
  "portfolio.unrealized-pnl": {
    label: "Unrealized P&L", owner: "portfolio", computation: "Read signed unrealized P&L and its independent coverage from Portfolio.",
    scopeDimensions: holdingDimensions, currencyRule: holdingCurrencyRule, compute: (models: KpiReadModels) => portfolioAmount(models, "portfolio-unrealized-pnl", ["MarkedPnl", "MarkedAndRetainedPnl", "UnrealizedPnl"], true)
  },
  "portfolio.open-positions": {
    label: "Open positions", owner: "portfolio", computation: "Count the positions supplied by the live Portfolio read model; never use the system overview count.",
    scopeDimensions: holdingDimensions, currencyRule: "Not a monetary figure.",
    compute: portfolioCount
  },
  "portfolio.cash": {
    label: "Cash", owner: "portfolio", computation: "Read the cash balance for the same portfolio.",
    scopeDimensions: holdingDimensions, currencyRule: holdingCurrencyRule,
    compute: (models: KpiReadModels) => portfolioAmount(models, "portfolio-cash", ["Cash"])
  },
  "portfolio.retained-market-value": retainedSummary("Market value", ["market value"], true),
  "portfolio.retained-records": retainedSummary("Retained positions", ["positions", "position records"]),
  "trading.net-pnl": sourceMetric("trading", "Net P&L", ["trading-net-pnl", "pnl"], true),
  "trading.open-orders": {
    label: "Open orders", owner: "crossScreenCounts", computation: "Open orders counted once by the shared cross-screen definition: count the Trading open-order list when loaded, otherwise read the shared server count.",
    scopeDimensions: holdingDimensions, currencyRule: "Not a monetary figure.", compute: crossScreenOpenOrders
  },
  "trading.cash": sourceMetric("trading", "Cash", ["trading-cash"], true),
  "trading.portfolio-value": sourceMetric("trading", "Portfolio value", ["trading-portfolio-value"], true),
  "trading.fills": sourceMetric("trading", "Fills", ["fills"]),
  "trading.risk": sourceMetric("trading", "Risk", ["risk"]),
  "strategy.active-runs": {
    ...sourceMetric("strategy", "Active recent runs", ["active-runs"]),
    computation: "Read active-runs from the Strategy workspace's recent retained run population (currently up to six records), not the system-wide active-run count."
  },
  "strategy.queued-runs": sourceMetric("strategy", "Queued promotions", ["queued-runs"]),
  "strategy.queued": sourceMetric("strategy", "Queued", ["queued"]),
  "strategy.review-runs": sourceMetric("strategy", "Needs review", ["review-runs", "review"]),
  "strategy.winning-runs": sourceMetric("strategy", "Positive P&L", ["winning-runs"]),
  "strategy.promotions": sourceMetric("strategy", "Promotions", ["promotions"]),
  "data.providers-healthy": dataProviderDefinition,
  "data.backfills-running": sourceMetric("data", "Backfills running", ["backfills-running", "backfills"]),
  "data.ops-review": sourceMetric("data", "Needs review", ["ops-review", "review"]),
  "data.kernel-critical-jumps": sourceMetric("data", "Kernel jump alerts", ["kernel-critical-jumps"]),
  "data.replacement-cost": sourceMetric("data", "Est. replacement cost", ["data-replacement-cost"], "compact-usd"),
  "accounting.open-breaks": {
    label: "Open breaks", owner: "crossScreenCounts", computation: "Use the Accounting server's open-break total before its possibly withheld case rows; otherwise read the shared server count. All sources use the unresolved, undismissed and unsigned-off break definition.",
    scopeDimensions: holdingDimensions, currencyRule: "Not a monetary figure.", compute: crossScreenOpenBreaks
  },
  "accounting.timing-drift": sourceMetric("accounting", "Timing drift", ["timing-drift", "drift"]),
  "accounting.security-gaps": sourceMetric("accounting", "Security gaps", ["security-gaps", "coverage"]),
  "accounting.audit-ready": sourceMetric("accounting", "Audit ready", ["audit-ready", "audit"]),
  "accounting.kernel-critical-jumps": sourceMetric("accounting", "Kernel jump alerts", ["kernel-critical-jumps"]),
  "system.providers-online": providerDefinition,
  "system.active-runs": {
    label: "Active runs", owner: "overview", computation: "Read the system overview's activeRuns; this is the system population, not the Strategy workspace's retained runs.",
    scopeDimensions: ["source", "account"], currencyRule: "Not a monetary figure.",
    compute: ({ overview }: KpiReadModels) => !overview ? unavailable()
      : overview.activeRuns == null ? unavailable("The host does not report this count") : scalar(overview.activeRuns)
  },
  "system.storage-health": {
    label: "Storage health", owner: "overview", computation: "Read storageHealth from system overview.",
    scopeDimensions: ["source", "account"], currencyRule: "Not a monetary figure.",
    compute: ({ overview }: KpiReadModels) => overview ? scalar(overview.storageHealth, overview.storageHealth === "Healthy" ? "success" : overview.storageHealth === "Critical" ? "danger" : "warning") : unavailable()
  }
} as const satisfies Record<string, KpiDefinition>;

export type KpiId = keyof typeof KPI_REGISTRY;
export interface ResolvedKpi extends MetricSnapshot {
  id: KpiId;
  /** What the figure counts, stated identically wherever it appears. */
  population: string;
  /** What a change in the figure is measured against, or null when the figure carries no change. */
  comparisonBasis: string | null;
  scope: string;
  canonicalValue: string;
  status: KpiStatus;
  currency: string | null;
}

/**
 * The fixed population and comparison basis of every registered figure. The shared read model
 * serves the same catalog (`GET /api/workstation/kpi-definitions`, WorkstationKpiDefinitions.cs) so
 * the desktop workstation states figures identically; `kpi-definitions.snapshot.json` pins the two.
 */
export const KPI_DEFINITIONS: Readonly<Record<KpiId, { population: string; comparisonBasis: string | null }>> = {
  "portfolio.total-exposure": { population: "Live holdings · all accounts", comparisonBasis: null },
  "portfolio.unrealized-pnl": { population: "Live holdings · all accounts", comparisonBasis: null },
  "portfolio.open-positions": { population: "Live holdings · all accounts", comparisonBasis: null },
  "portfolio.cash": { population: "Live holdings · all accounts", comparisonBasis: null },
  "portfolio.retained-market-value": { population: "Retained run records", comparisonBasis: null },
  "portfolio.retained-records": { population: "Retained run records", comparisonBasis: null },
  "trading.net-pnl": { population: "Brokerage session · selected account", comparisonBasis: "Session open" },
  "trading.open-orders": { population: "Open orders · selected account", comparisonBasis: null },
  "trading.cash": { population: "Brokerage session · selected account", comparisonBasis: null },
  "trading.portfolio-value": { population: "Brokerage session · selected account", comparisonBasis: null },
  "trading.fills": { population: "Brokerage session · selected account", comparisonBasis: null },
  "trading.risk": { population: "Brokerage session · selected account", comparisonBasis: null },
  "strategy.active-runs": { population: "Recent strategy runs", comparisonBasis: null },
  "strategy.queued-runs": { population: "Recent strategy runs", comparisonBasis: null },
  "strategy.queued": { population: "Recent strategy runs", comparisonBasis: null },
  "strategy.review-runs": { population: "Recent strategy runs", comparisonBasis: null },
  "strategy.winning-runs": { population: "Recent strategy runs", comparisonBasis: null },
  "strategy.promotions": { population: "Recent strategy runs", comparisonBasis: null },
  "data.providers-healthy": { population: "Providers in use", comparisonBasis: null },
  "data.backfills-running": { population: "Data operations", comparisonBasis: null },
  "data.ops-review": { population: "Data operations", comparisonBasis: null },
  "data.kernel-critical-jumps": { population: "Data operations", comparisonBasis: null },
  "data.replacement-cost": { population: "Data operations", comparisonBasis: null },
  "accounting.open-breaks": { population: "Unresolved reconciliation breaks", comparisonBasis: "Your last visit" },
  "accounting.timing-drift": { population: "Accounting workspace", comparisonBasis: null },
  "accounting.security-gaps": { population: "Accounting workspace", comparisonBasis: null },
  "accounting.audit-ready": { population: "Accounting workspace", comparisonBasis: null },
  "accounting.kernel-critical-jumps": { population: "Accounting workspace", comparisonBasis: null },
  "system.providers-online": { population: "Providers in use", comparisonBasis: null },
  "system.active-runs": { population: "All strategy runs · system", comparisonBasis: null },
  "system.storage-health": { population: "Storage · system", comparisonBasis: null }
};

/** The population a provider-health figure covers once the shared count is withheld. */
const PROVIDERS_VISIBLE_POPULATION = "Providers visible to you";

function kpiPopulation(id: KpiId, models: KpiReadModels): string {
  if (KPI_REGISTRY[id].owner === "portfolio") return describeLiveHoldingsSource(models.portfolio?.fundAccountId).label;
  const population = KPI_DEFINITIONS[id].population;
  if ((id === "system.providers-online" || id === "data.providers-healthy") && !models.crossScreenCounts?.providers && models.data?.providers) {
    return PROVIDERS_VISIBLE_POPULATION;
  }
  return population;
}

export const WORKSPACE_KPI_IDS = {
  portfolio: ["portfolio.total-exposure", "portfolio.unrealized-pnl", "portfolio.cash", "portfolio.open-positions"],
  trading: ["trading.net-pnl", "trading.open-orders", "trading.cash", "trading.portfolio-value"],
  strategy: ["strategy.active-runs", "strategy.queued-runs", "strategy.review-runs", "strategy.winning-runs"],
  data: ["data.providers-healthy", "data.backfills-running", "data.ops-review"],
  accounting: ["accounting.open-breaks", "accounting.timing-drift", "accounting.security-gaps", "accounting.audit-ready"],
  settings: ["system.providers-online", "system.active-runs", "portfolio.open-positions", "system.storage-health"],
  today: ["portfolio.total-exposure", "portfolio.open-positions", "system.active-runs", "system.providers-online"],
  retainedPortfolio: ["portfolio.retained-market-value", "portfolio.retained-records"]
} as const satisfies Record<string, readonly KpiId[]>;

const workspaceSourceIds = {
  trading: {
    "trading-net-pnl": "trading.net-pnl", pnl: "trading.net-pnl",
    "trading-open-orders": "trading.open-orders", orders: "trading.open-orders",
    "trading-cash": "trading.cash", "trading-portfolio-value": "trading.portfolio-value",
    fills: "trading.fills", risk: "trading.risk"
  },
  strategy: {
    "active-runs": "strategy.active-runs",
    "queued-runs": "strategy.queued-runs", queued: "strategy.queued",
    "review-runs": "strategy.review-runs", review: "strategy.review-runs",
    "winning-runs": "strategy.winning-runs", promotions: "strategy.promotions"
  },
  data: {
    "providers-healthy": "data.providers-healthy", providers: "data.providers-healthy",
    "backfills-running": "data.backfills-running", backfills: "data.backfills-running",
    "ops-review": "data.ops-review", review: "data.ops-review",
    "kernel-critical-jumps": "data.kernel-critical-jumps", "data-replacement-cost": "data.replacement-cost"
  },
  accounting: {
    "open-breaks": "accounting.open-breaks", breaks: "accounting.open-breaks",
    "timing-drift": "accounting.timing-drift", drift: "accounting.timing-drift",
    "security-gaps": "accounting.security-gaps", coverage: "accounting.security-gaps",
    "audit-ready": "accounting.audit-ready", audit: "accounting.audit-ready",
    "kernel-critical-jumps": "accounting.kernel-critical-jumps"
  }
} as const satisfies Record<string, Record<string, KpiId>>;

/** Select registered figures only; callers cannot supply the value or redefine its label. */
export function workspaceKpiIds(owner: keyof typeof workspaceSourceIds, metrics?: readonly Pick<MetricSnapshot, "id">[] | null): readonly KpiId[] {
  if (!metrics) return WORKSPACE_KPI_IDS[owner];
  const sourceIds: Readonly<Record<string, KpiId>> = workspaceSourceIds[owner];
  return [...new Set(metrics.flatMap(({ id }) => sourceIds[id] ? [sourceIds[id]] : []))];
}

const retainedScopeFields = [["account", "account id"], ["run", "run id"], ["as of"], ["source"]] as const;

function readRetainedScopeField(explorer: FinancialRecordExplorerDto | null | undefined, names: readonly string[]) {
  const values = [...new Set((explorer?.scopeItems ?? [])
    .filter((item) => names.includes(item.label.trim().toLowerCase()))
    .map((item) => item.value.trim()).filter(Boolean))];
  return { value: values.length === 1 ? values[0] : null, ambiguous: values.length > 1 };
}

/** The payload actually supplying a registered figure, including the shared-count fallback. */
export function kpiReadOwner(id: KpiId, models: KpiReadModels): Owner {
  const owner = KPI_REGISTRY[id].owner;
  if (owner !== "crossScreenCounts") return owner;
  if (id === "system.providers-online") return models.crossScreenCounts?.providers ? "crossScreenCounts" : "data";
  if (id === "data.providers-healthy") return models.crossScreenCounts?.providers ? "crossScreenCounts" : "data";
  if (id === "trading.open-orders") return hasTradingOrders(models.trading) ? "trading" : "crossScreenCounts";
  return models.accounting?.workspace?.openBreaks != null || models.accounting?.breakQueue ? "accounting" : "crossScreenCounts";
}

function readScope(id: KpiId, models: KpiReadModels): Record<string, string | null> {
  const owner = kpiReadOwner(id, models);
  if (owner === "portfolioExplorer") {
    const field = (...names: string[]) => readRetainedScopeField(models.portfolioExplorer, names).value;
    return { source: "retained-records", account: field("account", "account id"), run: field("run", "run id"), asOf: field("as of"), recordSource: field("source") };
  }
  // Use only the response identity. URL parameters alone never establish ownership.
  if (owner === "portfolio") return { source: "live-holdings", account: models.portfolio?.fundAccountId || "all" };
  return { source: owner, account: owner === "trading" ? models.trading?.brokerage?.account ?? null : "all" };
}

export function resolveKpi(id: KpiId, models: KpiReadModels, requestedScope?: KpiScope): ResolvedKpi {
  const definition: KpiDefinition = KPI_REGISTRY[id];
  const dimensions = readScope(id, models);
  const result = definition.compute(models);
  const scope = JSON.stringify(Object.fromEntries(Object.entries(dimensions).sort(([a], [b]) => a.localeCompare(b))));
  return applyKpiScope({
    ...result.evidence,
    id, label: definition.label, value: result.value, delta: result.delta, tone: result.tone, status: result.status, currency: result.currency, scope,
    population: kpiPopulation(id, models), comparisonBasis: KPI_DEFINITIONS[id].comparisonBasis,
    freshness: result.status === "unavailable" ? "unverified" : result.evidence?.freshness,
    canonicalValue: JSON.stringify({
      status: result.status, value: result.raw, currency: result.currency,
      coveredCount: result.evidence?.financialValue?.coveredCount ?? undefined,
      totalCount: result.evidence?.financialValue?.totalCount ?? undefined
    })
  }, requestedScope);
}

/** Validate after actual loaded scope has been attached; unavailable requests keep their identity. */
export function applyKpiScope(metric: ResolvedKpi, requestedScope?: KpiScope): ResolvedKpi {
  const definition: KpiDefinition = KPI_REGISTRY[metric.id];
  const dimensions = JSON.parse(metric.scope) as Record<string, string | null>;
  let invalid = false;
  for (const [key, value] of Object.entries(requestedScope ?? {})) {
    if (value == null || value === "") continue;
    if (!definition.scopeDimensions.includes(key) || dimensions[key] !== value) {
      invalid = true;
      dimensions[key] = value;
    }
  }
  if (!invalid) return metric;
  const result = unavailable("Requested scope is not supplied by its source data");
  return {
    ...metric, value: result.value, delta: result.delta, tone: result.tone, status: result.status, currency: null,
    financialValue: null, amountPassport: null, numberPassport: null, history: null,
    freshness: metric.freshness === "stale" ? "stale" : "unverified",
    canonicalValue: JSON.stringify({ status: result.status, value: null, currency: null }),
    scope: JSON.stringify(Object.fromEntries(Object.entries(dimensions).sort(([a], [b]) => a.localeCompare(b))))
  };
}

export function kpiAttributes(metric: ResolvedKpi) {
  return {
    "data-kpi-id": metric.id,
    "data-kpi-scope": metric.scope,
    "data-kpi-value": metric.canonicalValue,
    "data-kpi-display": metric.value,
    "data-kpi-population": metric.population
  };
}
