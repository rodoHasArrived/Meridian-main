import { useCallback, useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge, type BadgeProps } from "@/components/ui/badge";
import { PanelReload } from "@/components/ui/panel-reload";
import { TimeText } from "@/components/ui/time-text";
import { getJson, type ApiRequestOptions } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface PausedConnection {
  name: string;
  state: string;
  lastStateChange: string;
  tripCount: number;
  lastError: string | null;
  /** .NET TimeSpan text. Null once the pause has run out, or when its length was not reported. */
  cooldownRemaining: string | null;
}

export interface PausedConnectionsResponse {
  /** "Unknown" when the host does not track pauses; it then sends an empty list. */
  overallHealth: string;
  breakers: PausedConnection[];
  timestamp: string;
}

/** Milliseconds in a .NET TimeSpan ("[d.]hh:mm:ss[.fffffff]"), or null when it is not one. */
export function parseTimeSpanMs(value: string | null): number | null {
  const match = /^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})(\.\d+)?$/.exec(value ?? "");
  if (!match) return null;
  const [, days = "0", hours, minutes, seconds, fraction = "0"] = match;
  return Math.round((((Number(days) * 24 + Number(hours)) * 60 + Number(minutes)) * 60 + Number(seconds) + Number(fraction)) * 1000);
}

interface ConnectionStateText { label: string; variant: BadgeProps["variant"]; explanation: string }

/**
 * A connection stays "Open" on the host until its next call, however long ago the pause ended.
 * Only one with time left on its pause is still refusing calls.
 */
export function describeConnectionState({ state, cooldownRemaining }: PausedConnection): ConnectionStateText {
  if (state === "Open" && cooldownRemaining) {
    return { label: "Paused", variant: "danger", explanation: "Calls are refused until the pause ends." };
  }
  if (state === "Open") {
    return { label: "Waiting to retry", variant: "warning", explanation: "The pause has ended. The next call tests the connection." };
  }
  if (state === "HalfOpen") {
    return { label: "Testing", variant: "warning", explanation: "The next result decides whether calls resume." };
  }
  if (state === "Closed") {
    return { label: "Resumed", variant: "outline", explanation: "Calls are allowed again." };
  }
  return { label: VALUE_STATE_LABELS.unavailable, variant: "outline", explanation: `The host reported “${state}”.` };
}

const stateOrder: Record<string, number> = { Open: 0, HalfOpen: 1, Closed: 2 };

function buildColumns(readAt: string): DenseDataTableColumn<PausedConnection>[] {
  return [
    { id: "connection", label: "Connection", rowHeader: true, className: "font-mono text-xs", render: (row) => row.name },
    {
      id: "state", label: "State", render: (row) => {
        const state = describeConnectionState(row);
        return <><Badge variant={state.variant}>{state.label}</Badge><span className="mt-1 block text-xs text-muted-foreground">{state.explanation}</span></>;
      }
    },
    {
      id: "until", label: "Paused until", className: "whitespace-nowrap font-mono text-xs", render: (row) => {
        const remaining = row.state === "Open" ? parseTimeSpanMs(row.cooldownRemaining) : null;
        if (remaining !== null) return <TimeText value={Date.parse(readAt) + remaining} precision="second" />;
        return row.state === "Open" && row.cooldownRemaining ? VALUE_STATE_LABELS.unavailable : VALUE_STATE_LABELS.notApplicable;
      }
    },
    { id: "changed", label: "Last change", className: "whitespace-nowrap font-mono text-xs", render: (row) => <TimeText value={row.lastStateChange} precision="second" /> },
    { id: "trips", label: "Times paused", align: "right", render: (row) => row.tripCount },
    { id: "error", label: "Last failure", className: "break-words", render: (row) => row.lastError ?? "Not reported" }
  ];
}

const readPausedConnections = (options: ApiRequestOptions) =>
  getJson<PausedConnectionsResponse>(UI_API_ROUTES.ResilienceCircuitBreakers, { ...options, allowDevelopmentFallback: false });

/** Connections Meridian has stopped calling after repeated failures since the host started. */
export function PausedConnections({ load = readPausedConnections }: { load?: typeof readPausedConnections }) {
  const [snapshot, setSnapshot] = useState<PausedConnectionsResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const request = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const next = await load({ signal: controller.signal });
      if (controller.signal.aborted) return;
      setSnapshot(next);
      setError(null);
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "Paused connections could not be loaded.").summary);
    }
  }, [load]);

  useEffect(() => {
    void refresh();
    return () => request.current?.abort();
  }, [refresh]);

  const tracked = snapshot !== null && snapshot.overallHealth !== "Unknown";
  const rows = tracked
    ? [...snapshot.breakers].sort((a, b) =>
      (stateOrder[a.state] ?? 3) - (stateOrder[b.state] ?? 3) || Date.parse(b.lastStateChange) - Date.parse(a.lastStateChange))
    : [];

  return <section aria-labelledby="paused-connections-title" className="space-y-2 border-t border-border pt-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 id="paused-connections-title" className="text-sm font-semibold">Paused connections</h3>
      <PanelReload reload={refresh} failed={error !== null} what="paused connections" />
    </div>
    <p className="text-xs text-muted-foreground">
      After repeated failures Meridian briefly stops calling a connection. Only connections paused since the host started are listed, so this is not a health check.
    </p>
    {error ? <p role="alert" className="text-sm text-danger">
      {error}{snapshot ? " The list below is from an earlier read." : ""}
    </p> : null}
    {!snapshot && !error ? <p role="status" className="text-sm text-muted-foreground">Loading paused connections…</p> : null}
    {snapshot && !tracked ? <p role="status" className="text-sm">{VALUE_STATE_LABELS.unavailable}. This host does not record connection pauses.</p> : null}
    {snapshot && tracked ? <>
      {rows.length === 0
        ? <p role="status" className="text-sm">No pauses recorded since the host started.</p>
        : <DenseDataTable columns={buildColumns(snapshot.timestamp)} rows={rows} getRowId={(row) => row.name}
          ariaLabel="Connections paused since the host started" emptyText="No pauses recorded." />}
      <p className="text-xs text-muted-foreground">Read at <TimeText value={snapshot.timestamp} precision="second" /></p>
    </> : null}
  </section>;
}
