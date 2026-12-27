import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { getStatementManualMatch, reconcileStatementRun, recordStatementManualMatch } from "@/lib/api/statement-run-detail.api";
import { equalExactDecimals, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";
import type { StatementManualMatchGroup, StatementManualMatchWorkspace, StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { ManualMatchLineage } from "./manual-match-lineage";

function compare(rows: StatementMatchCandidate[]) {
  if (new Set(rows.map(row => row.currency.toUpperCase())).size > 1 ||
      new Set(rows.map(row => (row.comparedAs ?? row.symbol)?.toUpperCase() ?? "")).size > 1)
    return { issue: "Select a single currency and instrument." };
  if (new Set(rows.map(row => row.activity.toUpperCase())).size > 1)
    return { issue: "Select records of the same transaction type." };
  const source = rows.filter(row => row.isStatement);
  const ledger = rows.filter(row => !row.isStatement);
  if (!source.length || !ledger.length) return { issue: "Select records on both sides." };
  const amount = (items: StatementMatchCandidate[]) => sumExactDecimals(items.map(row => row.amount));
  const quantity = (items: StatementMatchCandidate[]) => sumExactDecimals(items.map(row => row.quantity));
  const residual = subtractExactDecimals(amount(source), amount(ledger));
  const units = subtractExactDecimals(quantity(source), quantity(ledger));
  const issue = !equalExactDecimals(residual, "0") || !equalExactDecimals(units, "0")
    ? "Amount and quantity must both balance." : null;
  return { issue, source: amount(source), ledger: amount(ledger), residual, units, currency: source[0]?.currency };
}

export function StatementManualMatch({ runId, accountId, onSaved }: {
  runId: string; accountId?: string | null; onSaved: () => void;
}) {
  const [workspace, setWorkspace] = useState<StatementManualMatchWorkspace | null>(null);
  const [selected, setSelected] = useState<string[]>([]);
  const [reason, setReason] = useState("");
  const [reviewing, setReviewing] = useState(false);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [reload, setReload] = useState(0);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setWorkspace(null);
    setSelected([]);
    setReason("");
    setReviewing(false);
    setError("");
    setMessage("");
    void getStatementManualMatch(runId, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      if (data.runId.toLowerCase() !== runId.toLowerCase()
          || (accountId && data.fundAccountId.toLowerCase() !== accountId.toLowerCase()))
        throw new Error("The selected statement scope changed. Refresh casework.");
      setWorkspace(data);
    }).catch(reason => {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : "Could not load retained allocations.");
    }).finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [runId, accountId, reload]);

  const rows = workspace?.candidates ?? [];
  const chosen = rows.filter(row => selected.includes(row.breakId));
  const comparison = compare(chosen);
  const unavailable = !workspace?.canMatch ? "Matching requires an authorized human operator."
    : comparison.issue ?? (selected.length > 100 ? "Select at most 100 cases."
      : !reason.trim() ? "Enter a match rationale." : null);

  async function submit(retry?: StatementManualMatchGroup) {
    if (!workspace || busy || (!retry && (unavailable || !reviewing))) return;
    setBusy(true);
    setError("");
    setMessage("");
    try {
      const versions = new Map((retry?.members ?? chosen).map(row => [row.breakId, row.version]));
      const selection = Array.from(versions, ([breakId, version]) => ({ breakId, version }));
      const result = await recordStatementManualMatch(workspace.runId, selection, retry?.reason ?? reason.trim());
      if (result.runId !== workspace.runId || !result.groups.some(group =>
        group.members.every(row => versions.get(row.breakId) === row.version) &&
        new Set(group.members.map(row => row.breakId)).size === versions.size &&
        !result.pendingGroupIds?.includes(group.matchGroupId)))
        throw new Error("Match status could not be verified. Refresh the cases before continuing.");
      setWorkspace(result);
      setMessage("Match recorded. The selected cases were resolved and await independent sign-off.");
      setSelected([]);
      setReason("");
      setReviewing(false);
      onSaved();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Match could not be confirmed. Refresh the cases to verify.");
    } finally {
      setBusy(false);
    }
  }

  async function rerun() {
    setBusy(true);
    setError("");
    setMessage("");
    try {
      const { matchingPreview } = await reconcileStatementRun(runId, {}, { allowDevelopmentFallback: false });
      if (!matchingPreview) throw new Error("A matching preview is unavailable for this run.");
      setMessage(`Preview only · ${matchingPreview.matchCount} matches · ${matchingPreview.breakCount} breaks. ` +
        (matchingPreview.agreesWithRetainedRun ? "Matches the retained run." : "Differs from the retained run. Existing cases are unchanged."));
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Could not re-run matching.");
    } finally {
      setBusy(false);
    }
  }

  return <section className="space-y-3" aria-label="Manual settlement match">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-sm font-semibold">Settlement matching{workspace ? ` · ${workspace.externalAccountId}` : ""}</h3>
      <div className="flex gap-2">
        <Button size="sm" variant="outline" disabled={busy || loading} onClick={() => setReload(n => n + 1)}>Refresh cases</Button>
        <Button size="sm" variant="outline" disabled={busy || loading || reviewing || !workspace?.canMatch}
          disabledReason={!workspace?.canMatch ? "Requires an authorized operator and a verified run." : undefined} onClick={() => void rerun()}>Re-run matching</Button>
      </div>
    </div>
    {loading ? <p role="status">Loading verified statement and ledger records…</p> : null}
    {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
    {message ? <StatusBanner role="status" title={message} /> : null}
    {workspace && !rows.length ? <p className="text-sm text-muted-foreground">No unmatched settlement records available for this statement run.</p> : null}
    {rows.length ? <>
      <p className="text-xs text-muted-foreground">Select records from this run. Records in the same case are selected together. Amounts use the retained comparison currency.</p>
      <div className="grid gap-3 md:grid-cols-2">
        {[true, false].map(isStatement => {
          const side = isStatement ? "Statement" : "Ledger";
          const records = (reviewing ? chosen : rows).filter(row => row.isStatement === isStatement);
          return <fieldset key={side} className="min-w-0">
            <legend className="text-sm font-medium">{side} · {records.length}</legend>
            <div className="mt-1 max-h-64 divide-y divide-border overflow-y-auto border border-border">
              {!records.length ? <p className="p-2 text-sm text-muted-foreground">No eligible records</p> : null}
              {records.map(row => <Checkbox key={row.recordId} checked={selected.includes(row.breakId)} disabled={busy || reviewing || !workspace?.canMatch}
                className="flex w-full p-2" aria-label={`${side} ${row.reference} ${row.amount} ${row.currency}`}
                onCheckedChange={checked => setSelected(values => checked ? [...values, row.breakId] : values.filter(id => id !== row.breakId))}
                label={<span className="block break-all text-xs">
                  <span className="block font-medium tabular-nums">{row.amount} {row.currency} · {row.quantity} units {row.symbol}</span>
                  {row.activity} · {row.tradeDate} · {row.reference}
                </span>} />)}
            </div>
          </fieldset>;
        })}
      </div>
      <div aria-live="polite" className="space-y-1 text-sm tabular-nums">
        {comparison.currency ? <p>Statement {comparison.source} − ledger {comparison.ledger} · Residual {comparison.residual ?? "unavailable"} {comparison.currency} · {comparison.units ?? "unavailable"} units</p> : null}
        {unavailable ? <p className="text-muted-foreground">{unavailable}</p> : null}
      </div>
      <FormRow label="Match rationale" labelFor="match-rationale">
        <TextArea id="match-rationale" rows={2} maxLength={2000} value={reason} disabled={reviewing || busy || !workspace?.canMatch} onChange={e => setReason(e.target.value)} />
      </FormRow>
      {reviewing ? <>
        <p className="text-sm">This records one group and resolves {selected.length} selected case(s). Sign-off remains separate.</p>
        <div className="flex gap-2">
          <Button disabled={busy} onClick={() => void submit()}>Confirm match and resolve</Button>
          <Button disabled={busy} variant="outline" onClick={() => setReviewing(false)}>Edit selection</Button>
        </div>
      </> : <Button disabled={busy || Boolean(unavailable)} disabledReason={unavailable ?? undefined} onClick={() => setReviewing(true)}>Review match</Button>}
    </> : null}
    {workspace?.groups.map(group => <div key={group.matchGroupId} className="space-y-2">
      {workspace.pendingGroupIds?.includes(group.matchGroupId) ? <StatusBanner tone="warning"
        title="Statement evidence handoff pending" detail={workspace.retryableGroupIds?.includes(group.matchGroupId)
          ? <Button size="sm" variant="outline" disabled={busy} onClick={() => void submit(group)}>Retry handoff</Button>
          : "The original operator must retry this handoff."} /> : null}
      <ManualMatchLineage group={group} />
    </div>)}
  </section>;
}
