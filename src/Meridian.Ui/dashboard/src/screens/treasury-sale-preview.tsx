import { useState } from "react";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { box, fields, secondary, type ReviewProps } from "./treasury-review.shared";
import { compareSale } from "./treasury-sale";

export function SalePreview({ data }: Pick<ReviewProps, "data">) {
  const [selected, select] = useState("");
  const [sale, setSale] = useState("");
  const [reserve, setReserve] = useState("0");
  const positions = data.accounts.flatMap(account => account.holdings.map(holding => ({
    account, holding, id: JSON.stringify([account.accountId, holding.linkId, holding.holdingId]),
  })));
  const position = positions.find(p => p.id === selected);
  const result = position && compareSale(data, position.account, position.holding, sale, reserve);
  return <section className={box} aria-label="Sale and pledge scenarios">
    <h4 className="text-sm font-semibold">Would a sale leave enough unpledged units?</h4>
    <p>Snapshot only · {data.generatedAt}. Assume a sale reduces this holding immediately. Compare one full release at a time, effective before the sale. All other pledges stay unchanged.</p>
    <div className={fields}>
      <label className="grid gap-1">Position to test
        <Select placeholder="Choose a holding" value={selected} onChange={e => {
          select(e.target.value); setSale(""); setReserve("0");
        }}>
          {positions.map(({ account, holding, id }) => <option key={id} value={id}>
            {account.name} · {account.accountCode} · {holding.symbol} · {holding.holdingId.slice(0, 8)}
          </option>)}
        </Select>
      </label>
      <label className="grid gap-1">Proposed sale (units)
        <Input disabled={!position} inputMode="decimal" value={sale} onChange={e => setSale(e.target.value)} />
      </label>
      <label className="grid gap-1">Unpledged reserve (units)
        <Input disabled={!position} inputMode="decimal" value={reserve} onChange={e => setReserve(e.target.value)} />
      </label>
    </div>
    {position && <p className={secondary + " break-all"}>Fund {data.fundProfileId} · Account {position.account.accountId} · Link {position.holding.linkId} · Holding {position.holding.holdingId}
      {" · "}Broker read {position.holding.readAt} · Held {position.holding.quantity} · Recorded pledges {position.holding.pledged}</p>}
    <div role="status">{result && (result.error || (result.baseline && <>
      <p>Held after sale {result.after} · {result.minimum === null ? "Reserve impossible even with all pledges released." :
        "Theoretical minimum release ignoring lender terms (units) " + result.minimum}</p>
      {result.multipleNeeded && <p>No single full release covers the shortfall.</p>}
    </>))}</div>
    {result?.baseline && <div className="overflow-x-auto">
      <DenseDataTable ariaLabel="Modeled units after sale" maxVisibleRows={null} emptyText="No supported scenarios."
        rows={[{ id: "base", scenario: "No release", result: result.baseline },
          ...result.alternatives.map(({ pledge, lender, result: scenarioResult }) => ({
            id: pledge.observationId, scenario: <>Release {pledge.quantity} · {lender.lenderName}
              <p className={secondary + " break-all"}>Current facility {pledge.facilityId} · {lender.asOfDate} · {lender.observationId}</p>
              <p className={secondary + " break-all"}>Pledge {pledge.asOf} · {pledge.reference} · {pledge.observationId}</p></>,
            result: scenarioResult,
          }))]} getRowId={r => r.id} columns={[
          { id: "case", label: "Scenario", rowHeader: true, render: r => r.scenario },
          { id: "pledged", label: "Still pledged", numeric: true, render: r => r.result.pledged },
          { id: "free", label: "Unpledged balance", numeric: true, render: r => r.result.remaining },
          { id: "margin", label: "Above reserve", numeric: true, render: r => r.result.headroom },
          { id: "gap", label: "Shortfall", numeric: true, render: r => r.result.gap },
        ]} />
      <p>Negative unpledged units mean the sale would conflict with recorded pledges. A shortfall includes the reserve. Reduce the sale or review release terms with the lender.</p>
    </div>}
    <p className={secondary}>No orders or releases are submitted. Check pending trades, settlement, lender consent, margin and custody restrictions separately. Refresh before acting.</p>
  </section>;
}
