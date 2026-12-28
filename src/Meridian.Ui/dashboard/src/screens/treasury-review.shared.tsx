import { type ReactNode, useEffect, useState } from "react";
import { Input } from "@/components/ui/input";
import { Button } from "@/components/ui/button";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatMoney, formatTimestamp, formatUtcDate } from "@/lib/format";
import type { Entry, TreasuryReviewData } from "@/types/treasury-review";

export interface ReviewProps {
  data: TreasuryReviewData;
  save: (id: string, request: () => Promise<{ id: string; warning?: string | null }>, success: string) => void;
}

export const fields = "grid items-end gap-3 md:grid-cols-2 xl:grid-cols-3";
export const box = "grid min-w-0 gap-3 rounded border border-border p-3";
export const secondary = "text-xs text-muted-foreground";
export const missing = "Not reported";

export function money(value?: string | null, currency?: string | null) {
  if (value == null) return missing;
  const parsed = typeof value === "string" && parseExactDecimal(value);
  if (!parsed) return "Amount unavailable";
  return formatMoney(value, { currency: null, decimals: Math.max(2, parsed.scale) }) + " " + (currency || "· Currency unknown");
}

// The host sends calendar dates without a time zone. Keep the same accounting day in every display zone.
export function calendarDay(value?: string | null) {
  if (!value) return missing;
  const day = new Date(value + "T00:00:00Z");
  return Number.isFinite(day.getTime()) && day.toISOString().slice(0, 10) === value ? formatUtcDate(day) : missing;
}

export function dateRange(first?: string | null, last?: string | null) {
  return first === last ? calendarDay(first) : calendarDay(first) + " – " + calendarDay(last);
}

export function when(value?: string | null) {
  return value ? formatTimestamp(value) : missing;
}
export function field(form: FormData, name: string) {
  return String(form.get(name) ?? "").trim();
}

export function Field({ label, name, value, kind = "text", required = false, readOnly = false }: {
  label: string; name: string; value?: string | null; kind?: "amount" | "text" | "date"; required?: boolean; readOnly?: boolean;
}) {
  return <label className="grid gap-1">{label}
    <Input name={name} defaultValue={value ?? ""} required={required} readOnly={readOnly}
      type={kind === "date" ? "date" : "text"} inputMode={kind === "amount" ? "decimal" : undefined}
      pattern={kind === "amount" ? "-?[0-9]+([.][0-9]+)?" : undefined}
      title={kind === "amount" ? "Enter a decimal without a currency sign, percent sign or thousands separators." : undefined} />
  </label>;
}

export function Actions({ submit, cancel }: { submit: string; cancel: () => void }) {
  return <div className="flex flex-wrap gap-2">
    <Button size="sm" type="submit">{submit}</Button>
    <Button size="sm" variant="outline" type="button" onClick={cancel}>Cancel</Button>
  </div>;
}

export function Evidence({ label, children }: { label: string; children: ReactNode }) {
  return <div className="min-w-0 break-words"><dt className={secondary}>{label}</dt><dd>{children ?? missing}</dd></div>;
}

export function current<T extends { observationId: string; supersedes?: string | null }>(entries: Entry<T>[]) {
  const replaced = new Set(entries.map(row => row.observation.supersedes));
  return entries.filter(row => !replaced.has(row.observation.observationId));
}

export type Read<T> = { state: "loading" } | { state: "error"; message: string } | { state: "ready"; value: T };
/** Only render inside a panel keyed to the complete read selection. */
export function useEvidence<T>(load: (signal: AbortSignal) => Promise<T>) {
  const [request] = useState(() => load);
  const [result, setResult] = useState<Read<T>>({ state: "loading" });
  useEffect(() => {
    const controller = new AbortController();
    void request(controller.signal).then(
      value => { if (!controller.signal.aborted) setResult({ state: "ready", value }); },
      reason => { if (!controller.signal.aborted) setResult({ state: "error",
        message: reason instanceof Error ? reason.message : "The evidence could not be read." }); });
    return () => controller.abort();
  }, [request]);
  return result;
}
