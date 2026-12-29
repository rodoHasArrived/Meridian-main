import { brokerageMoney } from "@/lib/brokerage-household-totals";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { formatNumber, formatRatioAsPercent as formatRatioAsPercentAmount, pluralizeCount, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type { BrokerageHouseholdPosition, TradingWorkspaceResponse, WorkstationFinancialValueDto } from "@/types";
import type {
  PortfolioBrokerageAccountOption,
  PortfolioDetailField,
  PortfolioPositionDetail,
  PortfolioPositionRow,
  PortfolioRunDetail,
  PortfolioRunRow
} from "@/screens/portfolio-screen.view-model";

export function pnlTone(value: string): "success" | "danger" | "default" {
  if (value.startsWith("+")) return "success";
  if (value.startsWith("-")) return "danger";
  return "default";
}

export function numericPnlTone(value: number): "success" | "danger" | "default" {
  if (value > 0) return "success";
  if (value < 0) return "danger";
  return "default";
}

export function pnlFieldTone(value: string): PortfolioDetailField["tone"] {
  const tone = pnlTone(value);
  if (tone === "success") return "success";
  if (tone === "danger") return "danger";
  return "default";
}

export function runStatusTone(
  status: string,
  pnl: PortfolioRunRow["pnlTone"]
): PortfolioRunDetail["statusTone"] {
  if (status === "Needs Review") return "warning";
  if (status === "Completed") return pnl === "danger" ? "warning" : "success";
  if (status === "Queued" || status === "Running") return "default";
  return pnl === "danger" ? "danger" : "default";
}

export function riskFieldTone(
  state: TradingWorkspaceResponse["risk"]["state"] | undefined
): PortfolioDetailField["tone"] {
  if (state === "Healthy") return "success";
  if (state === "Observe") return "warning";
  if (state === "Constrained") return "danger";
  return "muted";
}

export function riskTone(
  riskState: TradingWorkspaceResponse["risk"]["state"] | undefined,
  pnl: PortfolioPositionRow["pnlTone"]
): PortfolioPositionDetail["statusTone"] {
  if (riskState === "Constrained") return "danger";
  if (riskState === "Observe") return "warning";
  if (pnl === "danger") return "warning";
  if (pnl === "success" || riskState === "Healthy") return "success";
  return "default";
}

/** Input is a fraction of 1 (0.425 -> "42.5%"), not percent units. */
export function formatRatioAsPercent(value: number): string {
  return formatRatioAsPercentAmount(value);
}

function brokerageQuantityUnit(position: BrokerageHouseholdPosition): string {
  if (position.quantityUnit !== undefined) return position.quantityUnit?.trim() || "units";
  // Legacy snapshots can still identify common classes. Never infer a unit from a ticker.
  switch (position.assetClass?.trim().toLowerCase()) {
    case "equity":
    case "us_equity":
    case "stock":
      return "shares";
    case "option":
    case "options":
    case "us_option":
    case "future":
    case "futures":
      return "contracts";
    default:
      return "units";
  }
}

export function formatBrokeragePositionAmounts(position: BrokerageHouseholdPosition) {
  // A retained passport can supply the exact value on an older response. Explicit
  // missing evidence must never fall through to a defaulted numeric field.
  function evidence(field: string, value: WorkstationFinancialValueDto | null | undefined) {
    const proof = position.amountPassports?.[field];
    if (proof?.origin === "unavailable" && value?.availability !== "Unavailable") return null;
    if (value !== undefined || !proof) return value;
    if (proof.origin !== "sourced" || proof.exactValue == null) return null;
    if (proof.freshness != null && proof.freshness !== "current" && proof.freshness !== "stale") return null;
    return {
      exactValue: proof.exactValue, currency: proof.currency,
      availability: proof.freshness === "stale" ? "Stale" : "Complete"
    } satisfies WorkstationFinancialValueDto;
  }

  const currency = position.currency?.trim().toUpperCase() || null;
  const quantityValue = evidence("quantity", position.quantityValue);
  const quantityUnit = brokerageQuantityUnit(position);
  const quantity = quantityValue !== undefined
    ? formatFinancialValue(quantityValue, "quantity", { quantityUnit })
    : Number.isFinite(position.quantity) && Math.abs(position.quantity) <= Number.MAX_SAFE_INTEGER
      ? `${formatNumber(position.quantity, { maximumFractionDigits: 28 })} ${quantityUnit}`
      : VALUE_STATE_LABELS.unavailable;
  return {
    quantityUnit,
    quantity,
    averagePrice: brokerageMoney(evidence("average-price", position.averageEntryPriceValue), position.averageEntryPrice, currency, { decimals: 2 }),
    markPrice: brokerageMoney(evidence("mark", position.marketPriceValue), position.marketPrice, currency, { decimals: 2 }),
    marketValue: brokerageMoney(evidence("market-value", position.marketValueAmount), position.marketValue, currency),
    unrealizedPnl: brokerageMoney(evidence("unrealized-pnl", position.unrealizedPnlValue), position.unrealizedPnl, currency, { signed: true })
  };
}

export function formatCountLabel(count: number, noun: string): string {
  return pluralizeCount(count, noun);
}

export function formatDateTime(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? VALUE_STATE_LABELS.unavailable
    : formatTimestamp(date);
}

export function resolveBrokerageAccountFilterKeyCommand(
  key: string
): "next" | "previous" | "first" | "last" | null {
  if (key === "ArrowRight" || key === "ArrowDown") {
    return "next";
  }

  if (key === "ArrowLeft" || key === "ArrowUp") {
    return "previous";
  }

  if (key === "Home") {
    return "first";
  }

  if (key === "End") {
    return "last";
  }

  return null;
}

export function nextBrokerageAccountKey(
  options: PortfolioBrokerageAccountOption[],
  selectedKey: string,
  direction: "next" | "previous" | "first" | "last"
): string {
  if (options.length === 0) {
    return selectedKey;
  }

  if (direction === "first") {
    return options[0].key;
  }

  if (direction === "last") {
    return options[options.length - 1].key;
  }

  const selectedIndex = Math.max(0, options.findIndex((option) => option.key === selectedKey));
  const offset = direction === "next" ? 1 : -1;
  const nextIndex = (selectedIndex + offset + options.length) % options.length;
  return options[nextIndex].key;
}
