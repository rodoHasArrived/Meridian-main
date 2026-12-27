import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";

type Result = {
  version: string;
  cutoff: string;
  snapshot: { source: string; revision: number; policy: string; known: string; asOf: string;
    scope: { account: string; currency: string; instrumentRevision: string }; facts: unknown };
  lines: { label: string; value: string; unit: string; evidence: string }[];
};

const families = { F: "Lot reconciliation", E: "Preferred income", G: "Mortgage servicing",
  H: "Investor statement", K: "Available inventory" };

export function InvestmentReview({ account, inventoryOnly = false }: { account?: string | null; inventoryOnly?: boolean }) {
  const active = useRef<AbortController | null>(null);
  const [message, setMessage] = useState("");
  const [result, setResult] = useState<Result>();
  const [page, setPage] = useState(0);
  const [basis, setBasis] = useState("");
  const evidence = useId();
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
      const response = await fetch("/api/workstation/investment-review?" + query, {
        signal: controller.signal, cache: "no-store", method: "GET"
      });
      if (!response.ok) throw new Error();
      const data: Result = await response.json();
      if (!controller.signal.aborted) {
        setResult(data);
        setMessage("");
      }
    } catch {
      if (!controller.signal.aborted) setMessage("Evidence unavailable. Check scope, source revisions and cutoff, then retry.");
    }
  }
  const s = result?.snapshot;
  const rows = result?.lines.filter(row => !basis || row.unit !== basis) ?? [];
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
      <p className="my-2">{s.scope.account} · {s.scope.instrumentRevision} · {s.scope.currency} · {s.asOf} · cutoff {result.cutoff}</p>
      <p>{s.policy} · {result.version} · {s.source} r{s.revision} · observed {s.known}</p>
      {result.lines.some(row => row.unit === "per share") && <label>Display basis<Select value={basis}
        onChange={e => { setBasis(e.target.value); setPage(0); }}>
        <option value="">Both</option><option value="per unit">Underlying shares</option><option value="per share">Depositary units</option>
      </Select></label>}
      <table className="w-full text-left"><caption>{rows.length} lines including exceptions</caption>
        <thead><tr><th>Measure</th><th className="text-right">Result</th><th>Unit</th><th>Evidence</th></tr></thead>
        <tbody>{rows.slice(page * 25, page * 25 + 25).map((row, i) => <tr key={i}>
          <th scope="row">{row.label}</th><td className="text-right tabular-nums">{row.value}</td>
          <td>{row.unit === "money" ? s.scope.currency : row.unit}</td>
          <td><a href={"#" + evidence}>{row.evidence}</a></td></tr>)}</tbody>
      </table>
      {page > 0 && <Button type="button" onClick={() => setPage(page - 1)}>Previous lines</Button>}
      {(page + 1) * 25 < rows.length && <Button type="button" onClick={() => setPage(page + 1)}>Next lines</Button>}
      <details id={evidence}><summary>Selected evidence</summary><pre className="overflow-auto">{JSON.stringify(s, null, 2)}</pre></details>
      <a download="investment-review.json" href={"data:application/json;charset=utf-8," + encodeURIComponent(JSON.stringify(result))}>Export full review</a>
    </>}
  </details>;
}
