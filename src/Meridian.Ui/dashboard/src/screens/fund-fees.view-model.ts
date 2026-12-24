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
  cadence: FundFeeScheduleInput["cadence"];
  firstRunOn: string;
  endsOn: string;
  accrueFrom: string;
  ratePercent: string;
  yearBasisDays: string;
  highWaterMark: string;
  highWaterMarkDate: string;
  openingBalanceDate: string;
  hurdleAmount: string;
  crystallize: boolean;
  annualAmount: string;
  expenseId: string;
  fundAccountId: string;
}

export const EMPTY_FEE_FORM: FeeForm = {
  kind: "management-fee-accrual", entityId: "", cadence: "Monthly", firstRunOn: "", endsOn: "", accrueFrom: "", ratePercent: "", yearBasisDays: "",
  highWaterMark: "", highWaterMarkDate: "", openingBalanceDate: "", hurdleAmount: "", crystallize: false, annualAmount: "", expenseId: "", fundAccountId: ""
};

const monthsBetween = (from: string, to: string) => (Number(to.slice(0, 4)) - Number(from.slice(0, 4))) * 12 + Number(to.slice(5, 7)) - Number(from.slice(5, 7));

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
    if (!form.highWaterMarkDate) return "Enter the date the high-water mark was measured at.";
    if (!MONEY.test(form.hurdleAmount)) return "Enter the hurdle amount with at most two decimals and no separators, or 0.";
  } else if (!form.yearBasisDays) return "Choose the year basis stated in the agreement.";
  if (!isMonthEnd(form.firstRunOn)) return "Enter the first run as the last day of a month.";
  if (form.kind === "performance-fee-accrual" && form.highWaterMarkDate >= form.firstRunOn) return "The high-water mark date must be before the first run.";
  if (form.endsOn && (!isMonthEnd(form.endsOn) || form.endsOn < form.firstRunOn)) return "The last run must be a month end on or after the first.";
  if (form.endsOn && monthsBetween(form.firstRunOn, form.endsOn) % MONTHS[form.cadence] !== 0) return "The last run must be one of the schedule's own run dates.";
  if (form.kind === "performance-fee-accrual") {
    if (!form.highWaterMarkDate) return "Enter the date of the high-water mark: the close it was measured at.";
    if (form.highWaterMarkDate >= form.firstRunOn) return "The date of the high-water mark must be before the first run.";
    return form.openingBalanceDate && (form.openingBalanceDate < form.highWaterMarkDate || form.openingBalanceDate >= form.firstRunOn)
      ? "The opening balance date must be on or after the date of the high-water mark and before the first run." : null;
  }
  return form.accrueFrom > form.firstRunOn ? "The first accrual day cannot be after the first run." : null;
}

/** Sends only the terms the chosen kind uses, so a leftover value cannot be mistaken for a reviewed one. */
export function buildFeeInput(form: FeeForm, scope: FundFeeBookScope, evidence: Record<string, unknown>): FundFeeScheduleInput {
  const expense = form.kind === "fund-expense-accrual";
  const performance = form.kind === "performance-fee-accrual";
  return {
    fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId, entityId: form.entityId.trim(), kind: form.kind, cadence: form.cadence,
    firstRunOn: form.firstRunOn, endsOn: form.endsOn || null, accrueFrom: performance ? null : form.accrueFrom || null,
    ratePercent: expense ? null : Number(form.ratePercent), yearBasisDays: performance ? null : Number(form.yearBasisDays),
    highWaterMark: performance ? Number(form.highWaterMark) : null, highWaterMarkDate: performance ? form.highWaterMarkDate : null,
    openingBalanceDate: performance ? form.openingBalanceDate || null : null, hurdleAmount: performance ? Number(form.hurdleAmount) : null,
    crystallize: performance && form.crystallize, annualAmount: expense ? Number(form.annualAmount) : null,
    expenseId: expense ? form.expenseId.trim() : null, fundAccountId: form.fundAccountId.trim() || null, evidence: [evidence]
  };
}

function monthEndAfter(date: string, months: number): string {
  const [year, month] = date.split("-").map(Number) as [number, number];
  return new Date(Date.UTC(year, month + months, 0)).toISOString().slice(0, 10);
}

const addDays = (date: string, days: number) => new Date(Date.parse(`${date}T00:00:00Z`) + days * 86_400_000).toISOString().slice(0, 10);

/** The schedule's run at an index, stepped from its first run exactly as the server steps it. */
function runDate({ cadence, monthEnd, firstRunOn }: FundFeeSchedule, index: number): string {
  if (cadence === "Daily" || cadence === "Weekly") return addDays(firstRunOn, index * (cadence === "Daily" ? 1 : 7));
  const last = monthEndAfter(firstRunOn, index * MONTHS[cadence]);
  const day = firstRunOn.slice(8);
  return monthEnd || day > last.slice(8) ? last : `${last.slice(0, 8)}${day}`;
}

export const neverRuns = (schedule: FundFeeSchedule) => schedule.lastRunOn !== null && schedule.lastRunOn < schedule.firstRunOn;
/** A schedule ended ahead of time keeps running until its last run, so it is not "ended" before then. */
export const hasEnded = (schedule: FundFeeSchedule, today: string) => schedule.lastRunOn !== null && (neverRuns(schedule) || schedule.lastRunOn < today);

/** The runs a schedule can end after: from the latest one that has a journal, then the following twelve. */
export function endOptions(schedule: FundFeeSchedule, runs: readonly FundFeeRun[]): { beforeAny: boolean; dates: string[] } {
  const drafted = runs.filter((run) => run.scheduleId === schedule.scheduleId && run.journalEntryId).map((run) => run.effectiveDate).sort().at(-1);
  const dates: string[] = [];
  for (let index = 0; dates.length < 13; index++) {
    const date = runDate(schedule, index);
    if (schedule.lastRunOn && date > schedule.lastRunOn) break;
    if (!drafted || date >= drafted) dates.push(date);
  }
  return { beforeAny: !drafted, dates };
}

/** New terms for the same fee, starting the day after the ended schedule's last run. Crystallizing is chosen again each time. */
export function continueForm(schedule: FundFeeSchedule): FeeForm {
  const fresh = neverRuns(schedule) || !schedule.lastRunOn;
  const from = fresh ? schedule.accrueFrom ?? "" : addDays(schedule.lastRunOn!, 1);
  // This page schedules month ends only, so another rhythm moves to the first month end that closes one interval.
  const cadence = schedule.cadence === "Daily" || schedule.cadence === "Weekly" ? "Monthly" : schedule.cadence;
  const next = fresh ? monthEndAfter(schedule.firstRunOn, 0) : isMonthEnd(schedule.lastRunOn!)
    ? monthEndAfter(schedule.lastRunOn!, MONTHS[cadence]) : monthEndAfter(schedule.lastRunOn!, MONTHS[cadence] - 1);
  const text = (value: number | null) => value === null ? "" : String(value);
  return {
    kind: schedule.kind, entityId: schedule.entityId, cadence, endsOn: "", fundAccountId: "",
    firstRunOn: next,
    accrueFrom: schedule.kind === "performance-fee-accrual" ? "" : from,
    ratePercent: text(schedule.terms.ratePercent), yearBasisDays: text(schedule.terms.yearBasisDays), highWaterMark: text(schedule.terms.highWaterMark),
    highWaterMarkDate: schedule.terms.highWaterMarkDate ?? "", openingBalanceDate: schedule.terms.openingBalanceDate ?? "",
    hurdleAmount: text(schedule.terms.hurdleAmount), crystallize: false, annualAmount: text(schedule.terms.annualAmount), expenseId: schedule.terms.expenseId ?? ""
  };
}

export const feeName = (item: { kind: FundFeeKind; expenseId: string | null }) => item.expenseId ? `${KIND_LABELS[item.kind]}: ${item.expenseId}` : KIND_LABELS[item.kind];

export function termsText(schedule: FundFeeSchedule, currency: string): string {
  const { terms } = schedule;
  const money = (value: number | null) => value === null ? "not stated" : formatCurrencyAmount(value, currency);
  const basis = `${terms.yearBasisDays ?? "unstated"}-day year`;
  if (schedule.kind === "fund-expense-accrual") return `${money(terms.annualAmount)} a year, ${basis}`;
  const rate = terms.ratePercent === null ? "Rate not stated" : `${terms.ratePercent}%`;
  if (schedule.kind === "management-fee-accrual") return `${rate} a year of opening net assets, ${basis}`;
  const opened = terms.openingBalanceDate ? `, books opened ${terms.openingBalanceDate}` : "";
  return `${rate} above a high-water mark of ${money(terms.highWaterMark)} ${terms.highWaterMarkDate ? `at ${terms.highWaterMarkDate}` : "with no date"} and a hurdle of ${money(terms.hurdleAmount)}${opened}${terms.crystallize ? ", crystallized" : ""}`;
}

export function scheduleText(schedule: FundFeeSchedule): string {
  if (neverRuns(schedule)) return "Ended before any run";
  const often = schedule.cadence === "Daily" ? "Every day" : schedule.cadence === "Weekly" ? "Every week" : CADENCE_LABELS[schedule.cadence];
  return `${often} from ${schedule.firstRunOn}${schedule.lastRunOn ? ` to ${schedule.lastRunOn}` : ""}`;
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
