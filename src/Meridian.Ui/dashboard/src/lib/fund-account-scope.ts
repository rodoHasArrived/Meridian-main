const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function normalizeFundAccountGuid(value: string | null | undefined): string | undefined {
  const normalized = value?.trim();
  return normalized && guidPattern.test(normalized) ? normalized : undefined;
}

/** The read did not establish ownership. Discard even a previously loaded book for this account. */
export class PortfolioScopeError extends Error {}

// The summary endpoint links to the whole book with the explicit "all" selector.
// Preserve every other invalid token so it cannot silently broaden the read.
export function portfolioAccountKey(value: string | null | undefined): string | null {
  const key = value?.trim().toLowerCase();
  return key === "all" ? null : key ?? null;
}
