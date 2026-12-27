import { useCallback, useEffect, useState } from "react";
import { PauseCircle } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { SegmentedControl } from "@/components/ui/segmented-control";
import {
  describeReviewQueueFailure,
  discardSecurityMasterHeldAmendment,
  listSecurityMasterHeldAmendments,
  type SecurityMasterHeldAmendment,
  type SecurityMasterHeldAmendmentStatus
} from "@/lib/api/security-master-review-queues.api";
import type { SecurityMasterQueueOutstandingProps } from "./security-master-queue-outstanding";

/**
 * Held amendments (Security Master review A2): a lower-ranked source tried to overwrite a value a
 * higher-ranked source supplied, so the whole amendment was held. The operator adopts the held value
 * through the conflict's governed resolution (open the security, resolve the named conflict, which stages
 * a draft) or discards the row. The browser decides nothing about ranking; rows are shown as served.
 */
export interface SecurityMasterHeldAmendmentsPanelProps extends SecurityMasterQueueOutstandingProps {
  load?: (status: SecurityMasterHeldAmendmentStatus) => Promise<SecurityMasterHeldAmendment[]>;
  discard?: (row: SecurityMasterHeldAmendment) => Promise<unknown>;
  onOpenSecurity?: (securityId: string) => void;
}

type PanelState =
  | { status: "loading" }
  | { status: "ready"; rows: SecurityMasterHeldAmendment[] }
  | { status: "error"; message: string };

const STATUSES: SecurityMasterHeldAmendmentStatus[] = ["Held", "Replayed", "Discarded"];

const defaultLoad = (status: SecurityMasterHeldAmendmentStatus) => listSecurityMasterHeldAmendments({ status });
const defaultDiscard = (row: SecurityMasterHeldAmendment) => discardSecurityMasterHeldAmendment(row.heldAmendmentId);

export function formatHeldAt(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : `${date.toISOString().slice(0, 16).replace("T", " ")} UTC`;
}

export function SecurityMasterHeldAmendmentsPanel({ load, discard, onOpenSecurity, onOutstandingChange }: SecurityMasterHeldAmendmentsPanelProps) {
  const [filter, setFilter] = useState<SecurityMasterHeldAmendmentStatus>("Held");
  const [state, setState] = useState<PanelState>({ status: "loading" });
  const [reloadCount, setReloadCount] = useState(0);
  const [notice, setNotice] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [busyId, setBusyId] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    setState({ status: "loading" });
    (load ?? defaultLoad)(filter)
      .then((rows) => {
        if (cancelled) return;
        setState({ status: "ready", rows });
        if (filter === "Held") {
          onOutstandingChange?.({ status: "ready", count: rows.length, detail: rows.length === 0 ? "No amendments are held." : "From lower-ranked sources." });
        }
      })
      .catch((error: unknown) => {
        if (cancelled) return;
        setState({ status: "error", message: describeReviewQueueFailure(error, "view held Security Master amendments") });
        if (filter === "Held") onOutstandingChange?.({ status: "unavailable" });
      });
    return () => {
      cancelled = true;
    };
  }, [load, filter, onOutstandingChange, reloadCount]);

  const onDiscard = useCallback(
    async (row: SecurityMasterHeldAmendment) => {
      setBusyId(row.heldAmendmentId);
      setNotice(null);
      setActionError(null);
      try {
        await (discard ?? defaultDiscard)(row);
        setNotice(`Discarded the held amendment from ${row.sourceSystem}.`);
      } catch (error: unknown) {
        setActionError(describeReviewQueueFailure(error, "discard held Security Master amendments"));
      } finally {
        setBusyId(null);
        // A refused discard (409) means the row was replayed or discarded elsewhere; reload either way.
        setReloadCount((count) => count + 1);
      }
    },
    [discard]
  );

  const noun = filter.toLowerCase();

  return (
    <Card className="panel-surface" aria-label="Held Security Master amendments">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <PauseCircle className="h-4 w-4 text-primary" aria-hidden="true" />
          Held amendments
        </CardTitle>
        <CardDescription className="mt-2">
          A lower-ranked source tried to overwrite a value a higher-ranked source supplied, so its amendment was held. Open the
          security and resolve the named conflict to adopt the held value, or discard the row.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        <SegmentedControl
          size="sm"
          options={STATUSES}
          value={filter}
          onChange={(value) => {
            setNotice(null);
            setActionError(null);
            setFilter(value as SecurityMasterHeldAmendmentStatus);
          }}
          aria-label="Held amendment status"
        />
        {notice && (
          <p role="status" className="text-sm text-muted-foreground">
            {notice}
          </p>
        )}
        {actionError && (
          <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            {actionError}
          </div>
        )}
        {state.status === "loading" && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading held amendments…
          </p>
        )}
        {state.status === "error" && (
          <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            {state.message}
          </div>
        )}
        {state.status === "ready" && state.rows.length === 0 && <p className="text-sm text-muted-foreground">No {noun} amendments.</p>}
        {state.status === "ready" && state.rows.length > 0 && (
          <DenseDataTable
            ariaLabel="Held amendment rows"
            emptyText={`No ${noun} amendments.`}
            maxVisibleRows={null}
            rows={state.rows}
            getRowId={row => row.heldAmendmentId}
            columns={[
              { id: "source", label: "Source", render: row => row.sourceSystem },
              { id: "fields", label: "Dominated fields", className: "font-mono text-xs", render: row => row.dominatedFieldPaths.length === 0 ? "—" : row.dominatedFieldPaths.join(", ") },
              { id: "conflicts", label: "Conflicts", render: row => row.conflictIds.length },
              { id: "heldAt", label: "Held at", render: row => formatHeldAt(row.heldAt) },
              { id: "version", label: "Version", render: row => row.heldAtVersion },
              { id: "status", label: "Status", render: row => row.status },
              {
                id: "actions", label: "", srLabel: "Actions", render: row => (
                  <div className="flex gap-2">
                    {onOpenSecurity && (
                      <Button size="sm" variant="outline" onClick={() => onOpenSecurity(row.securityId)}>
                        Open security
                      </Button>
                    )}
                    {row.status === "Held" && (
                      <Button
                        size="sm"
                        variant="ghost"
                        disabled={busyId === row.heldAmendmentId}
                        onClick={() => void onDiscard(row)}
                      >
                        Discard
                      </Button>
                    )}
                  </div>
                )
              }
            ]}
          />
        )}
      </CardContent>
    </Card>
  );
}
