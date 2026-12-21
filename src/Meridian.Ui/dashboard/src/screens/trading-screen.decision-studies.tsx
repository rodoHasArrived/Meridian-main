import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { postJson } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { formatCurrency, formatRatioAsPercent } from "@/lib/format";

import { economicStudies, EconomicResults, type Economics } from "./trading-screen.economics";

type Review = { id: string; symbol: string; quantity: number; environment: string; evidenceVersion: string; expires: string };
type Response = {
  review?: Review | null; receiptId?: string; historical?: boolean;
  portfolio: {
    scope: { scopeId: string; currency: string; latestKnowledge: string; validThrough: string; evidenceVersion: string };
    provider: string; reconciled: boolean; cash: number; equity: number; grossExposure: number; netExposure: number;
    holdings: { symbol: string; mark: number; quantity: number; marketValue: number; borrowRate?: number | null }[];
    rateSource?: string; annualRate?: number; liquiditySource?: string; usableCash?: number;
    economics?: Economics;
    result?: {
      short?: { remainingNet: number; breakEvenAnnualRate: number; breakEvenCoverPrice: number };
      withdrawal?: { pnlChange: number; freeCashChange: number };
      information?: { id: string; changesDecision: boolean; netResolutionValue: number }[];
      amendment?: { incrementalPvBeforeFee: number; minimumUpfrontFee: number; additionalFeeNeeded: number };
      dependency?: { breakEvenAnnualPrice: number; annualNetBenefit: number };
    };
  };
};

type Field = [string, string, ("text" | "date" | "optional" | "percent" | "optionalPercent" | "authority")?];
const studies: Record<string, { title: string; note: string; fields: Field[] }> = {
  ...economicStudies,
  holdings: { title: "Portfolio reconstruction", note: "Compare cash and marked holdings with broker equity.", fields: [] },
  short: { title: "Short financing", note: "Compare holding through the target date with covering now. A provider rate takes precedence.",
    fields: [["symbol", "Short symbol", "text"], ["target", "Target price"], ["days", "Remaining days"], ["basis", "Day basis (360 or 365)"],
      ["dividendPerShare", "Dividends per share"], ["incrementalExitCost", "Extra exit costs"], ["assumedAnnualRate", "Fallback annual rate (%)", "optionalPercent"]] },
  withdrawal: { title: "Strategy withdrawal", note: "Model one period with and without a run. All retained fills must reconcile to the equity portfolio.",
    fields: [["runId", "Run ID", "text"], ["days", "Days"], ["priceChange", "Market change (%)", "percent"],
      ["marginFraction", "Margin on gross (%)", "percent"], ["annualShortRate", "Annual short rate (%)", "percent"], ["exitCost", "Unwind cost"]] },
  questions: { title: "Data certainty", note: "Compare acting or holding under two possible interpretations of a source discrepancy.",
    fields: [["id", "Discrepancy", "text"], ["probabilityA", "Probability of A (%)", "percent"], ["actNetA", "Act under A"], ["holdNetA", "Hold under A"],
      ["actNetB", "Act under B"], ["holdNetB", "Hold under B"], ["resolutionCost", "Investigation cost"], ["delayCost", "Delay cost"]] },
  amendment: { title: "Loan amendment", note: "Test a payment change against the account cash floor. Only include amounts collected on the payment date.",
    fields: [["id", "Loan ID", "text"], ["cashFloor", "Cash floor"], ["offeredUpfrontFee", "Offered fee"], ["end", "Payment date", "date"],
      ["existingCash", "Current receipt"], ["proposedCash", "Proposed receipt"], ["otherNetCash", "Other net cash"], ["discountFactor", "Discount factor"]] },
  dependency: { title: "Institutional dependency", note: "Test a disruption using the lower of account cash and settled cash. Supply a fallback when the provider omits settled cash.",
    fields: [["id", "Disruption", "text"], ["annualBackupPrice", "Annual backup cost"], ["costPerUnfundedUnit", "Loss per unfunded unit"],
      ["probability", "Annual probability (%)", "percent"], ["due", "Amount due"], ["accessibleFraction", "Accessible cash (%)", "percent"],
      ["backupFunds", "Usable backup funds"], ["otherLoss", "Other losses"], ["otherLossWithBackup", "Other losses with backup"],
      ["assumedSettledCash", "Fallback settled cash", "optional"]] }
};

function buildInputs(kind: string, values: Record<string, string>) {
  const fields: Record<string, string | number> = {};
  for (const [name, label, type] of studies[kind].fields) {
    const raw = values[name]?.trim();
    if (!raw && (type === "optional" || type === "optionalPercent")) continue;
    if (type === "authority") { fields[name] = raw ?? ""; continue; }
    if (!raw) throw new Error(`Enter ${label.toLowerCase()}.`);
    if (type === "text" || type === "date") fields[name] = raw;
    else {
      if (!Number.isFinite(Number(raw))) throw new Error(`Check ${label.toLowerCase()}.`);
      fields[name] = Number(raw) / (type === "percent" || type === "optionalPercent" ? 100 : 1);
    }
  }
  if (kind === "receipt") return fields;
  if (kind in economicStudies) {
    const { assumedSettledCash, ...terms } = fields;
    return { economics: { ...(assumedSettledCash == null ? {} : { assumedSettledCash }), [kind]: terms } };
  }
  if (kind === "holdings") return {};
  if (kind === "questions") return { questions: [fields] };
  if (kind === "amendment") {
    const { id, cashFloor, offeredUpfrontFee, ...step } = fields;
    return { amendment: { id, cashFloor, offeredUpfrontFee, steps: [step] } };
  }
  if (kind === "dependency") {
    const { annualBackupPrice, costPerUnfundedUnit, assumedSettledCash, ...state } = fields;
    return { dependency: { annualBackupPrice, costPerUnfundedUnit, assumedSettledCash, states: [state] } };
  }
  return { [kind]: fields };
}

export function DecisionStudies({ account, onAction }: { account: string; onAction: () => void }) {
  const [kind, setKind] = useState("holdings");
  const [values, setValues] = useState<Record<string, string>>({});
  const [response, setResponse] = useState<Response | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [armed, setArmed] = useState(false);
  const [expired, setExpired] = useState(false);
  const p = response?.portfolio;
  const review = kind in economicStudies ? null : response?.review;
  const result = p?.result;
  const money = (n: number) => formatCurrency(n, { currency: p?.scope.currency });
  function reset() {
    setResponse(null);
    setMessage("");
    setArmed(false);
  }
  useEffect(() => {
    if (!p) return;
    const timer = window.setTimeout(() => setExpired(true), Math.max(0, Date.parse(p.scope.validThrough) - Date.now()));
    return () => window.clearTimeout(timer);
  }, [p]);

  async function evaluate(refresh: boolean) {
    reset();
    setBusy(true);
    try {
      const assumptions = buildInputs(kind, values);
      const body = { fundAccountId: account, assumptions, refresh };
      const data = kind in economicStudies
        ? await postJson<Response>(UI_API_ROUTES.WorkstationDecisionStudy, body, { allowDevelopmentFallback: false })
        : await postJson<Response>(UI_API_ROUTES.WorkstationDecisionStudy, body);
      if (kind in economicStudies && (!data.portfolio.economics || !data.receiptId || !!data.historical !== (kind === "receipt")))
        throw new Error("The host did not return a verified comparison.");
      if (data.portfolio.scope.scopeId.toLowerCase() !== account.toLowerCase()) throw new Error("Account changed. Refresh the selected account.");
      setExpired(!(Date.parse(data.portfolio.scope.validThrough) > Date.now()));
      setResponse(data);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The study is unavailable.");
    } finally { setBusy(false); }
  }

  async function confirm() {
    if (!review || !armed || busy || expired || !(Date.parse(review.expires) > Date.now())) return;
    reset();
    setBusy(true);
    try {
      const action = await postJson<{ status: string; message: string }>(UI_API_ROUTES.WorkstationDecisionStudyConfirm, {
        fundAccountId: account, reviewId: review.id, evidenceVersion: review.evidenceVersion, confirmMarketBuy: true
      });
      setMessage(`${action.status} · ${action.message}`);
    } catch (error) {
      setMessage(`${error instanceof Error ? error.message : "Unable to verify submission."} Check orders and approvals before retrying.`);
    } finally {
      setBusy(false);
      onAction();
    }
  }

  return (
    <Card role="region" aria-label="Decision studies" aria-busy={busy}>
      <CardHeader>
        <CardTitle>Decision studies</CardTitle>
        <CardDescription>Fund account {account} · Evaluations are advisory. Refreshing reads the linked broker and reconciles supported execution accounts.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <fieldset disabled={busy} className="space-y-3">
          <div className="flex flex-wrap items-end gap-3">
            <label className="min-w-0 flex-auto basis-60 text-xs font-medium">Study
              <Select value={kind} onChange={e => { reset(); setValues({}); setKind(e.target.value); }}>
                {Object.entries(studies).map(([id, def]) => <option key={id} value={id}>{def.title}</option>)}
              </Select>
            </label>
            <Button type="button" variant="outline" onClick={() => void evaluate(false)}>{kind === "receipt" ? "Open receipt" : "Use reconciled snapshot"}</Button>
            {kind !== "receipt" && <Button type="button" onClick={() => void evaluate(true)}>{busy ? "Working…" : "Refresh and evaluate"}</Button>}
          </div>
          <p className="text-xs text-muted-foreground">{studies[kind].note}</p>
          {studies[kind].fields.length > 0 && <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
            {studies[kind].fields.map(([name, label, type]) => <label key={name} className="text-xs font-medium">{label}
              <Input type={type === "date" || type === "text" ? type : type === "authority" ? "text" : "number"} step="any" value={values[name] ?? ""}
                onChange={e => { reset(); setValues({ ...values, [name]: e.target.value }); }} />
            </label>)}
          </div>}
        </fieldset>
        {message && <p role="status" className="text-sm font-medium">{message}</p>}
        {p && <div className="space-y-3 text-sm" aria-live="polite">
          <p className={expired ? "text-warning" : "text-muted-foreground"}>{p.provider} · {response?.historical ? "Historical evidence" : expired ? "Expired — refresh required" : p.reconciled ? "Reconciled" : "Read-only observation"} · {p.scope.latestKnowledge}</p>
          <dl className="grid grid-cols-2 gap-3 border-y border-border py-3 md:grid-cols-4">
            {([["Equity", p.equity], ["Cash", p.cash], ["Gross exposure", p.grossExposure], ["Net exposure", p.netExposure]] as const)
              .map(([label, amount]) => <div key={label}><dt className="text-xs text-muted-foreground">{label}</dt><dd className="font-mono">{money(amount)}</dd></div>)}
          </dl>
          {result?.short && <p>Remaining net <strong>{money(result.short.remainingNet)}</strong> · Break-even rate {formatRatioAsPercent(result.short.breakEvenAnnualRate)} · Break-even cover price {money(result.short.breakEvenCoverPrice)} · {p.rateSource} {p.annualRate == null ? "Rate unavailable" : formatRatioAsPercent(p.annualRate)}</p>}
          {result?.withdrawal && <p>Change in profit <strong>{money(result.withdrawal.pnlChange)}</strong> · Change in minimum free cash {money(result.withdrawal.freeCashChange)}</p>}
          {result?.information?.map(q => <p key={q.id}>{q.id} · Net value of resolution <strong>{money(q.netResolutionValue)}</strong> · {q.changesDecision ? "Decision changes" : "Same decision"}</p>)}
          {result?.amendment && <p>Present value change {money(result.amendment.incrementalPvBeforeFee)} · Minimum fee <strong>{money(result.amendment.minimumUpfrontFee)}</strong> · Additional fee {money(result.amendment.additionalFeeNeeded)}</p>}
          {p.usableCash != null && <p>Usable cash {money(p.usableCash)} · {p.liquiditySource}</p>}
          {p.economics && response?.receiptId && <EconomicResults report={p.economics} receiptId={response.receiptId} historical={!!response.historical} />}
          {result?.dependency && <p>Break-even backup price <strong>{money(result.dependency.breakEvenAnnualPrice)}</strong> · Annual benefit {money(result.dependency.annualNetBenefit)}</p>}
          <TechnicalDetails label={`Holdings and evidence (${p.holdings.length})`}>
            {p.holdings.map(h => <p className="font-mono" key={h.symbol}>{h.symbol} · {h.quantity} · Mark {money(h.mark)} · Value {money(h.marketValue)}</p>)}
            <p className="break-all text-xs">{p.scope.evidenceVersion}</p>
          </TechnicalDetails>
          {review && !expired && <div className="space-y-3 rounded border border-warning p-3">
            <p><strong>{review.environment.toUpperCase()} · Buy {review.quantity} {review.symbol} at market</strong> to cover the full short. Final price may differ. Order controls and approvals apply.</p>
            <label className="flex items-center gap-2"><input type="checkbox" checked={armed} onChange={e => setArmed(e.target.checked)} />I reviewed the account, quantity and trading environment.</label>
            <Button type="button" disabled={!armed || busy} onClick={() => void confirm()}>Submit market buy for {review.quantity} {review.symbol}</Button>
          </div>}
        </div>}
      </CardContent>
    </Card>
  );
}
