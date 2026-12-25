import { TimeText } from "@/components/ui/time-text";
import { TableWorkbench } from "@/components/meridian/table-workbench";
/**
 * Execution audit trail panel for Trading → Risk.
 *
 * `GET /api/execution/audit/search` exposes the cross-object action trail with
 * actor, outcome, correlation, and hash-chain fields. Nothing in the workstation
 * called it; the flat `/api/execution/audit` list had no caller either. This panel
 * is the operator surface for both.
 */

import { useCallback, useEffect, useRef, useState } from "react";
import { ScrollText } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { searchExecutionAuditTrail } from "@/lib/api/execution-audit.api";
import { exportTableQuery } from "@/lib/table-workbench";
import {
  buildAuditTrailPanelViewModel,
  type AuditTrailTone
} from "@/screens/trading-screen.audit-trail.view-model";
import type { AuditTrailExplorerResult } from "@/types/execution-audit.types";
import { ExecutionJourney } from "@/screens/execution-journey";
import { ExecutionAuditTrace } from "@/screens/trading-screen.audit-trace";
import { StrategyRunDecisionTimelinePanel } from "@/screens/strategy-screen.decision-timeline";

import { VALUE_STATE_LABELS } from "@/lib/format";
const AUDIT_LIMIT = 50;


export function ExecutionAuditTrailPanel() {
  const [result, setResult] = useState<AuditTrailExplorerResult | null>(null);
  const [searchText, setSearchText] = useState("");
  const [appliedSearch, setAppliedSearch] = useState("");
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [openDecision, setOpenDecision] = useState<{ runId: string; clientOrderId: string } | null>(null);

  const pendingRead = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setLoading(true);
    setError(null);
    setResult(null);
    try {
      const next = await searchExecutionAuditTrail({
        searchText: appliedSearch || undefined,
        limit: AUDIT_LIMIT
      }, { signal: controller.signal });
      if (!controller.signal.aborted) setResult(next);
    } catch (reason) {
      if (!controller.signal.aborted) {
        setResult(null);
        setError(reason instanceof Error ? reason.message : "The audit trail could not be loaded.");
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, [appliedSearch]);

  useEffect(() => {
    void refresh();
    return () => pendingRead.current?.abort();
  }, [refresh]);

  // A new query closes the decision panel: the row that opened it may no longer be listed.
  useEffect(() => {
    setOpenDecision(null);
  }, [appliedSearch]);

  const vm = buildAuditTrailPanelViewModel(result, AUDIT_LIMIT);
  // Show the panel only while the row that opened it is still in the result.
  const shownDecision = openDecision && vm.rows.some((row) =>
    row.decisionTimeline?.runId === openDecision.runId && row.decisionTimeline.clientOrderId === openDecision.clientOrderId)
    ? openDecision
    : null;

  return (
    <Card className="panel-surface">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <div className="eyebrow-label">Controlled actions</div>
            <CardTitle className="flex items-center gap-2">
              <ScrollText className="h-5 w-5 text-primary" />
              Execution audit trail
            </CardTitle>
            <CardDescription>
              Retained order, control, and operator actions with their actor, outcome, and
              action-ledger chain position.
            </CardDescription>
          </div>
          <PanelReload reload={refresh} failed={error !== null} busy={loading} what="the execution audit trail" />
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        <ExecutionJourney recent={result} />
        {error ? <StatusBanner tone="danger" title="Audit trail unavailable" detail={error} /> : null}
        {result?.sourceAvailability?.executionAudit === false ? <StatusBanner tone="warning" title="Execution audit source unavailable" detail="The execution audit service is not configured. Empty results do not establish that no actions occurred." /> : null}
        {vm.truncationNotice ? (
          <StatusBanner tone="warning" title="Results truncated" detail={vm.truncationNotice} />
        ) : null}

        <form
          className="flex flex-wrap items-end gap-2"
          onSubmit={(event) => { event.preventDefault(); setAppliedSearch(searchText.trim()); }}
        >
          <label className="flex flex-1 flex-col gap-1 text-xs uppercase tracking-wide text-muted-foreground">
            Filter
            <Input
              aria-label="Audit trail search text"
              placeholder="Symbol, actor, run, correlation, or reason"
              value={searchText}
              onChange={(event) => setSearchText(event.target.value)}
            />
          </label>
          <Button size="sm" type="submit" disabled={loading}>
            {loading ? "Searching…" : "Search"}
          </Button>
          <div className="text-xs text-muted-foreground">
            <span className="font-mono">{vm.countLabel}</span> entries · as of{" "}
            <span className="font-mono">{vm.asOfLabel}</span>
          </div>
        </form>

        {result ? <details className="rounded-sm border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Related execution events</summary><div className="mt-3"><ExecutionAuditTrace result={result} /></div></details> : null}

        <TableWorkbench<(typeof vm.rows)[number]> maxVisibleRows={null}  workbenchId="trading-execution-audit" sourceKey={appliedSearch} sourceDescription="Authorized retained execution and Operations audit query; host execution retention limits apply. Actor, outcome, context and ledger status are retained."
 completePopulation={!loading && !error && Boolean(result) && !vm.truncated} rows={vm.rows} getRowId={(row)=>row.auditId} getRowAriaLabel={(row)=>row.ariaLabel}
 onExportAll={!loading && !error && result ? (columns, _search, sort, signal) => exportTableQuery("trading-execution-audit", columns, appliedSearch, sort?.columnId, sort?.direction, signal) : undefined}
 ariaLabel="Execution audit trail entries" emptyText={loading ? "Loading audit trail…" : vm.emptyState}
 filterState={{search:appliedSearch}} onRestoreFilters={(filters)=>{setSearchText(filters.search??"");setAppliedSearch(filters.search??"");}}
 columns={[{id:"column-1",label:"Occurred",className:"whitespace-nowrap",render:(row)=>(<TimeText value={row.occurredAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} />),exportValue:(row)=>row.occurredAt},
{id:"column-2",label:"Object",render:(row)=>(<>{row.objectLabel}{row.decisionTimeline ? <DecisionLink target={row.decisionTimeline} open={openDecision} onToggle={setOpenDecision} /> : null}</>),exportValue:(row)=>row.objectLabel},
{id:"column-3",label:"Action",render:(row)=>(<>{row.actionLabel}</>),exportValue:(row)=>row.actionLabel},
{id:"column-4",label:"Outcome",render:(row)=>(<><Badge variant={badgeVariant(row.outcomeTone)}>{row.outcome}</Badge></>),exportValue:(row)=>row.outcome},
{id:"column-5",label:"Actor",render:(row)=>(<>{row.actor}</>),exportValue:(row)=>row.actor},
{id:"column-6",label:"Context",render:(row)=>(<>{row.context}</>),exportValue:(row)=>row.context},
{id:"column-7",label:"Action ledger",render:(row)=>(<><Badge variant={badgeVariant(row.ledgerTone)}>{row.ledgerLabel}</Badge></>),exportValue:(row)=>row.ledgerLabel}]} />
        {shownDecision ? (
          <div className="space-y-2">
            <div className="flex justify-end">
              <Button type="button" variant="outline" size="sm" onClick={() => setOpenDecision(null)}
                aria-label={`Close decision behind order ${shownDecision.clientOrderId}`}>
                Close decision
              </Button>
            </div>
            <StrategyRunDecisionTimelinePanel key={`audit-trail-decision:${shownDecision.runId}:${shownDecision.clientOrderId}`}
              runId={shownDecision.runId} clientOrderId={shownDecision.clientOrderId} />
          </div>
        ) : null}
      </CardContent>
    </Card>
  );
}

type DecisionTarget = { runId: string; clientOrderId: string };

/** Opens (or closes) the decision timeline of the order a row records, shown below the table. */
function DecisionLink({ target, open, onToggle }: {
  target: DecisionTarget;
  open: DecisionTarget | null;
  onToggle: (next: DecisionTarget | null) => void;
}) {
  const isOpen = open?.runId === target.runId && open.clientOrderId === target.clientOrderId;
  return (
    <Button type="button" variant="outline" size="sm" className="ml-2" aria-expanded={isOpen}
      aria-label={`${isOpen ? "Hide" : "Show"} decision behind order ${target.clientOrderId} in run ${target.runId}`}
      onClick={() => onToggle(isOpen ? null : target)}>
      {isOpen ? "Hide decision" : "Decision"}
    </Button>
  );
}

function badgeVariant(tone: AuditTrailTone): "default" | "success" | "warning" | "danger" {
  return tone === "default" ? "default" : tone;
}
