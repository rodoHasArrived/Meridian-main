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

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ScrollText } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { searchExecutionAuditTrail } from "@/lib/api/execution-audit.api";
import { exportTableQuery } from "@/lib/table-workbench";
import {
  buildAuditTrailPanelViewModel,
  type AuditTrailTone
} from "@/screens/trading-screen.audit-trail.view-model";
import type { AuditTrailExplorerResult } from "@/types/execution-audit.types";
import { ExecutionJourney } from "@/screens/execution-journey";
import { entryNamesRule, summarizeRefusals } from "@/screens/trading-screen.audit-refusals";
import { RefusalsByRule } from "@/screens/trading-screen.audit-refusals.view";
import { ExecutionAuditTrace } from "@/screens/trading-screen.audit-trace";

import { VALUE_STATE_LABELS } from "@/lib/format";
const AUDIT_LIMIT = 50;
/** With an outcome chosen the read is narrow, so more of it is loaded and the counts cover a longer window. */
const FILTERED_AUDIT_LIMIT = 500;

/** Outcomes as the server records them; the search matches them exactly. */
const OUTCOME_FILTERS = [
  { value: "Rejected", label: "Refused" },
  { value: "Parked", label: "Waiting for approval" },
  { value: "Accepted", label: "Accepted" }
];



export function ExecutionAuditTrailPanel() {
  const [result, setResult] = useState<AuditTrailExplorerResult | null>(null);
  const [searchText, setSearchText] = useState("");
  const [appliedSearch, setAppliedSearch] = useState("");
  const [outcome, setOutcome] = useState("");
  const [rule, setRule] = useState("");
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const limit = outcome ? FILTERED_AUDIT_LIMIT : AUDIT_LIMIT;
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
        ...(outcome ? { outcome } : {}),
        limit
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
  }, [appliedSearch, outcome, limit]);

  useEffect(() => {
    void refresh();
    return () => pendingRead.current?.abort();
  }, [refresh]);

  const vm = buildAuditTrailPanelViewModel(result, limit);
  const refusals = useMemo(() => result ? summarizeRefusals(result) : null, [result]);
  // A rule that no loaded entry names cannot be the filter; the choice returns if a later read has it.
  const activeRule = refusals?.counts.some((count) => count.rule === rule) ? rule : "";
  const ruleRows = useMemo(() => activeRule && result
    ? new Set(result.entries.filter((entry) => entryNamesRule(entry, activeRule)).map((entry) => entry.auditId)) : null, [activeRule, result]);
  const rows = ruleRows ? vm.rows.filter((row) => ruleRows.has(row.auditId)) : vm.rows;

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
          <label className="flex flex-col gap-1 text-xs text-muted-foreground">
            Outcome
            <Select aria-label="Outcome filter" value={outcome} onChange={(event) => setOutcome(event.target.value)}>
              <option value="">All outcomes</option>
              {OUTCOME_FILTERS.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
            </Select>
          </label>
          <label className="flex flex-col gap-1 text-xs text-muted-foreground">
            Rule that refused
            <Select value={activeRule} onChange={(event) => setRule(event.target.value)} disabled={!refusals?.counts.length}>
              <option value="">{refusals?.counts.length ? "Any rule" : "No rule in these entries"}</option>
              {(refusals?.counts ?? []).map((count) => <option key={count.rule} value={count.rule}>{count.label}</option>)}
            </Select>
          </label>
          <Button size="sm" type="submit" disabled={loading}>
            {loading ? "Searching…" : "Search"}
          </Button>
          <div className="text-xs text-muted-foreground">
            <span className="font-mono">{vm.countLabel}</span> entries{ruleRows ? `, ${rows.length} naming this rule` : ""} · as of{" "}
            <span className="font-mono">{vm.asOfLabel}</span>
          </div>
        </form>

        {refusals ? <RefusalsByRule summary={refusals} /> : null}

        {result ? <details className="rounded-sm border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Related execution events</summary><div className="mt-3"><ExecutionAuditTrace result={result} /></div></details> : null}

        <TableWorkbench<(typeof vm.rows)[number]> maxVisibleRows={null}  workbenchId="trading-execution-audit" sourceKey={`${appliedSearch}|${outcome}|${activeRule}`} sourceDescription="Authorized retained execution and Operations audit query; host execution retention limits apply. Actor, outcome, context and ledger status are retained."
 completePopulation={!loading && !error && Boolean(result) && !vm.truncated && !outcome && !activeRule} rows={rows} getRowId={(row)=>row.auditId} getRowAriaLabel={(row)=>row.ariaLabel}
 onExportAll={!loading && !error && result && !outcome && !activeRule ? (columns, _search, sort, signal) => exportTableQuery("trading-execution-audit", columns, appliedSearch, sort?.columnId, sort?.direction, signal) : undefined}
 ariaLabel="Execution audit trail entries" emptyText={loading ? "Loading audit trail…" : vm.emptyState}
 filterState={{search:appliedSearch,outcome,rule:activeRule}} onRestoreFilters={(filters)=>{setSearchText(filters.search??"");setAppliedSearch(filters.search??"");setOutcome(filters.outcome??"");setRule(filters.rule??"");}}
 columns={[{id:"column-1",label:"Occurred",className:"whitespace-nowrap",render:(row)=>(<TimeText value={row.occurredAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} />),exportValue:(row)=>row.occurredAt},
{id:"column-2",label:"Object",render:(row)=>(<>{row.objectLabel}</>),exportValue:(row)=>row.objectLabel},
{id:"column-3",label:"Action",render:(row)=>(<>{row.actionLabel}</>),exportValue:(row)=>row.actionLabel},
{id:"column-4",label:"Outcome",render:(row)=>(<><Badge variant={badgeVariant(row.outcomeTone)}>{row.outcome}</Badge></>),exportValue:(row)=>row.outcome},
{id:"column-5",label:"Actor",render:(row)=>(<>{row.actor}</>),exportValue:(row)=>row.actor},
{id:"column-6",label:"Context",render:(row)=>(<>{row.context}</>),exportValue:(row)=>row.context},
{id:"column-7",label:"Action ledger",render:(row)=>(<><Badge variant={badgeVariant(row.ledgerTone)}>{row.ledgerLabel}</Badge></>),exportValue:(row)=>row.ledgerLabel}]} />
      </CardContent>
    </Card>
  );
}

function badgeVariant(tone: AuditTrailTone): "default" | "success" | "warning" | "danger" {
  return tone === "default" ? "default" : tone;
}
