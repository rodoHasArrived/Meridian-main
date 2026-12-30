import { BondCollections } from "./bond-collections";
import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { AccountBondTools } from "@/components/meridian/account-bond-tools";
import { AccountAssetLiabilityPanel } from "@/components/meridian/account-asset-liability-panel";
import { AccountAlternativesPanel } from "@/components/meridian/account-alternatives-panel";
import { AccountDedicationPanel } from "@/components/meridian/account-dedication-panel";
import { AccountBondPerformancePanel } from "@/components/meridian/account-bond-performance-panel";
import { captureBondMonitoring, getBondMonitoring, planAccountBondIncome } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import type { AccountBondIncomePlan, BondMonitoringSnapshot } from "@/types/bond-workflow.types";

const today = () => new Date().toISOString().slice(0, 10);
function twelveMonthEnd() { const date = new Date(); date.setUTCFullYear(date.getUTCFullYear() + 1); date.setUTCDate(date.getUTCDate() - 1); return date.toISOString().slice(0, 10); }

export function AccountBondPlanningPanel({ accountId, plan = planAccountBondIncome, history = getBondMonitoring, capture = captureBondMonitoring }: {
  accountId?: string; plan?: typeof planAccountBondIncome; history?: typeof getBondMonitoring; capture?: typeof captureBondMonitoring;
}) { return <PlanningInputs key={accountId ?? "unscoped"} accountId={accountId} plan={plan} history={history} capture={capture} />; }

function PlanningInputs({ accountId, plan, history, capture }: {
  accountId?: string; plan: typeof planAccountBondIncome; history: typeof getBondMonitoring; capture: typeof captureBondMonitoring;
}) {
  const id = useId();
  const [account, setAccount] = useState(accountId ?? ""); const [book, setBook] = useState("");
  const [start, setStart] = useState(today); const [end, setEnd] = useState(twelveMonthEnd);
  const [evidence, setEvidence] = useState(""); const [currency, setCurrency] = useState("");
  const [locked,setLocked]=useState(false);
  const [result, setResult] = useState<AccountBondIncomePlan | null>(null);
  const [records, setRecords] = useState<BondMonitoringSnapshot[]>([]);
  const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  const [message, setMessage] = useState<string | null>(null); const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  function edit(change: () => void) { active.current?.abort(); setResult(null); setRecords([]); setError(null); setMessage(null); setPending(false); change(); }
  function validateScope(scope: { accountId: string; bookId: string }) {
    if (scope.accountId.toLowerCase() !== account.trim().toLowerCase() || scope.bookId.toLowerCase() !== book.trim().toLowerCase())
      throw new Error("The response returned a different account or book.");
  }
  async function run(action: "plan" | "history") {
    active.current?.abort(); const controller = new AbortController(); active.current = controller;
    setError(null); setMessage(null);
    if (!book.trim() || !account.trim()) { setError("Enter the account ID and its ledger book ID."); return; }
    setPending(true);
    try {
      const options = { signal: controller.signal, allowDevelopmentFallback: false };
      if (action === "plan") {
        setResult(null); setRecords([]);
        if (!start || !end || start > end) throw new Error("Planning end must be on or after its start date.");
        const retained = evidence.trim() ? JSON.parse(evidence) as { openingBalances?: unknown[]; fxConversions?: unknown[] } : {};
        if (retained === null || typeof retained !== "object" || Array.isArray(retained)
          || (retained.openingBalances !== undefined && !Array.isArray(retained.openingBalances))
          || (retained.fxConversions !== undefined && !Array.isArray(retained.fxConversions)))
          throw new Error("Retained cash evidence must contain openingBalances and fxConversions arrays.");
        const response = await plan(book.trim(), account.trim(), {
          scope: { tenantId: "", companyId: "", accountId: account.trim(), bookId: book.trim(), baseCurrency: "" },
          periodStart: start, periodEnd: end, context: { asOf: `${start}T00:00:00Z`, settlementDate: start },
          openingBalances: retained.openingBalances ?? [], fxConversions: retained.fxConversions ?? [], minimumCashThreshold: 0, bucketDays: 7
        }, options);
        if (controller.signal.aborted) return;
        validateScope(response.scope);
        validateScope(response.monitoringInputs.scope);
        if (response.periodStart !== start || response.periodEnd !== end) throw new Error("The forecast returned a different planning period.");
        setResult(response); setCurrency(response.currencyLadders[0]?.baseCurrency ?? "");
      } else if (action === "history") {
        const response = await history(book.trim(), account.trim(), options);
        if (controller.signal.aborted) return;
        response.forEach((item) => validateScope(item.inputs.scope));
        setRecords(response);
        if (!response.length) setMessage("No retained collection or watch snapshots for this account and book.");
      }
    } catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "Account bond planning unavailable.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }
  const ladder = currency === "__base__" ? result?.baseCurrencyLadder : result?.currencyLadders.find((item) => item.baseCurrency === currency);
  return <Card className="panel-surface"><CardHeader><CardTitle>Account bond income planning</CardTitle>
    <CardDescription>Next twelve months from accepted holdings and retained terms. Native currencies stay separate; base totals require retained FX. Missing opening cash remains a coverage gap.</CardDescription></CardHeader>
    <CardContent className="space-y-4"><fieldset disabled={locked}><form onSubmit={(event: FormEvent) => { event.preventDefault(); void run("plan"); }} aria-label="Account bond planning" className="space-y-3">
      <FormGrid columns={2}>
        <FormRow label="Account ID" labelFor={`${id}-account`}><Input id={`${id}-account`} value={account} onChange={(e) => edit(() => setAccount(e.target.value))} required /></FormRow>
        <FormRow label="Ledger book ID" labelFor={`${id}-book`}><Input id={`${id}-book`} value={book} onChange={(e) => edit(() => setBook(e.target.value))} required /></FormRow>
        <FormRow label="Planning start" labelFor={`${id}-start`}><Input id={`${id}-start`} type="date" value={start} onChange={(e) => edit(() => setStart(e.target.value))} required /></FormRow>
        <FormRow label="Planning end (inclusive)" labelFor={`${id}-end`}><Input id={`${id}-end`} type="date" value={end} onChange={(e) => edit(() => setEnd(e.target.value))} required /></FormRow>
      </FormGrid>
      <details><summary className="cursor-pointer text-sm font-medium">Retained opening cash and FX inputs</summary><label htmlFor={`${id}-evidence`} className="mt-2 block text-xs text-muted-foreground">Optional evidence JSON: openingBalances and fxConversions arrays, with retained source provenance for every input.</label><textarea id={`${id}-evidence`} value={evidence} onChange={(e) => edit(() => setEvidence(e.target.value))} className="mt-2 min-h-24 w-full rounded border border-border bg-background p-2 font-mono text-xs" /></details>
      <div className="flex flex-wrap gap-2"><Button type="submit" disabled={pending}>{pending ? "Loading account evidence…" : "Build bond income plan"}</Button><Button type="button" variant="outline" disabled={pending} onClick={() => void run("history")}>Load collection and watch history</Button></div>
    </form></fieldset>
    <AccountBondTools key={`${book}-${account}-${start}`} bookId={book} accountId={account} asOf={start} />
    <AccountAssetLiabilityPanel key={`alm-${book}-${account}-${start}`} bookId={book} accountId={account} asOf={start} />
    <AccountDedicationPanel key={`dedication-${book}-${account}-${start}`} bookId={book} accountId={account} asOf={start} />
    <AccountAlternativesPanel key={`alternatives-${book}-${account}-${start}`} bookId={book} accountId={account} />
    <AccountBondPerformancePanel key={`performance-${book}-${account}-${start}-${end}`} bookId={book} accountId={account} start={start} end={end} />
    {error ? <StatusBanner tone="danger" role="alert" title="Account planning unavailable" detail={error} /> : null}
    {message ? <StatusBanner tone="info" role="status" title={message} /> : null}
    {result ? <section aria-label="Account bond income plan" className="space-y-3">
      <p className="text-xs text-muted-foreground">Holdings snapshot <span className="break-all font-mono">{result.holdingsBatchId ?? "Unavailable"}</span> · {result.periodStart} to {result.periodEnd} · {result.calculations.length} bond calculations.</p>
      {result.blockers.length ? <StatusBanner tone="warning" title="Forecast coverage gaps" detail={<ul>{result.blockers.map((blocker, index) => <li key={index}>{blocker}</li>)}</ul>} /> : null}
      {result.currencyLadders.length ? <FormRow label="Cash view currency" labelFor={`${id}-currency`}><Select id={`${id}-currency`} value={currency} onChange={(e) => setCurrency(e.target.value)}>{result.currencyLadders.map((item) => <option key={item.baseCurrency} value={item.baseCurrency}>{item.baseCurrency} · native</option>)}<option value="__base__">{result.scope.baseCurrency} · declared FX base view</option></Select></FormRow> : <p className="text-sm text-muted-foreground">No native-currency ladder available.</p>}
      {ladder ? <div className="space-y-2"><p className="mb-2 text-left text-sm font-medium">{ladder.baseCurrency} expected cash · {currency === "__base__" ? "declared FX base view" : "native currency"}</p><DenseDataTable
        ariaLabel={`${ladder.baseCurrency} expected cash · ${currency === "__base__" ? "declared FX base view" : "native currency"}`}
        emptyText="No periods"
        maxVisibleRows={null}
        rows={ladder.buckets}
        getRowId={bucket => bucket.bucketStart}
        columns={[
          { id: "period", label: "Period", rowHeader: true, render: bucket => bucket.label },
          { id: "inflows", label: "Inflows", className: "font-mono", render: bucket => bondDecimalText(bucket.inflows) },
          { id: "outflows", label: "Outflows", className: "font-mono", render: bucket => bondDecimalText(bucket.outflows) },
          { id: "net", label: "Net cash", className: "font-mono", render: bucket => bondDecimalText(bucket.netFlow) },
          { id: "closing", label: "Closing cash", className: "font-mono", render: bucket => ladder.isDecisionReady === true ? bondDecimalText(bucket.cumulativeCash) : "Unavailable · incomplete inputs" }
        ]}
      />{ladder.blockingReasons?.length ? <ul className="text-xs text-warning">{ladder.blockingReasons.map((reason, index) => <li key={index}>{reason}</li>)}</ul> : null}</div> : null}
      <details><summary className="cursor-pointer text-sm font-medium">Bond calculation coverage</summary><ul className="space-y-2 pt-2 text-xs">{result.calculations.map((item) => <li key={item.securityId}><span className="break-all font-mono">{item.securityId}</span> · {item.currency} · {item.isBlocked ? "Blocked" : item.issues.length ? "Partial" : "Calculated"}{item.issues.map((issue, index) => <p key={index}>{issue.code}: {issue.reason}</p>)}</li>)}</ul></details>
    </section> : null}
    {(result || records.length>0) && <BondCollections key={JSON.stringify([account,book,result?.monitoringInputs.runId])}
      account={account.trim()} book={book.trim()} records={records} setRecords={setRecords}
      plan={result?.monitoringInputs} history={history} capture={capture} lock={setLocked} loading={pending}/>}
  </CardContent></Card>;
}
