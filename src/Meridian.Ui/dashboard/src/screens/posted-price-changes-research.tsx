/** Retained research that used one changed price. Its effect stays unknown until someone runs it again. */
import { useCallback, useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import { reproduceStrategyBuilderEvidence } from "@/lib/api/strategy-builder.api";
import { getResearchUsingPrice, type PostedPriceChange, type ResearchUsingPrice, type ResearchUsingPriceReport } from "@/lib/api/posted-price-changes.api";
import { formatTimestamp } from "@/lib/format";
import { FailureBanner, type PageLoad } from "@/screens/ledger-book-picker";
import { describePriceChangeError, researchDates, researchHref } from "@/screens/posted-price-changes.view-model";
import { describeCheck } from "@/screens/strategy-builder-evidence.view-model";

const READ_PERMISSION = "Reading research needs View strategies.";
const KIND_LABELS: Record<string, string> = {
  Backtest: "Backtest", WalkForward: "Walk-forward study", CostSensitivity: "Cost study", Sweep: "Parameter sweep", SourceAgreement: "Data source study"
};

type Rerun = { state: "running" } | { state: "done"; view: NonNullable<ReturnType<typeof describeCheck>> } | { state: "failed"; detail: string };

/** The parent remounts this when the selected change changes. */
export function ResearchUsingPricePanel({ change }: { change: PostedPriceChange }) {
  const [load, setLoad] = useState<PageLoad<ResearchUsingPriceReport>>({ state: "loading" });
  const [reruns, setReruns] = useState<Record<string, Rerun>>({});
  const request = useRef<AbortController | null>(null);

  const read = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const data = await getResearchUsingPrice(change.symbol, researchDates(change), { signal: controller.signal });
      if (!controller.signal.aborted) setLoad({ state: "ready", data });
    } catch (error) {
      if (!controller.signal.aborted) setLoad({ state: "error", error: describePriceChangeError(error, "Could not find the research that used this price", READ_PERMISSION) });
    }
  }, [change]);
  useEffect(() => {
    void read();
    return () => request.current?.abort();
  }, [read]);

  const runAgain = async (item: ResearchUsingPrice) => {
    const set = (rerun: Rerun) => setReruns((current) => ({ ...current, [item.id]: rerun }));
    set({ state: "running" });
    try {
      const result = await reproduceStrategyBuilderEvidence(item.definitionId!, item.evidenceId!);
      const view = describeCheck(result.check);
      set(view ? { state: "done", view } : { state: "failed", detail: result.error ?? "It was not run again." });
    } catch (error) {
      set({ state: "failed", detail: describePriceChangeError(error, "", "Running research again needs Manage strategies.").detail });
    }
  };

  const columns: DenseDataTableColumn<ResearchUsingPrice>[] = [
    { id: "name", label: "Research", rowHeader: true, render: (item) => {
      const href = researchHref(item);
      return <>{href ? <Link className="underline" to={href}>{item.name}</Link> : item.name}
        <div className="text-xs text-muted-foreground">{KIND_LABELS[item.kind] ?? item.kind}</div></>;
    } },
    { id: "recorded", label: "Recorded", render: (item) => formatTimestamp(item.recordedAtUtc) },
    { id: "data", label: "Data used", render: (item) => <>
      {item.from && item.to ? `${item.from} to ${item.to}` : "Dates not recorded"}
      {item.finished ? null : <div className="text-xs text-muted-foreground">Not finished, so it may still use this price.</div>}
      {item.finished && !item.symbolRecorded ? <div className="text-xs text-muted-foreground">Its instruments were not recorded, so it may have used this price.</div> : null}
    </> },
    { id: "effect", label: "Effect", render: (item) => {
      const rerun = reruns[item.id];
      return <div aria-live="polite">{rerun?.state === "done" ? <>
        <StatusBadge status={rerun.view.status} label={rerun.view.label} />
        <div className="text-xs text-muted-foreground">{[rerun.view.figures, rerun.view.detail].filter(Boolean).join(" ")}</div>
      </> : <>Unknown until run again{rerun?.state === "failed" ? <div className="text-xs text-danger">{rerun.detail}</div> : null}</>}</div>;
    } },
    { id: "action", label: "", srLabel: "Action", render: (item) => item.canRunAgain ? (
      <Button size="sm" variant="outline" aria-label={`Run ${item.name}, recorded ${formatTimestamp(item.recordedAtUtc)}, again`} busy={reruns[item.id]?.state === "running"} busyLabel="Running…"
        onClick={() => void runAgain(item)}>Run again</Button>
    ) : null }
  ];

  return (
    <section aria-labelledby="price-research-heading" className="flex flex-col gap-3 border-t border-border pt-4">
      <h3 id="price-research-heading" className="text-sm font-semibold">Research that used this price</h3>
      {load.state === "loading" ? <StatusBanner role="status" tone="info" title="Looking for research" /> : null}
      {load.state === "error" ? <FailureBanner error={load.error} onRetry={() => { setLoad({ state: "loading" }); void read(); }} /> : null}
      {load.state === "ready" ? <>
        {load.data.isComplete ? null : <StatusBanner role="status" tone="warning" title="This list is incomplete" detail={load.data.problems.join(" ")} />}
        <DenseDataTable ariaLabel="Research that used this price" rows={load.data.research} getRowId={(item) => item.id} columns={columns}
          emptyText={load.data.isComplete ? "No kept backtest or study used this instrument on this date." : "None found so far, but some research could not be read."} />
      </> : null}
    </section>
  );
}
