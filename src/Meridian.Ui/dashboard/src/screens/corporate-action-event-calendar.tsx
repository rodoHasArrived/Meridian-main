import { useId, useMemo, useState, type KeyboardEvent } from "react";
import { Select } from "@/components/ui/select";
import { corporateCalendarEvents } from "@/screens/corporate-action-calendar";
import type { CorporateActionInboxRowModel } from "@/screens/data-screen.corporate-action-inbox.view-model";

type EventKind = "Ex-date" | "Record date" | "Payable date" | "Election deadline";
export interface CorporateActionCalendarEvent {
  id: string;
  rowId: string;
  date: string;
  retainedValue: string;
  kind: EventKind;
  label: string;
}

const eventSymbols: Record<EventKind, string> = {
  "Ex-date": "○", "Record date": "□", "Payable date": "◇", "Election deadline": "⚑"
};

function navigateCalendarMarkers(event: KeyboardEvent<HTMLDivElement>) {
  if (!(event.target instanceof HTMLElement)) return;
  const marker = event.target.closest<HTMLButtonElement>("button[data-calendar-marker]");
  if (!marker || !["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End"].includes(event.key)) return;
  const buttons = [...event.currentTarget.querySelectorAll<HTMLButtonElement>("button[data-calendar-marker]")];
  const row = Number(marker.dataset.calendarRow);
  const column = Number(marker.dataset.calendarColumn);
  const rowButtons = buttons.filter((button) => Number(button.dataset.calendarRow) === row);
  let target: HTMLButtonElement | undefined;
  if (event.key === "Home") target = rowButtons[0];
  else if (event.key === "End") target = rowButtons[rowButtons.length - 1];
  else if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
    target = rowButtons[rowButtons.indexOf(marker) + (event.key === "ArrowRight" ? 1 : -1)];
  } else {
    const direction = event.key === "ArrowDown" ? 1 : -1;
    target = buttons.filter((button) => Number(button.dataset.calendarColumn) === column && (Number(button.dataset.calendarRow) - row) * direction > 0)
      .sort((left, right) => (Number(left.dataset.calendarRow) - Number(right.dataset.calendarRow)) * direction)[0];
  }
  event.preventDefault();
  target?.focus();
}

export function buildCorporateActionCalendarEvents(rows: CorporateActionInboxRowModel[]): CorporateActionCalendarEvent[] {
  // Share the queue projection's evidence checks: a raw election preview, due date or
  // unverified cutoff cannot become a deadline just because it contains a date.
  return corporateCalendarEvents(rows).map((event): CorporateActionCalendarEvent => ({
    id: event.id, rowId: event.rowId, date: event.day,
    kind: event.kind === "Payment date" ? "Payable date" : event.kind === "Election cutoff" ? "Election deadline" : event.kind,
    retainedValue: event.kind === "Election cutoff" ? event.detail : event.day,
    label: rows.find((row) => row.rowId === event.rowId)?.actionType ?? "Retained event"
  })).sort((left, right) => left.date.localeCompare(right.date));
}

export function CorporateActionEventCalendar({ rows, selectedRowId, onSelectRow, workspaceId }: {
  rows: CorporateActionInboxRowModel[];
  selectedRowId: string | null;
  onSelectRow: (rowId: string) => void;
  workspaceId: string;
}) {
  const id = useId();
  const events = useMemo(() => buildCorporateActionCalendarEvents(rows), [rows]);
  const months = [...new Set(events.map((event) => event.date.slice(0, 7)))];
  const [requestedMonth, setRequestedMonth] = useState("");
  const month = months.includes(requestedMonth) ? requestedMonth : months[0] ?? "";
  const visibleEvents = events.filter((event) => event.date.startsWith(month));
  const dates = [...new Set(visibleEvents.map((event) => event.date))];
  const visibleRows = rows.filter((row) => visibleEvents.some((event) => event.rowId === row.rowId));
  const undated = rows.filter((row) => !events.some((event) => event.rowId === row.rowId));
  const columns = { gridTemplateColumns: `minmax(144px, 1fr) repeat(${dates.length}, minmax(160px, 1fr))` };

  return (
    <section className="space-y-3 rounded-[2px] border border-border bg-background p-3" aria-labelledby={`${id}-title`}>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 id={`${id}-title`} className="text-sm font-semibold">Corporate action event calendar</h3>
          <p className="mt-1 text-xs text-muted-foreground">Monthly dates for cases in the current queue filters. Select an event to inspect its case. Missing dates are not estimated; election cutoffs retain their supplied civil day and source offset.</p>
        </div>
        {months.length > 0 ? <label className="grid gap-1 text-xs text-muted-foreground">
          Event month
          <Select aria-label="Corporate action calendar month" value={month} onChange={(event) => setRequestedMonth(event.target.value)}>
            {months.map((value) => <option key={value} value={value}>{value}</option>)}
          </Select>
        </label> : null}
      </div>
      <p className="text-xs text-muted-foreground">○ Ex-date · □ Record date · ◇ Payable date · ⚑ Election deadline</p>
      {dates.length > 0 ? <div className="overflow-x-auto">
        <div role="grid" className="text-xs" aria-label="Corporate action dates by security" onKeyDown={navigateCalendarMarkers}>
          <div role="row" className="grid" style={columns}>
            <div role="columnheader" className="border-b border-border px-2 py-2 text-left font-semibold">Security / event</div>
            {dates.map((date) => <div key={date} role="columnheader" className="border-b border-border px-2 py-2 text-left font-mono font-semibold">{date}</div>)}
          </div>
          {visibleRows.map((row, rowIndex) => <div role="row" key={row.rowId} style={columns} className={`grid ${selectedRowId === row.rowId ? "bg-primary/5" : ""}`}>
            <div role="rowheader" className="border-b border-border/60 px-2 py-2 text-left">
              <span className="block font-mono">{row.ticker}</span>
              <span className="block font-normal text-muted-foreground">{row.actionType}</span>
            </div>
            {dates.map((date, columnIndex) => <div role="gridcell" key={date} className="border-b border-border/60 px-2 py-2">
              <div className="flex flex-col items-start gap-1">
                {visibleEvents.filter((event) => event.rowId === row.rowId && event.date === date).map((event) => <button
                  key={event.id} type="button" className="rounded-[2px] border border-border bg-secondary/20 px-2 py-1 text-left hover:bg-secondary/60 focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary"
                  aria-label={`Inspect ${event.kind} for ${row.ticker}: ${event.retainedValue} · ${event.label}`}
                  aria-controls={workspaceId} aria-pressed={selectedRowId === row.rowId}
                  data-calendar-marker="true" data-calendar-row={rowIndex} data-calendar-column={columnIndex}
                  title={`${event.kind}: ${event.retainedValue} · ${event.label}`}
                  onClick={() => onSelectRow(row.rowId)}
                >{eventSymbols[event.kind]} {event.kind}
                  {event.kind === "Election deadline" && event.retainedValue.length > 10 ? <span className="mt-0.5 block break-all font-mono text-xs">{event.retainedValue}</span> : null}
                </button>)}
              </div>
            </div>)}
          </div>)}
        </div>
      </div> : <p className="text-xs text-muted-foreground">No valid retained event dates in the filtered cases.</p>}
      {undated.length > 0 ? <p className="text-xs text-warning">{undated.length} filtered case(s) have no valid retained event dates. Their records remain available in the case queue.</p> : null}
    </section>
  );
}
