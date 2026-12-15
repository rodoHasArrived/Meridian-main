import { useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { getJson, postJson } from "@/lib/api/http-client";
import { ApiError } from "@/lib/api-errors";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { formatCurrency } from "@/lib/format";
import type { AcquisitionCostEstimate } from "@/types";

interface Plan {
  planName: string;
  currency: string;
  billingPeriod: string;
  usageUnit: string;
  unitsPerHistoricalRequest: number;
  includedUnitsPerPeriod: number | null;
  unitsUsedThisPeriod: number | null;
  usageAsOf: string | null;
  fixedFeePerPeriod: number | null;
  overageAllowed: boolean;
  overageUnitPrice: number | null;
  verification: string;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  sourceUrl: string | null;
}
interface Schedule { revision: string; periods: Plan[] }
interface Comparison {
  current: AcquisitionCostEstimate | null;
  proposed: AcquisitionCostEstimate;
  incompleteReason?: string;
}

function summary(cost: AcquisitionCostEstimate | null) {
  if (!cost) return "No applicable plan";
  if (!cost.isComplete || cost.incrementalCharge == null || cost.modeledPeriodTotal == null) return "Incomplete";
  if (!cost.overageAllowed && cost.exceedsPlanAllowance) return "Over allowance · excess requests would be refused";
  const money = (value: number) => formatCurrency(value, { currency: cost.currency, maximumFractionDigits: 6 });
  return `${cost.currency} ${money(cost.incrementalCharge)} additional · ${money(cost.modeledPeriodTotal)} period total`;
}

const selectClass = "block min-h-9 w-full rounded-md border border-border bg-background px-2 text-sm";

export function PricingEditor({ provider, requests }: { provider: string; requests: number }) {
  const [schedule, setSchedule] = useState<Schedule>();
  const [editing, setEditing] = useState<Plan | null>();
  const [comparison, setComparison] = useState<Comparison>();
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  const query = `?provider=${encodeURIComponent(provider)}`;
  const url = UI_API_ROUTES.BackfillPricing + query;
  const today = new Date().toISOString().slice(0, 10);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setMessage("");
    try {
      await action();
    } catch (error) {
      setComparison(undefined);
      setMessage(error instanceof ApiError && error.detail
        ? error.detail : "Could not complete the request. Reload the periods and review the draft before retrying.");
    } finally {
      setBusy(false);
    }
  }

  function edit(plan?: Plan | null) {
    setEditing(plan);
    setComparison(undefined);
    setMessage("");
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!schedule) return;
    const fields = Object.fromEntries(new FormData(event.currentTarget));
    const number = (name: string) => fields[name] ? Number(fields[name]) : null;
    // After a reload, only rebind the draft to a uniquely identifiable period.
    const matching = schedule.periods.filter(p => p.effectiveFrom === editing?.effectiveFrom);
    const target = editing && schedule.periods.includes(editing) ? editing : matching.length === 1 ? matching[0] : undefined;
    const editIndex = editing ? (target ? schedule.periods.indexOf(target) : -1) : null;
    if (editIndex === -1) {
      setMessage("The original period moved. Review the new dates and choose the period to edit again.");
      return;
    }
    const draft = {
      revision: schedule.revision, editIndex, sampleDate: fields.sampleDate, sampleRequests: number("sampleRequests"),
      terms: {
        planName: fields.planName, currency: fields.currency, usageUnit: fields.usageUnit,
        billingPeriod: fields.billingPeriod, verification: fields.verification,
        effectiveFrom: fields.effectiveFrom, effectiveTo: fields.effectiveTo,
        unitsPerHistoricalRequest: number("unitsPerHistoricalRequest"),
        fixedFeePerPeriod: number("fixedFeePerPeriod"), includedUnitsPerPeriod: number("includedUnitsPerPeriod"),
        unitsUsedThisPeriod: number("unitsUsedThisPeriod"), usageAsOf: fields.usageAsOf ? `${fields.usageAsOf}Z` : null,
        overageAllowed: fields.overageAllowed === "yes", overageUnitPrice: number("overageUnitPrice"),
        sourceUrl: editing?.sourceUrl ?? null
      }
    };
    void run(async () => {
      if (!comparison) {
        setComparison(await postJson<Comparison>(UI_API_ROUTES.BackfillPricingPreview + query, draft));
        return;
      }
      await postJson(url, draft);
      edit();
      setSchedule(undefined);
      setMessage("Revision saved. Preview the backfill again to use the updated terms. Earlier receipts stay unchanged.");
    });
  }

  return (
    <div className="space-y-3 rounded-md border border-border p-3 text-xs">
      <Button size="sm" variant="outline" disabled={busy} onClick={() => void run(async () => {
        setSchedule(await getJson<Schedule>(url));
        setComparison(undefined);
      })}>{schedule ? "Reload periods" : "Manage pricing terms"}</Button>
      {schedule && <>
        <p>Provider-wide estimates for {provider}. All amounts are estimates. No invoices are issued.</p>
        {schedule.periods.map((plan, i) => (
          <div key={i} className="space-y-1 border-t border-border pt-2">
            <p className="font-semibold">{plan.planName} · {plan.effectiveFrom ?? "Open start"} – {plan.effectiveTo ?? "Open end"}</p>
            <p>{plan.billingPeriod} · {plan.currency} {plan.fixedFeePerPeriod ?? "unknown fee"} · {plan.verification}</p>
            <p>{plan.includedUnitsPerPeriod ?? "Unknown"} {plan.usageUnit} included · {plan.unitsUsedThisPeriod ?? "Unknown"} used as of {plan.usageAsOf ?? "unknown"}</p>
            <p>Overage · {plan.overageAllowed ? `${plan.currency} ${plan.overageUnitPrice ?? "unknown"} per unit` : "Refused"}</p>
            {editing === undefined && <Button size="sm" variant="outline" onClick={() => edit(plan)}>Edit period</Button>}
          </div>
        ))}
        {editing === undefined ? <Button size="sm" onClick={() => edit(null)}>Add period</Button> : (
          <form onSubmit={submit} onChange={() => { setComparison(undefined); setMessage(""); }}>
            <fieldset disabled={busy} className="grid gap-3 sm:grid-cols-2">
              <legend className="mb-2 font-semibold">Pricing terms · UTC dates inclusive</legend>
              <label>Plan name<Input required name="planName" defaultValue={editing?.planName} /></label>
              <label>Currency<Input required pattern="[A-Z]{3}" name="currency" defaultValue={editing?.currency ?? "USD"} /></label>
              <label>Effective from<Input required type="date" name="effectiveFrom" defaultValue={editing?.effectiveFrom ?? today} /></label>
              <label>Effective through<Input required type="date" name="effectiveTo" defaultValue={editing?.effectiveTo ?? ""} /></label>
              <label>Billing period<select className={selectClass} name="billingPeriod" defaultValue={editing?.billingPeriod}>
                <option>monthly</option><option>daily</option><option>annual</option>
              </select></label>
              <label>Fixed fee per period<Input type="number" min="0" step="any" name="fixedFeePerPeriod" defaultValue={editing?.fixedFeePerPeriod ?? ""} /></label>
              <label>Usage unit<select className={selectClass} name="usageUnit" defaultValue={editing?.usageUnit}>
                <option>requests</option><option>credits</option>
              </select></label>
              <label>Units per request<Input required type="number" min="1" name="unitsPerHistoricalRequest" defaultValue={editing?.unitsPerHistoricalRequest ?? 1} /></label>
              <label>Included units<Input type="number" min="0" name="includedUnitsPerPeriod" defaultValue={editing?.includedUnitsPerPeriod ?? ""} /></label>
              <label>Units used this period<Input type="number" min="0" name="unitsUsedThisPeriod" defaultValue={editing?.unitsUsedThisPeriod ?? ""} /></label>
              <label>Usage timestamp (UTC)<Input type="datetime-local" step="any" name="usageAsOf" defaultValue={editing?.usageAsOf ? new Date(editing.usageAsOf).toISOString().slice(0, 23) : ""} /></label>
              <label>Verification status<select className={selectClass} name="verification" defaultValue={editing?.verification}>
                <option>unverified</option><option>user-configured</option><option>vendor-documented</option><option>estimated</option><option>verified</option>
              </select></label>
              <label>Overage allowed<select className={selectClass} name="overageAllowed" defaultValue={editing?.overageAllowed === false ? "no" : "yes"}>
                <option>yes</option><option>no</option>
              </select></label>
              <label>Overage price per unit<Input type="number" min="0" step="any" name="overageUnitPrice" defaultValue={editing?.overageUnitPrice ?? ""} /></label>
              <label>Sample requests<Input required type="number" min="0" name="sampleRequests" defaultValue={requests} /></label>
              <label>Sample date<Input required type="date" name="sampleDate" defaultValue={editing?.usageAsOf?.slice(0, 10) ?? today} /></label>
              {comparison && <div role="status" className="rounded-md bg-secondary/40 p-3 sm:col-span-2">
                <p>Sample estimates use recorded operator usage. Backfill previews can also use daily usage observed by the host.</p>
                <p>Current estimate · {summary(comparison.current)}</p>
                <p className="font-semibold">Proposed estimate · {summary(comparison.proposed)}</p>
                {comparison.incompleteReason && <p>{comparison.incompleteReason}</p>}
              </div>}
              <div className="flex gap-2 sm:col-span-2">
                <Button size="sm" type="submit" disabled={!!comparison?.incompleteReason}>{comparison ? "Save revision" : "Preview estimate"}</Button>
                <Button size="sm" variant="outline" type="button" onClick={() => edit()}>Cancel</Button>
              </div>
            </fieldset>
          </form>
        )}
      </>}
      {message && <p role="alert">{message}</p>}
    </div>
  );
}
