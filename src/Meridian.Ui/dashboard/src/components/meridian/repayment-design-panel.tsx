import { VALUE_STATE_LABELS } from "@/lib/format";
import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError } from "@/lib/api-errors";
import { repaymentDesign, type RepaymentDesignCash, type RepaymentDesignDraft, type RepaymentDesignResponse } from "@/lib/api/repayment-design.api";

const emptyRow = (): RepaymentDesignCash => ({ paymentDate: "", available: "", downsideAvailable: "" });
const initialDraft: RepaymentDesignDraft = {
  name: "", forecastSource: "", forecastRevision: "", forecastAsOf: "", currency: "",
  startDate: "", maturityDate: "", paymentMonths: "", principal: "", annualRatePercent: "",
  feePerPayment: "", targetCoverage: "", forecast: [emptyRow(), emptyRow()]
};

function download(text: string, filename: string) {
  const link = document.createElement("a");
  const revoke = URL.revokeObjectURL.bind(URL);
  link.href = URL.createObjectURL(new Blob([text], { type: "application/json" }));
  link.download = filename;
  link.click();
  setTimeout(() => revoke(link.href), 1000);
}

export function RepaymentDesignPanel() {
  const [draft, setDraft] = useState(initialDraft);
  const [result, setResult] = useState<RepaymentDesignResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  function reset() {
    pending.current?.abort();
    setBusy(false);
    setErrors([]);
    setResult(null);
  }

  function edit(change: Partial<RepaymentDesignDraft>) {
    reset();
    setDraft((current) => ({ ...current, ...change }));
  }

  async function calculate(file?: File) {
    reset();
    const controller = new AbortController();
    pending.current = controller;
    const { signal } = controller;
    setBusy(true);
    try {
      if (file && file.size > 128 * 1024) {
        setErrors(["Choose a repayment packet up to 128 KiB."]);
        return;
      }
      const request = file ? { packet: await file.text() } : { draft };
      if (signal.aborted) return;
      const response = await repaymentDesign(request, { signal });
      if (signal.aborted) return;
      if (response.errors.length) {
        setErrors(response.errors);
      } else if (response.draft && response.packet && response.definitionJson && response.periods.length) {
        setDraft(response.draft);
        setResult(response);
      } else {
        setErrors(["The service returned an incomplete repayment design."]);
      }
    } catch (reason) {
      if (!signal.aborted) setErrors([describeApiError(reason, "Unable to calculate or verify the repayment design.").summary]);
    } finally {
      if (!signal.aborted) setBusy(false);
    }
  }

  function field(key: Exclude<keyof RepaymentDesignDraft, "forecast">, label: string, type = "text") {
    return <label className="grid gap-1">{label}
      <Input required type={type} value={draft[key]} onChange={(event) => edit({ [key]: event.target.value })} />
    </label>;
  }

  return (
    <details className="min-w-0 rounded-md border border-border p-3">
      <summary className="cursor-pointer font-medium">Design repayments from forecast cash</summary>
      <div className="mt-3 grid min-w-0 gap-3">
        <p className="text-muted-foreground">
          Model a hypothetical fixed-rate borrower separately from the terms below. Use 2–60 regular periods on the first
          of the month, unadjusted 30/360. Each payment includes the stated fee. No borrowing, settlement or posting occurs.
        </p>
        <label className="grid gap-1">Open and verify repayment packet
          <Input type="file" accept=".json,application/json" disabled={busy} onChange={(event) => {
            const file = event.target.files?.[0];
            event.target.value = "";
            if (file) void calculate(file);
          }} />
        </label>
        <form aria-label="Repayment design" className="grid gap-3" onSubmit={(event) => { event.preventDefault(); void calculate(); }}>
          <div className="grid gap-2 md:grid-cols-4">
            {field("name", "Loan name")}
            {field("forecastSource", "Forecast source")}
            {field("forecastRevision", "Forecast revision")}
            {field("forecastAsOf", "Forecast as of (by loan start)", "date")}
            {field("startDate", "Loan start", "date")}
            {field("maturityDate", "Loan maturity", "date")}
            <label className="grid gap-1">Months per payment
              <Select required value={draft.paymentMonths} onChange={(e) => edit({ paymentMonths: e.target.value })}>
                <option value="">Choose interval</option>
                {["1", "3", "6", "12"].map((value) => <option key={value}>{value}</option>)}
              </Select>
            </label>
            <label className="grid gap-1">Loan currency
              <Select required value={draft.currency} onChange={(e) => edit({ currency: e.target.value })}>
                <option value="">Choose currency</option>
                {["USD", "EUR", "GBP"].map((value) => <option key={value}>{value}</option>)}
              </Select>
            </label>
            {field("principal", "Loan principal")}
            {field("annualRatePercent", "Annual fixed rate (%)")}
            {field("feePerPayment", "Fee per payment")}
            {field("targetCoverage", "Minimum coverage (×, at least 1)")}
          </div>
          <p>Enter cash available before debt service in payment order. Unused cash does not carry forward.
            The downside case uses the same repayments as the base case.</p>
          {draft.forecast.map((row, index) => (
            <fieldset key={index} className="grid items-end gap-2 md:grid-cols-4">
              <legend className="font-medium">Period {index + 1}</legend>
              {(["paymentDate", "available", "downsideAvailable"] as const).map((key, column) =>
                <label key={key} className="grid gap-1">{["Payment date", "Base cash", "Downside cash"][column]}
                  <Input required type={column === 0 ? "date" : "text"} value={row[key]} onChange={(event) =>
                    edit({ forecast: draft.forecast.map((item, i) => i === index ? { ...item, [key]: event.target.value } : item) })} />
                </label>)}
              <Button type="button" size="sm" variant="outline" disabled={draft.forecast.length <= 2}
                onClick={() => edit({ forecast: draft.forecast.filter((_, i) => i !== index) })}>Remove period {index + 1}</Button>
            </fieldset>
          ))}
          <div className="flex flex-wrap gap-2">
            <Button type="button" variant="outline" size="sm" disabled={draft.forecast.length >= 60}
              onClick={() => edit({ forecast: [...draft.forecast, emptyRow()] })}>Add forecast period</Button>
            <Button type="submit" size="sm" disabled={busy}>{busy ? "Checking…" : "Calculate repayments"}</Button>
          </div>
        </form>
        {errors.length > 0 && <ul role="alert">{errors.map((error, i) => <li key={i}>{error}</li>)}</ul>}
        {result && <DesignResults result={result} />}
      </div>
    </details>
  );
}

function DesignResults({ result }: { result: RepaymentDesignResponse }) {
  return (
    <>
      <p role="status" className="break-all">Total payments {bondDecimalText(result.totalPayments)} {result.draft!.currency} · Interest change
        versus equal principal {bondDecimalText(result.interestDelta)} {result.draft!.currency} · Fingerprint {result.fingerprint}</p>
      <p className="text-muted-foreground">Borrower obligations in {result.draft!.currency}. Negative downside headroom means
        the target is missed. Shortfall measures cash needed to pay. Coverage is undefined for zero service.</p>
      <DenseDataTable rows={result.periods} getRowId={(p) => p.paymentDate} caption={null}
        ariaLabel="Projected debt service" emptyText="No repayment periods."
        columns={[
          { id: "paymentDate", label: "Payment", render: (p) => p.paymentDate },
          { id: "openingBalance", label: "Opening", align: "right", render: (p) => bondDecimalText(p.openingBalance) },
          { id: "interest", label: "Interest", align: "right", render: (p) => bondDecimalText(p.interest) },
          { id: "fee", label: "Fee", align: "right", render: (p) => bondDecimalText(p.fee) },
          { id: "principal", label: "Principal", align: "right", render: (p) => bondDecimalText(p.principal) },
          { id: "closingBalance", label: "Closing", align: "right", render: (p) => bondDecimalText(p.closingBalance) },
          { id: "debtService", label: "Debt service", align: "right", render: (p) => bondDecimalText(p.debtService) },
          { id: "coverage", label: "Base ×", align: "right", render: (p) => p.coverage ?? VALUE_STATE_LABELS.unavailable },
          { id: "downsideCoverage", label: "Downside ×", align: "right", render: (p) => p.downsideCoverage ?? VALUE_STATE_LABELS.unavailable },
          { id: "downsideHeadroom", label: "Downside headroom", align: "right", render: (p) => bondDecimalText(p.downsideHeadroom) },
          { id: "downsideShortfall", label: "Cash shortfall", align: "right", render: (p) => bondDecimalText(p.downsideShortfall) }
        ]} />
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" onClick={() => download(result.packet!, "repayment-packet.json")}>Save repayment packet</Button>
        <Button type="button" size="sm" variant="outline" onClick={() => download(result.definitionJson!, "arrangement.json")}>Download loan definition</Button>
      </div>
      <p className="text-muted-foreground">Keep the packet for forecast replay. The definition contains only the loan terms
        and can be opened in the builder below. Nothing is saved automatically.</p>
    </>
  );
}
