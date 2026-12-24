import type { ReactNode } from "react";
import { Badge, type BadgeProps } from "@/components/ui/badge";
import { AsOfText } from "@/components/ui/as-of-text";
import { Button } from "@/components/ui/button";
import { StatusBadge } from "@/design-system/status";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { RecordIdentity } from "@/lib/record-workspace-context";
import type { SecurityMasterTrustPosture, SecurityValidationReport } from "@/types/security-master-trust";
import { SecurityValidationIssues } from "./security-validation-issues";

export type SecurityRecordTrust =
  | { status: "loading" }
  | { status: "unavailable" }
  | { status: "ready"; posture: SecurityMasterTrustPosture; validation?: SecurityValidationReport | null };

export interface SecurityRecordHeaderProps {
  titleId: string;
  /** Null until the record's own identity has been read. */
  record: RecordIdentity | null;
  version: number | null;
  currency: string | null;
  statusLabel: string;
  statusVariant: BadgeProps["variant"];
  trust: SecurityRecordTrust;
  onReviewConflicts: () => void;
  children?: ReactNode;
}

const TRUST_TONES: Record<string, { status: string; label: string }> = {
  Blocked: { status: "blocked", label: "Blocked" },
  Review: { status: "review", label: "Review" },
  Trusted: { status: "ready", label: "Trusted" }
};

/**
 * One security at a glance: what it is, whether its data can be relied on and why, and which version is
 * shown. The verdict, score and reason are the server's; the browser never derives or estimates them.
 */
export function SecurityRecordHeader({
  titleId, record, version, currency, statusLabel, statusVariant, trust, onReviewConflicts, children
}: SecurityRecordHeaderProps) {
  const posture = trust.status === "ready" ? trust.posture : null;
  const tone = posture ? TRUST_TONES[posture.tone] : undefined;
  return (
    <header className="space-y-2">
      <div className="flex flex-col gap-2 md:flex-row md:items-start md:justify-between">
        <h2 id={titleId} className="min-w-0 break-words text-xl font-semibold tracking-normal text-foreground">
          {record?.name ?? "Selected security"}
        </h2>
        <div className="flex flex-wrap items-center gap-2 text-xs">
          {record ? (
            record.identifier
              ? <span className="font-mono text-muted-foreground">{record.identifier}</span>
              : <Badge variant="warning">No primary identifier</Badge>
          ) : null}
          {record?.assetClass ? <Badge variant="outline">{record.assetClass}</Badge> : null}
          <Badge variant={statusVariant} dot>{statusLabel}</Badge>
        </div>
      </div>
      <dl className="flex flex-wrap items-center gap-x-6 gap-y-2 text-xs">
        <Fact label="Trust">
          {posture ? (
            <>
              <StatusBadge status={tone?.status ?? "info"} label={tone?.label ?? "Not assessed"} />
              {tone ? (
                <span>
                  <span className="font-mono font-semibold tabular-nums text-foreground">{posture.trustScore}</span>{" "}
                  <span className="text-muted-foreground">of 100</span>
                </span>
              ) : null}
            </>
          ) : <span role="status">{trust.status === "loading" ? "Loading" : VALUE_STATE_LABELS.unavailable}</span>}
        </Fact>
        {version !== null ? (
          <Fact label="Version">
            <span className="font-mono font-semibold tabular-nums text-foreground">{version}</span>
            {record?.asOf ? <span className="text-muted-foreground">from <AsOfText value={record.asOf} /></span> : null}
          </Fact>
        ) : null}
        {currency ? <Fact label="Currency"><span className="font-mono text-foreground">{currency}</span></Fact> : null}
      </dl>
      {posture || trust.status === "unavailable" ? (
        <div className="flex flex-wrap items-center gap-3 text-sm text-foreground">
          <p>{posture ? posture.summary : "The trust assessment could not be read, so this record's trust is unknown."}</p>
          {posture && posture.openConflictCount > 0 ? (
            <Button type="button" variant="outline" size="sm" onClick={onReviewConflicts}>
              Review {pluralizeCount(posture.openConflictCount, "open conflict")}
            </Button>
          ) : null}
        </div>
      ) : null}
      {record && trust.status === "ready" && trust.validation ? (
        <SecurityValidationIssues securityId={record.id} report={trust.validation} />
      ) : null}
      {children}
    </header>
  );
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex items-center gap-2">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="flex items-center gap-2">{children}</dd>
    </div>
  );
}
