// Decisions behind Accounting → Fund fees: what a schedule still needs, how terms and runs read, and
// how new terms follow an ended schedule. Every amount is calculated by the server.
import { isApiError } from "@/lib/api-errors";
import type { FundFeeBookScope, FundFeeKind, FundFeePreviewRun, FundFeeRun, FundFeeSchedule, FundFeeScheduleInput } from "@/lib/api/fund-fees.api";
import { formatCurrencyAmount } from "@/lib/format";
import { isMonthEnd } from "@/lib/local-date";
import { CADENCE_LABELS, type FixedAssetError, type Severity } from "@/screens/fixed-assets.view-model";

export const KIND_LABELS: Record<FundFeeKind, string> = {
  "management-fee-accrual": "Management fee", "performance-fee-accrual": "Performance fee", "fund-expense-accrual": "Fund expense"
};
const MONTHS = { Monthly: 1, Quarterly: 3, SemiAnnually: 6, Annually: 12 } as const;

export interface FeeForm {
  kind: FundFeeKind;
  entityId: string;
  cadence: FundFeeSchedule["cadence"];
  firstRunOn: string;
  endsOn: string;
  accrueFrom: string;
  ratePercent: string;
  yearBasisDays: string;
  highWaterMark: string;
  hurdleAmount: string;
  crystallize: boolean;
  annualAmount: string;
  expenseId: string;
  fundAccountId: string;
}

export const EMPTY_FEE_FORM: FeeForm = {
  kind: "management-fee-accrual", entityId: "", cadence: "Monthly", firstRunOn: "", endsOn: "", accrueFrom: "", ratePercent: "", yearBasisDays: "",
  highWaterMark: "", hurdleAmount: "", crystallize: false, annualAmount: "", expenseId: "", fundAccountId: ""
};

const MONEY = /^\d{1,13}(\.\d{1,2})?$/;
const RATE = /^\d{1,3}(\.\d{1,6})?$/;

export function feeFormProblem(form: FeeForm): string | null {
  if (!form.entityId.trim()) return "Choose the legal entity.";
  if (form.kind === "fund-expense-accrual") {
    if (!form.expenseId.trim()) return "Name the expense.";
    if (!MONEY.test(form.annualAmount) || Number(form.annualAmount) <= 0) return "Enter the annual amount as a positive number with at most two decimals and no separators.";
  } else if (!RATE.test(form.ratePercent) || Number(form.ratePercent) <= 0 || Number(form.ratePercent) > 100) return "Enter the rate as a percentage above 0, such as 2 for 2%.";
  if (form.kind === "performance-fee-accrual") {
    if (!MONEY.test(form.highWaterMark)) return "Enter the high-water mark with at most two decimals and no separators, or 0.";
    if (!MONEY.test(form.hurdleAmount)) return "Enter the hurdle amount with at most two decimals and no separators, or 0.";
  } else if (!form.yearBasisDays) return "Choose the year basis stated in the agreement.";
  if (!isMonthEnd(form.firstRunOn)) return "Enter the first run as the last day of a month.";
  if (form.endsOn && (!isMonthEnd(form.endsOn) || form.endsOn < form.firstRunOn)) return "The last run must be a month end on or after the first.";
  return form.kind !== "performance-fee-accrual" && form.accrueFrom > form.firstRunOn ? "The first accrual day cannot be after the first run." : null;
}

/** Sends only the terms the chosen kind uses, so a leftover value cannot be mistaken for a reviewed one. */
export function buildFeeInput(form: FeeForm, scope: FundFeeBookScope, evidence: Record<string, unknown>): FundFeeScheduleInput {
  const expense = form.kind === "fund-expense-accrual";
  const performance = form.kind === "performance-fee-accrual";
  return {
    fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId, entityId: form.entityId.trim(), kind: form.kind, cadence: form.cadence,
    firstRunOn: form.firstRunOn, endsOn: form.endsOn || null, accrueFrom: performance ? null : form.accrueFrom || null,
    ratePercent: expense ? null : Number(form.ratePercent), yearBasisDays: performance ? null : Number(form.yearBasisDays),
    highWaterMark: performance ? Number(form.highWaterMark) : null, hurdleAmount: performance ? Number(form.hurdleAmount) : null,
    crystallize: performance && form.crystallize, annualAmount: expense ? Number(form.annualAmount) : null,
    expenseId: expense ? form.expenseId.trim() : null, fundAccountId: form.fundAccountId.trim() || null, evidence: [evidence]
  };
}

function monthEndAfter(date: string, months: number): string {
  const [year, month] = date.split("-").map(Number) as [number, number];
  return new Date(Date.UTC(year, month + months, 0)).toISOString().slice(0, 10);
}

export const neverRuns = (schedule: FundFeeSchedule) => schedule.lastRunOn !== null && schedule.lastRunOn < schedule.firstRunOn;
export const hasEnded = (schedule: FundFeeSchedule, today: string) => schedule.endedBy !== null || (schedule.lastRunOn !== null && schedule.lastRunOn < today);

/** The runs a schedule can end after: from the latest one that has a journal, then the following twelve. */
export function endOptions(schedule: FundFeeSchedule, runs: readonly FundFeeRun[]): { beforeAny: boolean; dates: string[] } {
  const drafted = runs.filter((run) => run.scheduleId === schedule.scheduleId && run.journalEntryId).map((run) => run.effectiveDate).sort().at(-1);
  const dates: string[] = [];
  for (let date = drafted ?? schedule.firstRunOn; dates.length < 13 && (!schedule.lastRunOn || date <= schedule.lastRunOn); date = monthEndAfter(date, MONTHS[schedule.cadence])) dates.push(date);
  return { beforeAny: !drafted, dates };
}

/** New terms for the same fee, starting the day after the ended schedule's last run. */
export function continueForm(schedule: FundFeeSchedule): FeeForm {
  const fresh = neverRuns(schedule) || !schedule.lastRunOn;
  const text = (value: number | null) => value === null ? "" : String(value);
  return {
    kind: schedule.kind, entityId: schedule.entityId, cadence: schedule.cadence, endsOn: "", fundAccountId: "",
    firstRunOn: fresh ? schedule.firstRunOn : monthEndAfter(schedule.lastRunOn!, MONTHS[schedule.cadence]),
    accrueFrom: schedule.kind === "performance-fee-accrual" ? "" : fresh ? schedule.accrueFrom ?? ""
      : new Date(Date.parse(`${schedule.lastRunOn}T00:00:00Z`) + 86_400_000).toISOString().slice(0, 10),
    ratePercent: text(schedule.terms.ratePercent), yearBasisDays: text(schedule.terms.yearBasisDays), highWaterMark: text(schedule.terms.highWaterMark),
    hurdleAmount: text(schedule.terms.hurdleAmount), crystallize: schedule.terms.crystallize, annualAmount: text(schedule.terms.annualAmount), expenseId: schedule.terms.expenseId ?? ""
  };
}

export const feeName = (item: { kind: FundFeeKind; expenseId: string | null }) => item.expenseId ? `${KIND_LABELS[item.kind]}: ${item.expenseId}` : KIND_LABELS[item.kind];

export function termsText(schedule: FundFeeSchedule, currency: string): string {
  const { terms } = schedule;
  const money = (value: number | null) => value === null ? "not stated" : formatCurrencyAmount(value, currency);
  const basis = `${terms.yearBasisDays ?? "unstated"}-day year`;
  if (schedule.kind === "fund-expense-accrual") return `${money(terms.annualAmount)} a year, ${basis}`;
  const rate = terms.ratePercent === null ? "Rate not stated" : `${terms.ratePercent}%`;
  return schedule.kind === "management-fee-accrual" ? `${rate} a year of opening net assets, ${basis}`
    : `${rate} above a high-water mark of ${money(terms.highWaterMark)} and a hurdle of ${money(terms.hurdleAmount)}${terms.crystallize ? ", crystallized" : ""}`;
}

export function scheduleText(schedule: FundFeeSchedule): string {
  if (neverRuns(schedule)) return "Ended before any run";
  return `${CADENCE_LABELS[schedule.cadence]} from ${schedule.firstRunOn}${schedule.lastRunOn ? ` to ${schedule.lastRunOn}` : ""}`;
}

export function feePreviewStatus(run: FundFeePreviewRun, today: string): { label: string; severity: Severity } {
  if (run.periodMissing) return { label: "Period not created yet", severity: "info" };
  if (run.blocker) return { label: "Blocked", severity: "blocked" };
  if (run.amount === 0) return { label: "Nothing to charge", severity: "info" };
  return run.effectiveDate <= today ? { label: "Due now", severity: "review" } : { label: "Upcoming", severity: "ready" };
}

/** The journal memo names the fund and period by id; both are already on the page. */
export const readableBasis = (basis: string | null) => (basis ?? "").replace(/ for \S+ period [0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}(?= \()/i, "");

export function feePreviewDetail(run: FundFeePreviewRun): string {
  if (run.blocker && !run.periodMissing) return run.blocker;
  const known = run.certainty === "AfterPreviousRun" ? "Calculated once the run before it is posted."
    : run.certainty === "Estimate" ? `Estimate from the ledger as it stands now. ${readableBasis(run.basis)}`.trim() : readableBasis(run.basis);
  return run.periodMissing ? `It drafts once the period exists. ${known}`.trim() : known;
}

/** A reduction takes back fee accrued earlier, so it never reads as a charge. */
export const signedAmount = (item: { amount: number | null; reduces: boolean }, currency: string) =>
  item.amount === null ? "Not known yet" : formatCurrencyAmount(item.reduces ? -item.amount : item.amount, currency);

export function feePreviewProblem(runs: readonly FundFeePreviewRun[]): string | null {
  const blocked = runs.find((run) => run.blocker && !run.periodMissing);
  return blocked ? `The ${blocked.effectiveDate} run is blocked: ${blocked.blocker}` : null;
}

export function describeFundFeeError(error: unknown, title: string): FixedAssetError {
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) {
      return { title: "Permission required", detail: "Reading fund fees needs View ledger reports. Changing them needs Manage ledger reports, a signed-in session and access to this fund.", retryable: false };
    }
    if (error.status === 429) return { title, detail: "Too many changes were sent in a short time. Wait a minute, then try again.", retryable: false };
    return { title, detail: error.validationIssues.flatMap((issue) => issue.messages).join(" ") || error.detail || error.message, retryable: error.status >= 500 };
  }
  return { title, detail: "Meridian did not respond. Sending the same schedule again is safe: it is retained once.", retryable: true };
}
