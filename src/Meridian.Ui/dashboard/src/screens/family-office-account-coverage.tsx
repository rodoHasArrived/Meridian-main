import { Badge } from "@/components/ui/badge";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { describeAccountCoverage } from "@/screens/family-office-screen.view-model";
import { describeStatementCheck } from "@/screens/family-office-statement-check";
import type { FamilyAccountCoverage } from "@/types/family-office.types";

const STATE_LABELS: Record<string, string> = {
  Included: "Included",
  Stale: "Included, out of date",
  CashOnly: "Cash only",
  Missing: "No balance",
  ComparisonOnly: "Comparison only",
  OtherCurrency: "Other currency",
  CurrencyUnknown: "Currency unknown",
  DuplicateLink: "Possible duplicate",
  Unassigned: "Not linked to a client",
  Paper: "Paper, not counted"
};

const RECONCILIATION_LABELS: Record<string, string> = {
  Reconciled: "Reconciled",
  OpenBreaks: "Open breaks",
  NotReconciled: "Not reconciled"
};

/** Unknown states keep the server's own word instead of being mapped to a reassuring label. */
const stateLabel = (row: FamilyAccountCoverage) => STATE_LABELS[row.state] ?? row.state;
const reconciliationLabel = (row: FamilyAccountCoverage) => RECONCILIATION_LABELS[row.reconciliationStatus] ?? row.reconciliationStatus;

function stateVariant(row: FamilyAccountCoverage): "success" | "warning" | "outline" {
  if (row.state === "Included") return "success";
  return row.state === "OtherCurrency" || row.state === "Paper" ? "outline" : "warning";
}

const COLUMNS: TableWorkbenchColumn<FamilyAccountCoverage>[] = [
  { id: "account", label: "Account", wrap: true, render: row => row.displayName, exportValue: row => row.displayName, sortValue: row => row.displayName },
  { id: "owner", label: "Owner", wrap: true, render: row => row.ownerName ?? "No owner recorded", exportValue: row => row.ownerName ?? "", sortValue: row => row.ownerName ?? "" },
  { id: "state", label: "In total", render: row => <Badge variant={stateVariant(row)}>{stateLabel(row)}</Badge>, exportValue: stateLabel, sortValue: stateLabel },
  { id: "as-of", label: "Balance as of", render: row => row.asOfDate ?? VALUE_STATE_LABELS.unavailable, exportValue: row => row.asOfDate ?? "", sortValue: row => row.asOfDate ?? "" },
  { id: "source", label: "Source", priority: "medium", render: row => row.sourceSystem ?? VALUE_STATE_LABELS.unavailable, exportValue: row => row.sourceSystem ?? "" },
  { id: "reconciliation", label: "Reconciliation", render: reconciliationLabel, exportValue: reconciliationLabel, sortValue: reconciliationLabel },
  { id: "next", label: "What to do", wrap: true, render: row => [row.reason, row.nextAction].filter(Boolean).join(" ") || "Nothing needed", exportValue: row => [row.reason, row.nextAction].filter(Boolean).join(" ") },
  { id: "statement", label: "Statement check", wrap: true, render: describeStatementCheck, exportValue: describeStatementCheck, sortValue: describeStatementCheck },
  { id: "currency", label: "Currency", priority: "low", render: row => row.currency ?? VALUE_STATE_LABELS.unavailable, exportValue: row => row.currency ?? "" }
];

/** Every account behind the household total, including those the total leaves out. */
export function FamilyOfficeAccountCoverage({ coverage, scopeKey }: { coverage: FamilyAccountCoverage[]; scopeKey: string }) {
  return <section className="flex flex-col gap-2" aria-labelledby="family-office-account-coverage-heading">
    <h2 id="family-office-account-coverage-heading" className="text-base font-semibold text-foreground">Account coverage</h2>
    <p className="text-sm text-muted-foreground">{describeAccountCoverage(coverage)}</p>
    <TableWorkbench workbenchId="family-office-account-coverage" sourceKey={scopeKey}
      columns={COLUMNS} rows={coverage} getRowId={row => row.accountId}
      getSearchText={row => `${row.displayName} ${row.ownerName ?? ""} ${row.custodian ?? ""} ${stateLabel(row)} ${row.reason ?? ""}`}
      ariaLabel="Household account coverage" tableId="household-account-coverage"
      sourceDescription="Accounts considered for the household total"
      exportLabel="Export account coverage CSV"
      maxVisibleRows={null} emptyText="No accounts are linked yet." />
  </section>;
}
