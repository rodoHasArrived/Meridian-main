import { Link } from "react-router-dom";
import { FinancialValue } from "@/components/meridian/financial-value";
import { TriageAge } from "@/components/meridian/operator-triage-queue";
import { ATTENTION_GROUP_LABELS, type AttentionGroup } from "@/lib/attention-groups";
import type { AttentionItem } from "@/lib/attention-items";
import { useFundScopeNarrowingContext } from "@/lib/operating-scope/fund-scope-context";
import { AMOUNT_NOT_KNOWN, type KnownAmount } from "@/lib/reconciliation-break-headline";
import { currencyMinorUnits, formatExactDecimal, parseExactDecimal } from "@/lib/exact-financial-value";

const BREAK_AMOUNT_NOTE_ID = "today-break-amount-note";

/** The account's name when the shell knows it, its id when it does not, and plain words when there is none. */
function useBreakAccountLabel(fundAccountId: string | null): string {
  const accounts = useFundScopeNarrowingContext()?.structure.accounts ?? [];
  if (!fundAccountId) return "Account not recorded";
  const known = accounts.find((account) => account.id.toLowerCase() === fundAccountId.toLowerCase());
  return known ? known.label : `Account ${fundAccountId}`;
}

/** What a reconciliation break is worth, whose it is and how old it is. A missing amount says so. */
export function TodayBreakFacts({ row }: { row: AttentionItem }) {
  const account = useBreakAccountLabel(row.breakFacts?.fundAccountId ?? null);
  if (!row.breakFacts) return null;
  const { amount } = row.breakFacts;
  return (
    <span className="flex flex-wrap items-baseline gap-x-1.5 text-xs text-muted-foreground" data-testid="today-break-facts">
      {amount
        ? <FinancialValue value={amount.value} currency={amount.currency} signed
            decimals={Math.max(currencyMinorUnits(amount.currency), parseExactDecimal(amount.value)?.scale ?? 0)}
            conditionContextId={BREAK_AMOUNT_NOTE_ID} className="font-medium text-foreground" />
        : <span>{AMOUNT_NOT_KNOWN}</span>}
      <span aria-hidden="true">·</span>
      <span className="max-w-[14rem] truncate" title={account}>{account}</span>
      {row.observedAt ? <><span aria-hidden="true">·</span><TriageAge value={row.observedAt} /></> : null}
    </span>
  );
}

/** What a payment is worth. Without a recorded currency the amount is not known. */
export function TodayPaymentAmount({ amount }: { amount: KnownAmount | null }) {
  // The requested amount is an instruction, not a reported balance, so it carries no data condition.
  const text = amount && formatExactDecimal(amount.value, { currency: amount.currency,
    decimals: Math.max(currencyMinorUnits(amount.currency), parseExactDecimal(amount.value)?.scale ?? 0) });
  return text ? <span className="font-mono tabular-nums">{text} {amount.currency}</span> : <span>{AMOUNT_NOT_KNOWN}</span>;
}

/** Group heading with its row count. Decide also states what its break amounts are. */
export function TodayGroupHeading({ group, count, hasAmounts }: { group: AttentionGroup; count: number; hasAmounts: boolean }) {
  return (
    <span className="flex flex-wrap items-baseline gap-x-2">
      <span>{ATTENTION_GROUP_LABELS[group]} · {count}</span>
      {group === "decide" && hasAmounts
        ? <span id={BREAK_AMOUNT_NOTE_ID} className="text-xs font-normal text-muted-foreground">Amounts are the differences each source reported, not yet confirmed.</span>
        : null}
    </span>
  );
}

/** Integrations nobody has set up: closed by default and never counted as needing attention. */
export function TodaySetupList({ items }: { items: readonly AttentionItem[] }) {
  if (items.length === 0) return null;
  return (
    <details className="rounded-[2px] border border-border bg-card text-sm" data-testid="today-setup">
      <summary className="cursor-pointer px-3 py-2 font-medium focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]">
        {ATTENTION_GROUP_LABELS.setup} · {items.length}
      </summary>
      <p className="px-3 text-xs text-muted-foreground">Optional. These are not counted as needing attention.</p>
      <ul className="divide-y divide-border/70 px-3 py-1" aria-label={ATTENTION_GROUP_LABELS.setup}>
        {items.map((item) => (
          <li key={item.key} className="flex flex-wrap items-baseline justify-between gap-x-3 py-1.5">
            <span className="min-w-0"><span className="font-medium">{item.label}</span> <span className="text-xs text-muted-foreground">{item.detail}</span></span>
            {item.route ? <Link to={item.route} className="font-medium text-primary hover:underline" aria-label={`Set up: ${item.label}`}>Set up</Link> : null}
          </li>
        ))}
      </ul>
    </details>
  );
}
