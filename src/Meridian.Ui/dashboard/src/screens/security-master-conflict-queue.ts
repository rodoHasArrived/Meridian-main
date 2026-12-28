import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import type {
  BulkResolveSecurityMasterConflictsResult, ResolveConflictRequest, SecurityMasterConflict, SecurityMasterTrustSnapshot
} from "@/types";
import type { SecurityConflictResolutionResult, SecurityMasterServices } from "./accounting-screen.security-master";
import type { SecurityReviewScope } from "./security-master-review-evidence";

export function useSecurityConflictQueue(
  active: boolean, reviewKey: string, scope: SecurityReviewScope, services: SecurityMasterServices,
  snapshot: SecurityMasterTrustSnapshot | null, refreshEvidence: () => void
) {
  const [conflicts, setConflicts] = useState<SecurityMasterConflict[] | null>(null);
  const [conflictsLoading, setConflictsLoading] = useState(false);
  const [conflictsError, setConflictsError] = useState<ApiErrorDisplay | null>(null);
  const [conflictResolvingId, setConflictResolvingId] = useState<string | null>(null);
  const [conflictActionError, setConflictActionError] = useState<ApiErrorDisplay | null>(null);
  const reading = useRef<AbortController | null>(null);
  const writing = useRef<AbortController | null>(null);
  const { operator, fundProfileId } = scope;
  const preview = useMemo(() => {
    const rows = snapshot?.conflictAssessments ?? [];
    return { rows, eligible: rows.filter(row => row.isBulkEligible) };
  }, [snapshot]);

  const readQueue = useCallback(async () => {
    if (!active || writing.current) return;
    reading.current?.abort();
    const current = new AbortController();
    reading.current = current;
    setConflictsLoading(true);
    setConflictsError(null);
    try {
      const rows = await services.getConflicts({ signal: current.signal });
      if (!current.signal.aborted) setConflicts(rows);
    } catch (error) {
      if (!current.signal.aborted) {
        setConflicts(null);
        setConflictsError(describeApiError(error, "Identifier conflicts failed to load."));
      }
    } finally {
      if (!current.signal.aborted) {
        reading.current = null;
        setConflictsLoading(false);
      }
    }
  }, [active, services]);

  const refreshConflicts = useCallback(async () => {
    if (!active || writing.current) return;
    refreshEvidence();
    await readQueue();
  }, [active, readQueue, refreshEvidence]);
  useOnGlobalRefresh(refreshConflicts);

  useEffect(() => {
    setConflictResolvingId(null);
    setConflictActionError(null);
    setConflictsError(null);
    setConflicts(null);
    setConflictsLoading(false);
    void readQueue();
    return () => {
      reading.current?.abort();
      reading.current = null;
      writing.current?.abort();
      writing.current = null;
    };
  }, [reviewKey, readQueue]);

  const resolveConflict = useCallback(async (
    conflictId: string, resolution: ResolveConflictRequest["resolution"], reason: string, reviewFund?: string
  ): Promise<SecurityConflictResolutionResult> => {
    if (!active || writing.current) return { ok: false, error: new Error("A decision cannot be submitted now.") };
    const request = new AbortController();
    writing.current = request;
    reading.current?.abort();
    reading.current = null;
    setConflictsLoading(false);
    setConflictResolvingId(conflictId);
    setConflictActionError(null);
    try {
      const updated = await services.resolveConflict({
        conflictId, resolution, resolvedBy: operator?.trim() || "operator", reason: reason.trim(),
        ...(resolution !== "Dismiss" && (fundProfileId || reviewFund) ? { fundProfileId: fundProfileId || reviewFund } : {})
      }, { signal: request.signal });
      if (request.signal.aborted) return { ok: false, error: new Error("Selection changed.") };
      setConflicts(current => current?.map(row => row.conflictId === conflictId ? updated : row) ?? current);
      refreshEvidence();
      return { ok: true, conflict: updated };
    } catch (error) {
      if (!request.signal.aborted) setConflictActionError(describeApiError(error, "Conflict resolution failed."));
      return { ok: false, error };
    } finally {
      if (writing.current === request) {
        writing.current = null;
        setConflictResolvingId(null);
      }
    }
  }, [active, services, refreshEvidence, operator, fundProfileId]);

  const disabledReason = !operator?.trim() ? "Sign in to apply resolutions."
    : !fundProfileId || !snapshot?.downstreamImpact?.isScoped ? "Select a verified fund to apply resolutions."
    : !services.resolveBulk || !active || conflictsError || !conflicts ? "Refresh the conflict list before applying resolutions."
    : conflictsLoading || conflictResolvingId ? "Wait for the current request to finish."
    : preview.eligible.length === 0 ? "No eligible conflicts in this selection." : null;

  const apply = async (reason: string): Promise<BulkResolveSecurityMasterConflictsResult> => {
    if (disabledReason || writing.current || !services.resolveBulk || !operator || !fundProfileId) {
      throw new Error("Bulk resolution is unavailable for this selection.");
    }

    const request = new AbortController();
    writing.current = request;
    setConflictResolvingId("bulk");
    setConflictActionError(null);
    try {
      const result = await services.resolveBulk({
        conflictIds: preview.eligible.map(row => row.conflict.conflictId),
        resolvedBy: operator.trim(), reason: reason.trim() || null, fundProfileId
      }, { signal: request.signal });
      request.signal.throwIfAborted();
      writing.current = null;
      await refreshConflicts();
      return result;
    } finally {
      if (writing.current === request) writing.current = null;
      if (!request.signal.aborted) setConflictResolvingId(null);
    }
  };

  return {
    conflicts, conflictsLoading, conflictsError, conflictResolvingId, conflictActionError, refreshConflicts, resolveConflict,
    bulkReview: { ...preview, apply, disabledReason, fundProfileId, securityId: snapshot?.securityId ?? null }
  };
}
