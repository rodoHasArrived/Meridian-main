import type { ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { StatusBadge } from "@/design-system/status";
import { formatCompactTimestamp } from "@/lib/format";

export function Failure({ error, retry }: { error: string; retry?: () => void }) {
  return <div role="alert"><Callout tone="warning" title="Unable to continue">
    {error} {retry && <Button size="sm" variant="outline" onClick={retry}>Try again</Button>}
  </Callout></div>;
}

export function Facts({ items }: { items: [string, ReactNode][] }) {
  return <dl className="strategy-facts">{items.map(([label, value]) =>
    <div key={label}><dt>{label}</dt><dd>{value === "" || value == null ? "Unknown" : value}</dd></div>)}</dl>;
}

export function Stamp({ value }: { value?: string | null }) {
  return value ? <time dateTime={value} title={value}>{formatCompactTimestamp(value)}</time> : <>Unknown</>;
}

export function State({ value }: { value: string }) {
  return <StatusBadge status={/failed|blocked|diverged/i.test(value) ? "action"
    : /unknown|retired|archived|draft/i.test(value) ? "neutral"
    : /incomplete|review|paused|interrupted|inactive/i.test(value) ? "review" : "info"}>{value}</StatusBadge>;
}
