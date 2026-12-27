import { formatTimestamp, formatUtcDate, VALUE_STATE_LABELS } from "@/lib/format";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useEffect, useId, useRef, useState } from "react";
import { getJson } from "@/lib/api/http-client";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";

type Result = {
  version: string;
  cutoff: string;
  documentId?: string;
  ownerVersion?: string;
  snapshot: { source: string; revision: number; policy: string; known: string; asOf: string;
    scope: { account: string; currency: string; instrumentRevision: string; family: string }; facts: string };
  lines: { label: string; value: string; unit: string; evidence: string }[];
};

const families = { F: "Lot reconciliation", E: "Preferred income", G: "Mortgage servicing",
  H: "Investor statement", K: "Available inventory" };

export function InvestmentReview({ account, inventoryOnly = false }: { account?: string | null; inventoryOnly?: boolean }) {
  const active = useRef<AbortController | null>(null);
  const [message, setMessage] = useState("");
  const [result, setResult] = useState<Result>();
  const [page, setPage] = useState(0);
  const [size, setSize] = useState(25);
  const [basis, setBasis] = useState("");
  const evidence = useId();
  const [address, setAddress] = useState("");
  useEffect(() => () => active.current?.abort(), []);
  function clear() {
    active.current?.abort();
    setMessage("");
    setResult(undefined);
    setPage(0);
    setBasis("");
  }
  async function load(form: HTMLFormElement) {
    clear();
    const controller = new AbortController();
    active.current = controller;
    const query = new URLSearchParams();
    new FormData(form).forEach((v, k) => query.set(k, String(v)));
    query.set("cutoff", query.get("cutoff") + "Z");
    setMessage("Reading evidence…");
    try {
      const path = "/api/workstation/investment-review?" + query;
      const data = await getJson<Result>(path, {
        signal: controller.signal, requireCompleteResponse: true, allowDevelopmentFallback: false
      });
      if (!data?.snapshot || !Array.isArray(data.lines)) throw new Error();
      if (!controller.signal.aborted) {
        setAddress(path);
        setResult(data);
        setMessage("");
      }
    } catch {
      if (!controller.signal.aborted) setMessage("Evidence unavailable. Check scope, source revisions and cutoff, then retry.");
    }
  }
  async function recheck(action: number | "export" | "evidence", filter?: string, pageSize?: number) {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setMessage("Checking evidence…");
    try {
      const fresh = await getJson<Result>(address, {
        signal: controller.signal, requireCompleteResponse: true, allowDevelopmentFallback: false
      });
      if (controller.signal.aborted) return;
      if (JSON.stringify(fresh) !== JSON.stringify(result)) throw new Error();
      setMessage("");
      if (typeof action === "number") {
        if (filter !== undefined) setBasis(filter);
        if (pageSize !== undefined) setSize(pageSize);
        setPage(action);
        return;
      }
      if (action === "evidence") {
        const detail = document.getElementById(evidence);
        detail?.setAttribute("open", "");
        detail?.focus();
        return;
      }
      const link = document.createElement("a");
      const resource = URL.createObjectURL(new Blob([JSON.stringify(fresh)], { type: "application/json" }));
      link.href = resource;
      link.download = "investment-review.json";
      link.click();
      setTimeout(() => URL.revokeObjectURL(resource), 1000);
      setMessage("");
    } catch {
      if (!controller.signal.aborted) {
        clear();
        setMessage("Evidence changed or access is unavailable. Refresh the review.");
      }
    }
  }
  const s = result?.snapshot;
  const amount = (label: string) => result?.lines.find(row => row.label === label)?.value ?? VALUE_STATE_LABELS.unavailable;
  const rows = result?.lines.filter(row => {
    if (basis === "maturity") return /balloon|principal total|payoff|appraisal|DSCR|LTV|modeled/i.test(row.label);
    if (basis === "due") return /^(Due|Overdue)/.test(row.label);
    if (["sale", "pledge", "cover"].includes(basis)) {
      if (row.label.includes(" blocks ")) return row.label.split(" blocks ")[1]?.includes(basis);
      if (/^(sale|pledge|cover) /.test(row.label)) return row.label.startsWith(basis + " ");
      return basis === "cover" || !["Additional calls", "Remainder"].includes(row.label);
    }
    if (basis === "cost") return !/fair|overlay|spread/i.test(row.label);
    if (basis === "fair") return !/cost unexplained|recorded cost/i.test(row.label);
    return !basis || row.unit !== basis;
  }) ?? [];
  return <details className="my-2 border-y border-border py-2 text-sm" onToggle={e => { if (!e.currentTarget.open) clear(); }}>
    <summary className="cursor-pointer font-medium">{inventoryOnly ? "Review available inventory" : "Review investment evidence"}</summary>
    <p className="my-2 text-muted-foreground">Read-only projection. No booking, reservation or permission to execute.</p>
    <form className="grid grid-cols-2 gap-2 lg:grid-cols-4" onChange={clear}
      onSubmit={e => { e.preventDefault(); void load(e.currentTarget); }}>
      <label>Review<Select name="family">{Object.entries(families).filter(([k]) => !inventoryOnly || k === "K")
        .map(([k, v]) => <option key={k} value={k}>{v}</option>)}</Select></label>
      <label>Entity<Input required name="entity" /></label>
      <label>Account<Input required readOnly={!!account} defaultValue={account ?? ""} name="account" /></label>
      <label>Instrument revision<Input required name="instrumentRevision" /></label>
      <label>Population ID<Input required name="population" /></label>
      <label>Currency<Input required pattern="[A-Z]{3}" name="currency" /></label>
      <label>As of<Input required type="date" name="asOf" /></label>
      <label>Known by (UTC)<Input required type="datetime-local" step="1" name="cutoff" /></label>
      <Button type="submit">Review evidence</Button>
      {message.includes("…") && <Button type="button" variant="outline" onClick={clear}>Cancel</Button>}
    </form>
    <p role="status">{message}</p>
    {result && s && <>
      <p className="my-2">{s.scope.account} · {s.scope.instrumentRevision} · {s.scope.currency} · {formatUtcDate(new Date(s.asOf))} · cutoff {formatTimestamp(result.cutoff)}</p>
      <p>{s.policy} · {result.version} · {s.source} r{s.revision} · observed {formatTimestamp(s.known)}</p>
      {result.ownerVersion && <p className="break-all text-xs text-muted-foreground">Source version {result.ownerVersion}
        {result.documentId && <> · Reviewed document {result.documentId}</>}</p>}
      {result.lines.filter(row => row.label === "Projection").map(row => <p key={row.label} role="status">
        {row.value}. Only retained source balances are available.</p>)}
      {s.scope.family === "F" && !basis && <DenseDataTable
        ariaLabel="Book comparison" emptyText="No comparable values"
        rows={["Closing", "Recorded", "Unexplained"].map(label => ({
          label, cost: amount(label === "Unexplained" ? "Cost unexplained" : label + " cost"),
          fair: amount(label === "Unexplained" ? "Fair unexplained" : label + " fair")
        }))}
        getRowId={row => row.label}
        columns={[
          { id: "measure", label: s.scope.currency, render: row => row.label },
          { id: "cost", label: "Amortized cost", numeric: true, render: row => row.cost },
          { id: "fair", label: "Fair value", numeric: true, render: row => row.fair }
        ]}
      />}
      {["K", "G", "H"].includes(s.scope.family) && <label>Show<Select value={basis}
        onChange={e => void recheck(0, e.target.value)}>
        <option value="">All lines</option>
        {s.scope.family === "G" && <option value="maturity">Maturity and covenants</option>}
        {s.scope.family === "H" && <option value="due">Due and overdue calls</option>}
        {s.scope.family === "K" && <><option value="sale">Sale</option><option value="pledge">Pledge</option>
          <option value="cover">Covered calls</option></>}
      </Select></label>}
      {s.scope.family === "F" && <label>Book basis<Select value={basis}
        onChange={e => void recheck(0, e.target.value)}>
        <option value="">Compare both books</option><option value="cost">Effective interest</option><option value="fair">Fair value overlay</option>
      </Select></label>}
      {result.lines.some(row => row.unit === "per share") && <label>Display basis<Select value={basis}
        onChange={e => void recheck(0, e.target.value)}>
        <option value="">Both</option><option value="per unit">Underlying shares</option><option value="per share">Depositary units</option>
      </Select></label>}
      <DenseDataTable
        ariaLabel="Investment evidence" emptyText="No lines for the selected basis"
        caption={rows.length + " lines including exceptions"}
        rows={rows.slice(page * size, (page + 1) * size).map((row, i) => ({ ...row, id: String(page * size + i) }))}
        getRowId={row => row.id}
        columns={[
          { id: "measure", label: "Measure", render: row => row.label },
          { id: "result", label: "Result", numeric: true, render: row => row.value },
          { id: "unit", label: "Unit", render: row => row.unit === "money" ? s.scope.currency : row.unit },
          { id: "source", label: "Evidence", render: row => <a href={"#" + evidence}
            onClick={event => { event.preventDefault(); void recheck("evidence"); }}>{row.evidence}</a> }
        ]}
      />
      {rows.length > 25 && <label>Lines per page<Select value={String(size)}
        onChange={e => void recheck(0, undefined, Number(e.target.value))}>
        <option value="25">25</option><option value="100">100</option>
      </Select></label>}
      {page > 0 && <Button type="button" onClick={() => void recheck(page - 1)}>Previous lines</Button>}
      {(page + 1) * size < rows.length && <Button type="button" onClick={() => void recheck(page + 1)}>Next lines</Button>}
      <details id={evidence} tabIndex={-1}><summary onClick={event => {
        if (!event.currentTarget.parentElement?.hasAttribute("open")) {
          event.preventDefault();
          void recheck("evidence");
        }
      }}>Selected evidence</summary><pre className="overflow-auto">{s.facts}</pre></details>
      <Button type="button" variant="outline" onClick={() => void recheck("export")}>Export full review</Button>
    </>}
  </details>;
}
