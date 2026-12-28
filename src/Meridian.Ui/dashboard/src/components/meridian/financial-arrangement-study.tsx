import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { apiPostBlob, apiPostJson } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ArrangementCoverage, ArrangementFunding, FinancialArrangementObligationLadderRequest } from "@/types/financial-arrangement-obligations.types";
import type { FinancialArrangementRevisionHistory, FinancialArrangementRevisionHistoryRequest } from "@/types/financial-arrangement-revisions.types";
import { ArrangementCoverageResults } from "./arrangement-coverage-results";

type StudyRequest =
  | { history: FinancialArrangementRevisionHistoryRequest; funding?: ArrangementFunding[] }
  | { ladder: FinancialArrangementObligationLadderRequest; funding: ArrangementFunding[] };

interface Study {
  content: {
    history: FinancialArrangementRevisionHistory | null;
    coverage: ArrangementCoverage | null;
    request: StudyRequest;
    revisionVersion: string;
    coverageVersion: string;
  };
  contentHash: string;
}

// Rebuild from the submitted terms. A browser-parsed revision response may have rounded monetary values.
export async function calculateHistoryCoverage(history: FinancialArrangementRevisionHistoryRequest, funding: ArrangementFunding[], signal: AbortSignal) {
  const result = await apiPostJson<Study>(UI_API_ROUTES.FinancialArrangementStudyExport, { history, funding },
    { signal, allowDevelopmentFallback: false });
  if (!result.content.coverage?.isComplete) throw new Error("The selected revision has no complete coverage calculation.");
  return result.content.coverage;
}

export function SaveStudy({ request, label }: { request: StudyRequest; label: string }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  async function save() {
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setError("");
    try {
      const file = await apiPostBlob(UI_API_ROUTES.FinancialArrangementStudyExport, request,
        { signal: controller.signal, allowDevelopmentFallback: false });
      if (controller.signal.aborted) return;
      const link = document.createElement("a");
      link.href = URL.createObjectURL(file);
      link.download = "meridian-arrangement-study.json";
      link.click();
      setTimeout(() => URL.revokeObjectURL(link.href), 0);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The complete study could not be saved.").summary);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return (
    <div>
      <p className="text-muted-foreground">Saving recalculates with the installed calendars and pinned curves.
        {"history" in request && " The file includes every supplied revision, even those recorded after the selected date."}</p>
      <Button type="button" variant="outline" size="sm" disabled={busy} onClick={() => void save()}>{busy ? "Saving…" : label}</Button>
      {error && <p role="alert">{error}</p>}
    </div>
  );
}

export function ArrangementStudyReplay() {
  const [study, setStudy] = useState<Study | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  async function open(file: File) {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setStudy(null);
    setError("");
    setBusy(true);
    try {
      if (file.size > 4 * 1024 * 1024) { setError("Select a study no larger than 4 MiB."); return; }
      const packageJson = await file.text();
      if (controller.signal.aborted) return;
      const result = await apiPostJson<Study>(UI_API_ROUTES.FinancialArrangementStudyReplay, { packageJson },
        { signal: controller.signal, allowDevelopmentFallback: false });
      if (!controller.signal.aborted) setStudy(result);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The saved study could not be reproduced.").summary);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  const history = study?.content.history;
  const coverage = study?.content.coverage;
  return (
    <div className="grid min-w-0 gap-2 border-t border-border/60 pt-3">
      <label className="grid gap-1 font-medium">Replay a revision or funding study
        <Input type="file" accept=".json,application/json" onChange={(e) => {
          const file = e.currentTarget.files?.[0];
          e.currentTarget.value = "";
          if (file) void open(file);
        }} />
      </label>
      <p className="text-muted-foreground">Replay checks the saved assumptions and calculations. It leaves the current draft unchanged.</p>
      {busy && <p role="status">Recalculating from saved evidence…</p>}
      {error && <p role="alert">{error}</p>}
      {study && <p role="status">Study reproduced · hypothetical · source authenticity unverified</p>}
      {history && <div>
        <p className="font-medium">{history.termsInForce?.definition.name} · {history.asRecordedOn ?? "Latest recording"} · {study?.content.revisionVersion}</p>
        <ol>{history.revisions.map((r) => (
          <li key={r.revisionNumber}>{r.revisionId}{r.revisionNumber === history.revisionInForce ? " (in force)" : ""} · recorded {r.recordedOn}
            {r.effectiveDate && ` · effective ${r.effectiveDate}`} · {bondDecimalText(r.totals.totalPayments)} {r.definition.currency} {r.reason}</li>
        ))}</ol>
      </div>}
      {coverage && <>
        <p className="font-medium">Funding as of {coverage.ladder.asOfDate} · {study?.content.coverageVersion}</p>
        <p>{coverage.ladder.sources.map((s) => s.name).join(", ")}</p>
        <ArrangementCoverageResults result={coverage} />
      </>}
      {study && <p className="break-all font-mono text-muted-foreground">Study hash · {study.contentHash}</p>}
    </div>
  );
}
