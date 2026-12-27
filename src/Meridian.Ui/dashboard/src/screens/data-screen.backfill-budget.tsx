import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { getJson, postJson, putJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BackfillQuotaEstimate } from "@/types";

type Budget = { reserveHeadroomPercent: number; maxConcurrentRequests?: number | null; enforceDailyAllowance: boolean };
type Provider = { id: string; displayName: string; active: Budget; saved: Budget };
type Snapshot = { canEdit: boolean; providers: Provider[]; defaults: Budget };
type Comparison = { active: BackfillQuotaEstimate; draft: BackfillQuotaEstimate };
type Example = { provider: string; symbols: string; from: string; to: string; resumeFromCheckpoint?: boolean };

const route = UI_API_ROUTES.BackfillProviders + "/budgets";
const sameBudget = (a: Budget, b: Budget) =>
  a.reserveHeadroomPercent === b.reserveHeadroomPercent &&
  (a.maxConcurrentRequests ?? null) === (b.maxConcurrentRequests ?? null) &&
  a.enforceDailyAllowance === b.enforceDailyAllowance;

const describe = (policy: Budget) =>
  `${policy.reserveHeadroomPercent}% reserved · ${policy.maxConcurrentRequests == null ? "no concurrency cap" : `cap of ${policy.maxConcurrentRequests}`} · daily enforcement ${policy.enforceDailyAllowance ? "on" : "off"}`;

function Allowance({ title, quota }: { title: string; quota: BackfillQuotaEstimate }) {
  const queue = quota.queuedCommitment;
  return (
    <div className="space-y-1 rounded-md border border-border p-3">
      <h4 className="font-medium">{title}</h4>
      <p>{quota.backfillRequestsPerWindow == null ? "Window allowance unavailable" :
        `${quota.backfillRequestsPerWindow} ${quota.quotaUnit ?? "requests"} per ${quota.windowSeconds}s`}</p>
      <p>{quota.dailyBackfillAllowance == null ? "Daily allowance unavailable" :
        `${quota.dailyBackfillAllowance} per day · ${queue?.dailyRemainingAfterCommitments ?? "unknown"} left after commitments`}</p>
      <p className="font-medium">{!queue ? "Queue admission unknown" : queue.wouldBeRefused ? "Queue would refuse" :
        quota.exceedsBudget ? "Queue would admit with pacing" : "Queue would admit"}</p>
      <p className="text-xs text-muted-foreground">{queue?.basis ?? quota.uncertainty}</p>
    </div>
  );
}

export function BackfillBudgetEditor({ example }: { example: Example }) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [id, setId] = useState("");
  const [reserve, setReserve] = useState("");
  const [cap, setCap] = useState("");
  const [enforce, setEnforce] = useState(false);
  const [job, setJob] = useState({ ...example, symbols: example.symbols || "AAPL, MSFT, SPY" });
  const [preview, setPreview] = useState<Comparison>();
  const { status, start, succeed, fail, finish, invalidate } = useRequestLifecycle({ operation: "backfill-budget" });
  const provider = snapshot?.providers.find(item => item.id === id);
  const valid = /^\d+$/.test(reserve) && Number(reserve) <= 99 &&
    (cap === "" || (/^\d+$/.test(cap) && Number(cap) > 0 && Number(cap) <= 2147483647));
  const draft = { reserveHeadroomPercent: Number(reserve), maxConcurrentRequests: cap ? Number(cap) : null, enforceDailyAllowance: enforce };
  const symbols = job.symbols.split(/[,\s]+/).filter(Boolean);
  const busy = status.inFlight;

  function populate(policy: Budget) {
    setReserve(String(policy.reserveHeadroomPercent));
    setCap(policy.maxConcurrentRequests?.toString() ?? "");
    setEnforce(policy.enforceDailyAllowance);
    setPreview(undefined);
  }

  async function run(action: "load" | "preview" | "save") {
    const token = start({ busyMode: "drop", runningMessage: action === "save" ? "Saving budget…" : action === "load" ? "Loading budgets…" : "Checking allowance…" });
    if (!token) return;
    const options = { signal: token.signal, allowDevelopmentFallback: false };
    setPreview(undefined);
    try {
      if (action === "preview") {
        const result = await postJson<Comparison>(route + "/preview", {
          draft, job: { provider: id, symbols, resumeFromCheckpoint: job.resumeFromCheckpoint ?? false, from: job.from || null, to: job.to || null }
        }, options);
        if (!token.isCurrent()) return;
        setPreview(result);
        succeed(token, { message: "Preview only. No job submitted." });
      } else {
        const data = action === "load" ? await getJson<Snapshot>(route, options) :
          (await putJson<{ snapshot: Snapshot }>(route + "/" + encodeURIComponent(id), draft, options)).snapshot;
        if (!token.isCurrent()) return;
        const selected = data.providers.find(item => item.id === (id || example.provider)) ?? data.providers[0];
        setSnapshot(data);
        setId(selected?.id ?? "");
        if (selected) populate(selected.saved);
        if (action === "save") window.dispatchEvent(new Event("meridian:configuration-saved"));
        succeed(token, { message: action === "save" ? "Budget saved." : "" });
      }
    } catch (error) {
      if (!token.signal.aborted) fail(token, error);
    } finally {
      finish(token);
    }
  }

  return (
    <details className="rounded-md border border-border bg-card p-4" onToggle={event => {
      if (event.currentTarget.open && !snapshot && !busy) void run("load");
    }}>
      <summary className="cursor-pointer font-medium">Operational backfill budget</summary>
      <div className="mt-3 space-y-3 text-sm">
        <p>These limits apply to shared host backfills. Your vendor account entitlement stays the same. Running jobs keep their original settings.</p>
        <Button variant="outline" size="sm" disabled={busy} onClick={() => void run("load")}>Reload budgets</Button>
        {snapshot && !provider && <p>No historical providers available.</p>}
        {snapshot && provider && <>
          <label className="block">Historical provider
            <Select value={id} disabled={busy} onChange={event => {
              const next = snapshot.providers.find(item => item.id === event.target.value);
              if (next) { invalidate({ resetStatus: true }); setId(next.id); populate(next.saved); }
            }}>
              {snapshot.providers.map(item => <option key={item.id} value={item.id}>{item.displayName}</option>)}
            </Select>
          </label>
          <p>Defaults · {describe(snapshot.defaults)}</p>
          <p>Active for new jobs · {describe(provider.active)}</p>
          {!sameBudget(provider.active, provider.saved) &&
            <p role="alert">Saved but not applied · {describe(provider.saved)}. The previous budget remains active. Check host configuration before restarting.</p>}
          {!snapshot.canEdit && <p>Read only. Changes require Manage Providers and Modify Config permissions.</p>}
          <fieldset disabled={!snapshot.canEdit || busy} onChange={() => { invalidate({ resetStatus: true }); setPreview(undefined); }} className="space-y-3">
            <div className="grid items-end gap-3 sm:grid-cols-3">
              <label>Reserved headroom (%)<Input inputMode="numeric" value={reserve} onChange={event => setReserve(event.target.value)} /></label>
              <label>Backfill concurrency cap<Input inputMode="numeric" placeholder="No cap" value={cap} onChange={event => setCap(event.target.value)} /></label>
              <Checkbox label="Enforce daily allowance" checked={enforce} onCheckedChange={setEnforce} />
            </div>
            {!valid && <p role="alert">Enter a whole percentage from 0 to 99 and a positive whole-number cap or leave the cap blank.</p>}
            <p className="text-muted-foreground">With enforcement on, the queue refuses work over the remaining daily allowance when a daily limit is known. Otherwise, shared rate limits pace requests.</p>
            <div className="grid gap-3 sm:grid-cols-3">
              <label>Example symbols<Input value={job.symbols} onChange={event => setJob({ ...job, symbols: event.target.value })} /></label>
              <label>From<Input type="date" value={job.from} onChange={event => setJob({ ...job, from: event.target.value })} /></label>
              <label>Through<Input type="date" value={job.to} onChange={event => setJob({ ...job, to: event.target.value })} /></label>
            </div>
            <p className="text-xs text-muted-foreground">Daily bars · blank dates use the default one-year range ending today. {job.resumeFromCheckpoint && "Retained coverage is excluded."}</p>
            <Button variant="outline" disabled={!valid || !symbols.length} onClick={() => void run("preview")}>Preview allowance</Button>
            {preview && <div aria-live="polite" className="space-y-2">
              <p>Admission reflects the budget only. The host rechecks queue capacity and usage on submission.</p>
              <p>Estimated demand · {preview.draft.expectedRequests ?? "unknown"} {preview.draft.quotaUnit ?? "requests"}</p>
              <div className="grid gap-3 sm:grid-cols-2">
                <Allowance title="Active" quota={preview.active} />
                <Allowance title="Draft" quota={preview.draft} />
              </div>
            </div>}
            <div className="flex flex-wrap gap-2">
              <Button disabled={!valid || sameBudget(draft, provider.saved)} onClick={() => void run("save")}>Save budget</Button>
              <Button variant="outline" onClick={() => { invalidate({ resetStatus: true }); populate(snapshot.defaults); }}>Reset to defaults</Button>
            </div>
          </fieldset>
        </>}
        {status.error ? <p role="alert">{status.error}</p> : <p role="status">{status.message}</p>}
      </div>
    </details>
  );
}
