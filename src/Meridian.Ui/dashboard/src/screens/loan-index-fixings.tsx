/**
 * Loan index fixings against their publisher, for Portfolio → Loan book.
 *
 * A scheduled floating-rate reset reads the fixing store and fails closed when the fixing is
 * missing. This section reads a publisher (for example the New York Fed for SOFR) for a window,
 * shows each date beside what is recorded, and records the dates the operator ticks. Unrecorded
 * dates are offered for recording; a differing recorded fixing is replaced only when its own box is
 * ticked; a date the publisher did not fix is never filled. The server re-reads the publisher when
 * recording, so the value written is never the one shown in the browser.
 */

import { useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { formatDecimal, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import {
  getPublishedIndexFixingReview,
  listReferenceRateSources,
  recordPublishedIndexFixings
} from "@/lib/api/reference-rates.api";
import type {
  PublishedIndexFixingReview,
  PublishedIndexFixingRow,
  RecordPublishedIndexFixingsResult,
  ReferenceRateSource
} from "@/types/reference-rates.types";

const statusLabel: Record<PublishedIndexFixingRow["status"], string> = {
  NotRecorded: "Published, not yet recorded",
  Agrees: "Agrees",
  Differs: "Differs",
  RecordedNotPublished: "Recorded, not published",
  PublishedAmbiguous: "Publisher ambiguous"
};

function isoDate(date: Date): string {
  return date.toISOString().slice(0, 10);
}

function percent(fraction: number | null): string {
  return formatRatioAsPercent(fraction, { minimumFractionDigits: 4, maximumFractionDigits: 4 });
}

function failure(reason: unknown): string {
  return reason instanceof Error ? reason.message : "Request failed.";
}

/** Dates selected by default: every unrecorded date. Differing dates must be ticked deliberately. */
export function defaultFixingSelection(review: PublishedIndexFixingReview | null): Set<string> {
  return new Set((review?.rows ?? []).filter((row) => row.status === "NotRecorded").map((row) => row.observationDate));
}

const selectable = (row: PublishedIndexFixingRow) => row.status === "NotRecorded" || row.status === "Differs";

type ToggleFixing = (date: string, checked: boolean) => void;
type FixingColumn = DenseDataTableColumn<PublishedIndexFixingRow>;

function fixingColumns(selected: Set<string>, toggle: ToggleFixing): FixingColumn[] {
  return [
    {
      id: "record",
      label: "Record",
      render: (row) => selectable(row) ? (
        <Checkbox
          checked={selected.has(row.observationDate)}
          onCheckedChange={(checked) => toggle(row.observationDate, checked)}
          label={row.status === "Differs" ? `Replace the recorded fixing for ${row.observationDate}` : `Record ${row.observationDate}`}
        />
      ) : null
    },
    { id: "date", label: "Date", render: (row) => <span className="font-mono">{row.observationDate}</span> },
    {
      id: "status",
      label: "Status",
      render: (row) => <span>{statusLabel[row.status]}{row.publishedNote ? <span className="block text-xs text-warning">{row.publishedNote}</span> : null}</span>
    },
    {
      id: "published",
      label: "Published",
      align: "right",
      render: (row) => <span className="font-mono tabular-nums">{row.publishedOriginalValue === null ? "Not published" : `${row.publishedOriginalValue} ${row.publishedUnit ?? ""}`.trim()}</span>
    },
    {
      id: "recorded",
      label: "Recorded",
      align: "right",
      render: (row) => <span className="font-mono tabular-nums">{row.recordedRateFraction === null ? "Nothing recorded" : `${percent(row.recordedRateFraction)} (rev ${row.recordedRevision})`}</span>
    },
    {
      id: "difference",
      label: "Difference",
      align: "right",
      render: (row) => <span className="font-mono tabular-nums">{row.differenceBasisPoints === null ? VALUE_STATE_LABELS.notApplicable : `${formatDecimal(row.differenceBasisPoints, 2)} bp`}</span>
    },
    {
      id: "source",
      label: "Recorded from",
      render: (row) => <span className="text-xs text-muted-foreground">{row.recordedSourceRef ?? ""}{row.recordedBy ? ` · ${row.recordedBy}` : ""}</span>
    }
  ];
}

export function LoanIndexFixingSection({ defaultIndex = "SOFR" }: { defaultIndex?: string }) {
  const [sources, setSources] = useState<ReferenceRateSource[] | null>(null);
  const [sourceError, setSourceError] = useState<string | null>(null);
  const [index, setIndex] = useState(defaultIndex);
  const [provider, setProvider] = useState("");
  const [series, setSeries] = useState("");
  const [from, setFrom] = useState(() => isoDate(new Date(Date.now() - 30 * 86_400_000)));
  const [to, setTo] = useState(() => isoDate(new Date()));
  const [review, setReview] = useState<PublishedIndexFixingReview | null>(null);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<RecordPublishedIndexFixingsResult | null>(null);
  const pending = useRef<AbortController | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    listReferenceRateSources({ signal: controller.signal })
      .then((all) => {
        if (controller.signal.aborted) return;
        const rateSources = all.filter((source) => source.kind === "InterestRateFixings");
        setSources(rateSources);
        setProvider((current) => current || (rateSources.find((source) => !source.requiresCredential) ?? rateSources[0])?.name || "");
      })
      .catch((reason) => {
        if (!controller.signal.aborted) setSourceError(failure(reason));
      });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, []);

  const source = useMemo(() => sources?.find((candidate) => candidate.name === provider) ?? null, [sources, provider]);

  async function load(event?: FormEvent) {
    event?.preventDefault();
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const next = await getPublishedIndexFixingReview({ index: index.trim(), provider, series: series || undefined, from, to }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setReview(next);
      setSelected(defaultFixingSelection(next));
    } catch (reason) {
      // A publisher that could not be read is not a window with no fixings.
      if (!controller.signal.aborted) {
        setReview(null);
        setError(failure(reason));
      }
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  async function record() {
    if (!review) return;
    const rows = review.rows.filter((row) => selected.has(row.observationDate));
    const dates = rows.filter((row) => row.status === "NotRecorded").map((row) => row.observationDate);
    const supersedeDates = rows.filter((row) => row.status === "Differs").map((row) => row.observationDate);
    if (dates.length + supersedeDates.length === 0) return;
    setBusy(true);
    setError(null);
    try {
      const outcome = await recordPublishedIndexFixings({
        indexName: review.indexName,
        provider: review.provider,
        seriesId: review.seriesDiffersFromIndexName ? review.seriesId : null,
        dates,
        supersedeDates
      });
      setResult(outcome);
      const refreshed = await getPublishedIndexFixingReview({ index: review.indexName, provider: review.provider, series: series || undefined, from: review.from, to: review.to });
      setReview(refreshed);
      setSelected(defaultFixingSelection(refreshed));
    } catch (reason) {
      setError(failure(reason));
    } finally {
      setBusy(false);
    }
  }

  const toggle = (date: string, checked: boolean) =>
    setSelected((current) => {
      const next = new Set(current);
      if (checked) next.add(date); else next.delete(date);
      return next;
    });
  const selectedCount = review?.rows.filter((row) => selectable(row) && selected.has(row.observationDate)).length ?? 0;

  return (
    <section className="mt-6 grid gap-3" aria-label="Index fixings against the publisher">
      <div>
        <h3 className="text-sm font-semibold text-foreground">Index fixings against the publisher</h3>
        <p className="text-xs text-muted-foreground">
          Scheduled rate resets use the recorded fixing for their observation date and stop when it is missing. Compare what is recorded with the publisher and record the dates you choose.
          The publisher is read only when you ask.
        </p>
      </div>
      {sourceError ? <StatusBanner tone="danger" role="alert" title="Rate sources could not be listed" detail={sourceError} /> : null}
      {sources && sources.length === 0 ? <p className="text-sm text-muted-foreground">No interest-rate fixing source is connected.</p> : null}
      <form className="grid gap-2 sm:grid-cols-6" onSubmit={(event) => void load(event)}>
        <label className="grid gap-1 text-xs font-medium text-muted-foreground">Loan index
          <Input value={index} onChange={(event) => setIndex(event.target.value.toUpperCase())} aria-label="Loan index" required />
        </label>
        <label className="grid gap-1 text-xs font-medium text-muted-foreground">Publisher
          <Select value={provider} aria-label="Publisher" onChange={(event) => { setProvider(event.target.value); setSeries(""); }}>
            {(sources ?? []).map((candidate) => <option key={candidate.name} value={candidate.name}>{candidate.displayName}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-xs font-medium text-muted-foreground">Publisher series
          <Select value={series} aria-label="Publisher series" onChange={(event) => setSeries(event.target.value)}>
            <option value="">Same name as the loan index</option>
            {(source?.series ?? []).map((item) => <option key={item.seriesId} value={item.seriesId}>{item.seriesId} · {item.description}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-xs font-medium text-muted-foreground">From
          <Input type="date" value={from} onChange={(event) => setFrom(event.target.value)} aria-label="From" required />
        </label>
        <label className="grid gap-1 text-xs font-medium text-muted-foreground">To
          <Input type="date" value={to} onChange={(event) => setTo(event.target.value)} aria-label="To" required />
        </label>
        <div className="flex items-end">
          <Button type="submit" disabled={busy || !provider || !index.trim()} disabledReason="Choose a publisher and a loan index.">Compare with publisher</Button>
        </div>
      </form>
      {error ? <StatusBanner tone="danger" role="alert" title="The comparison could not be completed" detail={`${error} Nothing was recorded.`} /> : null}
      {result ? (
        <StatusBanner
          tone={result.writtenCount > 0 ? "success" : "info"}
          role="status"
          title={`${result.writtenCount} fixing${result.writtenCount === 1 ? "" : "s"} recorded`}
          detail={result.outcomes.filter((outcome) => outcome.outcome !== "Recorded" && outcome.outcome !== "Superseded")
            .map((outcome) => `${outcome.observationDate}: ${outcome.message}`).join(" ") || "Every selected date was recorded from the publisher."}
        />
      ) : null}
      {review ? (
        <>
          <p className="text-xs text-muted-foreground" role="status">
            {review.provider} {review.seriesId} against recorded {review.indexName}, {review.from} to {review.to}: {review.notRecordedCount} not recorded, {review.agreesCount} agree, {review.differsCount} differ, {review.recordedNotPublishedCount} recorded but not published.
          </p>
          {review.notes.map((note) => <p key={note} className="text-xs text-muted-foreground">{note}</p>)}
          <DenseDataTable
            columns={fixingColumns(selected, toggle)}
            rows={review.rows}
            getRowId={(row) => row.observationDate}
            getRowAriaLabel={(row) => `${row.observationDate} ${statusLabel[row.status]}`}
            emptyText="Neither the publisher nor the fixing store has a fixing in this window."
            ariaLabel="Published and recorded fixings"
          />
          <div>
            <Button type="button" disabled={busy || selectedCount === 0} disabledReason="Tick the dates to record." onClick={() => void record()}>
              Record {selectedCount} selected fixing{selectedCount === 1 ? "" : "s"} from the publisher
            </Button>
          </div>
        </>
      ) : null}
    </section>
  );
}
