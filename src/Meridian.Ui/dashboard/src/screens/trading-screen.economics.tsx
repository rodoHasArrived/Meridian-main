import { TechnicalDetails } from "@/components/ui/technical-details";
import { formatCurrency, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";

type Field = [string, string, ("text" | "optional" | "percent" | "authority")?];
const settled: Field = ["assumedSettledCash", "Settled cash if unreported (USD)", "optional"];
export const economicStudies: Record<string, { title: string; note: string; fields: Field[] }> = {
  capital: {
    title: "Capital competition",
    note: "Compare two proposed commitments against linked USD cash. The candidate has priority. Margin budget and borrowing are assumptions. Each comparison saves a private receipt.",
    fields: [
      ["incumbentCash", "Incumbent cash"], ["incumbentMargin", "Incumbent margin"], ["incumbentProfit", "Incumbent gross profit"], ["incumbentCost", "Incumbent execution cost"],
      ["candidateCash", "Candidate cash"], ["candidateMargin", "Candidate margin"], ["candidateProfit", "Candidate gross profit"], ["candidateCost", "Candidate execution cost"],
      ["borrowLimit", "Borrowing limit"], ["annualRate", "Annual funding rate (%)", "percent"], ["marginBudget", "Margin budget"], ["days", "Holding days"], settled
    ]
  },
  collateral: {
    title: "Collateral sensitivity and dispute",
    note: "Compare a broker short mark with a hypothetical price. Model a same-day cash call and the cost of challenging it. Leave the clause blank if permission is unknown. Saves a private receipt.",
    fields: [
      ["symbol", "Short equity symbol", "text"], ["alternatePrice", "Alternate share price"], ["threshold", "Threshold"], ["minimumTransfer", "Minimum transfer"],
      ["rounding", "Rounding increment"], ["posted", "Already posted"], ["reserve", "Cash reserve"], ["annualRate", "Annual funding rate (%)", "percent"],
      ["days", "Resolution days"], ["borrowLimit", "Borrowing limit"], ["undisputed", "Undisputed amount"], ["handlingFee", "Handling fee"],
      ["disputeAuthority", "Dispute clause (optional)", "authority"], settled
    ]
  },
  credit: {
    title: "Cash and PIK alternatives",
    note: "Test two quarters against linked USD cash. Compare the proposed first-quarter cash fraction with all cash, with and without a fee. Unpaid interest compounds. Saves a private receipt.",
    fields: [
      ["principal", "Principal"], ["quarterlyCoupon", "Quarterly coupon (%)", "percent"], ["cashFraction", "First coupon in cash (%)", "percent"],
      ["cashFloor", "Cash floor"], ["firstNetFlow", "Other cash flow Q1"], ["secondNetFlow", "Other cash flow Q2"], ["offeredFee", "Upfront fee"], settled
    ]
  },
  redemption: {
    title: "Redemption costs",
    note: "Compare selling long equities with using a facility after settled cash. Cite the authority for each permitted plan. Blank references block that plan. Saves a private receipt.",
    fields: [
      ["request", "Redemption amount"], ["saleCost", "Estimated sale cost"], ["financingCost", "Estimated facility cost"], ["borrowLimit", "Facility limit"],
      ["departingShare", "Departing cost share (%)", "percent"], ["firstCohortWeight", "First remaining cohort (%)", "percent"],
      ["saleAuthority", "Sale clause (optional)", "authority"], ["facilityAuthority", "Facility clause (optional)", "authority"], settled
    ]
  },
  receipt: { title: "Open economic receipt", note: "Open a saved comparison for this linked account without contacting the broker.", fields: [["receiptId", "Receipt ID", "text"]] }
};

type Mark = { delivery: number; fundingGap: number };
export type Economics = {
  model: string; assumptions: unknown; providerExcessLiquidity?: number | null;
  allocations?: { world: string; size: number; incremental: number; net: number; interest: number; displaced: string[]; rejected: string[] }[];
  marks?: { first: Mark; second: Mark; transferChanged: boolean; fundingChanged: boolean };
  responses?: { action: string; blocker?: string; economicCost: number | null; borrowed: number | null }[];
  amendments?: { cashFraction: number; fee: number; schedule: { cash: number; balance: number }[] }[];
  redemptions?: { plan: string; blocker?: string; proceeds: number | null; remainingLiquidAssets: number | null; remainingNav: number | null; remainingCosts: number[] | null }[];
};

const usd = (amount: number | null | undefined) => amount == null ? VALUE_STATE_LABELS.unavailable : formatCurrency(amount, { currency: "USD" });
export function EconomicResults({ report, receiptId, historical }: { report: Economics; receiptId: string; historical: boolean }) {
  const marks = report.marks;
  return <section className="space-y-3" aria-label="Economic comparison">
    <p className="break-all text-xs text-muted-foreground">{historical ? "Historical comparison" : "Saved comparison"} · Receipt {receiptId}</p>
    <p>Hypothetical USD results. Operator terms and permissions are unverified. No transaction is authorized.</p>
    {report.allocations && <>
      <p>Broker excess liquidity · {usd(report.providerExcessLiquidity)}</p>
      <div className="grid gap-2 lg:grid-cols-3">
        {report.allocations.map(row => <div className="space-y-1 rounded border border-border p-3" key={row.world + row.size}>
          <h4 className="font-medium">{row.world} · {formatRatioAsPercent(row.size)} candidate</h4>
          <p>Change in net profit <strong className="font-mono">{usd(row.incremental)}</strong></p>
          <p className="text-xs">Net {usd(row.net)} · Interest {usd(row.interest)}</p>
          {!!row.displaced.length && <p>Displaced {row.displaced.join(", ")}</p>}
          {!!row.rejected.length && <p>Excluded {row.rejected.join(", ")}</p>}
        </div>)}
      </div>
    </>}
    {marks && <>
      <p>Broker mark · Delivery {usd(marks.first.delivery)} · Funding gap {usd(marks.first.fundingGap)}</p>
      <p>Alternate mark · Delivery {usd(marks.second.delivery)} · Funding gap {usd(marks.second.fundingGap)}</p>
      <strong>{marks.transferChanged ? "Transfer changes" : "Same transfer decision"} · {marks.fundingChanged ? "Funding review changes" : "Same funding decision"}</strong>
      {report.responses?.length === 0 && <p>No alternate call to dispute.</p>}
      {report.responses?.map(row => <p key={row.action}>{row.action} · {row.blocker ?? `Cost ${usd(row.economicCost)} · Borrowing ${usd(row.borrowed)}`}</p>)}
    </>}
    {report.amendments?.length === 0 && <p>No combination maintains the cash floor.</p>}
    {report.amendments?.map(row => <p key={row.cashFraction + "/" + row.fee}>
      {formatRatioAsPercent(row.cashFraction)} cash · Fee {usd(row.fee)} · Q1 cash {usd(row.schedule[0].cash)} · Q2 cash {usd(row.schedule[1].cash)} · Principal {usd(row.schedule[1].balance)}
    </p>)}
    {report.redemptions?.map(row => <div key={row.plan}>
      <strong>{row.plan}</strong> · {row.blocker ?? `Proceeds ${usd(row.proceeds)} · Liquid assets ${usd(row.remainingLiquidAssets)} · NAV ${usd(row.remainingNav)}`}
      {row.remainingCosts && <p>Remaining cohort costs · {row.remainingCosts.map(usd).join(" / ")}</p>}
    </div>)}
    <TechnicalDetails label="Model and assumptions"><pre className="whitespace-pre-wrap break-all text-xs">{report.model}{"\n"}{JSON.stringify(report.assumptions, null, 2)}</pre></TechnicalDetails>
  </section>;
}
