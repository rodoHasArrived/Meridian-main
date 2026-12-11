import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { LocalDateText } from "@/components/ui/local-date-text";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { formatCount, formatTimestamp } from "@/lib/format";
import { getJson, postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StrategySeries } from "@/types";

const MODES = ["HistoricalAsOf", "AllVintages", "RevisionHistory", "SelectedVintageDates", "InitialRelease", "LatestAvailable"] as const;
type Mode = typeof MODES[number];
const MODE_LABELS: Record<Mode, string> = {
  HistoricalAsOf: "Historical as-of",
  AllVintages: "All vintages",
  RevisionHistory: "Revision history",
  SelectedVintageDates: "Selected vintage dates",
  InitialRelease: "Initial release",
  LatestAvailable: "Latest available"
};
interface Preview {
  receiptSha256: string;
  requestIdentity: string;
  mode: Mode;
  seriesId: string;
  retrievedAt: string;
  connectorRevision: string | null;
  connectorBound?: boolean;
  connector?: { connectionId: string; runtimeRevision: string; environment: string } | null;
  admissionPolicy: string;
  observationCount: number;
  nativeUnits: string[];
  windows: { vintageStart: string; vintageEnd: string; nativeUnits: string; nativeFrequency: string; seasonalAdjustment: string; count: number }[];
  observations: { observationDate: string; realtimeStart: string; realtimeEnd: string; originalValue: string; value: number | null }[];
}

type WindowRow = Preview["windows"][number];
type RevisionRow = Preview["observations"][number];
const WINDOW_COLUMNS: DenseDataTableColumn<WindowRow>[] = [
  { id: "start", label: "Vintage start", sortValue: row => row.vintageStart, render: row => <LocalDateText value={row.vintageStart} /> },
  { id: "end", label: "Vintage end", sortValue: row => row.vintageEnd, render: row => <LocalDateText value={row.vintageEnd} /> },
  { id: "units", label: "Native units", render: row => row.nativeUnits },
  { id: "frequency", label: "Frequency", render: row => row.nativeFrequency },
  { id: "seasonal", label: "Seasonality", render: row => row.seasonalAdjustment },
  { id: "rows", label: "Rows", numeric: true, sortValue: row => row.count, render: row => formatCount(row.count) }
];
const REVISION_COLUMNS: DenseDataTableColumn<RevisionRow>[] = [
  { id: "observation", label: "Observation", sortValue: row => row.observationDate, render: row => <LocalDateText value={row.observationDate} /> },
  { id: "start", label: "Known from", sortValue: row => row.realtimeStart, render: row => <LocalDateText value={row.realtimeStart} /> },
  { id: "end", label: "Known through", sortValue: row => row.realtimeEnd, render: row => <LocalDateText value={row.realtimeEnd} /> },
  { id: "value", label: "Native value", render: row => row.value === null ? "Missing" : row.originalValue }
];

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
  const canBind = preview !== null && preview.connectorBound === true && preview.mode !== "LatestAvailable" && preview.mode !== "InitialRelease"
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
          <Select id={id + "-mode"} value={mode} onChange={e => setMode(e.target.value as Mode)}>
            {MODES.map(value => <option key={value} value={value}>{MODE_LABELS[value]}</option>)}
          </Select>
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
        <p className="text-sm font-semibold">{preview.seriesId} · {MODE_LABELS[preview.mode]} · {formatCount(preview.observationCount)} revision rows</p>
        <p className="text-sm">Retrieved {formatTimestamp(preview.retrievedAt)} · Policy {preview.admissionPolicy} · Connector revision {preview.connectorRevision ?? "not captured"}</p>
        <code className="block break-all text-xs">{preview.receiptSha256}</code>
        {!preview.connectorBound && <p role="alert" className="text-sm text-danger">This receipt has no verified connector binding. It is inspection-only; reacquire using an owned FRED connection.</p>}
        {preview.connector && <p className="text-sm break-all">Connection: {preview.connector.connectionId} · Environment: {preview.connector.environment}</p>}
        <DenseDataTable ariaLabel="Retained vintage windows" columns={WINDOW_COLUMNS} rows={preview.windows}
          getRowId={row => row.vintageStart + "/" + row.vintageEnd} emptyText="No retained vintage windows." />
        <p className="text-sm">Preview of up to 100 retained revision rows. A missing value remains missing.</p>
        <DenseDataTable ariaLabel="Retained revisions" columns={REVISION_COLUMNS} rows={preview.observations}
          getRowId={row => row.observationDate + "/" + row.realtimeStart + "/" + row.realtimeEnd} emptyText="The retained population contains no observations." />
        <div className="grid gap-3 md:grid-cols-2">
          <label className="space-y-1 text-sm" htmlFor={id + "-name"}>Strategy series name<Input id={id + "-name"} value={name} onChange={e => setName(e.target.value)} /></label>
          <label className="space-y-1 text-sm" htmlFor={id + "-age"}>Maximum observation age (days)<Input id={id + "-age"} type="number" min={0} max={36500} value={age} onChange={e => setAge(e.target.value)} /></label>
        </div>
        <Button type="button" disabled={!canBind} disabledReason="A verified connector-bound nonempty historical dataset, common native units, unique series name and valid age are required."
          onClick={() => onAdd({ name, expression: "", economicInput: { receiptSha256: preview.receiptSha256, nativeUnits: preview.nativeUnits[0], maxObservationAgeDays: Number(age) } })}>Bind as strategy series</Button>
        <p className="text-sm text-muted-foreground">Latest-only and initial-release-only datasets cannot be used as revised historical snapshots. Uncovered days never use later observations.</p>
      </section>}
    </CardContent>
  </Card>;
}
