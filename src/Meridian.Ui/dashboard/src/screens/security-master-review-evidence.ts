import { useCallback, useEffect, useMemo, useState } from "react";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import type { InstrumentPassport, SecurityMasterTrustSnapshot } from "@/types";
import type { SecurityMasterDrillInServices } from "./accounting-screen.security-master";

export interface SecurityReviewScope {
  fundProfileId: string | null;
  operator: string | null;
  sessionKey: string;
}

export interface ScopedSecurityRequest {
  fundProfileId: string | null;
  signal: AbortSignal;
}

function sameId(left?: string | null, right?: string | null) {
  return Boolean(left && right && left.toLowerCase() === right.toLowerCase());
}

function matchesFund(binding: string | null | undefined, fund: string | null) {
  return !binding?.trim() || sameId(binding.trim(), fund);
}

function matchesImpact(usage: { isScoped?: boolean; fundProfileId?: string | null } | null | undefined, fund: string | null) {
  return (!usage?.isScoped || Boolean(usage.fundProfileId?.trim())) && matchesFund(usage?.fundProfileId, fund);
}

function matchesPassport(passport: InstrumentPassport, securityId: string, fund: string | null) {
  if (!sameId(passport.securityId, securityId) || (passport.identity && !sameId(passport.identity.securityId, securityId))) return false;
  if (!matchesImpact(passport.usage, fund)) return false;

  const model = passport.operatingModel;
  return !model || (sameId(model.securityId, securityId) && matchesFund(model.fundProfileId, fund) &&
    model.entitlementApplicability.every(row =>
      (!row.securityId || sameId(row.securityId, securityId)) && matchesFund(row.fundProfileId, fund)));
}

export function matchesSelection(snapshot: SecurityMasterTrustSnapshot, securityId: string, fund: string | null) {
  if (!sameId(snapshot.securityId, securityId) || (snapshot.security && !sameId(snapshot.security.securityId, securityId))) return false;
  if (snapshot.identity && !sameId(snapshot.identity.securityId, securityId)) return false;
  if (!matchesImpact(snapshot.downstreamImpact, fund)) return false;
  if (snapshot.instrumentPassport && !matchesPassport(snapshot.instrumentPassport, securityId, fund)) return false;

  const ids = new Set<string>();
  return (snapshot.conflictAssessments ?? []).every(({ conflict }) => {
    const id = conflict.conflictId?.trim().toLowerCase();
    if (!id || id === "00000000-0000-0000-0000-000000000000" || ids.has(id) || !sameId(conflict.securityId, securityId)) return false;
    ids.add(id);
    return true;
  });
}

interface ReadResult<T> {
  selection: object;
  value: T | null;
  error: ApiErrorDisplay | null;
}

/** Keep evidence from the previous selection out of the render before the new effect starts. */
export function useSecurityReviewEvidence(
  active: boolean, id: string | null, scope: SecurityReviewScope, services: SecurityMasterDrillInServices
) {
  const [refresh, setRefresh] = useState(0);
  const refreshEvidence = useCallback(() => setRefresh(value => value + 1), []);
  const selection = useMemo(() => ({
    securityId: active ? id : null, fundProfileId: scope.fundProfileId?.trim() || null, operator: scope.operator,
    sessionKey: scope.sessionKey, refresh, services
  }), [active, id, scope.fundProfileId, scope.operator, scope.sessionKey, refresh, services]);
  const [trust, setTrust] = useState<ReadResult<SecurityMasterTrustSnapshot> | null>(null);
  const [passport, setPassport] = useState<ReadResult<InstrumentPassport> | null>(null);

  useEffect(() => {
    const { securityId, fundProfileId } = selection;
    if (!securityId) return;
    const controller = new AbortController();
    const request = { signal: controller.signal, fundProfileId };
    void selection.services.getTrustSnapshot(securityId, request).then(value => {
      if (controller.signal.aborted) return;
      if (!matchesSelection(value, securityId, fundProfileId)) {
        setTrust({ selection, value: null, error: { summary: "Trust snapshot did not match this selection.", details: [] } });
        return;
      }
      setTrust({ selection, value, error: null });
    }).catch(error => {
      if (!controller.signal.aborted) setTrust({ selection, value: null, error: describeApiError(error, "Trust snapshot failed to load.") });
    });

    void selection.services.getInstrumentPassport(securityId, request).then(value => {
      if (controller.signal.aborted) return;
      if (!matchesPassport(value, securityId, fundProfileId)) {
        setPassport({ selection, value: null, error: { summary: "Instrument passport did not match this selection.", details: [] } });
        return;
      }
      setPassport({ selection, value, error: null });
    }).catch(error => {
      if (!controller.signal.aborted) setPassport({ selection, value: null, error: describeApiError(error, "Instrument passport failed to load.") });
    });
    return () => controller.abort();
  }, [selection]);

  return {
    trustSnapshot: trust?.selection === selection ? trust.value : null,
    trustSnapshotError: trust?.selection === selection ? trust.error : null,
    trustSnapshotLoading: !!selection.securityId && trust?.selection !== selection,
    instrumentPassport: passport?.selection === selection ? passport.value : null,
    instrumentPassportError: passport?.selection === selection ? passport.error : null,
    instrumentPassportLoading: !!selection.securityId && passport?.selection !== selection,
    refreshEvidence
  };
}
