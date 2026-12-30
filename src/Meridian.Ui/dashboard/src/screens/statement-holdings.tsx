import { useCallback, useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { acceptStatementHoldings, loadStatementHoldings } from "@/lib/api/statement-holdings.api";
import { isApiError } from "@/lib/api-errors";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount as exactAmount, formatTaxDecimal as exactDecimal } from "@/lib/ledger-tax-results-format";
import type { StatementHoldingPosition, StatementHoldingPromotion } from "@/types/statement-holdings.types";

/** Mounted only for the active Positions tab and keyed by the selected statement run. */
export function StatementHoldings({ runId, validationReady }: { runId: string; validationReady: boolean }) {
  const [holdings, setHoldings] = useState<StatementHoldingPromotion | null>(null);
  const [busy, setBusy] = useState<"read" | "accept" | null>(null);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);

  const request = useCallback(async (reviewToken?: string) => {
    const controller = new AbortController();
    const signal = controller.signal;
    active.current?.abort();
    active.current = controller;
    setBusy(reviewToken ? "accept" : "read");
    setFailure("");
    try {
      const result = reviewToken ? await acceptStatementHoldings(runId, reviewToken, signal)
        : await loadStatementHoldings(runId, signal);
      if (!signal.aborted) setHoldings(result);
    } catch (error) {
      if (signal.aborted) return;
      const denied = isApiError(error) && [401, 403, 404].includes(error.status);
      if (denied || !reviewToken) setHoldings(null);
      setFailure(denied ? "These holdings are unavailable in this account scope. Check your statement and brokerage access."
        : isApiError(error) && error.status === 409 ? error.message
          : reviewToken ? "The service did not confirm this. Reload before trying again; accepting twice never counts a statement twice."
            : "Could not load the statement's holdings. Reload to try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, [runId]);

  useEffect(() => {
    void request();
    return () => active.current?.abort();
  }, [request]);

  const waiting = busy ? "A request is in progress." : null;
  const blocked = waiting ?? (failure ? "Reload to review the latest figures."
    : validationReady ? null : "Check statement validation before accepting.");
  const token = holdings?.canAccept ? holdings.reviewToken : null;
  return (
    <section className="min-w-0 space-y-3 text-sm" aria-label="Statement holdings" aria-busy={!!busy}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h3 className="font-semibold">Use this statement for the account balance</h3>
          <p className="text-xs text-muted-foreground">Accepting records the closing cash and positions as the account's balance. It changes no tax lot, journal or accounting period.</p>
        </div>
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" disabled={!!busy} disabledReason={waiting} onClick={() => void request()}>Reload holdings</Button>
          {token && (
            <Button size="sm" disabled={!!blocked} disabledReason={blocked} onClick={() => void request(token)}>
              {holdings?.status === "Unfinished" ? "Finish accepting" : "Accept statement holdings"}
            </Button>
          )}
        </div>
      </div>
      <div role="status" className="text-xs">{busy === "read" ? "Loading statement holdings…" : busy === "accept" ? "Accepting statement holdings…" : ""}</div>
      {failure && <StatusBanner role="alert" tone="danger" title="Statement holdings not accepted or loaded" detail={failure} />}
      {holdings && <HoldingsReview holdings={holdings} />}
    </section>
  );
}

type HoldingRow = StatementHoldingPosition & { id: string };

const COLUMNS: DenseDataTableColumn<HoldingRow>[] = [
  { id: "symbol", label: "Symbol", render: row => (
    <>
      {row.symbol}
      {row.name && row.name !== row.symbol && <span className="block text-xs text-muted-foreground">{row.name}</span>}
    </>
  ) },
  { id: "quantity", label: "Quantity", numeric: true, render: row => exactDecimal(row.quantity) },
  { id: "value", label: "Market value", numeric: true, render: row => exactDecimal(row.marketValue, 2) }
];
const CONTRACT_SIZE: DenseDataTableColumn<HoldingRow> = { id: "contract", label: "Contract size", numeric: true,
  render: row => row.contractMultiplier != null ? exactDecimal(row.contractMultiplier) : row.assetClass === "Option" ? "Not stated" : "" };
const ACCRUED: DenseDataTableColumn<HoldingRow> = { id: "accrued", label: "Accrued interest", numeric: true,
  render: row => row.accruedInterest != null ? exactDecimal(row.accruedInterest, 2)
    : row.assetClass === "Bond" || row.assetClass === "TreasuryBill" ? "Not stated" : "" };

function HoldingsReview({ holdings }: { holdings: StatementHoldingPromotion }) {
  const amount = (value: string | null | undefined) =>
    value == null ? VALUE_STATE_LABELS.unavailable : exactAmount(value, holdings.currency);
  const { current } = holdings;
  // A refused statement can list one symbol twice, so the symbol alone does not identify a row.
  const rows = holdings.positions.map((row, index) => ({ ...row, id: `${index}:${row.symbol}` }));
  // Shares have neither, so a statement with only shares keeps its three columns.
  const columns = [
    ...COLUMNS.slice(0, 2),
    ...(rows.some(row => row.assetClass === "Option") ? [CONTRACT_SIZE] : []),
    COLUMNS[2],
    ...(rows.some(row => row.accruedInterest != null) ? [ACCRUED] : [])
  ];
  const facts: [string, string][] = [
    ["Balance date", holdings.asOfDate ?? VALUE_STATE_LABELS.unavailable],
    ["Closing cash", amount(holdings.cash)],
    ["Positions", amount(holdings.securities)],
    ...(holdings.accruedInterest != null ? [["Accrued interest", amount(holdings.accruedInterest)] as [string, string]] : []),
    ["Total", amount(holdings.total)],
    ["Account value on the statement", holdings.statedEquity == null ? "Not stated" : amount(holdings.statedEquity)],
    ["Balance now", current ? `${exactAmount(current.total, current.currency)} on ${current.asOfDate}` : "None recorded"],
    ...(holdings.change != null ? [["Change to the balance", amount(holdings.change)] as [string, string]] : [])
  ];
  return (
    <>
      {holdings.status === "Refused" && (
        <StatusBanner tone="warning" title="This statement cannot be used for the balance" detail={<Lines items={holdings.refusals} />} />
      )}
      {holdings.status === "Unfinished" && (
        <StatusBanner tone="warning" title="Accepting did not finish"
          detail="The positions were saved but the balance was not. Finish accepting to complete it." />
      )}
      {holdings.status === "Accepted" && (
        <StatusBanner tone="success" title="Accepted"
          detail={[holdings.acceptedBy && `By ${holdings.acceptedBy}`, holdings.acceptedAtUtc && formatUtcTimestamp(new Date(holdings.acceptedAtUtc))].filter(Boolean).join(" · ")} />
      )}
      {holdings.cautions.length > 0 && <StatusBanner tone="info" title="Before you rely on it" detail={<Lines items={holdings.cautions} />} />}
      <dl className="grid gap-x-6 gap-y-1 sm:grid-cols-2">
        {facts.map(([label, value]) => (
          <div key={label} className="flex justify-between gap-3">
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="text-right font-medium tabular-nums">{value}</dd>
          </div>
        ))}
      </dl>
      <DenseDataTable columns={columns} rows={rows} getRowId={row => row.id} ariaLabel="Statement positions"
        caption={`Positions for ${holdings.accountName} as the statement reports them, in ${holdings.currency}.`}
        emptyText="The statement lists no positions." />
      <p className="text-xs text-muted-foreground">{holdings.attestation}</p>
    </>
  );
}

function Lines({ items }: { items: string[] }) {
  return <>{items.map(item => <p key={item}>{item}</p>)}</>;
}
