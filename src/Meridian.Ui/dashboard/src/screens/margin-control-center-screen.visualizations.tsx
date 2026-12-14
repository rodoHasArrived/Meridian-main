import { useState } from "react";
import { MarginComparisonOverview, marginAccountAnchor, marginAccountKey } from "@/screens/margin-comparison-overview";
import { formatNumber } from "@/lib/format";
import { TimeText } from "@/components/ui/time-text";
import type { MarginControlAccount } from "@/types";

function knownAmount(value: number | null, currency: string): string {
  if (!/^[A-Z]{3}$/.test(currency)) return "Currency unavailable";
  return `${formatNumber(value, { maximumFractionDigits: 20, fallback: "Not reported" })}${value !== null && Number.isFinite(value) ? ` ${currency}` : ""}`;
}

/** Adds regime isolation and retained account detail to the workstation's existing comparison. */
export function MarginComparisonViews({ accounts, refreshing = false, onInspect }: {
  accounts: MarginControlAccount[];
  refreshing?: boolean;
  onInspect?: (account: MarginControlAccount) => void;
}) {
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const groups = new Map<string, MarginControlAccount[]>();
  for (const account of accounts) {
    const groupKey = JSON.stringify([account.currency || "Unknown currency", account.marginRegime || "Unknown regime"]);
    const group = groups.get(groupKey) ?? [];
    group.push(account);
    groups.set(groupKey, group);
  }
  const selected = accounts.find((account) => marginAccountKey(account) === selectedId);

  function inspect(account: MarginControlAccount) {
    setSelectedId(marginAccountKey(account));
    onInspect?.(account);
  }

  return <section data-testid="margin-comparison-views" aria-label="Margin headroom and model comparison" aria-busy={refreshing} className="space-y-3">
    <p className="text-xs text-muted-foreground">Accounts are grouped by currency and margin regime, then ranked from lowest reported headroom. Each group has independent scales. Missing figures remain unreported.</p>
    {refreshing ? <p role="status" className="text-xs text-warning">Refreshing margin evidence; the previous snapshot remains visible.</p> : null}
    {[...groups.entries()].sort(([left], [right]) => left.localeCompare(right)).map(([key, group]) => {
      const rows = [...group].sort((left, right) => {
        const l = left.providerExcessLiquidity;
        const r = right.providerExcessLiquidity;
        const knownLeft = l !== null && Number.isFinite(l);
        const knownRight = r !== null && Number.isFinite(r);
        return knownLeft && knownRight ? l! - r! || marginAccountKey(left).localeCompare(marginAccountKey(right))
          : knownLeft ? -1 : knownRight ? 1 : marginAccountKey(left).localeCompare(marginAccountKey(right));
      });
      const label = `${rows[0].currency || "Unknown currency"} · ${rows[0].marginRegime || "Unknown regime"}`;
      return <section key={key} aria-label={`${label} margin comparison`} className="space-y-2">
        <h3 className="text-sm font-semibold">{label}</h3>
        <MarginComparisonOverview accounts={rows} selectedId={selectedId} onSelect={inspect} />
      </section>;
    })}
    {!accounts.length ? <p className="text-xs text-muted-foreground">No account snapshots available for comparison.</p> : null}
    <section aria-label="Selected margin account" aria-live="polite" className="rounded-sm border border-border bg-secondary/20 p-3">
      {selected ? <>
        <h3 className="text-sm font-semibold">Selected account: {selected.accountId}</h3>
        <p className="mt-1 text-xs text-muted-foreground">{selected.providerId} · {selected.currency} · {selected.marginRegime} · as of <TimeText value={selected.asOf} precision="second" /> · {selected.snapshotPhase}</p>
        <dl className="mt-3 grid gap-3 text-xs sm:grid-cols-3">
          <div><dt>Provider excess liquidity</dt><dd className="mt-1 font-mono">{knownAmount(selected.providerExcessLiquidity, selected.currency)}</dd></div>
          <div><dt>Reported maintenance variance</dt><dd className="mt-1 font-mono">{knownAmount(selected.maintenanceVariance, selected.currency)}</dd></div>
          <div><dt>Restrictions</dt><dd className="mt-1">{selected.restrictions.length ? selected.restrictions.join("; ") : "No restrictions reported"}</dd></div>
        </dl>
        <a className="mt-3 inline-block text-xs font-medium text-primary underline underline-offset-4" href={`#${encodeURIComponent(marginAccountAnchor(selected))}`}>Inspect account evidence and position contributions</a>
      </> : <p className="text-xs text-muted-foreground">Select an account to inspect its retained snapshot and position contributions.</p>}
    </section>
  </section>;
}
