import { useEffect, useMemo, useState } from "react";
import { Link } from "react-router-dom";
import { AsOfText } from "@/components/ui/as-of-text";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { describeApiError } from "@/lib/api-errors";
import { getSecurityRevisionUsage, type SecurityRevisionUsage, type SecurityRevisionUsageItem } from "@/lib/api/security-revision-usage.api";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { evidenceWorkbenchPath } from "@/lib/workspace";

/** "certified-report" → "Certified report". */
function kindLabel(kind: string): string {
  const words = kind.replace(/([a-z0-9])([A-Z])/g, "$1 $2").replace(/[-_]/g, " ").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/**
 * The screen that shows a record, or null when there is none. The item's own `route` is an API route,
 * so it is never used as a link.
 */
function recordHref(item: SecurityRevisionUsageItem): string | null {
  // A certified report's id is "{reportId}:{version}"; the evidence workbench opens a report pack by its report id.
  return item.kind === "certified-report" ? evidenceWorkbenchPath("report-pack", item.id.split(":")[0]) : null;
}

const columns: DenseDataTableColumn<SecurityRevisionUsageItem>[] = [
  { id: "kind", label: "Record", render: (item) => kindLabel(item.kind) },
  { id: "label", label: "Name", rowHeader: true, render: (item) => {
    const href = recordHref(item);
    return href ? <Link className="text-primary underline" to={href}>{item.label}</Link> : item.label;
  } },
  { id: "asOf", label: "As of", render: (item) => (item.asOf ? <AsOfText value={item.asOf} /> : VALUE_STATE_LABELS.unavailable) },
  { id: "status", label: "Status", render: (item) => item.status ?? VALUE_STATE_LABELS.unavailable },
  { id: "journal", label: "Journal entry", render: (item) => (item.journalEntryId ? <span className="font-mono text-xs">{item.journalEntryId}</span> : "None") }
];

export interface SecurityRevisionUsagePanelProps {
  securityId: string;
  /** Recently recorded versions to choose from. The highest is the current one; older ones may be missing. */
  versions: readonly number[];
  load?: typeof getSecurityRevisionUsage;
}

type State =
  | { status: "idle" }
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
  const [state, setState] = useState<State>({ status: "idle" });

  useEffect(() => {
    if (version === null) {
      setState({ status: "idle" });
      return;
    }
    const controller = new AbortController();
    setState({ status: "loading" });
    load(securityId, version, controller.signal)
      .then((usage) => { if (!controller.signal.aborted) setState({ status: "ready", usage }); })
      .catch((error) => {
        if (!controller.signal.aborted) {
          setState({ status: "error", message: describeApiError(error, "The records that used this revision could not be read.").summary });
        }
      });
    return () => controller.abort();
  }, [load, securityId, version]);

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
          <Input className="h-9 w-40 text-sm" type="number" min={1} max={latest} step={1} aria-label="Other version" placeholder={`1 to ${latest}`}
            value={entered} onChange={(event) => setEntered(event.target.value)} />
          <Button type="submit" variant="outline" size="sm" disabled={enteredVersion === null}>Show version</Button>
        </form>
      ) : null}
      {state.status === "idle" ? <p className="text-muted-foreground">Choose a version to list the results that were calculated from it.</p> : null}
      {state.status === "loading" ? <p role="status">Finding records that used version {version}…</p> : null}
      {state.status === "error" ? <p role="alert" className="text-danger">{state.message}</p> : null}
      {state.status === "ready" ? <Usage usage={state.usage} /> : null}
    </section>
  );
}

function Usage({ usage }: { usage: SecurityRevisionUsage }) {
  return (
    <>
      <p>
        {usage.truncated
          ? `The first ${pluralizeCount(usage.items.length, "record")} that used version ${usage.version}. There are more.`
          : `${pluralizeCount(usage.items.length, "traced record")} used version ${usage.version}.`}
      </p>
      <DenseDataTable
        columns={columns}
        rows={usage.items}
        getRowId={(item) => `${item.kind}:${item.id}`}
        ariaLabel={`Records that used version ${usage.version}`}
        emptyText="No traced record used this version."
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
