const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function normalizeFundAccountGuid(value: string | null | undefined): string | undefined {
  const normalized = value?.trim();
  return normalized && guidPattern.test(normalized) ? normalized : undefined;
}

/** The read did not establish ownership. Discard even a previously loaded book for this account. */
export class FundAccountScopeError extends Error {}
export class PortfolioScopeError extends FundAccountScopeError {}

// The summary endpoint links to the whole book with the explicit "all" selector.
// Preserve every other invalid token so it cannot silently broaden the read.
export function portfolioAccountKey(value: string | null | undefined): string | null {
  const key = value?.trim().toLowerCase();
  return key === "all" ? null : key ?? null;
}

/** Account-aware reads accept only the explicit whole-book selector or a non-empty GUID. */
export function accountForRead(value: string | null | undefined): string | undefined {
  const account = portfolioAccountKey(value);
  if (account === null) return undefined;
  if (!normalizeFundAccountGuid(account) || account === "00000000-0000-0000-0000-000000000000") {
    throw new FundAccountScopeError("Select a valid fund account before loading account evidence.");
  }
  return account;
}

/** Legacy payloads may omit scope only on an explicit all-accounts request. */
export function matchesReadAccount(returned: unknown, requested: string | undefined): boolean {
  return returned == null ? requested === undefined : typeof returned === "string" && returned.toLowerCase() === requested;
}
