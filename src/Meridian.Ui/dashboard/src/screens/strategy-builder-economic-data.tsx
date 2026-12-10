import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { getJson, postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StrategySeries } from "@/types";

const MODES = ["HistoricalAsOf", "AllVintages", "RevisionHistory", "SelectedVintageDates", "InitialRelease", "LatestAvailable"] as const;
type Mode = typeof MODES[number];
interface Preview {
  receiptSha256: string;
  requestIdentity: string;
  mode: Mode;
  seriesId: string;
  retrievedAt: string;
  connectorRevision: string | null;
  admissionPolicy: string;
  observationCount: number;
  nativeUnits: string[];
  windows: { vintageStart: string; vintageEnd: string; nativeUnits: string; nativeFrequency: string; seasonalAdjustment: string; count: number }[];
  observations: { observationDate: string; realtimeStart: string; realtimeEnd: string; originalValue: string; value: number | null }[];
}

export function StrategyBuilderEconomicDataPanel({ existingNames, onAdd }: { existingNames: readonly string[]; onAdd: (series: StrategySeries) => void }) {
  const id = useId();
  const pending = useRef<AbortController | null>(null);
  const [seriesId, setSeriesId] = useState("DFF");
  const [from, setFrom] = useState("");
  const [through, setThrough] = useState("");
  const [mode, setMode] = useState<Mode>("HistoricalAsOf");
  const [asOf, setAsOf] = useState("");
  const [vintageStart, setVintageStart] = useState("");
  const [vintageDates, setVintageDates] = useState("");
  const [receipt, setReceipt] = useState("");
  const [preview, setPreview] = useState<Preview | null>(null);
  const [name, setName] = useState("macro");
  const [age, setAge] = useState("90");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  const load = async (read: boolean) => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true); setError(null); setPreview(null);
    try {
      const dates = vintageDates.split(/[,\s]+/).filter(Boolean);
      const result = read
        ? await getJson<Preview>(UI_API_ROUTES.WorkstationStrategyBuilderEconomicDatasetByReceipt.replace("{receiptSha256}", encodeURIComponent(receipt.trim())), { signal: controller.signal })
        : await postJson<Preview>(UI_API_ROUTES.WorkstationStrategyBuilderEconomicDatasets, {
            seriesId: seriesId.trim(), from, through, mode,
            ...(mode !== "LatestAvailable" && mode !== "SelectedVintageDates" ? { asOf } : {}),
            ...(mode === "RevisionHistory" ? { vintageStart } : {}),
            ...(mode === "SelectedVintageDates" ? { vintageDates: dates } : {}),
            pageSize: 10000, units: "lin"
          }, { signal: controller.signal });
      if (!controller.signal.aborted) { setPreview(result); setReceipt(result.receiptSha256); }
    } catch {
      if (!controller.signal.aborted) setError("The request failed. Check the series, vintage parameters, configured provider, access permissions and retained receipt.");
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  };
  const cutoffRequired = mode !== "LatestAvailable" && mode !== "SelectedVintageDates";
  const canAcquire = !!seriesId.trim() && !!from && !!through && from <= through
    && (!cutoffRequired || !!asOf) && (mode !== "RevisionHistory" || !!vintageStart)
    && (mode !== "SelectedVintageDates" || !!vintageDates.trim());
  const canBind = preview !== null && preview.mode !== "LatestAvailable" && preview.mode !== "InitialRelease"
    && preview.nativeUnits.length === 1 && preview.observationCount > 0 && /^[A-Za-z_][A-Za-z0-9_]*$/.test(name)
    && !existingNames.some(existing => existing.toLowerCase() === name.toLowerCase())
    && age.trim() !== "" && Number.isInteger(Number(age)) && Number(age) >= 0 && Number(age) <= 36500;

  return <Card role="region" aria-label="Point-in-time economic data" className="min-w-0">
    <CardHeader>
      <CardTitle>Economic research data (FRED / ALFRED)</CardTitle>
      <CardDescription>Acquire native levels, retain exact evidence and bind a fixed receipt to a non-tradable strategy series. Vintage dates do not establish intraday publication times or fixing authority.</CardDescription>
    </CardHeader>
    <CardContent className="space-y-4 p-4">
      <div className="grid gap-3 md:grid-cols-2">
        <label className="space-y-1 text-sm" htmlFor={id + "-series"}>Series ID<Input id={id + "-series"} value={seriesId} onChange={e => setSeriesId(e.target.value)} /></label>
        <label className="space-y-1 text-sm" htmlFor={id + "-mode"}>Acquisition mode
          <select id={id + "-mode"} className="block w-full rounded border bg-background p-2" value={mode} onChange={e => setMode(e.target.value as Mode)}>
            {MODES.map(value => <option key={value} value={value}>{value}</option>)}
          </select>
        </label>
        <label className="space-y-1 text-sm" htmlFor={id + "-from"}>Observation start<Input id={id + "-from"} type="date" value={from} onChange={e => setFrom(e.target.value)} /></label>
        <label className="space-y-1 text-sm" htmlFor={id + "-through"}>Observation end<Input id={id + "-through"} type="date" value={through} onChange={e => setThrough(e.target.value)} /></label>
        {cutoffRequired && <label className="space-y-1 text-sm" htmlFor={id + "-asof"}>Completed vintage cutoff<Input id={id + "-asof"} type="date" value={asOf} onChange={e => setAsOf(e.target.value)} /></label>}
        {mode === "RevisionHistory" && <label className="space-y-1 text-sm" htmlFor={id + "-vintage-start"}>Vintage start<Input id={id + "-vintage-start"} type="date" value={vintageStart} onChange={e => setVintageStart(e.target.value)} /></label>}
        {mode === "SelectedVintageDates" && <label className="space-y-1 text-sm" htmlFor={id + "-dates"}>Vintage dates (comma-separated YYYY-MM-DD)<Input id={id + "-dates"} value={vintageDates} onChange={e => setVintageDates(e.target.value)} /></label>}
      </div>
      <Button type="button" disabled={busy || !canAcquire} disabledReason={busy ? "Request in progress" : !canAcquire ? "Complete the date and series fields" : null} onClick={() => void load(false)}>Acquire and retain</Button>
      <div className="flex flex-wrap items-end gap-2">
        <label className="min-w-0 flex-1 space-y-1 text-sm" htmlFor={id + "-receipt"}>Retained receipt SHA-256<Input id={id + "-receipt"} value={receipt} onChange={e => setReceipt(e.target.value)} /></label>
        <Button type="button" variant="outline" disabled={busy || !/^[a-f0-9]{64}$/.test(receipt.trim())} disabledReason="Enter a canonical receipt SHA-256 and wait for any active request." onClick={() => void load(true)}>Open retained</Button>
      </div>
      <div aria-live="polite">{busy && <p className="text-sm">Reading complete source windows…</p>}{error && <p role="alert" className="text-sm text-danger">{error}</p>}</div>
      {preview && <section className="space-y-3" aria-label="Retained evidence">
        <p className="text-sm font-semibold">{preview.seriesId} · {preview.mode} · {preview.observationCount} revision rows</p>
        <p className="text-sm">Retrieved {preview.retrievedAt} · Policy {preview.admissionPolicy} · Connector revision {preview.connectorRevision ?? "not captured"}</p>
        <code className="block break-all text-xs">{preview.receiptSha256}</code>
        <div className="max-h-48 overflow-auto text-sm">
          <table className="w-full text-left"><thead><tr><th>Vintage start</th><th>Vintage end</th><th>Native units</th><th>Frequency</th><th>Seasonality</th><th>Rows</th></tr></thead>
            <tbody>{preview.windows.map(window => <tr key={window.vintageStart + window.vintageEnd}><td>{window.vintageStart}</td><td>{window.vintageEnd}</td><td>{window.nativeUnits}</td><td>{window.nativeFrequency}</td><td>{window.seasonalAdjustment}</td><td>{window.count}</td></tr>)}</tbody></table>
        </div>
        <p className="text-sm">Preview of up to 100 retained revision rows. A missing value remains missing.</p>
        <div className="max-h-56 overflow-auto text-sm"><table className="w-full text-left"><thead><tr><th>Observation</th><th>Known from</th><th>Known through</th><th>Native value</th></tr></thead>
          <tbody>{preview.observations.map((row, index) => <tr key={index}><td>{row.observationDate}</td><td>{row.realtimeStart}</td><td>{row.realtimeEnd}</td><td>{row.value === null ? "Missing" : row.originalValue}</td></tr>)}</tbody></table></div>
        <div className="grid gap-3 md:grid-cols-2">
          <label className="space-y-1 text-sm" htmlFor={id + "-name"}>Strategy series name<Input id={id + "-name"} value={name} onChange={e => setName(e.target.value)} /></label>
          <label className="space-y-1 text-sm" htmlFor={id + "-age"}>Maximum observation age (days)<Input id={id + "-age"} type="number" min={0} max={36500} value={age} onChange={e => setAge(e.target.value)} /></label>
        </div>
        <Button type="button" disabled={!canBind} disabledReason="A nonempty point-in-time dataset, common native units, unique series name and valid age are required."
          onClick={() => onAdd({ name, expression: "", economicInput: { receiptSha256: preview.receiptSha256, nativeUnits: preview.nativeUnits[0], maxObservationAgeDays: Number(age) } })}>Bind as strategy series</Button>
        <p className="text-sm text-muted-foreground">Latest-only and initial-release-only datasets cannot be used as revised historical snapshots. Uncovered days never use later observations.</p>
      </section>}
    </CardContent>
  </Card>;
}
