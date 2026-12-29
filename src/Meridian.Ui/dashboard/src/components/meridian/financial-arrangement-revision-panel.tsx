import { useEffect, useRef, useState } from "react";
import { BorrowerCoverage } from "./financial-arrangement-coverage";
import { SaveStudy } from "./financial-arrangement-study";
import { ExactCurveInputs } from "@/components/meridian/exact-curve-inputs";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { reconstructFinancialArrangementRevisions } from "@/lib/api/financial-arrangement-revisions.api";
import type { FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type {
  ArrangementAmendment,
  ArrangementReamortizationElection,
  ArrangementRecordedAmendment,
  FinancialArrangementRevisionHistory, FinancialArrangementRevisionHistoryRequest
} from "@/types/financial-arrangement-revisions.types";
import type { ExactCurvePin } from "@/types/security-curves.types";

interface Props {
  definition: FinancialArrangementDefinition;
}

interface DraftRow {
  key: number;
  recordedOn: string;
  effectiveDate: string;
  reason: string;
  /** A new fixed rate, or a new spread on a floating arrangement. */
  newRate: string;
  cancelCommitment: string;
  newMaturityDate: string;
  feeId: string;
  feeAmount: string;
  replaceBounds: boolean;
  floor: string;
  cap: string;
  election: ArrangementReamortizationElection | "";
  /** One installment per line: a date, a space and an amount. */
  installments: string;
}

const MAX_ROWS = 50;
const emptyRow = (key: number): DraftRow => ({ key, recordedOn: "", effectiveDate: "", reason: "", newRate: "", cancelCommitment: "", newMaturityDate: "",
  feeId: "", feeAmount: "", replaceBounds: false, floor: "", cap: "", election: "", installments: "" });

/**
 * Recorded amendment history for the previewed arrangement. Each row is a change with a recording
 * date (when it became known) and an effective date (when it applies). The server applies them in
 * order, refuses any that would restate cash already due, and reconstructs the terms as known on an
 * optional recording date. Nothing is stored, applied or posted.
 */
export function FinancialArrangementRevisionPanel({ definition }: Props) {
  const [originalRecordedOn, setOriginalRecordedOn] = useState("");
  const [rows, setRows] = useState<DraftRow[]>([emptyRow(1)]);
  const [asRecordedOn, setAsRecordedOn] = useState("");
  const [asOfDate, setAsOfDate] = useState("");
  const [pins, setPins] = useState<ExactCurvePin[]>([]);
  const floating = definition.floating != null;
  const delayedDraw = definition.delayedDraw != null;
  const amortizing = definition.repayment.kind !== "Bullet";
  const changeableFees = (definition.fees ?? []).filter((fee) => fee.kind !== "Upfront");
  const [submitted, setSubmitted] = useState<FinancialArrangementRevisionHistoryRequest | null>(null);
  const [history, setHistory] = useState<FinancialArrangementRevisionHistory | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const inFlight = useRef<AbortController | null>(null);
  const nextKey = useRef(2);

  useEffect(() => {
    inFlight.current?.abort();
    setHistory(null);
    setError(null);
    setBusy(false);
  }, [definition]);
  useEffect(() => () => inFlight.current?.abort(), []);

  /** Any input edit withdraws the shown history and any pending request. */
  function invalidate() {
    inFlight.current?.abort();
    inFlight.current = null;
    setHistory(null);
    setBusy(false);
  }

  function update(key: number, patch: Partial<DraftRow>) {
    setRows((current) => current.map((row) => (row.key === key ? { ...row, ...patch } : row)));
    invalidate();
  }

  function buildAmendments(): ArrangementRecordedAmendment[] | string {
    const amendments: ArrangementRecordedAmendment[] = [];
    for (const [index, row] of rows.entries()) {
      const label = `Revision ${index + 1}`;
      const rate = row.newRate.trim();
      if (!row.recordedOn || !row.effectiveDate) return `${label}: enter both the recording date and the effective date.`;
      if (!row.reason.trim()) return `${label}: record why the terms change.`;
      if (rate !== "" && !DECIMAL_LITERAL.test(rate)) return `${label}: enter the new rate as a plain decimal number in ${definition.rateUnit ?? "the definition's rate unit"}.`;
      const cancelled = delayedDraw ? row.cancelCommitment.trim() : "";
      if (cancelled !== "" && !DECIMAL_LITERAL.test(cancelled)) return `${label}: enter the cancelled commitment as a plain decimal number.`;
      const extra: Partial<ArrangementAmendment> = {};
      if (row.feeId) {
        if (!DECIMAL_LITERAL.test(row.feeAmount.trim())) return `${label}: enter the new amount of fee ${row.feeId} as a plain decimal number; 0 ends it.`;
        extra.newFee = { feeId: row.feeId, amount: row.feeAmount.trim() };
      }
      if (floating && row.replaceBounds) {
        const [floor, cap] = [row.floor.trim(), row.cap.trim()];
        if ([floor, cap].some((bound) => bound !== "" && !DECIMAL_LITERAL.test(bound))) return `${label}: enter the floor and cap as plain decimal numbers, or leave one blank to remove it.`;
        extra.newBounds = { floor: floor || null, cap: cap || null };
      }
      if (amortizing && row.newMaturityDate && !row.election) return `${label}: state how remaining principal is repaid under the new maturity.`;
      if (amortizing && row.election) {
        const lines = row.installments.split("\n").map((line) => line.trim()).filter(Boolean).map((line) => line.split(/\s+/));
        if (row.election === "StateInstallments" && (lines.length === 0 || lines.some((parts) => parts.length !== 2 || !/^\d{4}-\d{2}-\d{2}$/.test(parts[0]) || !DECIMAL_LITERAL.test(parts[1]))))
          return `${label}: list one installment per line as a date and an amount, for example 2029-01-01 10000.`;
        extra.reamortization = { election: row.election, ...(row.election === "StateInstallments" ? { installments: lines.map(([paymentDate, amount]) => ({ paymentDate, amount })) } : {}) };
      }
      if (rate === "" && !row.newMaturityDate && cancelled === "" && !extra.newFee && !extra.newBounds) return `${label}: change at least one term.`;
      amendments.push({
        revisionId: `rev-${index + 1}`,
        recordedOn: row.recordedOn,
        amendment: {
          effectiveDate: row.effectiveDate,
          reason: row.reason.trim(),
          newRate: rate === "" || floating ? null : rate,
          newMaturityDate: row.newMaturityDate || null,
          ...(rate !== "" && floating ? { newSpread: rate } : {}),
          ...(cancelled !== "" ? { cancelCommitment: cancelled } : {}),
          ...extra
        }
      });
    }
    return amendments;
  }

  async function run() {
    if (!originalRecordedOn) { setError("Enter the date the original terms were recorded."); return; }
    const amendments = buildAmendments();
    if (typeof amendments === "string") { setError(amendments); return; }
    if (floating && pins.some((pin) => !pin.role.trim() || !pin.curveId || !pin.curveVersionId)) {
      setError("Complete each curve pin: the reference index, curve and exact version.");
      return;
    }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(true);
    setError(null);
    try {
      const request: FinancialArrangementRevisionHistoryRequest = {
          original: definition, originalRecordedOn, amendments, asRecordedOn: asRecordedOn || null,
          ...(floating && asOfDate ? { asOfDate } : {}),
          ...(floating && pins.length > 0
            ? { curvePins: pins.map((pin) => ({ benchmarkKey: pin.role.trim(), curveId: pin.curveId, curveVersionId: pin.curveVersionId })) } : {})
      };
      setHistory(null);
      const result = await reconstructFinancialArrangementRevisions(request, { signal: controller.signal });
      if (!controller.signal.aborted) {
        setSubmitted(request);
        setHistory(result);
      }
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The revision history could not be reconstructed.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(false);
    }
  }

  const inForce = history?.revisionInForce != null ? history.revisions[history.revisionInForce] : null;

  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Recorded revision history">
      <div className="flex flex-wrap items-end gap-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Original terms recorded on
          <Input aria-label="Original recorded on" type="date" value={originalRecordedOn}
            onChange={(e) => { setOriginalRecordedOn(e.target.value); invalidate(); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Terms as recorded on (optional; latest when blank)
          <Input aria-label="Terms as recorded on" type="date" value={asRecordedOn}
            onChange={(e) => { setAsRecordedOn(e.target.value); invalidate(); }} />
        </label>
        {floating ? (
          <label className="grid gap-1 font-medium text-muted-foreground">Show cash from (optional; start date when blank)
            <Input aria-label="Revision history as-of date" type="date" value={asOfDate}
              onChange={(e) => { setAsOfDate(e.target.value); invalidate(); }} />
          </label>
        ) : null}
      </div>
      {floating ? (
        <ExactCurveInputs roleLabel="Reference index" pins={pins} onChange={(next) => { setPins(next); invalidate(); }}
          helpText="Resets after the date cash is shown from need a pinned forward curve. Earlier resets use the fixings in the terms. That date cannot be later than any amendment’s effective date." />
      ) : null}
      <ol className="grid gap-2" aria-label="Recorded amendments">
        {rows.map((row, index) => (
          <li key={row.key} className="flex flex-wrap items-end gap-2">
            <span className="font-mono">rev-{index + 1}</span>
            <label className="grid gap-1 font-medium text-muted-foreground">Recorded on
              <Input aria-label={`Revision ${index + 1} recorded on`} type="date" value={row.recordedOn}
                onChange={(e) => update(row.key, { recordedOn: e.target.value })} />
            </label>
            <label className="grid gap-1 font-medium text-muted-foreground">Effective
              <Input aria-label={`Revision ${index + 1} effective date`} type="date" value={row.effectiveDate}
                onChange={(e) => update(row.key, { effectiveDate: e.target.value })} />
            </label>
            <label className="grid gap-1 font-medium text-muted-foreground">{floating ? "New spread, from an accrual start" : "New fixed rate"} ({definition.rateUnit ?? "rate unit"})
              <Input aria-label={`Revision ${index + 1} new ${floating ? "spread" : "rate"}`} value={row.newRate}
                onChange={(e) => update(row.key, { newRate: e.target.value })} />
            </label>
            {delayedDraw ? (
              <label className="grid gap-1 font-medium text-muted-foreground">Cancel undrawn commitment ({definition.currency})
                <Input aria-label={`Revision ${index + 1} cancelled commitment`} value={row.cancelCommitment}
                  onChange={(e) => update(row.key, { cancelCommitment: e.target.value })} />
              </label>
            ) : null}
            <label className="grid gap-1 font-medium text-muted-foreground">New maturity
              <Input aria-label={`Revision ${index + 1} new maturity`} type="date" value={row.newMaturityDate}
                onChange={(e) => update(row.key, { newMaturityDate: e.target.value })} />
            </label>
            {amortizing ? (
              <label className="grid gap-1 font-medium text-muted-foreground">Remaining principal
                <Select aria-label={`Revision ${index + 1} remaining principal`} value={row.election} onChange={(e) => update(row.key, { election: e.target.value as DraftRow["election"] })}>
                  <option value="">Unchanged</option><option value="PreserveInstallments">Keep installments, balloon at maturity</option>
                  <option value="RecastInstallments">Recast over remaining dates</option><option value="StateInstallments">List installments</option>
                </Select>
              </label>
            ) : null}
            {amortizing && row.election === "StateInstallments" ? (
              <label className="grid gap-1 font-medium text-muted-foreground">Installments (one “date amount” per line)
                <textarea aria-label={`Revision ${index + 1} installments`} className="rounded border border-border bg-background p-1 font-mono" rows={3} value={row.installments}
                  onChange={(e) => update(row.key, { installments: e.target.value })} />
              </label>
            ) : null}
            {changeableFees.length > 0 ? (
              <>
                <label className="grid gap-1 font-medium text-muted-foreground">Change fee
                  <Select aria-label={`Revision ${index + 1} fee`} value={row.feeId} onChange={(e) => update(row.key, { feeId: e.target.value })}>
                    <option value="">No fee change</option>{changeableFees.map((fee) => <option key={fee.feeId} value={fee.feeId}>{fee.feeId}</option>)}
                  </Select>
                </label>
                {row.feeId ? (
                  <label className="grid gap-1 font-medium text-muted-foreground">New fee ({changeableFees.find((fee) => fee.feeId === row.feeId)?.basis === "FixedAmount" ? definition.currency : definition.rateUnit})
                    <Input aria-label={`Revision ${index + 1} new fee`} value={row.feeAmount} onChange={(e) => update(row.key, { feeAmount: e.target.value })} />
                  </label>
                ) : null}
              </>
            ) : null}
            {floating ? (
              <label className="flex items-center gap-2"><input type="checkbox" aria-label={`Revision ${index + 1} replace floor and cap`} checked={row.replaceBounds} onChange={(e) => update(row.key, { replaceBounds: e.target.checked })} />Replace floor and cap</label>
            ) : null}
            {floating && row.replaceBounds ? (["floor", "cap"] as const).map((bound) => (
              <label key={bound} className="grid gap-1 font-medium text-muted-foreground">New {bound} ({definition.rateUnit}, blank removes it)
                <Input aria-label={`Revision ${index + 1} new ${bound}`} value={row[bound]} onChange={(e) => update(row.key, { [bound]: e.target.value })} />
              </label>
            )) : null}
            <label className="grid gap-1 font-medium text-muted-foreground">Reason
              <Input aria-label={`Revision ${index + 1} reason`} value={row.reason}
                onChange={(e) => update(row.key, { reason: e.target.value })} />
            </label>
            {rows.length > 1 ? (
              <Button type="button" size="sm" variant="ghost" aria-label={`Remove revision ${index + 1}`}
                onClick={() => { setRows((current) => current.filter((r) => r.key !== row.key)); invalidate(); }}>
                Remove
              </Button>
            ) : null}
          </li>
        ))}
      </ol>
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" variant="ghost" disabled={rows.length >= MAX_ROWS}
          onClick={() => { setRows((current) => [...current, emptyRow(nextKey.current++)]); invalidate(); }}>
          Add amendment
        </Button>
        <Button type="button" size="sm" variant="outline" disabled={busy} aria-busy={busy} onClick={() => void run()}>
          {busy ? "Reconstructing…" : "Reconstruct revision history"}
        </Button>
      </div>
      {error ? <StatusBanner tone="danger" role="alert" title="Request refused" detail={error} /> : null}

      {history ? (
        <div className="grid gap-2" aria-label="Revision history result">
          {history.diagnostics.map((d) => (
            <p key={`${d.code}:${d.field}:${d.message}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          <DenseDataTable rows={history.revisions} getRowId={(row) => row.revisionId} caption={null}
            ariaLabel="Arrangement revisions" emptyText="No revision could be reconstructed: see the diagnostics."
            columns={[
              { id: "revision", label: "Revision", render: (row) => `${row.revisionNumber} · ${row.revisionId}${row.revisionNumber === history.revisionInForce ? " (in force)" : ""}` },
              { id: "recorded", label: "Recorded", render: (row) => row.recordedOn },
              { id: "effective", label: "Effective", render: (row) => row.effectiveDate ?? "origination" },
              { id: "reason", label: "Reason", render: (row) => row.reason ?? "Original terms" },
              { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText(row.totals.interest) },
              { id: "total", label: `Total payments (${definition.currency})`, align: "right", render: (row) => bondDecimalText(row.totals.totalPayments) },
              { id: "changes", label: "Changed lines", align: "right", render: (row) => String(row.changesFromPrior.length) }
            ]} />
          {inForce && history.termsInForce ? (
            <>
              <p role="status" aria-label="Terms in force">
                {history.asRecordedOn ? `As recorded on ${history.asRecordedOn}` : "Latest recorded terms"}: revision {inForce.revisionNumber} ({inForce.revisionId}),
                maturity {history.termsInForce.definition.maturityDate}, total payments {bondDecimalText(history.termsInForce.totals?.totalPayments)} {definition.currency}
              </p>
              <DenseDataTable rows={history.governingRevisions} getRowId={(row) => `${row.date}:${row.component}:${row.componentId}`} caption={null}
                ariaLabel="Cash lines by governing revision" emptyText="No cash lines."
                columns={[
                  { id: "date", label: "Date", render: (row) => row.date },
                  { id: "component", label: "Component", render: (row) => (row.component === "Fee" ? `Fee · ${row.componentId}` : row.component) },
                  { id: "amount", label: `Amount (${definition.currency})`, align: "right", render: (row) => bondDecimalText(row.amount) },
                  { id: "revision", label: "Set by revision", render: (row) => `${row.revisionNumber} · ${row.revisionId}` }
                ]} />
            </>
          ) : null}
          {history.isComplete && submitted && (
            <>
              <SaveStudy request={{ history: submitted }} label="Save revision history" />
              {submitted.original.perspective === "Borrower" && (
                <BorrowerCoverage history={submitted} currencies={[submitted.original.currency]}
                  request={{ arrangements: [submitted.original], asOfDate: submitted.asOfDate ?? submitted.original.startDate }} />
              )}
            </>
          )}
          <p className="text-muted-foreground">{history.methodology}</p>
          <p className="text-muted-foreground">{history.accountingImpact}</p>
          <p className="font-mono text-muted-foreground">Hypothetical · not applied · not postable · no transaction authority</p>
        </div>
      ) : null}
    </div>
  );
}
