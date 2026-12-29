// Pure helpers for research working sets: seal-request checks that mirror the host's rules, and the
// wording that keeps a frozen dataset distinguishable from the live data root. The host stays the
// authority; these checks only catch mistakes before a request is sent.
import type {
  ResearchWorkingSetRequest,
  ResearchWorkingSetSummary,
  ResearchWorkingSetVerification
} from "@/types/research-working-sets.types";

export type WorkingSetTone = "default" | "success" | "warning" | "danger";

/** Limits enforced by `FileResearchWorkingSetStore.SealAsync`. */
export const WORKING_SET_LIMITS = {
  maxNameLength: 120,
  maxSymbols: 500,
  maxWindowDays: 3660,
  maxReasonLength: 1000
} as const;

export interface SealFormInput {
  name: string;
  symbols: string;
  from: string;
  to: string;
  purpose: string;
}

export const EMPTY_SEAL_FORM: SealFormInput = { name: "", symbols: "", from: "", to: "", purpose: "" };

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;

function isIsoDate(value: string): boolean {
  if (!ISO_DATE.test(value)) return false;
  const parsed = new Date(`${value}T00:00:00Z`);
  return !Number.isNaN(parsed.getTime()) && parsed.toISOString().slice(0, 10) === value;
}

function daysBetween(from: string, to: string): number {
  return Math.round((Date.parse(`${to}T00:00:00Z`) - Date.parse(`${from}T00:00:00Z`)) / 86_400_000);
}

/** Splits operator text on commas and whitespace, upper-cases and de-duplicates, keeping order. */
export function parseSymbolList(text: string): string[] {
  const seen = new Set<string>();
  for (const token of text.split(/[\s,;]+/)) {
    const symbol = token.trim().toUpperCase();
    if (symbol) seen.add(symbol);
  }
  return [...seen];
}

/**
 * Builds the seal request, or the first problem the host would refuse it for. Event types are never
 * sent: a set sealed for fewer types than are stored is refused by the backtest check.
 */
export function buildSealRequest(
  form: SealFormInput,
  todayUtc: string
): { request: ResearchWorkingSetRequest } | { error: string } {
  const name = form.name.trim();
  if (!name) return { error: "Name the working set." };
  if (name.length > WORKING_SET_LIMITS.maxNameLength) return { error: `Keep the name to ${WORKING_SET_LIMITS.maxNameLength} characters.` };

  const symbols = parseSymbolList(form.symbols);
  if (symbols.length === 0) return { error: "List at least one symbol. A working set is bounded; it never seals the whole data root." };
  if (symbols.length > WORKING_SET_LIMITS.maxSymbols) return { error: `A working set covers at most ${WORKING_SET_LIMITS.maxSymbols} symbols.` };

  const from = form.from.trim();
  const to = form.to.trim();
  if (!isIsoDate(from) || !isIsoDate(to)) return { error: "Choose the first and last day." };
  if (from > to) return { error: "The last day must be on or after the first day." };
  if (daysBetween(from, to) + 1 > WORKING_SET_LIMITS.maxWindowDays) return { error: `The window can cover at most ${WORKING_SET_LIMITS.maxWindowDays} days, counting both ends.` };
  if (to >= todayUtc) return { error: `The last day must be before ${todayUtc} (UTC). Today's data is still changing and is never sealed.` };

  const purpose = form.purpose.trim();
  if (purpose.length > WORKING_SET_LIMITS.maxReasonLength) return { error: `Keep the purpose to ${WORKING_SET_LIMITS.maxReasonLength} characters.` };
  return { request: { name, symbols, from, to, ...(purpose ? { purpose } : {}) } };
}

/** `yyyy-MM-dd` for the current UTC day. */
export function utcToday(now: Date = new Date()): string {
  return now.toISOString().slice(0, 10);
}

export interface CoverageDescription {
  text: string;
  tone: WorkingSetTone;
}

/**
 * Covered weekdays over expected weekdays. A gap is missing data, not a day without trading, so it is
 * never rounded up to complete.
 */
export function describeCoverage(set: Pick<ResearchWorkingSetSummary, "coveredWeekdays" | "expectedWeekdays">): CoverageDescription {
  if (set.expectedWeekdays <= 0) return { text: "No weekdays in range", tone: "warning" };
  const missing = set.expectedWeekdays - set.coveredWeekdays;
  if (missing <= 0) return { text: `All ${set.expectedWeekdays} symbol-weekdays sealed`, tone: "success" };
  const share = Math.floor((set.coveredWeekdays / set.expectedWeekdays) * 1000) / 10;
  return { text: `${set.coveredWeekdays} of ${set.expectedWeekdays} symbol-weekdays (${share}%); ${missing} missing`, tone: "warning" };
}

export function describeStatus(set: Pick<ResearchWorkingSetSummary, "isActive" | "retiredAtUtc">): { label: string; tone: WorkingSetTone } {
  return set.isActive ? { label: "Active", tone: "success" } : { label: "Retired", tone: "default" };
}

export const USAGE_RIGHTS_NOTICE =
  "Usage rights are not established: Meridian does not record the provider's licensing terms. Use a working set for research on this host. It cannot be exported or shared from here.";

export function describeUsageRights(rights: string): string {
  return rights === "NotEstablished" ? "Not established" : rights;
}

export interface VerificationDescription {
  title: string;
  detail: string;
  tone: WorkingSetTone;
  runnable: boolean;
}

/** What a verification means for a backtest that would read the working set. */
export function describeVerification(verification: ResearchWorkingSetVerification): VerificationDescription {
  const changed = verification.integrity !== "Intact";
  const lists = [
    verification.missing.length > 0 ? `${verification.missing.length} missing` : null,
    verification.modified.length > 0 ? `${verification.modified.length} modified` : null,
    verification.unsealed.length > 0 ? `${verification.unsealed.length} unsealed in scope` : null
  ].filter((part): part is string => part !== null);
  const counts = lists.length > 0 ? ` (${lists.join(", ")}${verification.listsTruncated ? ", lists truncated" : ""})` : "";
  if (changed) {
    return {
      title: "Changed: backtests will refuse this working set",
      detail: `${verification.explanation}${counts}`,
      tone: "danger",
      runnable: false
    };
  }
  if (!verification.isActive) {
    return {
      title: "Intact, but retired",
      detail: `${verification.filesChecked} sealed files still match. A retired working set cannot be read by a backtest.`,
      tone: "default",
      runnable: false
    };
  }
  return {
    title: "Intact",
    detail: `${verification.filesChecked} sealed files match their seal. ${verification.explanation}`,
    tone: "success",
    runnable: true
  };
}

/** The first 12 hex characters of a dataset identity, for dense displays; the full value stays in the title. */
export function shortIdentity(identity: string): string {
  return identity.length > 12 ? identity.slice(0, 12) : identity;
}

export function buildRetireReason(text: string): { reason: string } | { error: string } {
  const reason = text.trim();
  if (!reason) return { error: "Give a reason. The host keeps it with the retired manifest." };
  if (reason.length > WORKING_SET_LIMITS.maxReasonLength) return { error: `Keep the reason to ${WORKING_SET_LIMITS.maxReasonLength} characters.` };
  return { reason };
}

/**
 * Why a backtest of these symbols and dates would be refused against the working set, as far as the
 * listing can tell. The host checks again (and also re-hashes the files) when the run starts.
 */
export function workingSetFitProblems(
  set: Pick<ResearchWorkingSetSummary, "symbols" | "from" | "to" | "isActive" | "eventTypes">,
  symbols: readonly string[],
  from: string,
  to: string
): string[] {
  const problems: string[] = [];
  if (!set.isActive) problems.push("This working set is retired and can no longer be read by a backtest.");
  if (set.eventTypes.length > 0) {
    problems.push(`It was sealed for ${set.eventTypes.join(", ")} only. A backtest is refused if other event types are stored for these symbols and dates.`);
  }
  const sealed = new Set(set.symbols.map((symbol) => symbol.toUpperCase()));
  const outside = [...new Set(symbols.map((symbol) => symbol.trim().toUpperCase()).filter((symbol) => symbol && !sealed.has(symbol)))];
  if (outside.length > 0) problems.push(`Not in the working set: ${outside.join(", ")}.`);
  if (from && from < set.from) problems.push(`The run starts ${from}, before the working set's first day ${set.from}.`);
  if (to && to > set.to) problems.push(`The run ends ${to}, after the working set's last day ${set.to}.`);
  return problems;
}

/** Active working sets first, newest seal first within each group. */
export function sortWorkingSets(sets: readonly ResearchWorkingSetSummary[]): ResearchWorkingSetSummary[] {
  return [...sets].sort((left, right) => {
    if (left.isActive !== right.isActive) return left.isActive ? -1 : 1;
    return right.sealedAtUtc.localeCompare(left.sealedAtUtc);
  });
}
