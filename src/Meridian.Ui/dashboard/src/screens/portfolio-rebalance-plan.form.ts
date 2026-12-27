// Pure editor state for the sleeve rebalance plan. Text is turned into the host's request or a list
// of what to fix; the host re-validates and does all sizing and cash arithmetic.
import type { ExecutionBlotterSnapshot } from "@/types/execution-blotter.types";
import { formatTimestamp } from "@/lib/format";
import type { BrokerFinancingAccount } from "@/types/provider-ownership.types";
import type { SleeveRebalancePlanRequest } from "@/types/sleeve-rebalance";

export interface RebalancePlanForm {
  account: string;
  currency: string;
  settledCash: string;
  buyingPower: string;
  sleeves: string;
  holdings: string;
  workingOrders: string;
  maximumSymbolWeight: string;
  minimumTrade: string;
  costBasisPoints: string;
  turnoverBudget: string;
  allowShort: boolean;
  countSaleProceeds: boolean;
  sellUntargeted: boolean;
}

export const EMPTY_REBALANCE_PLAN_FORM: RebalancePlanForm = {
  account: "",
  currency: "USD",
  settledCash: "",
  buyingPower: "",
  sleeves: "",
  holdings: "",
  workingOrders: "",
  maximumSymbolWeight: "",
  minimumTrade: "",
  costBasisPoints: "",
  turnoverBudget: "",
  allowShort: false,
  countSaleProceeds: false,
  sellUntargeted: false
};

/**
 * Settled cash for the account the blotter shows, or nothing and why. Reported cash can include sales
 * that have not settled, so it never stands in. Every key of a broker position starts with its fund account,
 * and that is the only thing that names the account: without a position no report can be matched to it.
 * The server's freshness rule for broker reports decides whether the figure is old.
 */
export function settledCashFromBroker(
  blotter: ExecutionBlotterSnapshot, reports: readonly BrokerFinancingAccount[] | null, currency: string
): { text: string; note: string; isStale: boolean } {
  const blank = (reason: string) => ({ text: "", note: `Settled cash is left empty: ${reason} Enter it if you know it.`, isStale: false });
  if (!blotter.isBrokerBacked) return blank("the simulated book does not separate settled from unsettled cash.");
  if (reports === null) return blank("the broker's account report could not be read.");
  if (blotter.positions.length === 0) return blank("the account holds no positions, so the broker report that belongs to it cannot be confirmed.");
  const owners = new Set(blotter.positions.map(position => position.positionKey.split("/")[0].replace(/-/g, "").toLowerCase()));
  const matches = reports.filter(report => owners.has(report.fundAccountId.replace(/-/g, "").toLowerCase()));
  if (matches.length !== 1 || owners.size > 1) return blank("the broker report for this account could not be identified.");
  const report = matches[0];
  if (report.settledCash == null || !report.reportedAt) return blank("the broker did not report it.");
  const wanted = currency.trim().toUpperCase();
  if (report.currency?.trim().toUpperCase() !== wanted) {
    return blank(`the broker reports in ${report.currency?.trim() || "an unknown currency"} and the plan is in ${wanted || "no currency"}.`);
  }
  const note = `Settled cash is what the broker reported on ${formatTimestamp(report.reportedAt)}.`;
  const isStale = report.freshness !== "Current";
  return { text: String(report.settledCash), isStale,
    note: isStale ? `${note} Warning: that report is out of date. Sync the account, or check the figure before you use it.` : note };
}

export type ParsedRebalancePlan =
  | { ok: true; request: SleeveRebalancePlanRequest }
  | { ok: false; problems: string[] };

/** A plain number with optional thousands separators and trailing `%`; anything else is refused. */
function readNumber(text: string): number | null {
  const cleaned = text.trim().replace(/,/g, "").replace(/%$/, "").trim();
  if (!/^-?\d+(\.\d+)?$/.test(cleaned)) return null;
  const value = Number(cleaned);
  return Number.isFinite(value) ? value : null;
}

function rows(text: string): { number: number; cells: string[] }[] {
  return text.split(/\r?\n/)
    .map((line, index) => ({ number: index + 1, line: line.trim() }))
    .filter(row => row.line.length > 0 && !row.line.startsWith("#"))
    .map(row => ({ number: row.number, cells: row.line.split(",").map(cell => cell.trim()) }));
}

function optionalAmount(text: string, label: string, problems: string[]): number | null {
  if (!text.trim()) return null;
  const value = readNumber(text);
  if (value === null || value < 0) {
    problems.push(`${label} must be a number of zero or more, or left empty when it is not known.`);
    return null;
  }
  return value;
}

/**
 * Turns the editor into a plan request, or lists what to fix.
 *
 * Sleeves: `sleeve, capital, SYMBOL weight%, SYMBOL weight%, …`.
 * Holdings and prices: `SYMBOL, quantity, price` (price may be left empty when it is not known).
 * Working orders: `order id, SYMBOL, buy|sell, remaining quantity, limit price (optional)`.
 */
export function parseRebalancePlanForm(form: RebalancePlanForm): ParsedRebalancePlan {
  const problems: string[] = [];
  const account = form.account.trim();
  const currency = form.currency.trim().toUpperCase();
  if (!account) problems.push("Name the account or portfolio the sleeves share.");
  if (!/^[A-Z]{3}$/.test(currency)) problems.push("Currency must be a three-letter code such as USD.");

  const settledCash = optionalAmount(form.settledCash, "Settled cash", problems);
  const buyingPower = optionalAmount(form.buyingPower, "Buying power", problems);

  const sleeves: SleeveRebalancePlanRequest["sleeves"] = [];
  for (const row of rows(form.sleeves)) {
    const [sleeveId, capitalText, ...targetCells] = row.cells;
    const capital = readNumber(capitalText ?? "");
    if (!sleeveId || capital === null || capital < 0) {
      problems.push(`Sleeves line ${row.number}: start with the sleeve name and its capital, for example "momentum, 60000, AAPL 50%".`);
      continue;
    }
    const targets: { symbol: string; weight: number }[] = [];
    for (const cell of targetCells.filter(cell => cell.length > 0)) {
      const match = /^(\S+)\s+(\S+)$/.exec(cell);
      const percent = match ? readNumber(match[2]) : null;
      if (!match || percent === null || percent === 0) {
        problems.push(`Sleeves line ${row.number}: "${cell}" is not a symbol followed by a percentage of the sleeve.`);
        continue;
      }
      targets.push({ symbol: match[1].toUpperCase(), weight: percent / 100 });
    }
    sleeves.push({ sleeveId, capital, targets });
  }
  if (sleeves.length === 0 && problems.length === 0) problems.push("Add at least one sleeve with its capital and targets.");

  const holdings: SleeveRebalancePlanRequest["holdings"] = [];
  const prices: SleeveRebalancePlanRequest["prices"] = [];
  for (const row of rows(form.holdings)) {
    const [symbolText, quantityText, priceText] = row.cells;
    const quantity = readNumber(quantityText ?? "");
    if (!symbolText || quantity === null) {
      problems.push(`Holdings line ${row.number}: use "SYMBOL, quantity, price". Use 0 for a symbol that is priced and not held.`);
      continue;
    }
    const symbol = symbolText.toUpperCase();
    if (quantity !== 0) holdings.push({ symbol, quantity });
    if (priceText) {
      const price = readNumber(priceText);
      if (price === null || price <= 0) {
        problems.push(`Holdings line ${row.number}: the price of ${symbol} must be above zero, or left empty when it is not known.`);
        continue;
      }
      prices.push({ symbol, price });
    }
  }

  const workingOrders: SleeveRebalancePlanRequest["workingOrders"] = [];
  for (const row of rows(form.workingOrders)) {
    const [orderId, symbolText, sideText, remainingText, limitText] = row.cells;
    const side = /^buy$/i.test(sideText ?? "") ? "Buy" : /^sell$/i.test(sideText ?? "") ? "Sell" : null;
    const remaining = readNumber(remainingText ?? "");
    const limit = limitText ? readNumber(limitText) : null;
    if (!orderId || !symbolText || !side || remaining === null || remaining <= 0 || (limitText && (limit === null || limit <= 0))) {
      problems.push(`Working orders line ${row.number}: use "order id, SYMBOL, buy or sell, remaining quantity, limit price (optional)".`);
      continue;
    }
    workingOrders.push({ orderId, symbol: symbolText.toUpperCase(), side, remainingQuantity: remaining, limitPrice: limit });
  }

  const percentLimit = (text: string, label: string, cap: number | null): number | null => {
    if (!text.trim()) return null;
    const value = readNumber(text);
    if (value === null || value <= 0 || (cap !== null && value > cap)) {
      problems.push(`${label} must be a percentage above 0${cap !== null ? ` and at most ${cap}` : ""}, or left empty.`);
      return null;
    }
    return value / 100;
  };
  const maximumSymbolWeight = percentLimit(form.maximumSymbolWeight, "The largest position", 100);
  const turnoverBudget = percentLimit(form.turnoverBudget, "The turnover budget", null);
  const minimumTradeNotional = optionalAmount(form.minimumTrade, "The smallest trade", problems);
  const costBasisPoints = optionalAmount(form.costBasisPoints, "Trading cost", problems);
  if (costBasisPoints !== null && costBasisPoints > 10000) problems.push("Trading cost cannot exceed 10,000 basis points.");

  if (problems.length > 0) return { ok: false, problems };
  return {
    ok: true,
    request: {
      parentScopeId: account,
      currency,
      settledCash,
      buyingPower,
      sleeves,
      holdings,
      prices,
      workingOrders,
      policy: {
        maximumSymbolWeight,
        minimumTradeNotional,
        costBasisPoints,
        turnoverBudget,
        allowShort: form.allowShort,
        countSaleProceeds: form.countSaleProceeds,
        untargetedHoldings: form.sellUntargeted ? "Sell" : "Leave"
      }
    }
  };
}

/**
 * Holdings text from the execution blotter. Only outright equity rows are taken: an option or bond
 * row's quantity times its quoted price is not its value, so those are counted and left out.
 */
export function holdingsFromBlotter(blotter: ExecutionBlotterSnapshot): { text: string; taken: number; skipped: number } {
  const equities = blotter.positions.filter(position => position.assetClass.toLowerCase() === "equity" && position.quantity !== 0);
  const text = equities
    .map(position => `${position.symbol.toUpperCase()}, ${position.quantity}, ${position.marketPrice > 0 ? position.marketPrice : ""}`.replace(/, $/, ","))
    .join("\n");
  return { text, taken: equities.length, skipped: blotter.positions.length - equities.length };
}
