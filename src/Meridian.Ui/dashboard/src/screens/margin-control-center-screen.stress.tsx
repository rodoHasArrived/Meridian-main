import { CommonDeposits } from "@/screens/margin-control-center-screen.common-deposit";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { listMarginStressRuns, getMarginStressRun, runMarginStress, verifyMarginStressRun } from "@/lib/api";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import { parseProposals, ProposalEditor, ProposalResults, type ProposalAccountOption, type ProposalDraft } from "@/screens/margin-control-center-screen.stress-proposals";
import { DEFAULT_DRAFTS, draft, MAX_SCENARIOS, parseDrafts, restoreProposals, restoreScenarios, type ScenarioDraft } from "@/screens/margin-control-center-screen.stress-authoring";
import { StressResults, type ResultRow } from "@/screens/margin-control-center-screen.stress-results";
import { RetainedRuns } from "@/screens/margin-control-center-screen.stress-history";
import { RetainedScenarioComparison } from "@/screens/margin-control-center-screen.stress-comparison";
import { useFundAccountScopeSelection } from "@/lib/operating-scope/scope-picker-context";
import type { MarginStressRun, MarginStressRunSummary, MarginStressRunVerification } from "@/types";
import { useCallback, useEffect, useRef, useState } from "react";

export { parseDrafts, type ScenarioDraft } from "@/screens/margin-control-center-screen.stress-authoring";

/**
 * Hypothetical stress of the retained brokerage accounts shown above: price shocks, a modeled
 * maintenance requirement, financing at an assumed rate, and the uniform move and financing rate
 * at which modeled headroom reaches zero. Results are model output, never balances or broker
 * requirements, and nothing here can place an order or move cash.
 */
export function MarginStressPanel({ accounts = [] }: { accounts?: ProposalAccountOption[] }) {
  const scope = useFundAccountScopeSelection()?.scope;
  // Changing the operating context or visible account population discards frozen selections and
  // aborts every pending request. A refresh of the same accounts does not refresh a frozen baseline.
  const scopeKey = JSON.stringify([
    scope?.entityId, scope?.fundId, scope?.fundAccountId,
    accounts.map(({ providerId, accountId, currency }) => [providerId, accountId, currency]).sort()
  ]);
  return <ScopedMarginStressPanel key={scopeKey} accounts={accounts} />;
}

function ScopedMarginStressPanel({ accounts }: { accounts: ProposalAccountOption[] }) {
  const [drafts, setDrafts] = useState<ScenarioDraft[]>(DEFAULT_DRAFTS);
  const [proposalDrafts, setProposalDrafts] = useState<ProposalDraft[]>([]);
  const [retain, setRetain] = useState(false);
  const [note, setNote] = useState("");
  const [running, setRunning] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [run, setRun] = useState<MarginStressRun | null>(null);
  const [sourceRun, setSourceRun] = useState<MarginStressRun | null>(null);
  const [selected, setSelected] = useState<ResultRow | null>(null);
  const [runs, setRuns] = useState<MarginStressRunSummary[]>([]);
  const [runsError, setRunsError] = useState<string | null>(null);
  const [verification, setVerification] = useState<MarginStressRunVerification | null>(null);
  const pending = useRef<AbortController | null>(null);
  const pendingList = useRef<AbortController | null>(null);
  const pendingVerification = useRef<AbortController | null>(null);
  const editor = useRef<HTMLFormElement | null>(null);
  // The latest result request (run or open) and the latest verification win; older replies are dropped.
  const resultToken = useRef(0);
  const verifyToken = useRef(0);

  const loadRuns = useCallback(async () => {
    pendingList.current?.abort();
    const controller = new AbortController();
    pendingList.current = controller;
    try {
      const summaries = await listMarginStressRuns({ signal: controller.signal });
      if (controller.signal.aborted || pendingList.current !== controller) return;
      setRuns(summaries);
      setRunsError(null);
    } catch (reason) {
      if (!controller.signal.aborted && pendingList.current === controller) setRunsError(reason instanceof Error ? reason.message : "Retained stress runs could not be listed.");
    }
  }, []);

  useEffect(() => {
    void loadRuns();
    return () => {
      pending.current?.abort();
      pendingList.current?.abort();
      pendingVerification.current?.abort();
    };
  }, [loadRuns]);

  const parsed = parseDrafts(drafts);
  const parsedProposals = parseProposals(proposalDrafts);
  const inputErrors = [...parsed.errors, ...parsedProposals.errors];
  const proposalAccounts = sourceRun ? sourceRun.baselines.map((baseline) => ({
    providerId: baseline.providerId, accountId: baseline.accountId, currency: baseline.currency,
    symbols: [...new Set(baseline.positions.map((position) => position.symbol))]
  })) : accounts;

  const cancelPending = () => {
    pending.current?.abort();
    pendingVerification.current?.abort();
    resultToken.current++;
    verifyToken.current++;
    setRunning(false);
    setVerification(null);
    setError(null);
  };

  const revise = (retained: MarginStressRun) => {
    if (!retained.retained || retained.modelVersion !== "3") return;
    cancelPending();
    setSourceRun(retained);
    setDrafts(restoreScenarios(retained));
    setProposalDrafts(restoreProposals(retained));
    setNote(retained.note ?? "");
    setRetain(true);
    editor.current?.focus();
    editor.current?.scrollIntoView?.({ block: "start", behavior: "auto" });
  };

  const execute = async () => {
    if (inputErrors.length > 0) return;
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    const token = ++resultToken.current;
    verifyToken.current++;
    pendingVerification.current?.abort();
    setRunning(true);
    setError(null);
    setVerification(null);
    try {
      const result = await runMarginStress({
        scenarios: parsed.scenarios,
        retain,
        note: note.trim() || null,
        proposals: parsedProposals.proposals.length > 0 ? parsedProposals.proposals : null,
        ...(sourceRun ? { sourceRunId: sourceRun.runId } : {})
      }, { signal: controller.signal });
      if (controller.signal.aborted || token !== resultToken.current) return;
      setRun(result);
      setSelected(null);
      if (result.retained) void loadRuns();
    } catch (reason) {
      if (!controller.signal.aborted && token === resultToken.current) setError(reason instanceof Error ? reason.message : "The stress run failed.");
    } finally {
      if (!controller.signal.aborted && token === resultToken.current) setRunning(false);
    }
  };

  const openRun = async (runId: string) => {
    pending.current?.abort();
    pendingVerification.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setRunning(false);
    const token = ++resultToken.current;
    verifyToken.current++;
    setError(null);
    setVerification(null);
    try {
      const opened = await getMarginStressRun(runId, { signal: controller.signal });
      if (controller.signal.aborted || token !== resultToken.current) return;
      setRun(opened);
      setSelected(null);
    } catch (reason) {
      if (!controller.signal.aborted && token === resultToken.current) setError(reason instanceof Error ? reason.message : "The retained run could not be opened.");
    }
  };

  const verifyRun = async (runId: string) => {
    pendingVerification.current?.abort();
    const controller = new AbortController();
    pendingVerification.current = controller;
    const token = ++verifyToken.current;
    setError(null);
    setVerification(null);
    try {
      const result = await verifyMarginStressRun(runId, { signal: controller.signal });
      if (!controller.signal.aborted && token === verifyToken.current) setVerification(result);
    } catch (reason) {
      if (!controller.signal.aborted && token === verifyToken.current) setError(reason instanceof Error ? reason.message : "The retained run could not be verified.");
    }
  };

  const update = (key: number, patch: Partial<ScenarioDraft>) =>
    setDrafts((current) => current.map((item) => (item.key === key ? { ...item, ...patch } : item)));

  return (
    <Card aria-label="Margin stress scenarios">
      <CardHeader>
        <CardTitle>Stress scenarios (hypothetical)</CardTitle>
        <CardDescription>
          Apply price and financing shocks to account evidence, or revise assumptions on a saved run&apos;s frozen baseline.
          Results are Meridian model estimates, not balances or broker requirements, and nothing here places orders or moves cash.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        <section className="rounded-[2px] border border-border p-3 text-xs leading-5" aria-label="Scenario baseline">
          {sourceRun ? <>
            <p className="font-medium">Frozen baseline from run <span className="font-mono">{sourceRun.runId}</span></p>
            <p>All {sourceRun.baselines.length} account baseline(s) retained with this run will be reused. Current statement evidence is not refreshed for this execution.</p>
            <ul className="list-disc pl-5">{sourceRun.baselines.map((baseline) => <li key={JSON.stringify([baseline.providerId, baseline.accountId])}>
              {baseline.providerId} · {baseline.accountId} · {baseline.currency} · observed {formatDateTimeLabel(baseline.asOf)}
            </li>)}</ul>
            <Button type="button" size="sm" variant="outline" className="mt-2" onClick={() => { cancelPending(); setSourceRun(null); }}>Use latest account evidence</Button>
            <p className="mt-1 text-muted-foreground">Switching to latest evidence keeps the edited assumptions and proposals; the baseline may differ.</p>
          </> : <>
            <p className="font-medium">Latest account evidence</p>
            <p>Execution uses the latest retained statement for every authorized account. The shell&apos;s selected fund or account does not narrow this analysis. Open a saved run to revise its frozen baseline.</p>
          </>}
        </section>
        <form
          ref={editor}
          tabIndex={-1}
          className="flex flex-col gap-3"
          aria-label="Scenario definitions"
          onSubmit={(event) => {
            event.preventDefault();
            void execute();
          }}
        >
          {drafts.map((item, index) => (
            <fieldset key={item.key} className="grid gap-2 rounded-[2px] border border-border p-3 sm:grid-cols-2 xl:grid-cols-4" aria-label={`Scenario ${index + 1}`}>
              <Field label="Name" value={item.name} onChange={(name) => update(item.key, { name })} />
              <Field label="Price change %" value={item.priceChange} onChange={(priceChange) => update(item.key, { priceChange })} placeholder="-20" />
              <Field label="Symbol overrides" value={item.symbolShocks} onChange={(symbolShocks) => update(item.key, { symbolShocks })} placeholder="XYZ=-35, ABC=-10" />
              <Field label="Long maintenance %" value={item.longMaintenance} onChange={(longMaintenance) => update(item.key, { longMaintenance })} placeholder="Regime default" />
              <Field label="Short maintenance %" value={item.shortMaintenance} onChange={(shortMaintenance) => update(item.key, { shortMaintenance })} placeholder="Regime default" />
              <Field label="Base financing rate %" value={item.baseRate} onChange={(baseRate) => update(item.key, { baseRate })} placeholder="Not modeled" />
              <Field label="Stressed financing rate %" value={item.stressedRate} onChange={(stressedRate) => update(item.key, { stressedRate })} placeholder="Not modeled" />
              <Field label="Horizon days" value={item.horizonDays} onChange={(horizonDays) => update(item.key, { horizonDays })} />
              <label className="text-xs font-medium">
                Day count
                <Select
                  className="mt-1"
                  value={item.basis}
                  onChange={(event) => update(item.key, { basis: event.target.value === "365" ? "365" : "360" })}
                >
                  <option value="360">Actual/360</option>
                  <option value="365">Actual/365</option>
                </Select>
              </label>
              <div className="sm:col-span-2 xl:col-span-4">
                <Button type="button" size="sm" variant="outline" onClick={() => setDrafts((current) => current.filter((row) => row.key !== item.key))} disabled={drafts.length === 1} disabledReason="Keep at least one scenario.">
                  Remove scenario
                </Button>
              </div>
            </fieldset>
          ))}
          <ProposalEditor drafts={proposalDrafts} accounts={proposalAccounts} onChange={setProposalDrafts} />
          <div className="flex flex-wrap items-end gap-3">
            <Button type="button" size="sm" variant="outline" onClick={() => setDrafts((current) => [...current, draft({ name: `Scenario ${current.length + 1}` })])} disabled={drafts.length >= MAX_SCENARIOS} disabledReason={`At most ${MAX_SCENARIOS} scenarios compare in one run.`}>
              Add scenario
            </Button>
            <label className="flex items-center gap-2 text-xs font-medium">
              <input type="checkbox" checked={retain} onChange={(event) => setRetain(event.target.checked)} />
              Retain this run
            </label>
            <label className="min-w-0 flex-1 text-xs font-medium">
              Run note
              <Input className="mt-1" value={note} onChange={(event) => setNote(event.target.value)} placeholder="Optional; kept with a retained run" />
            </label>
            <Button type="submit" size="sm" disabled={inputErrors.length > 0} disabledReason="Fix the scenario and proposal inputs first." busy={running} busyLabel="Running…">
              Run scenarios
            </Button>
            {running ? <Button type="button" size="sm" variant="outline" onClick={() => { cancelPending(); void loadRuns(); }}>Cancel request</Button> : null}
          </div>
          {inputErrors.length > 0 ? (
            <ul className="list-disc pl-5 text-xs text-destructive" aria-label="Scenario input problems">
              {inputErrors.map((message) => <li key={message}>{message}</li>)}
            </ul>
          ) : null}
          {running ? <p className="text-xs text-muted-foreground" role="status">Running against the selected baseline. Cancelling stops this request; a run already retained can be reopened from history.</p> : null}
        </form>

        {error ? <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">{error}</div> : null}

        {run ? <>
          <StressResults run={run} selected={selected} onSelect={setSelected} />
          <div className="flex flex-wrap items-center gap-2 text-xs">
            <Button type="button" size="sm" variant="outline" onClick={() => revise(run)} disabled={!run.retained || run.modelVersion !== "3"} disabledReason="Frozen-baseline revisions require a retained run from current model v3.">Revise on this baseline</Button>
            <span className="text-muted-foreground">Restores this run&apos;s scenario assumptions, proposals and note into the editor. The retained result stays unchanged.</span>
          </div>
        </> : null}
        {run ? <CommonDeposits run={run} /> : null}
        {run ? <ProposalResults run={run} /> : null}

        <RetainedRuns runs={runs} error={runsError} verification={verification} onOpen={(id) => void openRun(id)} onVerify={(id) => void verifyRun(id)} onRefresh={() => void loadRuns()} />
        <RetainedScenarioComparison key={JSON.stringify([sourceRun?.runId, run?.runId])} runs={runs} referenceRun={sourceRun} candidateRun={run?.retained ? run : null} />
      </CardContent>
    </Card>
  );
}

function Field({ label, value, onChange, placeholder }: { label: string; value: string; onChange: (value: string) => void; placeholder?: string }) {
  return (
    <label className="text-xs font-medium">
      {label}
      <Input className="mt-1" value={value} onChange={(event) => onChange(event.target.value)} placeholder={placeholder} />
    </label>
  );
}
