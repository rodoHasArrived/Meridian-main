import { useState } from "react";
import { formatNumber } from "@/lib/format";
import { Button } from "@/components/ui/button";
import type { SecurityCashFlowReceiptDiff } from "@/lib/api/security-impact-preview.api";

// Compare decimal strings without converting financial amounts to binary floating point.
function decimal(text?: string) {
  if (typeof text !== "string") return null;
  const match = /^([+-]?)(\d+)(?:\.(\d+))?$/.exec(text.trim());
  if (!match) return null;
  const whole = match[2].replace(/^0+(?=\d)/, "");
  const fraction = (match[3] ?? "").replace(/0+$/, "");
  const negative = match[1] === "-" && (whole !== "0" || fraction);
  return (negative ? "-" : "") + whole + (fraction ? "." + fraction : "");
}

type Result = { seconds: string; matched: number; total: number; exceptions: string[] };

export function SecurityImpactInvestigation({ diff, currency }: { diff: SecurityCashFlowReceiptDiff; currency: string }) {
  const [start, setStart] = useState<number | null>(null);
  const [input, setInput] = useState("");
  const [error, setError] = useState("");
  const [result, setResult] = useState<Result | null>(null);
  const changed = diff.periods.filter(row => row.change !== "Unchanged");
  if (!changed.length) return null;
  if (changed.some(row => decimal(row.exactInterestDelta) === null || decimal(row.exactPrincipalDelta) === null))
    return <p>Independent comparison unavailable. Exact decimal differences are missing.</p>;

  function finish() {
    if (start === null) return;
    const expected = new Map<string, { interest: string; principal: string }>();
    for (const line of input.trim().split(/\r?\n/)) {
      const fields = line.split(",").map(value => value.trim());
      const date = fields[0];
      const interest = decimal(fields[1]);
      const principal = decimal(fields[2]);
      if (fields.length !== 3 || !/^\d{4}-\d{2}-\d{2}$/.test(date) || !Number.isFinite(Date.parse(date))
        || new Date(date).toISOString().slice(0, 10) !== date || interest === null || principal === null || expected.has(date)) {
        setError("Enter one valid date and two signed decimal amounts per line. Each date must be unique.");
        return;
      }
      expected.set(date, { interest, principal });
    }

    const exceptions: string[] = [];
    for (const row of changed) {
      const item = expected.get(row.paymentDate);
      if (!item) exceptions.push(row.paymentDate + " · Missing independent amounts");
      else {
        const differences = [];
        if (item.interest !== decimal(row.exactInterestDelta)) differences.push("interest");
        if (item.principal !== decimal(row.exactPrincipalDelta)) differences.push("principal");
        if (differences.length) exceptions.push(row.paymentDate + " · Check " + differences.join(" and "));
      }
      expected.delete(row.paymentDate);
    }
    const total = changed.length + expected.size;
    for (const date of expected.keys()) exceptions.push(date + " · No corresponding change in the preview");
    setResult({ seconds: formatNumber((performance.now() - start) / 1000, { minimumFractionDigits: 1, maximumFractionDigits: 1 }), matched: total - exceptions.length, total, exceptions });
    setError("");
    setStart(null);
  }

  return <section aria-label="Independent comparison" className="space-y-2 border-y border-border py-3">
    <h5 className="font-medium">Independent comparison</h5>
    <p>Time your review and compare both differences for each changed payment date. Results stay in this preview until you leave or restart.</p>
    {start === null ? <Button type="button" variant="outline" size="sm" onClick={() => {
      setInput(""); setResult(null); setStart(performance.now());
    }}>{result ? "Restart investigation" : "Start investigation"}</Button> : <>
      <label className="block">
        Independently calculated differences ({currency})
        <span className="block text-muted-foreground">Enter one changed date per line as YYYY-MM-DD, interest change, principal change. Use a decimal point and no thousands separators.</span>
        <textarea className="mt-2 w-full rounded border bg-background p-2 font-mono" rows={4}
          value={input} onChange={event => setInput(event.target.value)} />
      </label>
      {error && <p role="alert">{error}</p>}
      <Button type="button" size="sm" onClick={finish}>Finish investigation and compare</Button>
    </>}
    {result && <div role="status">
      <p>Investigation time {result.seconds} s · Agreement {result.matched} of {result.total} payment dates</p>
      <ul>{result.exceptions.map(message => <li key={message}>{message}</li>)}</ul>
    </div>}
  </section>;
}
