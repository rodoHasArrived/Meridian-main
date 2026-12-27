import { useEffect, useId, useRef, useState } from "react";
import { getJson } from "@/lib/api/http-client";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";

type Result = {
  version: string;
  cutoff: string;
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
  async function download() {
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
        setMessage("Export unavailable. Review the current evidence again.");
      }
    }
  }
  const s = result?.snapshot;
  const rows = result?.lines.filter(row => {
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
      <p className="my-2">{s.scope.account} · {s.scope.instrumentRevision} · {s.scope.currency} · {s.asOf} · cutoff {result.cutoff}</p>
      <p>{s.policy} · {result.version} · {s.source} r{s.revision} · observed {s.known}</p>
      {s.scope.family === "F" && <label>Book basis<Select value={basis}
        onChange={e => { setBasis(e.target.value); setPage(0); }}>
        <option value="">Compare both books</option><option value="cost">Effective interest</option><option value="fair">Fair value overlay</option>
      </Select></label>}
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
      <details id={evidence}><summary>Selected evidence</summary><pre className="overflow-auto">{s.facts}</pre></details>
      <Button type="button" variant="outline" onClick={() => void download()}>Export full review</Button>
    </>}
  </details>;
}
