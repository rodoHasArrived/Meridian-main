import { useEffect, useMemo, useState } from "react";
import { AsOfText } from "@/components/ui/as-of-text";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { describeApiError } from "@/lib/api-errors";
import { getSecurityRevisionUsage, type SecurityRevisionUsage, type SecurityRevisionUsageItem } from "@/lib/api/security-revision-usage.api";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";

/** "certified-report" → "Certified report". */
function kindLabel(kind: string): string {
  const words = kind.replace(/([a-z0-9])([A-Z])/g, "$1 $2").replace(/[-_]/g, " ").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

function RecordReferences({ item }: { item: SecurityRevisionUsageItem }) {
  const posting = item.kind === "tax-lot" || item.kind === "journal-leg";
  if (posting || item.kind === "price-receipt" || item.kind === "position-valuation") {
    const title = posting ? "Posting references" : item.kind === "position-valuation" ? "Valuation references" : "Receipt ID";
    return (
      <details className="max-w-xs whitespace-normal">
        <summary className="cursor-pointer font-medium">{title}</summary>
        <dl className="mt-2 space-y-1 text-xs">
          <div>
            <dt>{item.kind === "position-valuation" ? "Calculation" : kindLabel(item.kind)}</dt>
            <dd className="break-all font-mono">{item.id}</dd>
          </div>
          {item.ledgerBookId && <div><dt>Ledger book</dt><dd className="break-all font-mono">{item.ledgerBookId}</dd></div>}
          {item.periodId && <div><dt>Accounting period</dt><dd className="break-all font-mono">{item.periodId}</dd></div>}
          {item.mutationBatchId && <div><dt>Posting batch</dt><dd className="break-all font-mono">{item.mutationBatchId}</dd></div>}
          {item.journalEntryId && <div><dt>Journal entry</dt><dd className="break-all font-mono">{item.journalEntryId}</dd></div>}
          {item.priceReceiptId && <div><dt>Price receipt</dt><dd className="break-all font-mono">{item.priceReceiptId}</dd></div>}
        </dl>
      </details>
    );
  }
  return item.journalEntryId ? <span className="break-all font-mono text-xs">Journal {item.journalEntryId}</span> : "None";
}

const columns: DenseDataTableColumn<SecurityRevisionUsageItem>[] = [
  { id: "kind", label: "Record", render: (item) => kindLabel(item.kind) },
  // Plain text: no screen opens any of these records by its id. A report's id is its workflow record's,
  // which neither the evidence workbench nor the run detail can look up.
  { id: "label", label: "Name", rowHeader: true, className: "align-top", render: (item) => item.label },
  { id: "asOf", label: "As of", render: (item) => (item.asOf ? <AsOfText value={item.asOf} /> : VALUE_STATE_LABELS.unavailable) },
  { id: "status", label: "Status", render: (item) => item.status ?? VALUE_STATE_LABELS.unavailable },
  { id: "references", label: "References", render: (item) => <RecordReferences item={item} /> }
];

export interface SecurityRevisionUsagePanelProps {
  securityId: string;
  /** Recently recorded versions to choose from. The highest is the current one; older ones may be missing. */
  versions: readonly number[];
  load?: typeof getSecurityRevisionUsage;
}

type State =
  | { status: "loading" }
  | { status: "ready"; usage: SecurityRevisionUsage }
  | { status: "error"; message: string };

/**
 * Which retained records used one revision of a security. The records that keep no version are always
 * listed beside the result, so a short list is not read as the full scope of a correction.
 */
export function SecurityRevisionUsagePanel({ securityId, versions, load = getSecurityRevisionUsage }: SecurityRevisionUsagePanelProps) {
  const ordered = useMemo(() => [...new Set(versions)].filter((version) => version > 0).sort((a, b) => b - a), [versions]);
  const [chosen, setChosen] = useState<{ securityId: string; version: number } | null>(null);
  const version = chosen?.securityId === securityId ? chosen.version : null;
  const [entered, setEntered] = useState("");
  const latest = ordered[0] ?? 0;
  const enteredVersion = /^\d+$/.test(entered) && Number(entered) >= 1 && Number(entered) <= latest ? Number(entered) : null;
  const listed = version === null || ordered.includes(version) ? ordered : [...ordered, version].sort((a, b) => b - a);
  return (
    <section className="space-y-3 rounded-md border border-border p-4 text-sm" aria-label="What used this revision">
      <div className="flex flex-wrap items-center gap-3">
        <h3 className="text-base font-semibold">What used this revision?</h3>
        <Select
          className="h-9 w-48 text-sm"
          aria-label="Revision"
          value={version === null ? "" : String(version)}
          disabled={ordered.length === 0}
          onChange={(event) => setChosen(event.target.value ? { securityId, version: Number(event.target.value) } : null)}
        >
          <option value="">{ordered.length === 0 ? "No recorded versions" : "Choose a version"}</option>
          {listed.map((item) => <option key={item} value={item}>Version {item}</option>)}
        </Select>
      </div>
      {ordered.length < latest ? (
        <form
          className="flex flex-wrap items-center gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            if (enteredVersion !== null) setChosen({ securityId, version: enteredVersion });
          }}
        >
          <p className="text-muted-foreground">The list shows {ordered.length} of {latest} versions.</p>
          <label className="flex items-center gap-2">
            Other version
            <Input className="h-9 min-w-28 text-sm" type="number" min={1} max={latest} step={1}
              value={entered} onChange={(event) => setEntered(event.target.value)} />
          </label>
          <Button type="submit" variant="outline" size="sm" disabled={enteredVersion === null}>Show version</Button>
        </form>
      ) : null}
      {version === null && <p className="text-muted-foreground">Choose a version to list the results that were calculated from it.</p>}
      <RevisionRecords securityId={securityId} version={version} load={load} />
    </section>
  );
}

/** Separate from the captured receipt. This live lookup can include later uses and other authorized funds. */
export function SecurityReviewedRevisionUsage({ securityId, version }: { securityId: string; version: number }) {
  const [open, setOpen] = useState(false);
  if (!Number.isSafeInteger(version) || version < 1) return null;
  return (
    <section aria-label="Current revision usage" className="min-w-0 space-y-3 rounded border border-border p-3 text-sm">
      <Button size="sm" variant="outline" type="button" aria-expanded={open} onClick={() => setOpen(!open)}>
        {open ? "Close usage" : "Find records that used version " + version}
      </Button>
      {open && (
        <p className="text-muted-foreground">
          This lookup covers your current access across funds and can include records added after the correction review.
          It leaves the retained receipt unchanged.
        </p>
      )}
      <RevisionRecords securityId={securityId} version={open ? version : null} load={getSecurityRevisionUsage} />
    </section>
  );
}

function RevisionRecords({ securityId, version, load }: {
  securityId: string;
  version: number | null;
  load: typeof getSecurityRevisionUsage;
}) {
  const [state, setState] = useState<State>({ status: "loading" });

  useEffect(() => {
    setState({ status: "loading" });
    if (version === null) return;
    const controller = new AbortController();
    load(securityId, version, controller.signal)
      .then((usage) => { if (!controller.signal.aborted) setState({ status: "ready", usage }); })
      .catch((error) => {
        if (!controller.signal.aborted) {
          setState({ status: "error", message: describeApiError(error, "The records that used this revision could not be read.").summary });
        }
      });
    return () => controller.abort();
  }, [load, securityId, version]);

  if (version === null) return null;
  return (
    <>
      {state.status === "loading" ? <p role="status">Finding records that used version {version}…</p> : null}
      {state.status === "error" ? <p role="alert" className="text-danger">{state.message}</p> : null}
      {state.status === "ready" && state.usage.version === version && state.usage.securityId.toLowerCase() === securityId.toLowerCase()
        ? <Usage usage={state.usage} /> : null}
    </>
  );
}

function Usage({ usage }: { usage: SecurityRevisionUsage }) {
  const valuations = usage.items.some(item => item.kind === "position-valuation");
  const lots = usage.items.some(item => item.kind === "tax-lot");
  const noMatches = usage.items.length === 0 && usage.untraced.length > 0;
  return (
    <>
      <p>
        {usage.truncated
          ? `The first ${pluralizeCount(usage.items.length, "record")} that used version ${usage.version}. There are more.`
          : noMatches
            ? `The financial impact of version ${usage.version} remains unknown. Review the gaps below.`
            : `${pluralizeCount(usage.items.length, "traced record")} used version ${usage.version}.`}
      </p>
      {(valuations || lots || usage.items.some(item => item.kind === "journal-leg")) && (
        <p className="text-muted-foreground">
          {valuations && "A price receipt can support several valuations. "}
          {lots && "A lot can appear at both acquisition and disposal. "}
          This list does not recalculate amounts or change posted entries.
        </p>
      )}
      <DenseDataTable
        columns={columns}
        rows={usage.items}
        getRowId={(item) => `${item.kind}:${item.id}:${item.mutationBatchId ?? ""}`}
        ariaLabel={`Records that used version ${usage.version}`}
        emptyText="This search found no matching records."
      />
      <section aria-label="Not traced">
        <h4 className="font-semibold">Not traced</h4>
        {usage.untraced.length === 0 ? (
          <p className="text-muted-foreground">The server reported no gaps for this version.</p>
        ) : (
          <ul className="mt-1 list-disc space-y-1 pl-5 text-muted-foreground">
            {usage.untraced.map((gap) => <li key={`${gap.kind}:${gap.reason}`}><span className="text-foreground">{kindLabel(gap.kind)}:</span> {gap.reason}</li>)}
          </ul>
        )}
      </section>
    </>
  );
}
