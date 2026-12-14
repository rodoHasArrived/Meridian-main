import { formatTaxAmount } from "@/lib/ledger-tax-results-format";
import type { PortfolioCashLadder } from "@/types/portfolio-cash-ladder.types";
import { formatCashLadderDate } from "./cash-ladder-screen.view-model";

export function CashLadderLiquidity({ ladder, selectBucket }: {
  ladder: PortfolioCashLadder;
  selectBucket: (index: number, date: string) => void;
}) {
  const { liquidity, baseCurrency } = ladder;
  if (ladder.isDecisionReady !== true) return null;
  if (!liquidity) return <p role="status">Daily minimum and funding requirement unavailable.</p>;

  const { firstBreachDate, firstRecoveryDate, minimumCashDate, minimumAtOpening } = liquidity;
  const bucket = ladder.buckets.findIndex((row) => row.bucketStart <= minimumCashDate && row.bucketEnd >= minimumCashDate);
  return (
    <section aria-label="Daily liquidity" className="space-y-2 rounded border border-border bg-card px-4 py-3 text-sm">
      <dl className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
        <div>
          <dt className="text-xs text-muted-foreground">Lowest daily cash</dt>
          <dd className="font-semibold tabular-nums">{formatTaxAmount(liquidity.minimumCash, baseCurrency)}</dd>
          <dd className="text-xs text-muted-foreground">
            {minimumAtOpening ? "At opening · " : ""}{formatCashLadderDate(minimumCashDate)}
          </dd>
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">Additional funding required</dt>
          <dd className={firstBreachDate ? "font-semibold tabular-nums text-warning" : "font-semibold tabular-nums"}>
            {formatTaxAmount(liquidity.additionalFundingRequired, baseCurrency)}
          </dd>
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">First threshold breach</dt>
          <dd className="font-semibold">{firstBreachDate ? formatCashLadderDate(firstBreachDate) : "No breach"}</dd>
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">First recovery</dt>
          <dd className="font-semibold">{firstRecoveryDate ? formatCashLadderDate(firstRecoveryDate)
            : firstBreachDate ? "No recovery within horizon" : "Not applicable"}</dd>
        </div>
      </dl>
      <p className="text-xs text-muted-foreground">
        The minimum includes opening cash and each day’s net settlements. Funding covers the largest shortfall against the applied threshold.{" "}
        {!minimumAtOpening && bucket >= 0 ? (
          <a href="#cash-ladder-contributing-flows" className="text-foreground underline underline-offset-2"
            onClick={() => selectBucket(bucket, minimumCashDate)}>Inspect flows on the minimum date</a>
        ) : null}
      </p>
    </section>
  );
}
