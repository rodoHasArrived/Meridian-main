/** Presentation shared by the two file-exchange screens: Holdings migration and Account activity. */
import type { ReactNode } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import type { ExchangeIdentityBasis } from "@/lib/api/holdings-migration.api";
import { IDENTITY_BASIS_LABELS, type ExchangeIdentityRow, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

export function saveBlob(blob: Blob, fileName: string) {
  if (typeof URL === "undefined" || typeof URL.createObjectURL !== "function") return;
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = fileName;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

export function ErrorState({ error }: { error: HoldingsMigrationErrorView }) {
  return <StatusBanner role="alert" tone={error.tone} title={error.title} detail={error.detail || undefined} />;
}

export function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="break-words font-mono text-sm text-foreground">{children}</dd>
    </div>
  );
}

const IDENTITY_BASES = Object.keys(IDENTITY_BASIS_LABELS) as ExchangeIdentityBasis[];

export function IdentityBasisSelect({ id, value, onChange }: { id: string; value: ExchangeIdentityBasis; onChange: (basis: ExchangeIdentityBasis) => void }) {
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id}>Match instruments by</Label>
      <Select id={id} value={value} onChange={(event) => onChange(IDENTITY_BASES.find((basis) => basis === event.target.value) ?? "SourceIdentifiers")}>
        {IDENTITY_BASES.map((basis) => <option key={basis} value={basis}>{IDENTITY_BASIS_LABELS[basis]}</option>)}
      </Select>
    </div>
  );
}

const identityColumns: DenseDataTableColumn<ExchangeIdentityRow>[] = [
  { id: "identifier", label: "Identifier", rowHeader: true, render: (row) => <span className="font-mono">{row.identifierLabel}</span> },
  { id: "dates", label: "Observed", render: (row) => row.datesLabel },
  { id: "result", label: "Match", render: (row) => <StatusBadge status={row.status.severity} label={row.status.label} /> },
  { id: "security", label: "Security", render: (row) => <span className="font-mono">{row.securityLabel}</span> }
];

/** How each identifier was matched. Nothing is shown when identifiers were compared as written. */
export function IdentityTable({ rows }: { rows: ExchangeIdentityRow[] }) {
  if (rows.length === 0) return null;
  return (
    <DenseDataTable ariaLabel="Instrument matches" caption="How each identifier was matched" rows={rows} getRowId={(row) => row.id}
      emptyText="No identifiers." columns={identityColumns} />
  );
}
