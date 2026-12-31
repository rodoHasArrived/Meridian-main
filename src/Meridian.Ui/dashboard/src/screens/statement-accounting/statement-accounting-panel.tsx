import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Badge } from "@/components/ui/badge";
import { useScopeStructure } from "@/lib/operating-scope/use-scope-structure";
import {
  executeStatementAccounting, getStatementAccounting, simulateStatementAccounting,
  type AccountingCommand, type AccountingReceipt, type AccountingSimulation, type SimulationInput,
  type StatementScope, type StatementWorkspace
} from "@/lib/api/statement-accounting.api";
import { sameScope, scopeKeys, scopeLabels, statementPath, type StatementActions } from "./statement-commands";
import { ActivityReview } from "./statement-review";
import { RuleEditor } from "./statement-rules";
import { StatementAudit } from "./statement-audit";

interface Props {
  search: string;
  defaults: Partial<Record<keyof StatementScope, string | null>>;
}

/** Scope and session are remount boundaries. Opening an unrelated journal never triggers a classification read. */
export function StatementAccountingPanel({ search, defaults }: Props) {
  const query = new URLSearchParams(search);
  const [open, setOpen] = useState(query.get("classification") === "1");
  const id = useId();
  return <section className="workspace-section-band" aria-labelledby={id}>
    <div className="workspace-section-subheader">
      <h3 id={id} className="workspace-section-title">Statement classification</h3>
      <Button type="button" size="sm" variant="outline" aria-expanded={open} onClick={() => setOpen(!open)}>
        {open ? "Hide activity" : "Review statement activity"}
      </Button>
    </div>
    {open && <ScopeSelection key={search} search={search} defaults={defaults} />}
  </section>;
}

function ScopeSelection({ search, defaults }: Props) {
  const query = new URLSearchParams(search);
  const unique = scopeKeys.every(key => query.getAll(key).length <= 1);
  const [scope, setScope] = useState<StatementScope>(() => {
    const initial = (key: keyof StatementScope) => query.get(key)?.trim() || defaults[key] || "";
    return {
      fundProfileId: initial("fundProfileId"), ledgerBookId: initial("ledgerBookId"), fundAccountId: initial("fundAccountId"),
      entityId: initial("entityId"), periodId: initial("periodId")
    };
  });
  const [editing, setEditing] = useState(!unique || !scopeKeys.every(key => !!query.get(key)?.trim()));
  const { structure } = useScopeStructure(editing);
  const listId = useId();
  const set = (key: keyof StatementScope, value: string) => setScope(current => ({ ...current, [key]: value }));
  if (editing) return <div className="space-y-3 text-sm">
    <p>Select the exact ledger period and account. Use a close readiness link to load its full scope.</p>
    {!unique && <p role="alert">Repeated scope parameters require a new selection.</p>}
    <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
      {scopeKeys.map(key => <label key={key} className="text-xs font-semibold">{scopeLabels[key]}
        <Input value={scope[key]} list={key === "fundAccountId" ? listId : undefined}
          onChange={event => set(key, event.target.value.trim())} />
      </label>)}
      <datalist id={listId}>{structure.accounts.filter(account =>
        (!scope.entityId || scope.entityId === account.entityId) && (!scope.fundProfileId || scope.fundProfileId === account.fundId))
        .map(account => <option key={account.id} value={account.id}>{account.label}</option>)}</datalist>
    </div>
    {scopeKeys.every(key => scope[key]) ? <Link className="font-semibold underline" to={statementPath(scope, undefined, search)}
      onClick={() => setEditing(false)}>Load statement scope</Link> : <p className="text-muted-foreground">All five identifiers are required.</p>}
  </div>;
  return <div className="space-y-3 text-sm">
    <details><summary className="cursor-pointer break-all">Account {scope.fundAccountId} · Period {scope.periodId}</summary>
      <dl className="grid gap-2 py-2 sm:grid-cols-2 xl:grid-cols-3">
        {scopeKeys.map(key => <div key={key}><dt className="text-muted-foreground">{scopeLabels[key]}</dt>
          <dd className="break-all font-mono text-xs">{scope[key]}</dd></div>)}
      </dl>
      <Button type="button" variant="outline" size="sm" onClick={() => setEditing(true)}>Change scope</Button>
    </details>
    <ScopedActivity scope={scope} />
  </div>;
}

function ScopedActivity({ scope }: { scope: StatementScope }) {
  const { search } = useLocation();
  const [view, setView] = useState<"Activity" | "Rules" | "History">("Activity");
  const [workspace, setWorkspace] = useState<StatementWorkspace | null>(null);
  const [receipt, setReceipt] = useState<AccountingReceipt | null>(null);
  const [preview, setPreview] = useState<AccountingSimulation | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [retry, setRetry] = useState<AccountingCommand | null>(null);
  const [rationale, setRationale] = useState("");
  const [evidence, setEvidence] = useState("");
  const active = useRef<AbortController | null>(null);

  const run = useCallback(async (work: (signal: AbortSignal) => Promise<void>) => {
    if (active.current) return;
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setFailure(null);
    try {
      await work(controller.signal);
    } catch (error) {
      if (!controller.signal.aborted) setFailure(error instanceof Error ? error.message : "The server did not return a complete result.");
    } finally {
      if (active.current === controller) {
        setBusy(false);
        active.current = null;
      }
    }
  }, []);

  const load = useCallback(async (signal: AbortSignal) => {
    const data = await getStatementAccounting(scope, signal);
    if (signal.aborted) return;
    if (!sameScope(data.scope, scope) || !Array.isArray(data.rows)) throw new Error("The result did not match the requested scope.");
    setWorkspace(data);
    setRetry(null);
    setPreview(null);
  }, [scope]);
  const refresh = useCallback(() => {
    setWorkspace(null);
    setPreview(null);
    void run(load);
  }, [load, run]);
  useEffect(() => {
    refresh();
    return () => {
      active.current?.abort();
      active.current = null;
    };
  }, [refresh]);

  const submit = (command: AccountingCommand) => void run(async signal => {
    setRetry(command);
    setReceipt(null);
    setPreview(null);
    const result = await executeStatementAccounting(command, signal);
    if (signal.aborted) return;
    if (result.commandId !== command.commandId) throw new Error("The server returned a different command identity.");
    setReceipt(result);
    setRetry(null);
    setRationale("");
    setEvidence("");
    setWorkspace(null);
    await load(signal);
  });
  const simulate = (input: SimulationInput) => void run(async signal => {
    setPreview(null);
    const result = await simulateStatementAccounting(scope, input, signal);
    if (signal.aborted) return;
    if (result.version !== workspace?.version) throw new Error("The classification version changed. Refresh before continuing.");
    setPreview(result);
  });
  const canEdit = workspace?.canManage && workspace.open;
  const disabledReason = !canEdit ? "Read-only scope" : busy ? "A request is in progress" : retry ? "Retry the same command or refresh"
    : !rationale.trim() || !evidence.trim() ? "Supply a rationale and supporting evidence" : undefined;
  const actions: StatementActions | null = workspace && {
    workspace, busy, disabledReason, preview, simulate, clearPreview: () => setPreview(null),
    execute: intent => {
      if (disabledReason || !workspace) return;
      submit({ ...intent, scope, rationale: rationale.trim(), evidenceId: evidence.trim(),
        commandId: crypto.randomUUID(), expectedVersion: workspace.version });
    }
  };
  return <>
    <div className="flex flex-wrap items-center gap-2">
      {workspace && <>
        <strong>{workspace.period} · {workspace.currency}</strong>
        <Badge variant={workspace.open ? "outline" : "warning"}>{workspace.open ? "Open" : "Closed"}</Badge>
        <span className="text-muted-foreground">Primary book · {workspace.policyId} v{workspace.policyVersion} · Revision {workspace.version}</span>
      </>}
      <Button type="button" size="sm" variant="outline" disabled={busy} onClick={refresh}>Refresh evidence</Button>
      {busy && <span role="status">Checking retained evidence…</span>}
    </div>
    {failure && <div role="alert" className="space-y-1 text-danger">
      <p>{failure}</p>
      {retry && <><p>Refresh to check the retained result or retry with the original inputs and command ID.</p>
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => submit(retry)}>Retry same command</Button></>}
    </div>}
    {receipt && <div role="status" className="space-y-1 rounded border border-border p-2">
      <strong>{receipt.replayed ? "Retained decision" : "Command processed"} · Revision {receipt.version}</strong>
      {receipt.outcomes.map(item => <p key={item.economicId} className="break-words">
        <span className="font-mono">{item.economicId.slice(0, 10)}</span> · {item.status} · {item.message}{" "}
        {item.journalEntryId && item.status !== "Reserved" && <Link className="underline" to={statementPath(scope, item.journalEntryId, search)}>Open workbench</Link>}
      </p>)}
    </div>}
    {workspace && actions && <>
      <p>Coverage includes accepted batches and accounting activity CSVs. {workspace.includesLegacy ?
        "Legacy imports are enrolled for this period." : workspace.unenrolledFiles + " other retained imports are outside classification."}</p>
      {workspace.singlePerson && <p className="text-muted-foreground">One person may prepare and approve this book&apos;s work. Each such approval is labeled self-attested, not independently reviewed.</p>}
      {workspace.coverageIssues.map(issue => <p role="alert" key={issue} className="break-words text-danger">{issue}</p>)}
      <div className="flex flex-wrap gap-2" role="group" aria-label="Statement classification views">
        {(["Activity", "Rules", "History"] as const).map(label => <Button key={label} type="button" size="sm" variant="outline"
          disabled={busy} aria-pressed={label === view} onClick={() => { setPreview(null); setView(label); }}>{label}</Button>)}
      </div>
      {!canEdit && <p className="text-muted-foreground">{workspace.open ? "Read-only access" : "Period closed"} · Replay and evidence remain available.</p>}
      {canEdit && view !== "History" && <div className="grid gap-3 md:grid-cols-2">
        <label className="text-xs font-semibold">Decision rationale<Input value={rationale} maxLength={512} disabled={busy}
          onChange={event => setRationale(event.target.value)} /></label>
        <label className="text-xs font-semibold">Supporting evidence ID<Input value={evidence} maxLength={512} disabled={busy}
          onChange={event => setEvidence(event.target.value)} /></label>
      </div>}
      <fieldset disabled={busy} className="min-w-0 space-y-3">
        {view === "Activity" && <ActivityReview {...actions} />}
        {view === "Rules" && <RuleEditor {...actions} />}
        {view === "History" && <StatementAudit workspace={workspace} />}
      </fieldset>
    </>}
  </>;
}
