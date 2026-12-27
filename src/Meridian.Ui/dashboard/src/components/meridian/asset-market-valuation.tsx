import { useEffect, useRef, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { getAssetMarketValuation, getRetainedAssetMarketValuation, listRetainedAssetMarketValuations, retainAssetMarketValuation } from "@/lib/api/asset-market-valuation.api";
import { formatTaxDecimal as formatExactDecimal } from "@/lib/ledger-tax-results-format";
import type { AssetMarketValuationQuery } from "@/lib/workstation-endpoints";
import type { AssetPositionMarketValuation, RetainedAssetPositionValuation } from "@/types/asset-market-valuation";
import { TimeText } from "@/components/ui/time-text";

export function AssetMarketValuation({
  securityId,
  query,
  currency,
  supportsBondExplanation = false
}: {
  securityId: string;
  query: AssetMarketValuationQuery;
  currency: string;
  supportsBondExplanation?: boolean;
}) {
  const { positionId, ledgerBookId, accountId, valuationDate, economicStateId, economicStateVersion, knownAt } = query;
  const scopeKey = JSON.stringify([
    securityId,
    query.positionId,
    query.ledgerBookId,
    query.accountId,
    query.valuationDate,
    query.economicStateId,
    query.economicStateVersion,
    query.knownAt,
    currency
  ]);
  const [settlementInput, setSettlementInput] = useState({ scopeKey, value: query.settlementDate ?? "" });
  const settlementDate = settlementInput.scopeKey === scopeKey ? settlementInput.value : query.settlementDate ?? "";
  const key = JSON.stringify([scopeKey, settlementDate, query.selectionReceiptId, supportsBondExplanation]);
  const request = { ...query, ...(settlementDate ? { settlementDate } : {}) };
  const [history, setHistory] = useState<{ key: string; rows: RetainedAssetPositionValuation[] }>({ key, rows: [] });
  const [action, setAction] = useState<{ key: string; busy: boolean; message: string; error: boolean }>({ key, busy: false, message: "", error: false });
  const actionAbort = useRef<AbortController | null>(null);
  const readAbort = useRef<AbortController | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<{
    key: string;
    status: "loading" | "error" | "ready" | "settlement";
    result?: AssetPositionMarketValuation;
    retained?: RetainedAssetPositionValuation;
  }>({ key, status: "loading" });
  useEffect(() => {
    const controller = new AbortController();
    readAbort.current = controller;
    actionAbort.current?.abort();
    setAction({ key, busy: false, message: "", error: false });
    setState({ key, status: supportsBondExplanation && !settlementDate ? "settlement" : "loading" });
    if (supportsBondExplanation && !settlementDate) return () => controller.abort();
    void getAssetMarketValuation(
      securityId,
      {
        positionId,
        ledgerBookId,
        accountId,
        valuationDate,
        economicStateId,
        economicStateVersion,
        ...(knownAt ? { knownAt } : {}),
        ...(settlementDate ? { settlementDate } : {}),
        ...(query.selectionReceiptId ? { selectionReceiptId: query.selectionReceiptId } : {})
      },
      currency,
      { signal: controller.signal }
    ).then(
      (result) => {
        if (!controller.signal.aborted) setState({ key, status: "ready", result });
      },
      () => {
        if (!controller.signal.aborted) setState({ key, status: "error" });
      }
    );
    return () => controller.abort();
  }, [
    key,
    attempt,
    securityId,
    positionId,
    ledgerBookId,
    accountId,
    valuationDate,
    economicStateId,
    economicStateVersion,
    knownAt,
    currency,
    settlementDate,
    supportsBondExplanation,
    query.selectionReceiptId
  ]);
  useEffect(() => () => actionAbort.current?.abort(), [key]);
  const current = state.key === key ? state : null;
  const currentAction = action.key === key ? action : null;
  const result = current?.result;
  const bond = result?.bondExplanation;
  const runAction = async (work: (signal: AbortSignal) => Promise<string>) => {
    actionAbort.current?.abort();
    const controller = new AbortController();
    actionAbort.current = controller;
    setAction({ key, busy: true, message: "Loading retained evidence…", error: false });
    try {
      const message = await work(controller.signal);
      if (!controller.signal.aborted) setAction({ key, busy: false, message, error: false });
    } catch {
      if (!controller.signal.aborted) setAction({ key, busy: false, message: "Couldn’t load or retain matching evidence. Refresh the calculation or retry history.", error: true });
    }
  };
  const retain = () => runAction(async signal => {
    if (!result?.calculationId) throw new Error("Calculate before retaining.");
    const saved = await retainAssetMarketValuation(securityId, {
      ...request, ...(result.selectionReceiptId ? { selectionReceiptId: result.selectionReceiptId } : {})
    }, result.calculationId, { signal });
    if (!signal.aborted) {
      setState({ key, status: "ready", result: saved.result, retained: saved });
      setHistory(previous => ({ key, rows: [saved, ...(previous.key === key ? previous.rows.filter(row => row.calculationId !== saved.calculationId) : [])] }));
    }
    return "Retained calculation saved. Reopening preserves these original inputs and amounts.";
  });
  const loadHistory = () => runAction(async signal => {
    const rows = await listRetainedAssetMarketValuations(securityId, query, { signal });
    if (!signal.aborted) setHistory({ key, rows });
    return rows.length ? `${rows.length} retained calculation(s) for this position, account and book.` : "No retained calculations for this position, account and book.";
  });
  const reopen = (calculationId: string) => runAction(async signal => {
    readAbort.current?.abort();
    const saved = await getRetainedAssetMarketValuation(securityId, query, calculationId, { signal });
    if (!signal.aborted) setState({ key, status: "ready", result: saved.result, retained: saved });
    return "Showing the original retained result. Current prices have not replaced its evidence.";
  });
  return (
    <section aria-label="Market valuation" className="space-y-2 border-t border-border pt-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="text-xs font-semibold">Market valuation · {result?.valuationDate ?? query.valuationDate}</h4>
        {current?.status === "ready" ? (
          <Badge variant={current.result?.status === "Ready" ? "outline" : "warning"}>{current.result?.status}</Badge>
        ) : null}
      </div>
      {supportsBondExplanation ? (
        <div className="max-w-sm space-y-1">
          <label className="text-xs text-muted-foreground">
            Valuation settlement date
            <Input type="date" value={settlementDate} onChange={event => setSettlementInput({ scopeKey, value: event.target.value })} />
          </label>
          <p className="text-xs text-muted-foreground">Choose the settlement for this valuation. Acquisition settlement is a separate fact.</p>
        </div>
      ) : null}
      {current?.status === "settlement" ? (
        <p role="status" className="text-xs text-muted-foreground">Choose a valuation settlement date to calculate, or reopen a retained result.</p>
      ) : !current || current.status === "loading" ? (
        <p role="status" className="text-xs text-muted-foreground">
          Valuing the retained position…
        </p>
      ) : current.status === "error" || !current.result ? (
        <div role="alert" className="space-y-2 text-sm">
          <p>Couldn’t load a matching market valuation. Amounts are withheld.</p>
          <Button size="sm" variant="outline" onClick={() => setAttempt((value) => value + 1)}>
            Retry valuation
          </Button>
        </div>
      ) : (
        <>
          {bond ? (
            <>
              <p className="text-xs text-muted-foreground">Settlement {bond.settlementDate} · Carrying balances {bond.carryingAsOfDate} · {bond.completeness}</p>
              <dl className="grid gap-3 sm:grid-cols-2" aria-label="Bond valuation and accounting explanation">
                <Value label={`Clean market value · ${current.result.currency}`} value={bond.cleanMarketValue} />
                <Value label={`Settlement accrued interest · ${current.result.currency}`} value={bond.settlementAccruedInterest} />
                <Value label={`Dirty market value · ${current.result.currency}`} value={bond.dirtyMarketValue} />
                <Value label={`Principal carrying amount · ${current.result.currency}`} value={bond.principalCarryingAmount} />
                <Value label={`Recorded accrued-interest carrying amount · ${current.result.currency}`} value={bond.accruedInterestCarryingAmount} />
                <Value label={`Comparable carrying value · ${current.result.currency}`} value={bond.comparableCarryingValue} />
                <Value label={`Market-over-book difference · ${current.result.currency}`} value={bond.marketOverBookDifference} />
              </dl>
            </>
          ) : (
            <dl className="grid gap-3 sm:grid-cols-2">
              <Value label={`Market value · ${current.result.currency || currency}`} value={current.result.marketValue} />
              <Value label={`Unrealized mark-to-carrying P/L · ${current.result.currency || currency}`} value={current.result.unrealizedPnl} />
            </dl>
          )}
          <p className="text-xs text-muted-foreground">{current.result.unrealizedPnlBasis}</p>
          {current.result.blockers.length ? (
            <ul className="space-y-1 text-xs text-foreground" aria-label="Valuation blockers">
              {current.result.blockers.map((blocker, index) => (
                <li key={`${blocker.code}-${index}`}>
                  <span className="font-semibold">{blocker.code}:</span> {blocker.reason}
                </li>
              ))}
            </ul>
          ) : null}
          <p className="break-words text-xs text-muted-foreground">
            Source {current.result.selectedSource ?? "see model inputs"} · Observed{" "}
            {current.result.observedAsOf ?? "unavailable"} · {current.result.freshnessStatus}
          </p>
          <details className="text-xs">
            <summary className="cursor-pointer font-medium focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary">
              Valuation calculation and source evidence
            </summary>
            <div className="mt-2 space-y-2 break-words">
              <p>{current.result.calculationBasis}</p>
              <dl className="grid gap-2 sm:grid-cols-2">
                {current.result.calculationId ? <Text label="Calculation identity" value={current.result.calculationId} /> : null}
                {current.retained ? <Text label="Retained document" value={`${current.retained.documentId} · ${current.retained.retainedAt} · SHA-256 ${current.retained.contentHashSha256}`} /> : null}
                <Text label="Model" value={`${current.result.modelKey} · ${current.result.modelVersion}`} />
                <Text label="Price unit" value={current.result.priceUnit} />
                <Text
                  label="Price"
                  value={current.result.price === null ? "Unavailable" : formatExactDecimal(current.result.price)}
                />
                <Text label="Knowledge cutoff" value={current.result.knowledgeAsOf ?? "Unavailable"} />
                <Text label="Price selection receipt" value={current.result.selectionReceiptId ?? "Not supplied"} />
                <Text
                  label="Retained state"
                  value={`${current.result.economicStateId} · Version ${current.result.economicStateVersion}`}
                />
              </dl>
              {bond ? <>
                <dl className="grid gap-2 sm:grid-cols-2">
                  <Text label="Accrual period" value={`${bond.accrualStart ?? "Unavailable"} → ${bond.accrualEnd ?? "Unavailable"}`} />
                  <Text label="Next payment" value={bond.nextPaymentDate ?? "Unavailable"} />
                  <Text label="Day count / coupon cash basis" value={`${bond.dayCountConvention ?? "Unavailable"} · ${bond.couponCashBasis ?? "Unavailable"}`} />
                  <Text label="Original face" value={bond.originalFace === null ? "Unavailable" : `${formatExactDecimal(bond.originalFace)} ${current.result.currency}`} />
                  <Text label="Annual coupon rate (fraction)" value={bond.annualCouponRate ?? "Unavailable"} />
                  <Text label="Accrued interest per 100 face" value={bond.accruedInterestPer100 ?? "Unavailable"} />
                  <Text label="Quotation / settlement basis" value={bond.quotation ? `${bond.quotation.basis} · ${bond.quotation.convention} · ${bond.quotation.status} · ${bond.quotation.settlementBasis}` : "Unavailable"} />
                  <Text label="Observation revision" value={bond.observationRevision ?? "Unavailable"} />
                  <Text label="Price policy observed" value={bond.hierarchyAsOf ?? "Unavailable"} />
                  <Text label="Price selection digest" value={bond.priceSelectionContentSha256 ?? "Unavailable"} />
                  <Text label="Security terms" value={`Version ${bond.securityVersion} · SHA-256 ${bond.securityTermsContentSha256 ?? "Unavailable"}`} />
                </dl>
                <p>{bond.rounding}</p>
                <ul aria-label="Accounting contribution evidence" className="space-y-2">
                  {bond.accountingContributions.map(line => <li key={`${line.journalEntryId}-${line.entryId}`}>
                    {line.component} · {line.ledgerAccountName} · {line.currency} debit {formatExactDecimal(line.debit)} / credit {formatExactDecimal(line.credit)} · effective {line.effectiveDate} · recorded <TimeText value={line.recordedAt} precision="second" /> · journal {line.journalEntryId} · line {line.entryId} · period {line.periodId} · sequence {line.globalSequence} · policy {line.accountingPolicyId} / {line.accountingPolicyVersion} · source SHA-256 {line.sourceContentSha256 ?? "unavailable"}
                  </li>)}
                </ul>
                {bond.inputEvidence ? <details><summary className="cursor-pointer">Exact retained input snapshot</summary><pre className="mt-2 max-h-80 overflow-auto whitespace-pre-wrap font-mono">{JSON.stringify(bond.inputEvidence, null, 2)}</pre></details> : null}
                {bond.accountingEvidence ? <details><summary className="cursor-pointer">Exact accounting scope evidence</summary><pre className="mt-2 max-h-80 overflow-auto whitespace-pre-wrap font-mono">{JSON.stringify(bond.accountingEvidence, null, 2)}</pre></details> : null}
              </> : null}
              <ul className="space-y-1" aria-label="Valuation inputs">
                {current.result.inputs.map((input, index) => (
                  <li key={index}>
                    {input.kind}: {input.reference}
                    {input.version != null ? ` · Version ${input.version}` : ""}
                    {input.asOf ? ` · As of ${input.asOf}` : ""}
                    {input.contentSha256 ? ` · SHA-256 ${input.contentSha256}` : ""}
                  </li>
                ))}
              </ul>
              {current.result.diagnostics.map((diagnostic, index) => (
                <p key={index}>{diagnostic}</p>
              ))}
            </div>
          </details>
        </>
      )}
      {supportsBondExplanation || bond ? (
        <div className="space-y-2 border-t border-border pt-2">
          <div className="flex flex-wrap gap-2">
            <Button size="sm" variant="outline" disabled={currentAction?.busy || !result?.calculationId || !!current?.retained || result.status === "Blocked"} onClick={() => void retain()}>Retain calculation</Button>
            <Button size="sm" variant="outline" disabled={currentAction?.busy} onClick={() => void loadHistory()}>Load retained valuations</Button>
            {current?.retained ? <Button size="sm" variant="outline" onClick={() => setAttempt(value => value + 1)}>Recalculate from current inputs</Button> : null}
          </div>
          {currentAction?.message ? <p role={currentAction.error ? "alert" : "status"} className="text-xs text-muted-foreground">{currentAction.message}</p> : null}
          {history.key === key && history.rows.length > 0 ? <ul aria-label="Retained valuations" className="space-y-2">
            {history.rows.map(row => <li key={row.calculationId} className="flex flex-wrap items-center gap-2 text-xs">
              <span>{row.result.currency} · valuation {row.result.valuationDate} · settlement {row.result.bondExplanation?.settlementDate ?? "unavailable"} · {row.calculationId.slice(0, 12)}</span>
              <Button size="sm" variant="ghost" disabled={currentAction?.busy} onClick={() => void reopen(row.calculationId)} aria-label={`Reopen valuation ${row.calculationId}`}>Reopen</Button>
            </li>)}
          </ul> : null}
          <p className="text-xs text-muted-foreground">Each retained position keeps its native currency and original evidence. No currency translation or posting is performed.</p>
        </div>
      ) : null}
    </section>
  );
}
function Value({ label, value }: { label: string; value: string | null }) {
  return (
    <div>
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="mt-1 break-words font-mono text-sm font-semibold tabular-nums">
        {value === null ? "Unavailable" : formatExactDecimal(value)}
      </dd>
    </div>
  );
}
function Text({ label, value }: { label: string; value: string }) {
  return (
    <div>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="mt-1 break-all font-mono">{value}</dd>
    </div>
  );
}
