import { useEffect, useMemo, useRef, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { SegmentedControl } from "@/components/ui/segmented-control";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { getStatementManualMatch, reconcileStatementRun, recordStatementManualMatch } from "@/lib/api/statement-run-detail.api";
import { parseExactDecimal } from "@/lib/exact-financial-value";
import { pluralizeCount } from "@/lib/format";
import type { ReconciliationBreakQueueItem } from "@/types";
import type { StatementManualMatchWorkspace, StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { ManualMatchLineage } from "./manual-match-lineage";
import { flagBreaks, flagRestriction, isFlaggedBreak } from "./statement-break-flag";
import { StatementMatchPane } from "./statement-match-pane";
import { compareSelection, exactPlaces, isLikelyCounterpart, MATCH_MAX_CASES, unambiguousMatches } from "./statement-match-selection";
import "@/styles/statement-match.css";

const TOLERANCES = ["0", "1", "2"].map(value => ({ value, label: `T+${value}` }));
const NO_CASES: readonly ReconciliationBreakQueueItem[] = [];

function versionedCases(rows: readonly StatementMatchCandidate[]) {
  return Array.from(new Map(rows.map(row => [row.breakId, row.version])), ([breakId, version]) => ({ breakId, version }));
}

function recordKey(row: StatementMatchCandidate): string {
  return JSON.stringify([row.breakId, row.isStatement, row.recordId]);
}

function errorText(reason: unknown, fallback: string): string {
  return reason instanceof Error ? reason.message : fallback;
}

/**
 * Split-pane settlement matcher. Match stages a balanced group locally; Confirm records each staged group
 * through the governed match endpoint, which re-checks it. Nothing is resolved before Confirm.
 */
export function StatementManualMatch({ runId, accountId, focusBreakId = null, operatorId = null, cases = NO_CASES, onSaved }: {
  runId: string; accountId?: string | null;
  /** The case the operator arrived from. It starts selected. */
  focusBreakId?: string | null; operatorId?: string | null;
  /** Queue rows for the current scope, which carry each case's owner and lifecycle state. */
  cases?: readonly ReconciliationBreakQueueItem[]; onSaved: () => void;
}) {
  const [workspace, setWorkspace] = useState<StatementManualMatchWorkspace | null>(null);
  const [selected, setSelected] = useState<string[]>([]);
  const [staged, setStaged] = useState<StatementMatchCandidate[][]>([]);
  const [tolerance, setTolerance] = useState("0");
  const [reason, setReason] = useState("");
  const [flagReason, setFlagReason] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [reload, setReload] = useState(0);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");
  const focusedRef = useRef<string | null>(null);
  const stagedRef = useRef(staged);
  useEffect(() => { stagedRef.current = staged; }, [staged]);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setWorkspace(null);
    setFlagReason(null);
    setError("");
    setMessage("");
    void getStatementManualMatch(runId, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      if (data.runId.toLowerCase() !== runId.toLowerCase()
          || (accountId && data.fundAccountId.toLowerCase() !== accountId.toLowerCase()))
        throw new Error("The selected statement scope changed. Refresh casework.");
      // Prepared work survives a refresh only while every case in it is unchanged.
      const versions = new Map(data.candidates.map(row => [recordKey(row), row.version]));
      const kept = stagedRef.current.filter(group => group.every(row => versions.get(recordKey(row)) === row.version));
      const released = stagedRef.current.length - kept.length;
      const available = new Set(data.candidates.map(row => row.breakId));
      setStaged(kept);
      setSelected(ids => ids.filter(id => available.has(id)));
      if (!kept.length) setReason("");
      if (released) setMessage(`${pluralizeCount(released, "staged match", { plural: "staged matches" })} released because the cases changed. Review them again.`);
      setWorkspace(data);
    }).catch(reason => {
      if (!controller.signal.aborted) setError(errorText(reason, "Could not load retained allocations."));
    }).finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [runId, accountId, reload]);

  useEffect(() => {
    if (!workspace?.canMatch || !focusBreakId || focusedRef.current === focusBreakId) return;
    focusedRef.current = focusBreakId;
    if (workspace.candidates.some(row => row.breakId === focusBreakId)
        && !stagedRef.current.flat().some(row => row.breakId === focusBreakId)) {
      setSelected([focusBreakId]);
      setFlagReason(null);
    }
  }, [workspace, focusBreakId]);

  const casesById = useMemo(() => new Map(cases.map(item => [item.breakId, item])), [cases]);
  const stagedRows = staged.flat();
  const recordedRows = workspace?.groups.flatMap(group => group.members) ?? [];
  const openRows = useMemo(() => {
    const held = new Set(staged.flat().map(row => row.breakId));
    return (workspace?.candidates ?? []).filter(row => !held.has(row.breakId));
  }, [workspace, staged]);
  const selectedIds = new Set(selected);
  const chosen = openRows.filter(row => selectedIds.has(row.breakId));
  const likelyIds = new Set(openRows.filter(row => isLikelyCounterpart(row, chosen, Number(tolerance))).map(row => row.recordId));
  const flaggedIds = useMemo(() => new Set(openRows.filter(row => {
    const item = casesById.get(row.breakId);
    return item && isFlaggedBreak(item);
  }).map(row => row.breakId)), [openRows, casesById]);
  const comparison = compareSelection(chosen);
  // Flagged cases are under investigation, so they are only matched by an explicit selection.
  const exactPairs = useMemo(() => unambiguousMatches(openRows, Number(tolerance), flaggedIds), [openRows, tolerance, flaggedIds]);

  const permission = !workspace?.canMatch ? "Matching requires an authorized human operator." : null;
  const matchUnavailable = permission ?? (!chosen.length ? "Select records on both sides." : comparison.issue
    ?? (selected.length > MATCH_MAX_CASES ? `Select at most ${MATCH_MAX_CASES} cases.` : null));
  const flagUnavailable = permission ?? flagRestriction(versionedCases(chosen), casesById, operatorId);
  const exactUnavailable = permission ?? (!exactPairs.length ? "No unambiguous one-to-one matches at this date tolerance." : null);
  const confirmUnavailable = permission ?? (!reason.trim() ? "Enter a match rationale." : null);

  const totalRecords = openRows.length + stagedRows.length + recordedRows.length;
  const reconciledPercent = totalRecords ? Math.floor((recordedRows.length / totalRecords) * 100) : 0;

  function toggle(breakId: string, checked: boolean) {
    setFlagReason(null);
    setSelected(values => checked ? [...values, breakId] : values.filter(id => id !== breakId));
  }

  function clearSelection() {
    setSelected([]);
    setFlagReason(null);
  }

  function stage(added: StatementMatchCandidate[][]) {
    if (busy || permission) return;
    const taken = new Set(added.flat().map(row => row.breakId));
    setStaged(groups => [...groups, ...added]);
    setSelected(ids => ids.filter(id => !taken.has(id)));
    setFlagReason(null);
    setMessage("");
    setError("");
  }

  async function record(rows: readonly StatementMatchCandidate[], rationale: string) {
    const selection = versionedCases(rows);
    const versions = new Map(selection.map(row => [row.breakId, row.version]));
    const result = await recordStatementManualMatch(runId, selection, rationale);
    if (result.runId.toLowerCase() !== runId.toLowerCase() || !result.groups.some(group =>
      group.members.every(row => versions.get(row.breakId) === row.version) &&
      new Set(group.members.map(row => row.breakId)).size === versions.size &&
      !result.pendingGroupIds?.includes(group.matchGroupId)))
      throw new Error("Match status could not be verified. Refresh the cases before continuing.");
    setWorkspace(result);
  }

  async function run(action: () => Promise<void>, fallback: string) {
    if (busy) return;
    setBusy(true);
    setError("");
    setMessage("");
    try {
      await action();
    } catch (reason) {
      setError(errorText(reason, fallback));
    } finally {
      setBusy(false);
    }
  }

  const confirmAll = () => run(async () => {
    let recorded = 0;
    try {
      // One at a time: each group is its own governed decision, and a refusal keeps the rest staged.
      for (const group of staged) {
        await record(group, reason.trim());
        recorded += 1;
        setStaged(groups => groups.filter(item => item !== group));
      }
      setReason("");
      setMessage(`${pluralizeCount(recorded, "match", { plural: "matches" })} recorded. The matched cases were resolved and await independent sign-off.`);
    } finally {
      if (recorded) onSaved();
    }
  }, "Match could not be confirmed. Refresh the cases to verify.");

  const retry = (group: StatementManualMatchWorkspace["groups"][number]) => run(async () => {
    await record(group.members, group.reason);
    setMessage("Statement evidence handoff completed.");
    onSaved();
  }, "Match could not be confirmed. Refresh the cases to verify.");

  const flag = () => run(async () => {
    const selection = versionedCases(chosen);
    await flagBreaks(selection, casesById, flagReason?.trim() ?? "", operatorId);
    setSelected([]);
    setFlagReason(null);
    setMessage(`${pluralizeCount(selection.length, "break")} flagged for investigation.`);
    onSaved();
    // Flagging advances case versions, so read them again while keeping the staged groups.
    setWorkspace(await getStatementManualMatch(runId, new AbortController().signal));
  }, "The flag could not be confirmed. Refresh the cases to verify.");

  const rerun = () => run(async () => {
    const { matchingPreview } = await reconcileStatementRun(runId, {}, { allowDevelopmentFallback: false });
    if (!matchingPreview) throw new Error("A matching preview is unavailable for this run.");
    setMessage(`Preview only · ${matchingPreview.matchCount} matches · ${matchingPreview.breakCount} breaks. ` +
      (matchingPreview.agreesWithRetainedRun ? "Matches the retained run." : "Differs from the retained run. Existing cases are unchanged."));
  }, "Could not re-run matching.");

  const amount = (value: string | null, signed = false) => value === null ? <span className="text-muted-foreground">–</span>
    : <FinancialValue value={value} currency={comparison.currency ?? undefined} condition="confirmed" signed={signed}
        decimals={exactPlaces(value, comparison.currency)} />;
  const balanced = parseExactDecimal(comparison.residual)?.coefficient === 0n;
  const unitsDiffer = comparison.units !== null && parseExactDecimal(comparison.units)?.coefficient !== 0n;
  const paneProps = { selectedIds, likelyIds, flaggedIds, disabled: busy || Boolean(permission), onToggle: toggle };

  return <section className="space-y-3" aria-label="Manual settlement match">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-sm font-semibold">Settlement matching{workspace ? ` · ${workspace.externalAccountId}` : ""}</h3>
      <div className="flex gap-2">
        <Button size="sm" variant="outline" disabled={busy || loading} onClick={() => setReload(n => n + 1)}>Refresh cases</Button>
        <Button size="sm" variant="outline" disabled={busy || loading || !workspace?.canMatch}
          disabledReason={!workspace?.canMatch ? "Requires an authorized operator and a verified run." : undefined} onClick={() => void rerun()}>Re-run matching</Button>
      </div>
    </div>
    {loading ? <p role="status">Loading verified statement and ledger records…</p> : null}
    {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
    {message ? <StatusBanner role="status" title={message} /> : null}
    {workspace && !totalRecords ? <p className="text-sm text-muted-foreground">No unmatched settlement records available for this statement run.</p> : null}
    {workspace && totalRecords ? <div className="statement-match">
      <div className="statement-match-toolbar">
        <dl className="statement-match-metrics">
          <div><dt>Unmatched</dt><dd className="text-[var(--red-dim)]">{openRows.length}</dd></div>
          <div><dt>Matched</dt><dd className="text-[var(--green-dim)]">{workspace.groups.length}</dd></div>
          <div><dt>Flagged breaks</dt><dd className="text-[var(--orange-dim)]">{flaggedIds.size}</dd></div>
        </dl>
        <div className="statement-match-tolerance">
          <span>Date tolerance</span>
          <SegmentedControl size="sm" aria-label="Date tolerance for likely counterparts" options={TOLERANCES} value={tolerance} onChange={setTolerance} />
        </div>
        <Button size="sm" variant="outline" className="ml-auto" disabled={busy || Boolean(exactUnavailable)} disabledReason={exactUnavailable}
          onClick={() => stage(exactPairs)}>{exactPairs.length ? `Stage ${pluralizeCount(exactPairs.length, "exact pair")}` : "Stage exact pairs"}</Button>
      </div>
      <div className="statement-match-selection">
        <dl className="statement-match-readout" aria-live="polite" aria-label="Selection totals">
          <div><dt>Statement</dt><dd>{amount(comparison.source)}</dd></div>
          <div><dt>Internal</dt><dd>{amount(comparison.ledger)}</dd></div>
          <div className="statement-match-delta"><dt>Δ Delta</dt>
            <dd className={comparison.residual === null ? undefined : balanced ? "text-[var(--green-dim)]" : "text-[var(--red-dim)]"}>{amount(comparison.residual, true)}</dd></div>
          {unitsDiffer ? <div><dt>Δ Units</dt><dd className="text-[var(--red-dim)]">{comparison.units}</dd></div> : null}
        </dl>
        <p role="status" className="statement-match-guidance">{permission
          ?? (chosen.length ? matchUnavailable ?? "Selection balances. Match to stage it." : "Select records on both sides. Records in the same case are selected together.")}</p>
        <div className="statement-match-actions">
          {chosen.length ? <Button size="sm" variant="ghost" disabled={busy} onClick={clearSelection}>Clear selection</Button> : null}
          <Button size="sm" disabled={busy || Boolean(matchUnavailable)} disabledReason={matchUnavailable} onClick={() => stage([chosen])}>Match</Button>
          <Button size="sm" variant="destructive" disabled={busy || Boolean(flagUnavailable)} disabledReason={flagUnavailable}
            onClick={() => setFlagReason("")}>Flag break</Button>
        </div>
      </div>
      {flagReason !== null ? <div className="statement-match-decision">
        <FormRow label="Break reason" labelFor="flag-reason"
          hint="Starts an investigation on the selected cases. Unowned cases are assigned to you. They stay available to match.">
          <TextArea id="flag-reason" autoFocus rows={2} maxLength={2000} value={flagReason} disabled={busy} onChange={event => setFlagReason(event.target.value)} />
        </FormRow>
        <div className="flex gap-2">
          <Button size="sm" variant="destructive" disabled={busy || Boolean(flagUnavailable) || !flagReason.trim()}
            disabledReason={flagUnavailable ?? (!flagReason.trim() ? "Enter a break reason." : null)}
            onClick={() => void flag()}>Flag {pluralizeCount(selected.length, "case")}</Button>
          <Button size="sm" variant="outline" disabled={busy} onClick={() => setFlagReason(null)}>Cancel</Button>
        </div>
      </div> : null}
      {staged.length ? <div className="statement-match-decision statement-match-staged">
        <ul className="statement-match-staged-list" aria-label="Staged matches">
          {staged.map((group, index) => {
            const totals = compareSelection(group);
            return <li key={group[0].recordId} className="flex flex-wrap items-center gap-2">
              <span className="font-semibold">{group[0].symbol || group[0].activity}</span>
              <FinancialValue value={totals.source} currency={totals.currency ?? undefined} condition="confirmed" decimals={exactPlaces(totals.source, totals.currency)} />
              <span className="text-muted-foreground">{group.filter(row => row.isStatement).length} statement : {group.filter(row => !row.isStatement).length} internal</span>
              <Button size="sm" variant="ghost" disabled={busy} aria-label={`Remove staged match ${index + 1}`}
                onClick={() => setStaged(groups => groups.filter(item => item !== group))}>Remove</Button>
            </li>;
          })}
        </ul>
        <div className="grid content-start gap-2"><FormRow label="Match rationale" labelFor="match-rationale"
          hint="Kept with every match in this batch. Confirming resolves the matched cases. Sign-off remains separate.">
          <TextArea id="match-rationale" rows={2} maxLength={2000} value={reason} disabled={busy || Boolean(permission)} onChange={event => setReason(event.target.value)} />
        </FormRow>
          <Button size="sm" className="justify-self-end" disabled={busy || Boolean(confirmUnavailable)} disabledReason={confirmUnavailable}
            onClick={() => void confirmAll()}>Confirm {pluralizeCount(staged.length, "match", { plural: "matches" })}</Button>
        </div>
      </div> : null}
      <div className="statement-match-panes">
        {(["Statement", "Ledger"] as const).map(side => {
          const onSide = (row: StatementMatchCandidate) => row.isStatement === (side === "Statement");
          return <StatementMatchPane key={side} side={side} {...paneProps}
            source={side === "Statement" ? `Account ${workspace.externalAccountId}` : "Meridian ledger"}
            open={openRows.filter(onSide)} staged={stagedRows.filter(onSide)} recorded={recordedRows.filter(onSide)} />;
        })}
      </div>
      <div className="statement-match-foot">
        <span>{recordedRows.length} of {pluralizeCount(totalRecords, "record")} matched ({reconciledPercent}%)</span>
        <span>{staged.length ? `${staged.length} pending confirm` : "Nothing pending"}</span>
      </div>
    </div> : null}
    {workspace?.groups.length ? <h4 className="pt-1 text-sm font-semibold">Match history</h4> : null}
    {workspace?.groups.map(group => <div key={group.matchGroupId} className="space-y-2">
      {workspace.pendingGroupIds?.includes(group.matchGroupId) ? <StatusBanner tone="warning"
        title="Statement evidence handoff pending" detail={workspace.retryableGroupIds?.includes(group.matchGroupId)
          ? <Button size="sm" variant="outline" disabled={busy} onClick={() => void retry(group)}>Retry handoff</Button>
          : "The original operator must retry this handoff."} /> : null}
      <ManualMatchLineage group={group} />
    </div>)}
  </section>;
}
