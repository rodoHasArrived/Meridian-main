import { useEffect, useState } from "react";
import { Badge } from "@/components/ui/badge";
import {
  buildFreshnessChipViewModel,
  type FreshnessChipInput
} from "@/components/ui/freshness-chip.view-model";

/**
 * Compact "how current is this number" indicator built on Badge. Feed it the last
 * successful update timestamp (lifecycle `lastSucceededAt` or a server as-of field)
 * plus a per-surface staleness budget; it re-evaluates its age on an internal tick
 * so a surface whose polling stops visibly ages. Intentionally not `aria-live` —
 * high-frequency surfaces update every couple of seconds.
 */
export interface FreshnessChipProps extends Omit<FreshnessChipInput, "now"> {
  className?: string;
  /** Print the subject before the state ("Quote matrix: No data") where several chips sit together. */
  showLabel?: boolean;
}

const MAX_TICK_MS = 30_000;

export function FreshnessChip({ className, showLabel = false, ...input }: FreshnessChipProps) {
  const now = useNowTick(input.live && input.showLiveAge ? 1000 : Math.max(1000, Math.min(input.staleBudgetMs, MAX_TICK_MS)), input.timestamp);
  const vm = buildFreshnessChipViewModel({ ...input, now });

  return (
    <Badge
      aria-label={vm.ariaLabel}
      className={className}
      data-freshness-state={vm.state}
      dot={vm.dot}
      title={vm.title ?? undefined}
      variant={vm.badgeVariant}
    >
      {showLabel && input.label?.trim() ? `${input.label.trim()}: ${vm.text}` : vm.text}
    </Badge>
  );
}

function useNowTick(intervalMs: number, resetKey: string | null): number {
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    setNow(Date.now());
    const id = window.setInterval(() => setNow(Date.now()), intervalMs);
    return () => window.clearInterval(id);
  }, [intervalMs, resetKey]);

  return now;
}
