import { useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormGrid } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  unitRegisterPath, type NavMovementBridge, type NavMovementCategory, type UnitLedgerValuationCheck, type UnitRegisterView
} from "@/lib/api/fund-unit-register.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { OperationError, useEntityData } from "./accounting-screen.entity-operations.shared";
import { Field, show } from "./accounting-screen.fund-unit-register.forms";

const CHECK_LABELS = { Agrees: "Agrees", Differs: "Differs", NotComparable: "Not comparable" } as const;

export const NAV_MOVEMENT_LABELS: Record<NavMovementCategory, string> = {
  Subscriptions: "Subscriptions",
  Redemptions: "Redemptions",
  Distributions: "Distributions",
  OtherCapital: "Other capital",
  RealizedGainLoss: "Realized gain or loss",
  UnrealizedGainLoss: "Unrealized gain or loss",
  FxGainLoss: "FX gain or loss",
  Income: "Income",
  ManagementFees: "Management fees",
  PerformanceFees: "Performance fees",
  Expenses: "Other expenses"
};

/** Every strike in the book against the ledger as it reads now, so a back-dated journal shows on the prices it changed. */
export function StrikeLedgerCheck({ view }: { view: UnitRegisterView }) {
  const [requested, setRequested] = useState(false);
  const currency = view.scope.currency;
  const load = useEntityData<UnitLedgerValuationCheck>(requested
    ? unitRegisterPath("LedgerPrivateCapitalUnitRegisterLedgerCheck", view.scope.ledgerBookId) : null);
  const check = load.data;
  return <section className="space-y-3" aria-label="Strikes against the ledger">
    <Button type="button" variant="outline" onClick={() => { if (requested) load.refresh(); else setRequested(true); }}>
      {requested ? "Check the strikes again" : "Check strikes against the ledger"}</Button>
    <OperationError error={load.error} />
    {load.loading ? <p role="status">Comparing each strike with the ledger…</p> : null}
    {check ? <>
      <StatusBanner tone={check.agrees ? "success" : "warning"}
        title={check.agrees ? "Every comparable strike agrees with the ledger" : "The ledger has moved since a strike was priced"}
        detail={`Tolerance ${show(check.tolerance, currency)}. A difference blocks statements that include that dealing until the dealing or the journal is corrected.`} />
      <TableWorkbench workbenchId="fund-unit-register-ledger-check" sourceKey={`${view.shareClassId}:${view.revision}`} rows={check.rows}
        getRowId={row => row.valuationDate} getSearchText={row => `${row.valuationDate} ${row.shareClassIds.join(" ")} ${row.status}`}
        ariaLabel="Strike to ledger comparison" emptyText="No dealing is in effect in this book." completePopulation
        sourceDescription="Net assets each strike was priced on, summed over the classes dealt that day, against ledger net assets before dealing at that close."
        columns={[
          { id: "date", label: "Valuation date", rowHeader: true, exportValue: row => row.valuationDate, render: row => row.valuationDate },
          { id: "classes", label: "Classes", exportValue: row => row.shareClassIds.join(" "), render: row => row.shareClassIds.join(", ") },
          { id: "struck", label: "Struck on", exportType: "decimal", exportValue: row => row.struckNetAssets, render: row => show(row.struckNetAssets, currency) },
          { id: "ledger", label: "Ledger now", exportType: "decimal", exportValue: row => row.ledgerNetAssets ?? "", render: row => show(row.ledgerNetAssets, currency) },
          { id: "variance", label: "Difference", exportType: "decimal", exportValue: row => row.variance ?? "", render: row => show(row.variance, currency) },
          { id: "status", label: "Result", exportValue: row => row.status, render: row => CHECK_LABELS[row.status] },
          { id: "reason", label: "Detail", exportValue: row => row.reason ?? "", render: row => row.reason ?? "None" }
        ]} />
    </> : null}
  </section>;
}

/** Several accounts share a name, one for each security or financial account, so the label says which one a row is. */
const accountLabel = (row: NavMovementBridge["accounts"][number]) => {
  const parts = [row.symbol ?? row.securityId, row.financialAccountId].filter(Boolean);
  return parts.length ? `${row.accountName} (${parts.join(", ")})` : row.accountName;
};

/** Why the book's net assets moved between two closes: capital apart from performance, by category and account. */
export function NavBridge({ view }: { view: UnitRegisterView }) {
  const strikes = view.activities.filter(item => item.status === "Approved" && item.dealing).map(item => item.dealing!.input.valuationDate).sort();
  return <BookNavBridge ledgerBookId={view.scope.ledgerBookId} currency={view.scope.currency} initialFrom={strikes.at(-2)} initialTo={strikes.at(-1)} />;
}

/** The same explanation for one ledger book, wherever the book and dates come from. */
export function BookNavBridge({ ledgerBookId, currency, initialFrom = "", initialTo = "" }: {
  ledgerBookId: string; currency: string; initialFrom?: string; initialTo?: string;
}) {
  const [from, setFrom] = useState(initialFrom);
  const [to, setTo] = useState(initialTo);
  const [requested, setRequested] = useState<{ from: string; to: string } | null>(null);
  const load = useEntityData<NavMovementBridge>(requested
    ? `${UI_API_ROUTES.LedgerPrivateCapitalNavBridge}?${new URLSearchParams({ ledgerBookId, ...requested })}` : null);
  const bridge = load.data;
  // An answer belongs to the dates it was asked for, so a changed date takes it away.
  const change = (set: (value: string) => void) => (value: string) => { set(value); setRequested(null); };
  return <section className="space-y-3" aria-label="Why net assets moved">
    <FormGrid columns={2}>
      <Field label="From the close of" type="date" value={from} onChange={change(setFrom)} />
      <Field label="To the close of" type="date" value={to} onChange={change(setTo)} />
    </FormGrid>
    <Button type="button" variant="outline" disabled={!from || !to || to < from} onClick={() => setRequested({ from, to })}>Explain the movement</Button>
    <OperationError error={load.error} />
    {load.loading ? <p role="status">Reading the ledger…</p> : null}
    {bridge ? <>
      <p className="text-sm">From the close of {bridge.from} to the close of {bridge.to}.</p>
      <StatusBanner tone={bridge.residual === "0" || Number(bridge.residual) === 0 ? "info" : "warning"}
        title={`Net assets ${show(bridge.openingNetAssets, currency)} to ${show(bridge.closingNetAssets, currency)}`}
        detail={`Capital ${show(bridge.capitalMovement, currency)} · performance ${show(bridge.performance, currency)} · unexplained ${show(bridge.residual, currency)} · ${bridge.journalCount} journals`} />
      <TableWorkbench workbenchId="fund-nav-bridge" sourceKey={`${bridge.from}:${bridge.to}`} rows={bridge.accounts}
        getRowId={row => JSON.stringify([row.category, row.accountType, row.accountName, row.financialAccountId, row.symbol, row.securityId])}
        getSearchText={row => `${NAV_MOVEMENT_LABELS[row.category]} ${accountLabel(row)}`} ariaLabel="Net asset movement by account"
        emptyText="Nothing moved net assets in this window." completePopulation
        sourceDescription="Each posted journal that moves an asset or liability, split into the capital it moves and its income and expense lines. Closing transfers move no net assets and are left out."
        columns={[
          { id: "category", label: "Category", rowHeader: true, exportValue: row => NAV_MOVEMENT_LABELS[row.category], render: row => NAV_MOVEMENT_LABELS[row.category] },
          { id: "account", label: "Account", exportValue: accountLabel, render: accountLabel },
          { id: "amount", label: "Effect on net assets", exportType: "decimal", exportValue: row => row.amount, render: row => show(row.amount, currency) }
        ]} />
    </> : null}
  </section>;
}
