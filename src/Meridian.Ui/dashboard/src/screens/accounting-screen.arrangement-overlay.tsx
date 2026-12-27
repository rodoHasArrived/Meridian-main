import { useEffect, useRef, useState } from "react";
import { parseExactArrangementDefinition } from "@/components/meridian/financial-arrangement-draft";
import { ExactCurveInputs } from "@/components/meridian/exact-curve-inputs";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { overlayArrangements } from "@/lib/api/account-oversight.api";
import { describeApiError } from "@/lib/api-errors";
import type { AccountCashForecastSnapshot, OversightScope } from "@/types/account-oversight";
import type { ArrangementCashOverlay } from "@/types/financial-arrangement-overlay.types";
import type { FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type { ExactCurvePin } from "@/types/security-curves.types";

/** Lays downloaded arrangement definitions over a retained forecast to show their effect on funding. */
export function ArrangementOverlay({ snapshot, scope }: { snapshot: AccountCashForecastSnapshot; scope: OversightScope }) {
  const [definitions, setDefinitions] = useState<FinancialArrangementDefinition[]>([]);
  const [overlay, setOverlay] = useState<ArrangementCashOverlay>();
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [pins, setPins] = useState<ExactCurvePin[]>([]);
  const active = useRef<AbortController | null>(null);
  const latest = useRef(0);
  const floating = definitions.some(row => row.floating != null);
  useEffect(() => () => active.current?.abort(), []);
  useEffect(() => { active.current?.abort(); setOverlay(undefined); setError(undefined); setBusy(false); }, [snapshot.snapshotId]);

  async function choose(files: File[]) {
    const id = ++latest.current;
    active.current?.abort();
    setDefinitions([]);
    setOverlay(undefined);
    setError(undefined);
    setBusy(false);
    try {
      if (files.some(file => file.size > 4 * 1024 * 1024)) throw new Error("A file is larger than 4 MB.");
      const opened = (await Promise.all(files.map(file => file.text()))).map(parseExactArrangementDefinition);
      if (latest.current === id) setDefinitions(opened);
    } catch (reason) {
      if (latest.current === id) setError(reason instanceof Error ? reason.message : "The files could not be read.");
    }
  }
  async function run() {
    if (floating && pins.some(pin => !pin.role.trim() || !pin.curveId || !pin.curveVersionId)) { setError("Complete each curve pin: the reference index, curve and exact version."); return; }
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setError(undefined);
    setOverlay(undefined);
    try {
      const result = await overlayArrangements(scope, snapshot.snapshotId, definitions,
        floating ? pins.map(pin => ({ benchmarkKey: pin.role.trim(), curveId: pin.curveId, curveVersionId: pin.curveVersionId })) : [], { signal: controller.signal });
      if (!controller.signal.aborted) setOverlay(result);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The arrangements could not be laid over this forecast.").summary);
    } finally {
      if (active.current === controller) setBusy(false);
    }
  }

  return <section aria-label="Arrangement overlay" className="space-y-2 text-sm">
    <h3 className="font-semibold">Try hypothetical arrangements</h3>
    <p>Open definitions downloaded from the arrangement builder to see their effect on funding. The retained forecast does not change, and nothing is treated as expected or settled cash.</p>
    <label className="grid w-fit gap-1">Arrangement definitions
      <Input type="file" multiple accept=".json,application/json" aria-label="Arrangement definitions" onChange={event => {
        const files = Array.from(event.target.files ?? []);
        event.target.value = "";
        if (files.length) void choose(files);
      }} />
    </label>
    {definitions.length > 0 && <p role="status">Selected: {definitions.map(row => row.name).join(", ")}</p>}
    {floating && <ExactCurveInputs roleLabel="Reference index" pins={pins} onChange={next => { active.current?.abort(); setBusy(false); setPins(next); setOverlay(undefined); }}
      helpText="Pin the forward curve known when the forecast was recorded. Without it, a floating arrangement with later resets is left out." />}
    <Button type="button" disabled={!definitions.length || busy} aria-busy={busy} onClick={() => void run()}>{busy ? "Calculating…" : "Show effect on funding"}</Button>
    {error && <p role="alert">{error}</p>}
    {overlay && <div aria-label="Overlay result" className="space-y-2 tabular-nums">
      {overlay.diagnostics.map(row => <p key={`${row.code}:${row.message}`}>{row.message}</p>)}
      {overlay.arrangements.filter(row => !row.included).map(row => <p key={row.index}>{row.name} is not included: {row.diagnostics.map(d => d.message).join(" ")}</p>)}
      {overlay.currencies.map(row => <div key={row.currency}>
        <h4 className="font-semibold">{row.currency} · {overlay.asOfDate} to {overlay.through}</h4>
        <p>Hypothetical receipts {row.hypotheticalReceipts} · payments {row.hypotheticalPayments}</p>
        <p>Forecast minimum {row.forecast.minimumCash} on {row.forecast.minimumCashDate} · with arrangements {row.withArrangements.minimumCash} on {row.withArrangements.minimumCashDate}</p>
        <p>Funding required {row.forecast.additionalFundingRequired} → {row.withArrangements.additionalFundingRequired} (change {row.additionalFundingChange}) · first breach {row.withArrangements.firstBreachDate ?? "none"}</p>
      </div>)}
      {overlay.arrangements.flatMap(row => row.excludedContingencies.map(text => <p key={`${row.index}:${text}`}>{row.name}: {text}</p>))}
    </div>}
  </section>;
}
