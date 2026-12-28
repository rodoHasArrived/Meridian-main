import { apiGetJson, apiPostJson, type ApiRequestOptions } from "./http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import type { BookReceiptRun } from "@/types/income-receipt-queue.types";

const decimalFields = new Set(["amount", "expectedAmount", "receivedAmount", "postedAmount", "remainingAmount", "quantity", "journalCashAmount"]);

function validateDecimals(value: unknown): void {
  if (Array.isArray(value)) { value.forEach(validateDecimals); return; }
  if (value === null || typeof value !== "object") return;
  for (const [key, entry] of Object.entries(value)) {
    if (decimalFields.has(key) && !(key === "journalCashAmount" && entry === null) && !isTaxDecimalText(entry)) {
      throw new Error("Receipt evidence contains a non-exact amount. Reload authoritative evidence before continuing.");
    }
    validateDecimals(entry);
  }
}

function validBusinessDate(value: string) {
  if (typeof value !== "string" || !/^\d{4}-\d{2}-\d{2}$/.test(value) || value <= "0001-01-01") return false;
  const date = new Date(value + "T00:00:00Z");
  return Number.isFinite(date.getTime()) && date.toISOString().slice(0, 10) === value;
}

function checkedRun(value: BookReceiptRun, ledgerBookId: string, runId?: string, asOfDate?: string): BookReceiptRun {
  if (!value || value.scope?.ledgerBookId !== ledgerBookId || !value.runId || !Array.isArray(value.items)
      || !Array.isArray(value.coverage) || !value.sourceSnapshot || !validBusinessDate(value.asOfDate)
      || (runId !== undefined && value.runId !== runId) || (asOfDate !== undefined && value.asOfDate !== asOfDate)) {
    throw new Error("Receipt evidence does not match the selected book or retained run.");
  }
  const keys = new Set<string>();
  for (const item of value.items) {
    if (typeof item?.obligationKey !== "string" || !item.obligationKey.trim() || keys.has(item.obligationKey)) {
      throw new Error("Receipt evidence contains a missing or ambiguous obligation key.");
    }
    if (!validBusinessDate(item.dueDate) || typeof item.flowType !== "string" || !item.flowType.trim()
        || typeof item.currency !== "string" || !/^[A-Z]{3}$/.test(item.currency)) {
      throw new Error("Receipt evidence lacks a valid due date, cash type or currency.");
    }
    keys.add(item.obligationKey);
    if (![item.expectedAmount, item.receivedAmount, item.postedAmount, item.remainingAmount].every(isTaxDecimalText)) {
      throw new Error("Receipt evidence contains a non-exact amount. Reload authoritative evidence before continuing.");
    }
  }
  validateDecimals(value);
  return value;
}

export async function getBookReceiptRuns(ledgerBookId: string, options: ApiRequestOptions = {}): Promise<BookReceiptRun[]> {
  const runs = await apiGetJson<BookReceiptRun[]>(`${UI_API_ROUTES.WorkstationBookReceiptRuns}?${new URLSearchParams({ ledgerBookId })}`, { ...options, allowDevelopmentFallback: false, requireCompleteResponse: true });
  if (!Array.isArray(runs)) throw new Error("Retained receipt runs are unavailable.");
  return runs.map(run => checkedRun(run, ledgerBookId));
}

export async function getBookReceiptRun(ledgerBookId: string, runId: string, options: ApiRequestOptions = {}): Promise<BookReceiptRun> {
  const run = await apiGetJson<BookReceiptRun>(`${UI_API_ROUTES.WorkstationBookReceiptRuns}/${encodeURIComponent(runId)}?${new URLSearchParams({ ledgerBookId })}`, { ...options, allowDevelopmentFallback: false, requireCompleteResponse: true });
  return checkedRun(run, ledgerBookId, runId);
}

export async function runBookReceiptQueue(ledgerBookId: string, asOfDate: string, options: ApiRequestOptions = {}): Promise<BookReceiptRun> {
  const run = await apiPostJson<BookReceiptRun>(UI_API_ROUTES.WorkstationBookReceiptRuns, { ledgerBookId, asOfDate }, { ...options, allowDevelopmentFallback: false });
  return checkedRun(run, ledgerBookId, undefined, asOfDate);
}
