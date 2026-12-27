import { formatNumber } from "@/lib/format";

/** One `SYMBOL number` pair typed into a portfolio study. */
export interface SymbolNumber {
  symbol: string;
  value: number;
}

/**
 * Reads `SYMBOL number` pairs separated by commas, semicolons or lines, and adds what it cannot
 * read to `problems`. `accept` refuses numbers the caller has no use for.
 */
export function parseSymbolNumbers(
  text: string,
  problems: string[],
  describe: { unreadable: (entry: string) => string; repeated: (symbol: string) => string; accept?: (value: number) => boolean; percent?: boolean }
): SymbolNumber[] {
  const found: SymbolNumber[] = [];
  for (const entry of text.split(/[,;\n]/).map(part => part.trim()).filter(Boolean)) {
    const match = /^(\S+)\s+([+-]?\d+(?:\.\d+)?)(\s*%)?$/.exec(entry);
    const value = match ? Number(match[2]) : NaN;
    if (!match || !Number.isFinite(value) || (match[3] !== undefined && !describe.percent) || describe.accept?.(value) === false) {
      problems.push(describe.unreadable(entry));
      continue;
    }
    const symbol = match[1].toUpperCase();
    if (found.some(item => item.symbol === symbol)) problems.push(describe.repeated(symbol));
    else found.push({ symbol, value });
  }
  return found;
}

/** A number as someone would type it, never as `1e-7`, which the parsers above refuse. */
export function typedNumber(value: number): string {
  return formatNumber(value, { maximumFractionDigits: 20, useGrouping: false });
}

/** Trades are a symbol and a quantity; a minus sign sells. */
export function parseTrades(text: string, problems: string[]): { symbol: string; quantity: number }[] {
  return parseSymbolNumbers(text, problems, {
    unreadable: entry => `"${entry}" is not a trade. Write a symbol and a quantity, such as AAPL -50.`,
    repeated: symbol => `${symbol} appears more than once. Combine its quantities.`,
    accept: value => value !== 0
  }).map(({ symbol, value }) => ({ symbol, quantity: value }));
}

/** A draft order as a trade to try, or null when the draft names no whole trade. */
export function tradeTextForOrder(order: { symbol: string; side: string; quantity: string }): string | null {
  const symbol = order.symbol.trim().toUpperCase();
  const quantity = order.quantity.trim();
  if (!/^[^\s,;]+$/.test(symbol) || !/^\d+(\.\d+)?$/.test(quantity) || Number(quantity) === 0) return null;
  const sells = /^sell/i.test(order.side.trim());
  if (!sells && !/^buy/i.test(order.side.trim())) return null;
  return `${symbol} ${sells ? "-" : ""}${quantity}`;
}
