import type { PostedPeriodComparison } from "./posted-period-comparison-api";

export const POSTED_EXPLANATION_ACCOUNT_PARAM = "explainAccountKey";
export const POSTED_EXPLANATION_POPULATION_PARAM = "expectedPopulationHash";
export const POSTED_EXPLANATION_RETURN_PARAM = "comparisonReturn";
const fingerprint = /^[a-f0-9]{64}$/;

/** Retain the resolved cut, not the defaults that happened to resolve to it before drill-through. */
export function postedExplanationReturnPath(comparison: PostedPeriodComparison, accountKey: string, search: string): string {
  const query = new URLSearchParams(search);
  query.delete(POSTED_EXPLANATION_RETURN_PARAM);
  query.set("ledgerBookId", comparison.ledgerBookId);
  query.set("periodId", comparison.current.periodId);
  query.set("baselinePeriodId", comparison.baseline!.periodId);
  query.set("asOf", comparison.asOf);
  query.set("accountingBasis", comparison.accountingBasis);
  query.set("comparison", comparison.measure === "ClosingBalances" ? "closing" : "prior");
  if (comparison.measure === "ClosingBalances") query.set("view", "trial-balance");
  query.set(POSTED_EXPLANATION_ACCOUNT_PARAM, accountKey);
  query.set(POSTED_EXPLANATION_POPULATION_PARAM, comparison.populationHash);
  return `/accounting/ledger?${query}`;
}

/** Only the existing read workflow in this journal's book is a valid investigation return target. */
export function readPostedExplanationReturn(value: string | null, ledgerBookId: string | null): { href: string; asOf: string } | null {
  if (!value || value.length > 16_384 || !value.startsWith("/accounting/ledger?")) return null;
  let url: URL;
  try { url = new URL(value, "https://meridian.invalid"); } catch { return null; }
  const query = url.searchParams;
  const asOf = query.get("asOf");
  if (url.origin !== "https://meridian.invalid" || url.pathname !== "/accounting/ledger" || url.hash
    || !ledgerBookId || query.get("ledgerBookId")?.toLowerCase() !== ledgerBookId.toLowerCase()
    || !query.get("periodId") || !query.get("baselinePeriodId") || !query.get("accountingBasis")
    || !asOf || !/T.*(?:Z|[+-]\d{2}:\d{2})$/i.test(asOf) || !Number.isFinite(Date.parse(asOf))
    || !["prior", "closing"].includes(query.get("comparison") ?? "")
    || !fingerprint.test(query.get(POSTED_EXPLANATION_ACCOUNT_PARAM) ?? "")
    || !fingerprint.test(query.get(POSTED_EXPLANATION_POPULATION_PARAM) ?? "")
    || [...query.keys()].some(key => query.getAll(key).length !== 1)
    || query.has(POSTED_EXPLANATION_RETURN_PARAM)) return null;
  return { href: `${url.pathname}${url.search}`, asOf };
}

export function clearPostedExplanationSelection(query: URLSearchParams): URLSearchParams {
  const next = new URLSearchParams(query);
  next.delete(POSTED_EXPLANATION_ACCOUNT_PARAM);
  next.delete(POSTED_EXPLANATION_POPULATION_PARAM);
  return next;
}

export function isPostedExplanationFingerprint(value: string | null): value is string {
  return value !== null && fingerprint.test(value);
}
