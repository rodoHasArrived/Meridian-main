import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { DetailFields } from "@/components/meridian/detail-pane";
import { StatusBanner } from "@/components/ui/status-banner";
import { formatTaxDecimal as formatExact } from "@/lib/ledger-tax-results-format";
import { Button } from "@/components/ui/button";
import { describeApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import { stressReceipts } from "@/lib/api/account-oversight.api";
import type { AccountCashForecastSnapshot, OversightScope, ReceiptDeferral, ReceiptStress } from "@/types/account-oversight";

export function ReceiptDependencies({ snapshot, scope }: { snapshot: AccountCashForecastSnapshot; scope: OversightScope }) {
  const [analysis, setAnalysis] = useState<ReceiptStress>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  async function run() {
    if (active.current) return;
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setError("");
    try {
      const result = await stressReceipts(scope, snapshot, { signal: controller.signal });
      if (!controller.signal.aborted) setAnalysis(result);
    } catch (reason) {
      const issue = describeApiError(reason, "Receipt comparison unavailable.");
      if (!controller.signal.aborted) setError([issue.summary, ...issue.details].join(" "));
    } finally {
      active.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  const columns: DenseDataTableColumn<ReceiptDeferral>[] = [
    { id: "flow", label: "Receipt and evidence", render: row => {
      const source = snapshot.inputs.flows.find(flow => flow.versionId === row.versionId);
      return <details>
        <summary>{row.expectedFlowId} · {source?.flowType}</summary>
        <div className="break-all">Version {row.versionId}<br />Security {source?.securityId ?? "Unspecified"}<br />
          {source?.provenance.sourceDomain} · {source?.provenance.sourceEntityId}<br />
          Evidence {source?.provenance.evidence.evidenceId}</div>
      </details>;
    } },
    { id: "date", label: "Expected", render: row => row.receiptDate },
    { id: "amount", label: "Deferred", align: "right", render: row => formatExact(row.amount) },
    { id: "breach", label: "First breach", render: row => row.deferred.firstBreachDate ?? "None" },
    { id: "minimum", label: "Minimum cash", align: "right", render: row => formatExact(row.deferred.minimumCash) },
    { id: "gap", label: "Funding gap", align: "right", render: row => formatExact(row.deferred.additionalFundingRequired) },
    { id: "delta", label: "Gap increase", align: "right", render: row => formatExact(row.increase) }
  ];
  return <section aria-label="Receipt dependencies" className="space-y-2 border-y py-3 text-sm tabular-nums">
    <h4 className="font-semibold">Which receipts protect the reserve?</h4>
    <p>Defer each included outstanding credit, then all together, past {snapshot.inputs.periodEnd}.
      Keep observed cash and payment dates fixed. Manual preview dates below do not change this comparison.</p>
    {!analysis && <Button type="button" disabled={busy} onClick={run}>{busy ? "Comparing receipts…" : "Compare receipt delays"}</Button>}
    {error && <p role="alert">{error} Check the open period and native evidence, then retry.</p>}
    {analysis && <>
      <p role="status">Hypothetical · As recorded {formatTimestamp(analysis.recordedAtUtc, { timeZone: "UTC", precision: "second" })} · Through {analysis.through}</p>
      <p>Starts after observed movements. Remaining gross credits assume no further deductions.
        Daily netting omits intraday timing and restrictions. Check current buying power and permissions separately.</p>
      {analysis.currencies.map(item => <section key={item.currency} aria-label={`${item.currency} receipt delays`} className="space-y-2">
        <h5 className="font-semibold">{item.currency} · Reserve {formatExact(item.reserve)}
          {item.currency !== scope.baseCurrency && " (default zero outside the book currency)"}</h5>
        {!item.receipts.length ? <p>No included outstanding credits in this currency.</p> : <>
          <StatusBanner tone={item.joint.firstBreachDate ? "warning" : "info"}
            title={item.jointOnlyIncrease ? "Only the combined delay increases the funding gap among the scenarios tested."
              : item.joint.firstBreachDate ? "Cash falls below reserve if all receipts are delayed." : "The reserve holds through the modeled period."}
            detail={`At the joint minimum ${item.joint.minimumCashDate}${item.joint.minimumAtOpening ? " (opening)" : ""}, baseline cash ${formatExact(item.baselineAtJointMinimum)} less deferred receipts ${formatExact(item.withheldAtJointMinimum)} leaves ${formatExact(item.joint.minimumCash)} ${item.currency}.`} />
          <DetailFields columns="auto" fields={[
            { label: "Baseline gap", value: formatExact(item.baseline.additionalFundingRequired) },
            { label: "All delayed", value: formatExact(item.joint.additionalFundingRequired) },
            { label: "Gap increase", value: formatExact(item.jointIncrease) },
            { label: "Baseline breach", value: item.baseline.firstBreachDate ?? "None" },
            { label: "First joint breach", value: item.joint.firstBreachDate ?? "None" }
          ]} />
          <DenseDataTable columns={columns} rows={item.receipts} getRowId={row => row.versionId}
            ariaLabel={`${item.currency} single receipt delays`} emptyText="No credits to compare." />
          <p>Review the source before relying on a receipt. Test revised dates below. Do not sum individual increases to estimate the joint gap.</p>
        </>}
      </section>)}
      <details><summary>Reproduction details</summary><p className="break-all">{analysis.method} · {analysis.snapshotId} · Book {analysis.scope.bookId} · Account {analysis.scope.accountId}</p></details>
    </>}
  </section>;
}
