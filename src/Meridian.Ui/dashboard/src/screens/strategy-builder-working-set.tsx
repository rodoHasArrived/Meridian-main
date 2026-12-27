// Data basis for a research backtest: the live data root, or a sealed research working set that the
// host re-verifies before the run reads it. A working-set run needs no provider or network connection
// and checks the requested files against a manifest; a live-data-root run may read different data later.
// The host is the only authority on whether a set can be read. The checks here only explain in
// advance why it would refuse.
import { useEffect, useId, useMemo, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { ApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import { getResearchWorkingSets } from "@/lib/api/research-working-sets.api";
import {
  describeCoverage,
  describeUsageRights,
  shortIdentity,
  sortWorkingSets,
  workingSetFitProblems
} from "@/screens/data-operations-research-working-sets.view-model";
import type { BacktestForm } from "@/screens/strategy-builder-screen.view-model";
import type { ResearchWorkingSetEvidence } from "@/types";
import type { ResearchWorkingSetSummary } from "@/types/research-working-sets.types";

export const LIVE_DATA_ROOT_NOTICE =
  "Reads market data as stored on the host when the run starts. Backfills, repairs and retention can change it, so a rerun later may read different data.";

type SetsState =
  | { kind: "loading" }
  | { kind: "ready"; sets: ResearchWorkingSetSummary[] }
  | { kind: "failed"; message: string };

export function WorkingSetBasisField({ form, error, symbols, onFormChange }: {
  form: BacktestForm;
  error?: string;
  /** Symbols of the definition in the editor. */
  symbols: readonly string[];
  onFormChange: (update: (form: BacktestForm) => BacktestForm) => void;
}) {
  const id = useId();
  const [state, setState] = useState<SetsState>({ kind: "loading" });

  useEffect(() => {
    const controller = new AbortController();
    getResearchWorkingSets({ signal: controller.signal })
      .then((listing) => setState({ kind: "ready", sets: sortWorkingSets(listing.workingSets).filter((set) => set.isActive) }))
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return;
        setState({ kind: "failed", message: listMessage(reason) });
      });
    return () => controller.abort();
  }, []);

  const sets = state.kind === "ready" ? state.sets : [];
  const selected = sets.find((set) => set.workingSetId === form.workingSetId) ?? null;
  const unlisted = form.workingSetId !== "" && selected === null && state.kind !== "loading";
  const problems = useMemo(
    () => (selected ? workingSetFitProblems(selected, symbols, form.from.trim(), form.to.trim()) : []),
    [selected, symbols, form.from, form.to]
  );
  const selectId = `${id}-working-set`;

  return (
    <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="strategy-builder-data-basis">
      <legend className="px-1 text-sm font-semibold text-foreground">Data basis</legend>
      <label htmlFor={selectId} className="mb-1 block text-xs font-medium text-muted-foreground">Market data the run reads</label>
      <Select id={selectId} value={form.workingSetId} error={Boolean(error) || unlisted}
        aria-describedby={`${selectId}-hint`}
        onChange={(event) => onFormChange((current) => ({ ...current, workingSetId: event.target.value }))}>
        <option value="">Live data root</option>
        {sets.map((set) => (
          <option key={set.workingSetId} value={set.workingSetId}>
            Working set: {set.name} ({set.from} to {set.to})
          </option>
        ))}
        {unlisted ? <option value={form.workingSetId}>{form.workingSetId} (not an active working set)</option> : null}
      </Select>
      <div id={`${selectId}-hint`} className="mt-1 space-y-1 text-xs leading-5 text-muted-foreground">
        {selected ? (
          <>
            <p>
              Sealed manifest <code className="font-mono" title={selected.datasetIdentity}>{shortIdentity(selected.datasetIdentity)}</code>:{" "}
              {selected.symbols.join(", ")}, {describeCoverage(selected).text}. The host checks the requested files against the manifest before the run and refuses it
              if they differ. No provider or network connection is needed.
            </p>
            <p>Usage rights: {describeUsageRights(selected.usageRights)}. Corporate actions, dividends and Security Master records are not part of the seal.</p>
          </>
        ) : (
          <p>{LIVE_DATA_ROOT_NOTICE}</p>
        )}
        {state.kind === "loading" ? <p>Loading working sets…</p> : null}
        {state.kind === "failed" ? <p className="text-warning">{state.message}</p> : null}
        {state.kind === "ready" && sets.length === 0 ? <p>No active working sets. Seal one in Data → Storage to check the data before a rerun.</p> : null}
      </div>
      {unlisted ? (
        <p className="mt-1 text-xs leading-5 text-danger">
          This working set is not active on this host (retired, removed, or the list could not be read). The host will refuse the run.
        </p>
      ) : null}
      {problems.length > 0 ? (
        <ul className="mt-1 list-disc space-y-0.5 pl-5 text-xs leading-5 text-warning" aria-label="Why the host would refuse this working set">
          {problems.map((problem) => <li key={problem}>{problem}</li>)}
        </ul>
      ) : null}
      {selected && (form.from !== selected.from || form.to !== selected.to) ? (
        <Button type="button" size="sm" variant="outline" className="mt-2"
          onClick={() => onFormChange((current) => ({ ...current, from: selected.from, to: selected.to }))}>
          Use the working set's dates
        </Button>
      ) : null}
      {error ? <p className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </fieldset>
  );
}

/** What the run read: a verified working set, or the live data root. */
export function BacktestDataBasis({ evidence }: { evidence: ResearchWorkingSetEvidence | null | undefined }) {
  if (!evidence) {
    return (
      <section aria-label="Data basis of this run" className="min-w-0 space-y-1" data-testid="strategy-builder-run-data-basis">
        <h4 className="text-sm font-semibold text-foreground">Data basis: live data root</h4>
        <p className="text-xs leading-5 text-muted-foreground">{LIVE_DATA_ROOT_NOTICE}</p>
      </section>
    );
  }
  return (
    <section aria-label="Data basis of this run" className="min-w-0 space-y-1" data-testid="strategy-builder-run-data-basis">
      <h4 className="text-sm font-semibold text-foreground">Data basis: working set {evidence.name}</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        <code className="font-mono">{evidence.workingSetId}</code> · dataset{" "}
        <code className="font-mono" title={evidence.datasetIdentity}>{shortIdentity(evidence.datasetIdentity)}</code> · sealed{" "}
        {formatTimestamp(new Date(evidence.sealedAtUtc))} · {evidence.partitionsVerified} partitions verified{" "}
        {formatTimestamp(new Date(evidence.verifiedAtUtc))} · usage rights {describeUsageRights(evidence.usageRights)}
      </p>
      {evidence.coverageGaps.length > 0 ? (
        <ul className="list-disc space-y-0.5 pl-5 text-xs leading-5 text-warning" aria-label="Coverage gaps">
          {evidence.coverageGaps.map((gap) => <li key={gap}>{gap}. Treat these days as missing data, not as days without trading.</li>)}
        </ul>
      ) : (
        <p className="text-xs leading-5 text-muted-foreground">Every weekday in the run has a sealed partition for every symbol.</p>
      )}
    </section>
  );
}

function listMessage(reason: unknown): string {
  if (reason instanceof ApiError && reason.status === 503) return "Working sets are not available on this host. Runs read the live data root.";
  if (reason instanceof ApiError && reason.status === 403) return "You cannot list working sets: it needs the View historical data, View strategies or Manage storage permission.";
  return `Working sets could not be listed: ${reason instanceof Error ? reason.message : "unknown error"}. Runs read the live data root.`;
}
