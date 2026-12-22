// Decisions behind Accounting → Fixed assets: what a registration still needs, how the asset's own
// history is stated, and how schedules and runs read. Depreciation itself is calculated by the server.
import { isApiError } from "@/lib/api-errors";
import type {
  DepreciationCadence, DepreciationPreviewRun, DepreciationRun, FixedAssetBookScope, FixedAssetPosition, RegisterFixedAssetRequest
} from "@/lib/api/fixed-assets.api";
import { formatCurrencyAmount } from "@/lib/format";

export const METHOD_LABELS = { StraightLine: "Straight line", DecliningBalance: "Declining balance", UnitsOfProduction: "Units of production" } as const;
export const CADENCE_LABELS: Record<DepreciationCadence, string> = { Monthly: "Every month", Quarterly: "Every three months", SemiAnnually: "Every six months", Annually: "Every year" };

export interface AssetForm {
  displayName: string;
  cost: string;
  salvageValue: string;
  inServiceDate: string;
  usefulLifeMonths: string;
  method: "StraightLine" | "DecliningBalance";
  factor: string;
  evidenceUri: string;
  /** Asked only when the asset entered service before this month. */
  earlier: "" | "none" | "recorded";
  recordedThrough: string;
}

export const EMPTY_ASSET_FORM: AssetForm = {
  displayName: "", cost: "", salvageValue: "0", inServiceDate: "", usefulLifeMonths: "", method: "StraightLine", factor: "2",
  evidenceUri: "", earlier: "", recordedThrough: ""
};

const MONEY = /^\d{1,13}(\.\d{1,2})?$/;

export function isMonthEnd(date: string): boolean {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  return match !== null && Number(match[3]) === new Date(Date.UTC(Number(match[1]), Number(match[2]), 0)).getUTCDate();
}

function dayBefore(date: string): string {
  return new Date(Date.parse(`${date}T00:00:00Z`) - 86_400_000).toISOString().slice(0, 10);
}

/** Months before this one have ended, so whether they are already in the ledger has to be stated. */
export function needsEarlierAnswer(inServiceDate: string, today: string): boolean {
  return Boolean(inServiceDate) && inServiceDate.slice(0, 7) < today.slice(0, 7);
}

export function assetFormProblem(form: AssetForm, today: string): string | null {
  if (!form.displayName.trim()) return "Name the asset.";
  if (!MONEY.test(form.cost) || Number(form.cost) <= 0) return "Enter the cost as a positive amount with at most two decimals and no separators.";
  if (!MONEY.test(form.salvageValue)) return "Enter the salvage value with at most two decimals and no separators, or 0.";
  if (Number(form.salvageValue) > Number(form.cost)) return "The salvage value cannot exceed the cost.";
  if (!form.inServiceDate) return "Enter the date the asset entered service.";
  if (!/^[1-9]\d{0,3}$/.test(form.usefulLifeMonths)) return "Enter the useful life in whole months.";
  if (form.method === "DecliningBalance" && !(Number(form.factor) > 0)) return "Enter a declining-balance factor above zero, such as 2 for double-declining.";
  if (needsEarlierAnswer(form.inServiceDate, today)) {
    const problem = earlierProblem(form.earlier, form.recordedThrough, form.inServiceDate);
    if (problem) return problem;
  }
  return form.evidenceUri.trim() ? null : "Enter where the invoice or other source is kept.";
}

export function earlierProblem(earlier: AssetForm["earlier"], recordedThrough: string, inServiceDate: string): string | null {
  if (!earlier) return "Say whether depreciation before this month is already in the ledger.";
  if (earlier === "none") return null;
  if (!isMonthEnd(recordedThrough)) return "Enter the last day of the last month already depreciated.";
  return recordedThrough < inServiceDate ? "That month is before the asset entered service." : null;
}

/** The register reads a date before the in-service date as "none recorded". */
export function depreciatedThroughFor(earlier: AssetForm["earlier"], recordedThrough: string, inServiceDate: string): string | null {
  return earlier === "recorded" ? recordedThrough : earlier === "none" ? dayBefore(inServiceDate) : null;
}

export function buildRegistration(form: AssetForm, scope: FixedAssetBookScope, currency: string, assetId: string, today: string): RegisterFixedAssetRequest {
  return {
    ...scope,
    asset: {
      assetId, displayName: form.displayName.trim(), currency, cost: Number(form.cost), salvageValue: Number(form.salvageValue),
      inServiceDate: form.inServiceDate, usefulLifeMonths: Number(form.usefulLifeMonths), method: form.method,
      decliningBalanceFactor: form.method === "DecliningBalance" ? Number(form.factor) : 2
    },
    evidenceUri: form.evidenceUri.trim(),
    retiredOn: null,
    depreciatedThrough: needsEarlierAnswer(form.inServiceDate, today) ? depreciatedThroughFor(form.earlier, form.recordedThrough, form.inServiceDate) : null
  };
}

/** Resends the registered terms unchanged; the server refuses any other change to them. */
export function reviseAsset(asset: FixedAssetPosition, scope: FixedAssetBookScope, change: { retiredOn?: string; depreciatedThrough?: string | null; evidenceUri: string }): RegisterFixedAssetRequest {
  return {
    ...scope,
    asset: {
      assetId: asset.assetId, displayName: asset.displayName, currency: asset.currency, cost: asset.cost, salvageValue: asset.salvageValue,
      inServiceDate: asset.inServiceDate, usefulLifeMonths: asset.usefulLifeMonths, method: asset.method, decliningBalanceFactor: asset.decliningBalanceFactor
    },
    evidenceUri: change.evidenceUri.trim(),
    retiredOn: change.retiredOn ?? asset.retiredOn,
    depreciatedThrough: change.depreciatedThrough ?? asset.depreciatedThrough
  };
}

export type Severity = "ready" | "review" | "action" | "blocked" | "info";

export function assetStatus(asset: FixedAssetPosition, today: string): { label: string; severity: Severity; detail: string | null } {
  if (asset.retiredOn) {
    return asset.chargedAfterRetirement > 0
      ? { label: "Needs correction", severity: "action", detail: `${formatCurrencyAmount(asset.chargedAfterRetirement, asset.currency, { showCode: true })} was charged for months after ${asset.retiredOn}. Correct it in the journal workbench.` }
      : { label: "Retired", severity: "info", detail: `Retired ${asset.retiredOn}. Record the disposal as its own journal.` };
  }
  if (asset.issue) return { label: "Blocks runs", severity: "blocked", detail: `${asset.issue} Retire it to let the other assets run.` };
  if (asset.withdrawn > 0) return { label: "Withdrawn charge", severity: "action", detail: `${formatCurrencyAmount(asset.withdrawn, asset.currency, { showCode: true })} was rejected, reversed or rebooked. It is not counted here and will not be drafted again; follow it in the journal workbench.` };
  if (asset.depreciatedThrough === null && asset.posted + asset.awaitingPosting === 0 && needsEarlierAnswer(asset.inServiceDate, today)) {
    return { label: "Earlier months undecided", severity: "action", detail: "Say whether depreciation before this month is already in the ledger." };
  }
  return asset.remaining <= 0
    ? { label: "Fully depreciated", severity: "info", detail: null }
    : { label: "Depreciating", severity: "ready", detail: null };
}

export const canStateEarlier = (asset: FixedAssetPosition, today: string) =>
  asset.depreciatedThrough === null && asset.retiredOn === null && needsEarlierAnswer(asset.inServiceDate, today);

export function runStatus(run: DepreciationRun): { label: string; severity: Severity } {
  if (run.state === "NoDraftRequired") return { label: "Nothing to charge", severity: "info" };
  if (run.journalStatus === "Posted" || run.journalStatus === "CloseLocked") return { label: "Posted", severity: "ready" };
  if (run.journalStatus === "Rejected") return { label: "Rejected", severity: "blocked" };
  if (run.journalStatus === "Reversed" || run.journalStatus === "Rebooked") return { label: run.journalStatus, severity: "info" };
  if (run.journalStatus === "Approved") return { label: "Approved, not posted", severity: "review" };
  if (run.journalStatus === "NeedsFix") return { label: "Needs a fix", severity: "action" };
  if (run.state === "Drafted") return { label: "Awaiting approval", severity: "review" };
  return run.state === "Claimed" ? { label: "Interrupted", severity: "action" } : { label: "Blocked", severity: "blocked" };
}

export function previewRunStatus(run: DepreciationPreviewRun, today: string): { label: string; severity: Severity } {
  if (run.periodMissing) return { label: "Period not created yet", severity: "info" };
  if (run.blocker) return { label: "Blocked", severity: "blocked" };
  if (run.amount === 0) return { label: "Nothing to charge", severity: "info" };
  return run.effectiveDate <= today ? { label: "Due now", severity: "review" } : { label: "Upcoming", severity: "ready" };
}

export function previewProblem(runs: readonly DepreciationPreviewRun[]): string | null {
  const blocked = runs.find((run) => run.blocker && !run.periodMissing);
  return blocked ? `The ${blocked.effectiveDate} run is blocked: ${blocked.blocker}` : runs.some((run) => run.amount > 0) ? null : "No run in this preview would charge anything.";
}

export interface FixedAssetError { title: string; detail: string; retryable: boolean }

export function describeFixedAssetError(error: unknown, title: string): FixedAssetError {
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) {
      return { title: "Permission required", detail: "Reading fixed assets needs View ledger reports. Changing them needs Manage ledger reports, a signed-in session and access to this fund.", retryable: false };
    }
    if (error.status === 429) return { title, detail: "Too many changes were sent in a short time. Wait a minute, then try again.", retryable: false };
    return { title, detail: error.validationIssues.flatMap((issue) => issue.messages).join(" ") || error.detail || error.message, retryable: error.status >= 500 };
  }
  return { title, detail: "Meridian did not respond. Sending the same entry again is safe: it is recorded once.", retryable: true };
}
