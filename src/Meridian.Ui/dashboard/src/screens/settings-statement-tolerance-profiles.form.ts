import type {
  StatementToleranceInForcePeriod,
  StatementTolerancePendingRevision,
  StatementToleranceRules
} from "@/types/statement-tolerance-profiles";

/**
 * Editor fields as typed text. Settlement windows accept a number of days or a value with a unit
 * (`5m`, `2h`, `1d`); a blank basis-point allowance means none. A blank candidate date window means
 * the default of 2 business days, and a blank absorbed variance cap means no limit.
 */
export interface CashRuleForm { ruleId: string; absolute: string; basisPoints: string; window: string }
export interface PositionRuleForm { ruleId: string; quantity: string; marketValue: string; valueBasisPoints: string; price: string }
export interface TransactionRuleForm { ruleId: string; amount: string; window: string; price: string }

export interface ToleranceProfileForm {
  cash: CashRuleForm[];
  position: PositionRuleForm[];
  transaction: TransactionRuleForm[];
  candidateDateWindowDays: string;
  absorbedVarianceCap: string;
}

/** The rule lists in the editor (the profile-wide settings are single fields). */
export type ToleranceRuleListKey = "cash" | "position" | "transaction";

/** Business days used when a profile leaves the candidate date window blank. */
export const DEFAULT_CANDIDATE_DATE_WINDOW_DAYS = 2;

export type ToleranceProfileFormResult =
  | { ok: true; rules: StatementToleranceRules }
  | { ok: false; problems: string[] };

const MINUTES_PER_DAY = 1440;

function text(value: number): string {
  return String(Number(value.toPrecision(12)));
}

/** Days as the shortest exact unit: `5m`, `2h`, `1d`, `1.5d`. */
export function formatSettlementWindow(days: number): string {
  const minutes = Math.round(days * MINUTES_PER_DAY * 1000) / 1000;
  if (minutes === 0) return "0d";
  if (Number.isInteger(minutes) && minutes < 60) return `${minutes}m`;
  const hours = minutes / 60;
  if (Number.isInteger(hours) && hours < 24) return `${hours}h`;
  return `${text(days)}d`;
}

/** Days from `5m`, `2h`, `1d` or a bare number of days; NaN when unreadable. */
export function parseSettlementWindow(raw: string): number {
  const match = /^(\d+(?:\.\d+)?)\s*(m|min|h|d)?$/i.exec(raw.trim());
  if (!match) return Number.NaN;
  const value = Number(match[1]);
  switch ((match[2] ?? "d").toLowerCase()) {
    case "m":
    case "min":
      return value / MINUTES_PER_DAY;
    case "h":
      return value / 24;
    default:
      return value;
  }
}

export function formFromRules(rules: StatementToleranceRules): ToleranceProfileForm {
  return {
    cash: rules.cashRules.map(rule => ({
      ruleId: rule.ruleId,
      absolute: text(rule.absoluteCashTolerance),
      basisPoints: rule.basisPointCashTolerance == null ? "" : text(rule.basisPointCashTolerance),
      window: formatSettlementWindow(rule.settlementDateToleranceDays)
    })),
    position: rules.positionRules.map(rule => ({
      ruleId: rule.ruleId,
      quantity: text(rule.quantityTolerance),
      marketValue: text(rule.marketValueTolerance),
      valueBasisPoints: rule.basisPointMarketValueTolerance == null ? "" : text(rule.basisPointMarketValueTolerance),
      price: text(rule.priceTolerance)
    })),
    transaction: rules.transactionRules.map(rule => ({
      ruleId: rule.ruleId,
      amount: text(rule.absoluteCashTolerance),
      window: formatSettlementWindow(rule.settlementDateToleranceDays),
      price: text(rule.priceTolerance)
    })),
    candidateDateWindowDays: rules.candidateDateWindowDays == null ? "" : text(rules.candidateDateWindowDays),
    absorbedVarianceCap: rules.absorbedVarianceCap == null ? "" : text(rules.absorbedVarianceCap)
  };
}

export function emptyCashRule(index: number): CashRuleForm {
  return { ruleId: `cash-${index}`, absolute: "0.01", basisPoints: "", window: "0d" };
}

export function emptyPositionRule(index: number): PositionRuleForm {
  return { ruleId: `position-${index}`, quantity: "0", marketValue: "0", valueBasisPoints: "", price: "0" };
}

export function emptyTransactionRule(index: number): TransactionRuleForm {
  return { ruleId: `transaction-${index}`, amount: "0.01", window: "0d", price: "0" };
}

function amount(raw: string, label: string, problems: string[]): number {
  const trimmed = raw.trim();
  const value = trimmed === "" ? Number.NaN : Number(trimmed);
  if (!Number.isFinite(value)) problems.push(`${label}: enter a number.`);
  else if (value < 0) problems.push(`${label}: cannot be negative.`);
  return value;
}

function windowDays(raw: string, label: string, problems: string[]): number {
  const value = parseSettlementWindow(raw);
  if (!Number.isFinite(value)) problems.push(`${label}: enter days, or a value such as 5m, 2h or 1d.`);
  else if (value > 31) problems.push(`${label}: at most 31 days.`);
  return value;
}

function candidateWindow(raw: string, problems: string[]): number | null {
  const trimmed = raw.trim();
  if (trimmed === "") return null;
  const value = Number(trimmed);
  if (!Number.isInteger(value) || value < 0 || value > 31)
    problems.push("Candidate date window: enter a whole number of business days from 0 to 31, or leave it blank for the default of 2.");
  return value;
}

function varianceCap(raw: string, problems: string[]): number | null {
  const trimmed = raw.trim();
  if (trimmed === "") return null;
  const value = Number(trimmed);
  if (!Number.isFinite(value)) problems.push("Absorbed variance cap: enter an amount, or leave it blank for no limit.");
  else if (value < 0) problems.push("Absorbed variance cap: cannot be negative.");
  return value;
}

function ruleIds(category: string, ids: string[], problems: string[]) {
  if (ids.length === 0) problems.push(`Add at least one ${category} rule; without one, ${category} rows are never matched.`);
  const seen = new Set<string>();
  for (const id of ids.map(value => value.trim())) {
    if (!id) problems.push(`Give every ${category} rule an id.`);
    else if (seen.has(id)) problems.push(`The ${category} rule id "${id}" is used twice.`);
    seen.add(id);
  }
}

/**
 * Parses and checks the editor. The host repeats every check; this only catches mistakes before a
 * round trip.
 */
export function rulesFromForm(form: ToleranceProfileForm): ToleranceProfileFormResult {
  const problems: string[] = [];
  ruleIds("cash", form.cash.map(rule => rule.ruleId), problems);
  ruleIds("position", form.position.map(rule => rule.ruleId), problems);
  ruleIds("transaction", form.transaction.map(rule => rule.ruleId), problems);

  const rules: StatementToleranceRules = {
    cashRules: form.cash.map(rule => {
      const label = `Cash rule "${rule.ruleId.trim()}"`;
      const bps = rule.basisPoints.trim() === "" ? null : amount(rule.basisPoints, `${label} basis points`, problems);
      if (bps != null && bps > 10_000) problems.push(`${label} basis points: at most 10000 (100% of the expected amount).`);
      return {
        ruleId: rule.ruleId.trim(),
        absoluteCashTolerance: amount(rule.absolute, `${label} amount`, problems),
        basisPointCashTolerance: bps,
        settlementDateToleranceDays: windowDays(rule.window, `${label} settlement window`, problems)
      };
    }),
    positionRules: form.position.map(rule => {
      const label = `Position rule "${rule.ruleId.trim()}"`;
      const bps = rule.valueBasisPoints.trim() === "" ? null : amount(rule.valueBasisPoints, `${label} value basis points`, problems);
      if (bps != null && bps > 10_000) problems.push(`${label} value basis points: at most 10000 (100% of the expected value).`);
      return {
        ruleId: rule.ruleId.trim(),
        quantityTolerance: amount(rule.quantity, `${label} quantity`, problems),
        marketValueTolerance: amount(rule.marketValue, `${label} market value`, problems),
        basisPointMarketValueTolerance: bps,
        priceTolerance: amount(rule.price, `${label} price`, problems)
      };
    }),
    transactionRules: form.transaction.map(rule => {
      const label = `Transaction rule "${rule.ruleId.trim()}"`;
      return {
        ruleId: rule.ruleId.trim(),
        absoluteCashTolerance: amount(rule.amount, `${label} amount`, problems),
        settlementDateToleranceDays: windowDays(rule.window, `${label} settlement window`, problems),
        priceTolerance: amount(rule.price, `${label} price`, problems)
      };
    }),
    candidateDateWindowDays: candidateWindow(form.candidateDateWindowDays, problems),
    absorbedVarianceCap: varianceCap(form.absorbedVarianceCap, problems)
  };
  return problems.length > 0 ? { ok: false, problems } : { ok: true, rules };
}

const PROFILE_ID_PATTERN = /^[a-z0-9][a-z0-9-]{1,62}[a-z0-9]$/;

/** Problem with a new profile id, or null when the host will accept its shape. */
export function profileIdProblem(profileId: string, existing: string[]): string | null {
  const id = profileId.trim().toLowerCase();
  if (!PROFILE_ID_PATTERN.test(id))
    return "Use 3 to 64 lowercase letters, digits and hyphens for the profile id, starting and ending with a letter or digit.";
  if (existing.some(candidate => candidate.toLowerCase() === id)) return `A profile named "${id}" already exists.`;
  return null;
}

const SETTING_LABELS: Record<string, string> = {
  absoluteCashTolerance: "amount",
  basisPointCashTolerance: "basis points",
  settlementDateToleranceDays: "settlement window",
  quantityTolerance: "quantity",
  marketValueTolerance: "market value",
  basisPointMarketValueTolerance: "market value basis points",
  priceTolerance: "price"
};

/** A candidate date window in words; null is the default. */
export function describeCandidateWindow(value?: number | null): string {
  return value == null
    ? `default (${DEFAULT_CANDIDATE_DATE_WINDOW_DAYS} business days)`
    : `${text(value)} business ${value === 1 ? "day" : "days"}`;
}

/** An absorbed variance cap in words; null is no limit. */
export function describeVarianceCap(value?: number | null): string {
  return value == null ? "no limit" : text(value);
}

/** Profile-wide settings arrive as `Matching` changes on rule id `profile`. */
const PROFILE_SETTINGS: Record<string, { label: string; show: (value?: number | null) => string }> = {
  candidateDateWindowDays: {
    label: "Candidate date window",
    show: describeCandidateWindow
  },
  absorbedVarianceCap: {
    label: "Absorbed variance cap",
    show: describeVarianceCap
  }
};

/** The date an approval without one gets (yyyy-mm-dd): never before the version it builds on starts. */
export function defaultEffectiveFrom(pending: StatementTolerancePendingRevision, today: string): string {
  const fromHost = pending.defaultEffectiveFrom;
  return fromHost && fromHost > today ? fromHost : today;
}

/**
 * The versions an effective date replaces: the one in force on that date and every later one. Each
 * carries what the pending loosening changes in it.
 */
export function periodsReplacedFrom(pending: StatementTolerancePendingRevision, effectiveFrom: string): StatementToleranceInForcePeriod[] {
  const periods = pending.inForcePeriods ?? [];
  return periods.filter((_, index) => {
    const next = periods[index + 1]?.from;
    return next == null || next > effectiveFrom;
  });
}

/** One line describing a change from the host's preview. */
export function describeChange(change: {
  category: string; ruleId: string; setting: string; before?: number | null; after?: number | null; direction: string;
}): string {
  const profileSetting = change.ruleId === "profile" ? PROFILE_SETTINGS[change.setting] : undefined;
  if (profileSetting)
    return `${profileSetting.label}: ${profileSetting.show(change.before)} → ${profileSetting.show(change.after)} (${change.direction.toLowerCase()}).`;
  if (change.direction === "Added") return `${change.category} rule "${change.ruleId}" added (another way for rows to match).`;
  if (change.direction === "Removed") return `${change.category} rule "${change.ruleId}" removed.`;
  const label = SETTING_LABELS[change.setting] ?? change.setting;
  const show = (value?: number | null) => value == null
    ? "none"
    : change.setting === "settlementDateToleranceDays" ? formatSettlementWindow(value) : text(value);
  return `${change.category} rule "${change.ruleId}" ${label}: ${show(change.before)} → ${show(change.after)} (${change.direction.toLowerCase()}).`;
}
