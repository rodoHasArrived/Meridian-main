import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { usePolledRead } from "@/hooks/use-polled-read";
import { useVisibleInterval } from "@/hooks/use-visible-interval";
import { getMonitoringAlerts } from "@/lib/api/live-limits.api";
import { getExecutionNotifications, type ExecutionNotification } from "@/lib/api/execution-workflows.api";
import { isApiError } from "@/lib/api-errors";
import { usePriceAlerts } from "@/lib/price-alerts/service";
import { getOperatorInbox, type ApiRequestOptions } from "@/lib/api";
import {
  buildNotificationCenterModel,
  type NotificationCenterModel
} from "@/lib/notification-center/merge";
import {
  dismissNotification,
  loadNotificationReadState,
  setNotificationStatus,
  markNotificationRead,
  markNotificationsRead,
  saveNotificationReadState,
  type NotificationReadState,
  type StorageLike
} from "@/lib/notification-center/read-state";
import type { NotificationEnvelope } from "@/lib/notification-center/types";
import type { OperatorInbox, SystemOverviewResponse } from "@/types";

const DEFAULT_INBOX_POLL_INTERVAL_MS = 60_000;
const MONITORING_ALERT_POLL_INTERVAL_MS = 60_000;
const DEFAULT_INBOX_REQUEST_TIMEOUT_MS = 15_000;

export interface UseNotificationCenterOptions {
  overview: SystemOverviewResponse | null;
  fundAccountId?: string | null;
  fetchInbox?: (fundAccountId?: string, options?: ApiRequestOptions) => Promise<OperatorInbox>;
  storage?: StorageLike | null;
  pollIntervalMs?: number;
}

export interface NotificationCenterApi extends NotificationCenterModel {
  inboxStatus: "loading" | "ready" | "unavailable";
  retryInbox: () => void;
  markRead: (id: string) => void;
  markAllRead: () => void;
  dismiss: (id: string) => void;
  /** Reverts one inbox/system item to a prior read state and clears its dismissal. */
  restoreStatus: (id: string, status: { read: boolean }) => void;
}

interface ScopedInboxState {
  fundAccountId: string | undefined;
  inbox: OperatorInbox | null;
  status: NotificationCenterApi["inboxStatus"];
}

/**
 * Shell-level notification center: fetches the operator inbox, reads system
 * events off the overview payload and price-alert triggers off the price-alerts
 * context, then merges them into one read-state-aware feed. Inbox fetch failures
 * are non-blocking — the center still surfaces the other feeds.
 */
export function useNotificationCenter(options: UseNotificationCenterOptions): NotificationCenterApi {
  const { overview, fundAccountId, fetchInbox = getOperatorInbox, storage, pollIntervalMs = DEFAULT_INBOX_POLL_INTERVAL_MS } = options;
  const priceAlerts = usePriceAlerts();
  // Past alerts stay true when a later poll fails, so the last list is kept until access is refused.
  const { data: monitoringAlerts } = usePolledRead(getMonitoringAlerts, MONITORING_ALERT_POLL_INTERVAL_MS);
  const [execution, setExecution] = useState<ExecutionNotification[]>([]);
  useEffect(() => {
    setExecution([]);
    if (!fundAccountId) return;
    const controller = new AbortController();
    let requestVersion = 0;
    let streamVersion = 0;
    let stream: EventSource | null = null;
    const publish = (items: ExecutionNotification[]) =>
      setExecution(items.filter((item) => item.accountId.toLowerCase() === fundAccountId.toLowerCase()));
    const load = () => {
      const request = ++requestVersion;
      const snapshot = streamVersion;
      void getExecutionNotifications(fundAccountId, { signal: controller.signal })
        .then((items) => {
          if (controller.signal.aborted || request !== requestVersion || snapshot !== streamVersion) return;
          publish(items);
          subscribe();
        })
        .catch((error: unknown) => {
          if (controller.signal.aborted || request !== requestVersion) return;
          // A stream can supersede a snapshot, but cannot override loss of access.
          if (isApiError(error) && (error.status === 401 || error.status === 403)) {
            stream?.close();
            stream = null;
            setExecution([]);
          }
        });
    };
    const subscribe = () => {
      if (stream || typeof EventSource === "undefined") return;
      const source = new EventSource(`/api/execution/notifications/stream?accountId=${encodeURIComponent(fundAccountId)}`);
      stream = source;
      source.addEventListener("execution-notifications", (event) => {
        if (controller.signal.aborted || stream !== source) return;
        try {
          const items = JSON.parse((event as MessageEvent<string>).data) as ExecutionNotification[];
          if (Array.isArray(items)) {
            publish(items);
            streamVersion += 1;
          }
        } catch { load(); }
      });
    };
    load();
    subscribe();
    const timer = window.setInterval(load, 30_000);
    return () => { controller.abort(); stream?.close(); window.clearInterval(timer); };
  }, [fundAccountId]);
  const [inboxState, setInboxState] = useState<ScopedInboxState | null>(null);
  const [retryRevision, setRetryRevision] = useState(0);
  const [readState, setReadState] = useState<NotificationReadState>(() => loadNotificationReadState(storage));

  // Hold fetchInbox in a ref so an inline (unstable) fetchInbox prop cannot re-run
  // the poll effect every render — the effect only reacts to fund account + cadence.
  const fetchInboxRef = useRef(fetchInbox);
  fetchInboxRef.current = fetchInbox;

  const loadInboxRef = useRef<(() => Promise<void>) | null>(null);
  const pollInbox = useCallback(() => loadInboxRef.current?.(), []);

  const normalizedFundAccountId = fundAccountId ?? undefined;
  // Withhold the previous account on the first render, before effect cleanup runs.
  const currentInbox = inboxState?.fundAccountId === normalizedFundAccountId ? inboxState : null;
  const inbox = currentInbox?.inbox ?? null;
  const inboxStatus = currentInbox?.status ?? "loading";
  const retryInbox = useCallback(() => setRetryRevision((revision) => revision + 1), []);

  useEffect(() => {
    let cancelled = false;
    let activeRequest: { controller: AbortController; timeoutId: number } | null = null;
    setInboxState({ fundAccountId: normalizedFundAccountId, inbox: null, status: "loading" });

    const load = async () => {
      // Slow reads must not accumulate or overwrite a later poll out of order.
      if (activeRequest) return;
      const request = { controller: new AbortController(), timeoutId: 0 };
      activeRequest = request;
      request.timeoutId = window.setTimeout(() => {
        if (cancelled || activeRequest !== request) return;
        activeRequest = null;
        request.controller.abort();
        setInboxState({ fundAccountId: normalizedFundAccountId, inbox: null, status: "unavailable" });
      }, DEFAULT_INBOX_REQUEST_TIMEOUT_MS);
      try {
        const next = await fetchInboxRef.current(normalizedFundAccountId, { signal: request.controller.signal });
        if (!cancelled && activeRequest === request) {
          setInboxState({ fundAccountId: normalizedFundAccountId, inbox: next, status: "ready" });
        }
      } catch {
        if (!cancelled && activeRequest === request) {
          // Failed evidence is unavailable, never an empty or previously loaded inbox.
          // Independent system events and price alerts remain visible.
          setInboxState({ fundAccountId: normalizedFundAccountId, inbox: null, status: "unavailable" });
        }
      } finally {
        window.clearTimeout(request.timeoutId);
        if (activeRequest === request) activeRequest = null;
      }
    };

    loadInboxRef.current = load;
    void load();
    return () => {
      cancelled = true;
      if (activeRequest) {
        window.clearTimeout(activeRequest.timeoutId);
        activeRequest.controller.abort();
      }
      if (loadInboxRef.current === load) loadInboxRef.current = null;
    };
  }, [normalizedFundAccountId, retryRevision]);

  // Paused while the tab is hidden; refreshes once on return.
  useVisibleInterval(pollInbox, pollIntervalMs);

  const model = useMemo(
    () =>
      buildNotificationCenterModel({
        execution: execution.filter((item) => item.accountId.toLowerCase() === fundAccountId?.toLowerCase()),
        inbox: inbox?.items ?? [],
        systemEvents: overview?.recentEvents ?? [],
        // A host from before this list existed answers with an object.
        monitoringAlerts: Array.isArray(monitoringAlerts) ? monitoringAlerts : [],
        priceTriggers: priceAlerts.state.triggers,
        readState
      }),
    [execution, fundAccountId, inbox, monitoringAlerts, overview, priceAlerts.state.triggers, readState]
  );

  const findEnvelope = useCallback(
    (id: string): NotificationEnvelope | undefined => model.notifications.find((entry) => entry.id === id),
    [model.notifications]
  );

  const commitReadState = useCallback(
    (next: NotificationReadState) => {
      setReadState((current) => {
        if (next === current) {
          return current;
        }
        saveNotificationReadState(next, storage);
        return next;
      });
    },
    [storage]
  );

  const markRead = useCallback(
    (id: string) => {
      const envelope = findEnvelope(id);
      if (!envelope) {
        return;
      }
      if (envelope.source === "price-alert") {
        priceAlerts.acknowledgeTrigger(envelope.sourceId);
        return;
      }
      commitReadState(markNotificationRead(readState, id));
    },
    [commitReadState, findEnvelope, priceAlerts, readState]
  );

  const markAllRead = useCallback(() => {
    priceAlerts.acknowledgeAllTriggers();
    const ids = model.notifications
      .filter((entry) => entry.source !== "price-alert" && !entry.read)
      .map((entry) => entry.id);
    if (ids.length > 0) {
      commitReadState(markNotificationsRead(readState, ids));
    }
  }, [commitReadState, model.notifications, priceAlerts, readState]);

  const dismiss = useCallback(
    (id: string) => {
      const envelope = findEnvelope(id);
      if (!envelope || !envelope.dismissible) {
        return;
      }
      commitReadState(dismissNotification(readState, id));
    },
    [commitReadState, findEnvelope, readState]
  );

  // Undo for a single read or dismiss. Uses a functional update so a restore that
  // fires after other changes cannot roll back unrelated read state.
  const restoreStatus = useCallback(
    (id: string, status: { read: boolean }) => {
      setReadState((current) => {
        const next = setNotificationStatus(current, id, { read: status.read, dismissed: false });
        if (next === current) {
          return current;
        }
        saveNotificationReadState(next, storage);
        return next;
      });
    },
    [storage]
  );

  return { ...model, inboxStatus, retryInbox, markRead, markAllRead, dismiss, restoreStatus };
}
