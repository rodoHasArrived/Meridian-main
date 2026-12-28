import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { ReportAmountStatementRow, ReportLedgerAmountBinding } from "@/types/report-amount-proof";
import { exactReportValue, RetainedAmountValue } from "./reporting-retained-amounts.value";

// LedgerStatementControlPack.AddCashRows owns the figures. Classified lines must never be added to their totals.
const steps = [
  { key: "opening-cash", label: "Opening cash" },
  { key: "operating-cash", label: "Operating cash flow" },
  { key: "investing-cash", label: "Investing cash flow" },
  { key: "financing-cash", label: "Financing cash flow" },
  { key: "exchange-rate-effects", label: "Exchange-rate effects" },
  { key: "ending-cash", label: "Ending cash" },
  { key: "cash-bridge", label: "Unexplained residual" }
];

type CashMeasure = ReportLedgerAmountBinding & { statementRow: ReportAmountStatementRow };

export function isCashMeasure(binding: ReportLedgerAmountBinding): binding is CashMeasure {
  const row = binding.statementRow;
  if (!row) return false;
  if (row.rowKey === "cash-bridge") return row.statement === "Agreement Controls" && row.measure === "Variance";
  return row.statement === "Cash Bridge" && row.measure === "Total" && steps.some(step => step.key === row.rowKey);
}

export function isCurrentCashLine({ statementRow: row }: ReportLedgerAmountBinding) {
  return row?.statement === "Cash Bridge" && row.comparisonPeriodId == null &&
    ["Operating", "Investing", "Financing"].includes(row.measure);
}

/** The parent has already checked run, tenant, organization, fund, book, period and checkpoint. */
export function RetainedCashBridge({ bindings, priorWithheld }: { bindings: ReportLedgerAmountBinding[]; priorWithheld?: boolean }) {
  const measures = bindings.filter(isCashMeasure);
  if (!measures.length || measures.every(binding => binding.proofAvailable !== true)) return null;
  const current = measures.filter(binding => binding.statementRow.comparisonPeriodId == null);
  const anchor = current.find(binding => binding.statementRow.statement === "Cash Bridge");
  if (!anchor) return <StatusBanner role="status" title="Cash movement unavailable"
    detail="This report has no retained cash measures for the current period. A control alone cannot explain cash movement." />;

  const identity = anchor.amountPassport?.identity;
  const aligned = (binding: CashMeasure) => {
    const reference = binding.amountPassport;
    return binding.proofAvailable === true && binding.currency === anchor.currency && binding.statementRow.capitalInvestorId == null &&
      reference != null && reference.identity.scope.entityId == null && reference.identity.scope.accountId == null &&
      reference.identity.scope.basis === identity?.scope.basis && reference.identity.asOf === identity?.asOf &&
      (reference.freshness == null || reference.freshness === "current") && exactReportValue(binding) !== null;
  };
  const byKey = new Map(current.map(binding => [binding.statementRow.rowKey, binding]));
  if (!identity || typeof identity.scope.basis !== "string" || !identity.scope.basis.trim() ||
    typeof identity.asOf !== "string" || !Number.isFinite(Date.parse(identity.asOf)) ||
    byKey.size !== current.length || !current.every(aligned)) {
    return <StatusBanner tone="warning" role="status" title="Cash movement needs review"
      detail="Each measure needs one exact retained amount in the same currency, accounting basis and cutoff. Inspect the individual records below." />;
  }

  // Both periods share the run's passport scope. Only the server's amount link identifies a comparable prior row.
  const prior = measures.filter(binding => binding.statementRow.comparisonPeriodId != null);
  const priorPeriod = prior[0]?.statementRow.comparisonPeriodId;
  const priorById = new Map(prior.map(binding => [binding.amountId, binding]));
  const rows = steps.map(step => {
    const amount = byKey.get(step.key);
    const previous = amount?.comparativeAmountId == null ? undefined : priorById.get(amount.comparativeAmountId);
    return { ...step, amount, previous };
  });
  const linked = rows.filter(row => row.amount?.comparativeAmountId != null);
  const compare = !priorWithheld && linked.length > 0 && typeof priorPeriod === "string" && !!priorPeriod.trim() &&
    priorPeriod !== anchor.scope.periodId && new Set(prior.map(binding => binding.statementRow.rowKey)).size === prior.length &&
    prior.every(binding => binding.statementRow.comparisonPeriodId === priorPeriod && binding.comparativeAmountId == null && aligned(binding)) &&
    linked.every(row => row.previous?.statementRow.rowKey === row.key);
  const residual = rows.find(row => row.key === "cash-bridge");
  const unexpected = residual?.amount?.amountPassport?.isZero === false ||
    (compare && residual?.previous?.amountPassport?.isZero === false);
  const columns: DenseDataTableColumn<typeof rows[number]>[] = [
    { id: "measure", label: "Cash movement", rowHeader: true, render: row => row.label },
    { id: "current", label: "Report period", numeric: true, render: row => row.amount
      ? <RetainedAmountValue binding={row.amount} context={`report period · ${row.label}`} /> : VALUE_STATE_LABELS.unavailable }
  ];
  if (compare) columns.push({
    id: "prior", label: "Prior period", numeric: true, render: row => row.previous
      ? <RetainedAmountValue binding={row.previous} context={`prior period · ${row.label}`} /> : VALUE_STATE_LABELS.unavailable
  });

  return <section aria-label="Cash movement" className="min-w-0 space-y-2 border-b border-border pb-3 text-sm">
    <h3 className="font-semibold">Cash movement</h3>
    <p>{anchor.currency} · {identity.scope.basis === "Gaap" ? "GAAP" : identity.scope.basis} basis · Report cutoff {formatTimestamp(identity.asOf)}</p>
    <p className="text-muted-foreground">
      {current.length} of {steps.length} report measures retained.{" "}
      {compare ? `${pluralizeCount(linked.length, "prior measure")} linked. Open a paired report amount for its change and prior close evidence.`
        : "No prior comparison is shown."}
    </p>
    {!compare && (priorWithheld || linked.length > 0 || prior.length > 0) ? <StatusBanner role="status" tone="warning"
      title="Prior cash comparison withheld"
      detail={priorWithheld ? "Prior cash evidence with a different currency, basis or cutoff was excluded from this report."
        : "The retained links do not identify comparable measures in one earlier period. Review the original records below."} /> : null}
    {unexpected ? <StatusBanner tone="warning" role="alert" title="Unexpected cash control difference"
      detail="A certified report should have a zero residual. Check the retained control and supporting records before relying on these figures." /> : null}
    <DenseDataTable columns={columns} rows={rows} getRowId={row => row.key}
      getRowClassName={row => row.key === "ending-cash" || row.key === "cash-bridge" ? "font-semibold" : undefined}
      ariaLabel="Retained cash movement" emptyText="No retained cash measures." />
    <p className="text-xs leading-5 text-muted-foreground">
      The ledger calculates the residual as opening cash plus the three flows and exchange-rate effects, less ending cash.
      Missing measures stay unknown even if the control is zero. Bank balances and available funds require separate checks.
    </p>
    <TechnicalDetails label="Cash scope and period IDs">
      <p>Cash includes ledger asset accounts whose names begin with “Cash”. Other accounts can fall outside this definition.</p>
      <dl className="mt-2 space-y-1 break-all font-mono text-xs">
        <div><dt className="font-semibold">Book</dt><dd>{anchor.scope.ledgerBookId}</dd></div>
        <div><dt className="font-semibold">Report period</dt><dd>{anchor.scope.periodId}</dd></div>
        {compare ? <div><dt className="font-semibold">Prior period</dt><dd>{priorPeriod}</dd></div> : null}
      </dl>
    </TechnicalDetails>
  </section>;
}
