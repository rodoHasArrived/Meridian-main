import { Button } from "@/components/ui/button";
import { formatCount } from "@/lib/format";
import type { SourceAgreementResponse } from "@/types/source-agreement.types";

export function hourLabel(hour: number) {
  return `${String(hour).padStart(2, "0")}:00 UTC`;
}

export function SourceAgreementHours({ response, exceptionHour, select }: {
  response: SourceAgreementResponse;
  exceptionHour?: number;
  select: (hour?: number) => void;
}) {
  const { hours, utcHour } = response;
  if (!hours || (!hours.length && utcHour == null)) return null;

  const visible = new Set(hours.map(bin => bin.utcHour));
  if (exceptionHour != null) visible.add(exceptionHour);
  if (utcHour != null) visible.add(utcHour);
  return <section aria-label="Retained differences by UTC hour" className="space-y-2">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-sm font-semibold">Differences by trigger hour · UTC</h3>
      {utcHour != null && <Button size="sm" variant="outline" onClick={() => select()}>Return to full day</Button>}
    </div>
    <p className="text-xs text-muted-foreground">
      Select an hour to retrieve up to 250 differences from that hour. Counts cover all retained fields and pairs, including repeats.
      Hours without differences are omitted unless selected or flagged. An empty hour does not prove agreement.
    </p>
    <div className="grid gap-2 [grid-template-columns:repeat(auto-fit,minmax(min(100%,10rem),1fr))]">
      {[...visible].sort((a, b) => a - b).map(hour => {
        const bin = hours.find(item => item.utcHour === hour);
        return <Button key={hour} variant={utcHour === hour ? "default" : "outline"} aria-pressed={utcHour === hour}
          className="h-auto! flex-col items-start! gap-1! whitespace-normal! px-3! py-2! text-left tabular-nums"
          onClick={() => select(hour)}>
          <span>{hourLabel(hour)}{exceptionHour === hour && " · Exception start"}</span>
          <span className="text-xs">Alerts {formatCount(bin?.alertCount ?? 0)} · Info {formatCount(bin?.informationalCount ?? 0)}</span>
        </Button>;
      })}
    </div>
    {utcHour != null && !response.disagreements.length &&
      <p role="status">No retained differences in the hour starting {hourLabel(utcHour)}. Comparison volume is only available for the day.</p>}
  </section>;
}
