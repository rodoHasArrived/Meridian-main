import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Input } from "@/components/ui/input";
import { describeApiError } from "@/lib/api-errors";
import { verifyValuationEvidence } from "@/lib/api/financial-arrangement-valuation-evidence.api";
import { bondDecimalText } from "@/lib/bond-decimal-format";

export function downloadValuation(blob: Blob) {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = "arrangement-valuation.json";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

/** Read independently of the current draft. Only a server-recalculated packet can populate this view. */
export function ValuationReplay() {
  const [saved, setSaved] = useState<Awaited<ReturnType<typeof verifyValuationEvidence>> | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);
  const value = saved?.content.valuation;

  async function open(file?: File) {
    pending.current?.abort();
    setSaved(null);
    setError("");
    setBusy(false);
    if (!file) return;
    if (!file.size || file.size > 4 * 1024 * 1024) {
      setError("Choose a valuation evidence file of up to 4 MiB.");
      return;
    }
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    try {
      const raw = await file.text();
      if (controller.signal.aborted) return;
      const packet = await verifyValuationEvidence(raw, { signal: controller.signal });
      if (!controller.signal.aborted) setSaved(packet);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The saved valuation could not be reproduced.").summary);
    } finally {
      if (pending.current === controller) setBusy(false);
    }
  }

  return (
    <section aria-label="Saved valuation evidence" className="grid min-w-0 gap-2" aria-busy={busy}>
      <label className="grid gap-1 font-medium text-muted-foreground">Open valuation evidence
        <Input type="file" accept=".json,application/json" onChange={(e) => void open(e.target.files?.[0])} />
      </label>
      {error && <p role="alert">{error}</p>}
      {busy && <p role="status">Recalculating with the saved curves and calendars…</p>}
      {value && saved && (
        <div className="grid min-w-0 gap-2">
          <p role="status" className="font-medium tabular-nums">
            Reproduced {value.isCompleteEstimate ? "estimate" : "partial estimate"} · {value.name} · {value.valuationDate} · {bondDecimalText(value.value)} {value.currency}
          </p>
          <p>Curve {value.discountCurve?.curveKey} v{value.discountCurve?.version} · credit spread {bondDecimalText(value.creditSpreadBps)} bp from {value.creditSpreadSource} · DV01 {bondDecimalText(value.risk?.dv01)}</p>
          {value.excludedValue.map((item) => <p key={item}>Excluded · {item}</p>)}
          <DenseDataTable rows={value.lines} getRowId={(row) => `${row.date}:${row.component}:${row.componentId}`} caption={null} ariaLabel="Reproduced discounted payments" emptyText="No later cash."
            columns={[
              { id: "date", label: "Payment", render: (row) => row.date },
              { id: "component", label: "Component", render: (row) => `${row.component} · ${row.componentId}` },
              { id: "cash", label: "Amount", align: "right", render: (row) => bondDecimalText(row.amount) },
              { id: "discount", label: "Factor", align: "right", render: (row) => bondDecimalText(row.discountFactor) },
              { id: "present", label: "Present value", align: "right", render: (row) => bondDecimalText(row.presentValue) }
            ]} />
          <p className="break-all text-muted-foreground">{saved.content.methodVersion} · {saved.contentHash}</p>
          <p>Reproduction confirms internal consistency only. Sources remain unverified. No mark, approval or posting follows.</p>
        </div>
      )}
    </section>
  );
}
