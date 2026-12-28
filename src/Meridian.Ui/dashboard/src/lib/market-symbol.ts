// The separator is part of the provider's instrument identifier.
export function isMarketPair(symbol: string): boolean {
  return /^[A-Z0-9]{1,15}\/[A-Z0-9]{1,15}$/.test(symbol);
}

export function normalizeSubjectSymbol(value: string | null | undefined): string | null {
  const symbol = value?.trim().toUpperCase() ?? "";
  if (symbol.includes("/")) return isMarketPair(symbol) ? symbol : null;
  // Compact OSI includes an expiry, option right and eight-digit strike.
  if (/^[A-Z0-9]{1,6}\d{6}[CP]\d{8}$/.test(symbol)) return symbol;
  const normalized = symbol.replace(/[^A-Z0-9._-]/g, "");
  return normalized.length > 0 ? normalized.slice(0, 16) : null;
}
