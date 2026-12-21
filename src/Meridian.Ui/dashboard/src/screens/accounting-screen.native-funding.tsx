import { ReceiptDependencies } from "./accounting-screen.receipt-dependencies";
import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { previewAccountFunding } from "@/lib/api/account-oversight.api";
import type { AccountCashForecastLadder, AccountCashForecastSnapshot, AccountFundingPreview, OversightScope } from "@/types/account-oversight";

function FundingResult({ ladder }: { ladder: AccountCashForecastLadder }) {
  const summary = ladder.isDecisionReady && ladder.liquidity;
  return <div className="space-y-1 text-sm tabular-nums">
    <h4 className="font-semibold">{ladder.baseCurrency} · Opening {ladder.isDecisionReady ? ladder.openingCash : "unavailable"} · Reserve {ladder.minimumCashThreshold}</h4>
    {summary ? <>
      <p>Minimum {summary.minimumCash} on {summary.minimumCashDate} · Funding required {summary.additionalFundingRequired}</p>
      <p>First breach {summary.firstBreachDate ?? "None"} · Recovery {summary.firstBreachDate ? summary.firstRecoveryDate ?? "None within horizon" : "Not applicable"}</p>
    </> : <p>{ladder.blockingReasons.join(" ") || "Daily funding unavailable for this forecast."}</p>}
    {ladder.isDecisionReady && <details><summary>Bucket balances</summary>
      {ladder.buckets.map(row => <p key={row.bucketEnd}>{row.bucketEnd} · {row.cumulativeCash}</p>)}
    </details>}
  </div>;
}

export function NativeFunding({ snapshot, scope }: { snapshot: AccountCashForecastSnapshot; scope: OversightScope }) {
  const [dates, setDates] = useState(new Map<string, string>());
  const [preview, setPreview] = useState<AccountFundingPreview>();
  const [error, setError] = useState(false);
  const [busy, setBusy] = useState(false);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const current = snapshot.engineVersion === "account-cash-forecast-v4";
  async function run() {
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setError(false);
    setPreview(undefined);
    try {
      const result = await previewAccountFunding(scope, snapshot.snapshotId,
        Array.from(dates, ([expectedFlowId, paymentDate]) => ({ expectedFlowId, paymentDate })), { signal: controller.signal });
      if (!controller.signal.aborted) setPreview(result);
    } catch {
      if (!controller.signal.aborted) setError(true);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }
  return <section aria-label="Native funding" className="space-y-3">
    <h3 className="text-sm font-semibold">Funding by currency</h3>
    <p className="text-sm">Currencies settle independently. Hypothetical dates affect outstanding amounts only. Dates beyond {snapshot.inputs.periodEnd} defer cash without settling it.</p>
    {current && <ReceiptDependencies snapshot={snapshot} scope={scope} />}
    {!current && <p>Historical methodology. Prepare a new v4 forecast to assess outstanding payments.</p>}
    {snapshot.residuals?.map((row, index) => <div key={index} className="flex flex-wrap items-center gap-3 text-sm">
      <span>{row.expectedFlowId} · {row.remainingAmount} {row.currency} · {row.status} · Due {row.originalReceiptDate}
        {row.revisedReceiptDate && ` · Revised ${row.revisedReceiptDate}`} · {row.includedInForecast ? "Included" : "Excluded"}</span>
      {current && row.status !== "Collected" && row.status !== "Unexplained" &&
        <label>Hypothetical date for {row.expectedFlowId}
          <Input type="date" disabled={busy} value={dates.get(row.expectedFlowId) ?? ""}
            min={[snapshot.inputs.periodStart, snapshot.inputs.recordedAtUtc.slice(0, 10)].sort()[1]}
            onChange={event => {
              const next = new Map(dates);
              if (event.target.value) next.set(row.expectedFlowId, event.target.value);
              else next.delete(row.expectedFlowId);
              setDates(next);
              setPreview(undefined);
              setError(false);
            }} />
        </label>}
    </div>)}
    {current && (busy
      ? <Button type="button" onClick={() => { active.current?.abort(); setBusy(false); }}>Cancel preview</Button>
      : <Button type="button" disabled={!dates.size} onClick={run}>Preview funding</Button>)}
    {error && <p role="alert">Funding preview unavailable. Check the selected obligations and dates.</p>}
    {preview?.residuals.filter(row => row.status === "Deferred").map(row =>
      <p key={row.expectedFlowId}>{row.expectedFlowId} deferred beyond the horizon · {row.remainingAmount} {row.currency}</p>)}
    <div className="grid gap-4 md:grid-cols-2">
      <div className="space-y-2"><h4>Retained baseline</h4>
        {snapshot.currencyLadders?.map(row => <FundingResult key={row.baseCurrency} ladder={row} />)}
      </div>
      {preview && <div className="space-y-2"><h4>Hypothetical funding</h4>
        {preview.currencyLadders.map(row => <FundingResult key={row.baseCurrency} ladder={row} />)}
        {preview.blockers.map((issue, index) => <p key={index}>{issue.message}</p>)}
      </div>}
    </div>
  </section>;
}
