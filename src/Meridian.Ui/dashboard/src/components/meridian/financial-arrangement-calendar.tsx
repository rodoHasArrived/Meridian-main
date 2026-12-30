import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import type { FinancialArrangementPreview } from "@/types/financial-arrangement.types";
import { PAYMENT_RULES, type ArrangementDraft } from "./financial-arrangement-draft";

export function ArrangementCalendarFields({ draft, update }: {
  draft: ArrangementDraft;
  update: (change: Partial<ArrangementDraft>) => void;
}) {
  return (
    <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4 md:grid-cols-4">
      <legend>Business days</legend>
      <label className="grid gap-1 font-medium text-muted-foreground">Payment calendar IDs
        <Input aria-label="Payment calendar IDs" value={draft.paymentCalendarIds ?? ""}
          onChange={(e) => update({ paymentCalendarIds: e.target.value })} />
      </label>
      <label className="grid gap-1 font-medium text-muted-foreground">Business-day convention
        <Select aria-label="Business-day convention" value={draft.businessDayConvention ?? ""}
          onChange={(e) => update({ businessDayConvention: e.target.value })}>
          <option value="">Unstated (keep dates)</option>
          {PAYMENT_RULES.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </Select>
      </label>
      <label className="grid gap-1 font-medium text-muted-foreground">Accrual boundaries
        <Select aria-label="Accrual boundaries" value={draft.accrualAdjusted == null ? "" : String(draft.accrualAdjusted)}
          onChange={(e) => update({ accrualAdjusted: e.target.value === "" ? null : e.target.value === "true" })}>
          <option value="">Unstated (keep dates)</option>
          <option value="false">Keep contractual dates</option>
          <option value="true">Apply convention</option>
        </Select>
      </label>
      <label className="grid gap-1 font-medium text-muted-foreground">Payment lag (business days)
        <Input aria-label="Payment lag (business days)" inputMode="numeric" value={draft.paymentLag ?? ""}
          onChange={(e) => update({ paymentLag: e.target.value })} />
      </label>
      <p className="text-muted-foreground md:col-span-4">
        Preview checks installed calendar IDs. Separate IDs with commas to require a business day in every calendar.
        Use WEEKENDS only for Saturday and Sunday closures without holidays.
        {Number(draft.paymentLag) > 0
          ? " A positive lag counts business days after the accrual end, without applying a payment roll first."
          : " The convention moves payment dates. Adjusting accrual boundaries can change interest."}
      </p>
    </fieldset>
  );
}

/** Source coverage and the actual range queried by the kernel are separate facts. */
export function ArrangementCalendarEvidence({ preview }: { preview: FinancialArrangementPreview }) {
  const evidence = preview.engineResult?.evidence;
  if (!evidence?.calendars.length) return null;
  return (
    <div className="grid gap-1" aria-label="Resolved payment calendars">
      {evidence.calendars.map((snapshot) => {
        const calendar = snapshot as {
          calendarId: string; coverageStart: string; coverageEnd: string;
          sourceCoverageStart?: string | null; sourceCoverageEnd?: string | null;
        };
        return (
          <p key={calendar.calendarId}>
            {calendar.calendarId} · queried {calendar.coverageStart} to {calendar.coverageEnd} · source coverage {calendar.sourceCoverageStart ?? "start unspecified"} to {calendar.sourceCoverageEnd ?? "end unspecified"}
          </p>
        );
      })}
      {evidence.warnings.filter((w) => w.startsWith("CalendarCoverageExceeded:")).map((w) => (
        <p key={w} role="alert">Holiday coverage is incomplete. Verify adjusted dates before relying on this preview. {w}</p>
      ))}
    </div>
  );
}
