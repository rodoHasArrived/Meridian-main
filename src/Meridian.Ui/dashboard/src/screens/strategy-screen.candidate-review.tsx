import { VALUE_STATE_LABELS } from "@/lib/format";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { runMoney } from "@/lib/strategy-performance";
import type { useStrategyRunLibraryViewModel } from "./strategy-screen.view-model";
import { strategyVersion, type useCandidatePackets } from "./strategy-screen.candidates";

type Props = {
  vm: ReturnType<typeof useStrategyRunLibraryViewModel>;
  packets: ReturnType<typeof useCandidatePackets>;
};

function versionFor({ vm, packets }: Props, id: string) {
  const diff = vm.runDiff;
  const version = strategyVersion(packets.get(id)) ?? (diff?.baseRunId === id ? diff.baseStrategyVersion
    : diff?.targetRunId === id ? diff.targetStrategyVersion : null);
  return version ? `Version ${version}` : "";
}

export function candidateName(props: Props, id: string) {
  const item = props.vm.comparisonSelection.find(run => run.id === id);
  return [item?.strategyName, id.slice(-8), versionFor(props, id)].filter(Boolean).join(" · ");
}

export function CandidateControls({ vm, packets, id }: Props & { id: string }) {
  const label = candidateName({ vm, packets }, id);
  const version = versionFor({ vm, packets }, id);
  return <>
    <span className="font-mono text-muted-foreground" title={id}>· {id.slice(-8)} {version}</span>
    {vm.unavailable.includes(id) ? <strong className="text-warning">{VALUE_STATE_LABELS.unavailable}</strong> : <>
      {vm.focus === id ? <strong className="text-primary">Focus</strong> :
        <Button size="sm" className="h-6 px-1" variant="ghost" aria-label={`Focus ${label}`} onClick={() => vm.focusRun(id)}>Set focus</Button>}
      {vm.baseline === id ? <span>Baseline</span> :
        <Button size="sm" className="h-6 px-1" variant="outline" aria-label={`Use as baseline ${label}`} disabled={!!vm.activeCommand}
          disabledReason={vm.activeCommand ? "Wait for the current command." : null} onClick={() => vm.setBaseline(id)}>Use as baseline</Button>}
    </>}
  </>;
}

export function ComparableBasis({ vm, packets }: Props) {
  const rows = vm.selectedIds.map(id => {
    const run = vm.runs.find(item => item.id === id);
    const packet = packets.get(id);
    const detail = packet?.run;
    const source = detail?.replayProvenance?.sourceMix ?? [];
    const curve = vm.comparisonCurves?.find(item => item.runId === id);
    const dates = curve?.points?.map(point => point.date).sort();
    const terms = detail?.executionAssumptions;
    const missing = packet === undefined ? "Loading…" : VALUE_STATE_LABELS.unavailable;
    const currency = curve?.initialEquityValue?.currency ?? detail?.summary.netPnlValue?.currency ?? run?.netPnlValue?.currency ?? packet?.continuity?.cashFlow?.currency;
    const assumptions = terms ?? detail?.biasDisclosure ?? run?.biasDisclosure;
    return {
      id,
      name: candidateName({ vm, packets }, id),
      dates: dates?.length ? `${dates[0]} – ${dates.at(-1)}` : run?.window ?? missing,
      instruments: [...new Set(source.map(item => item.symbol))].join(", ") || detail?.parameters?.symbols || missing,
      capital: curve?.initialEquityValue ? runMoney(curve.initialEquityValue, "InitialEquity").text : detail?.parameters?.initialCapital ?? (vm.comparisonCurvesLoading ? "Loading…" : missing),
      currency: currency ?? missing,
      coverage: source.map(item => `${item.symbol} · ${item.source} · ${item.bars} bars`).join(", ") || run?.dataset || missing,
      commission: terms ? [terms.commissionKind, terms.commissionScheduleId, terms.commissionScheduleVersion,
        `rate ${terms.commissionRate}, min ${terms.commissionMinimum}, max ${terms.commissionMaximum ?? "uncapped"}`].filter(Boolean).join(" · ") : missing,
      fills: assumptions ? [terms?.origin, terms?.executionModel, assumptions.fillTiming, assumptions.fillConservatism,
        terms && `${terms.slippageBasisPoints} bps slippage`].filter(Boolean).join(" · ") : missing
    };
  });
  return <section className="space-y-2">
    <h3 className="text-sm font-semibold">Comparable basis</h3>
    <DenseDataTable
      rows={rows}
      getRowId={row => row.id}
      ariaLabel="Retained assumptions by candidate"
      emptyText="No comparison candidates selected."
      columns={[
        { id: "name", label: "Run", render: row => row.name },
        { id: "dates", label: "Dates", render: row => row.dates },
        { id: "instruments", label: "Instruments", render: row => row.instruments },
        { id: "capital", label: "Initial capital", align: "right", render: row => row.capital },
        { id: "currency", label: "Currency", render: row => row.currency },
        { id: "coverage", label: "Source coverage", render: row => row.coverage },
        { id: "commission", label: "Commission", render: row => row.commission },
        { id: "fills", label: "Fill assumptions", render: row => row.fills }
      ]}
    />
  </section>;
}

export function CandidateDecision({ vm, packets, fund, onSelect }: Props & { fund?: string; onSelect: (ids: string[]) => void }) {
  const id = vm.focus;
  if (!id) return null;
  const run = vm.selectedRuns.find(item => item.id === id);
  const detail = packets.get(id)?.run;
  const eligible = run?.mode === "backtest" && run.status === "Completed";
  return <section className="space-y-2 border-t pt-3 text-xs">
    <h3 className="text-sm font-semibold">Candidate decision</h3>
    <strong>Focus · {candidateName({ vm, packets }, id)}</strong>
    <p className="break-all">Evidence · {detail?.evidenceLoop?.retainedEvidenceReferences.join(", ") || detail?.summary.auditReference || VALUE_STATE_LABELS.unavailable}</p>
    <p>Review rationale · {eligible ? "Completed backtest. Check the retained evidence and record your rationale during governed paper review." : "This candidate cannot enter paper review."}</p>
    {detail?.evidenceLoop?.operatorAcceptanceCriteria.length ? <p>Acceptance criteria · {detail.evidenceLoop.operatorAcceptanceCriteria.join(" · ")}</p> : null}
    <div className="flex flex-wrap items-center gap-2">
      {run && <Button size="sm" variant="outline" onClick={() => vm.openRunDetailById(id, fund)}>Inspect focus evidence</Button>}
      {eligible ? <Button size="sm" onClick={() => onSelect([id])}>Select only this candidate for paper review</Button>
        : <span>Paper review requires one completed backtest from the library.</span>}
    </div>
  </section>;
}
