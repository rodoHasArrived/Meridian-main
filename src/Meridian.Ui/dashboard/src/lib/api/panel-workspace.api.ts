/**
 * Reads used by workspace panels that no other screen shares. Development fixtures are refused:
 * a panel shows retained records for the exact context printed on it, or says it has none.
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import {
  RISK_API_ENDPOINTS,
  workstationRunHistoryEndpoint,
  workstationSecurityMasterEconomicDefinitionEndpoint,
  workstationSecurityMasterHistoryEndpoint
} from "@/lib/workstation-endpoints";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { RiskRuleStatus, StrategyRunSummary } from "@/types";

/** Mirrors SecurityEconomicDefinitionRecord in Meridian.Contracts. */
export interface SecurityDefinitionRecord {
  securityId: string;
  assetClass: string;
  assetFamily: string | null;
  subType: string;
  typeName: string;
  issuerType: string | null;
  riskCountry: string | null;
  status: string;
  displayName: string;
  currency: string;
  classification: Record<string, unknown> | null;
  commonTerms: Record<string, unknown> | null;
  economicTerms: Record<string, unknown> | null;
  version: number;
  effectiveFrom: string;
  effectiveTo: string | null;
  identifiers: { kind: string; value: string; isPrimary: boolean; validFrom?: string | null; validTo?: string | null }[];
}

/** Mirrors SecurityTermsAsOf: the terms in force at one instant, as they were known at another. */
export interface SecurityTermsAsOf {
  securityId: string;
  validAt: string;
  knownAt: string;
  streamVersion: number;
  assertedValidFrom: string;
  recordedAt: string;
  definition: SecurityDefinitionRecord;
}

export interface SecurityChangeRecord {
  streamVersion: number;
  eventType: string;
  eventTimestamp: string;
  actor: string;
}

export interface SecurityFieldSource {
  fieldPath: string;
  sourceSystem: string;
  asOf: string | null;
  recordedAt: string;
  origin: string;
}

/** The host returns at most this many changes, oldest first. */
export const MAX_SECURITY_CHANGES = 500;

const authoritative = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
const forSecurity = (route: string, securityId: string) => route.replace("{securityId:guid}", encodeURIComponent(securityId));

export function getSecurityDefinitionRecord(securityId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<SecurityDefinitionRecord>(workstationSecurityMasterEconomicDefinitionEndpoint(securityId), authoritative(options));
}

export function getSecurityTermsAsOf(securityId: string, query: { validAt: string; knownAt: string }, options: ApiRequestOptions = {}) {
  const search = new URLSearchParams(query);
  return apiGetJson<SecurityTermsAsOf>(`${forSecurity(UI_API_ROUTES.SecurityMasterTermsAsOf, securityId)}?${search}`, authoritative(options));
}

export function getSecurityChanges(securityId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<SecurityChangeRecord[]>(
    `${workstationSecurityMasterHistoryEndpoint(securityId)}?take=${MAX_SECURITY_CHANGES}`, authoritative(options));
}

export function getSecurityFieldSources(securityId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<SecurityFieldSource[]>(forSecurity(UI_API_ROUTES.SecurityMasterFieldProvenance, securityId), authoritative(options));
}

export function getRetainedRuns(limit: number, options: ApiRequestOptions = {}) {
  return apiGetJson<StrategyRunSummary[]>(workstationRunHistoryEndpoint({ limit }), authoritative(options));
}

export function getRiskRuleStatuses(options: ApiRequestOptions = {}) {
  return apiGetJson<RiskRuleStatus[]>(RISK_API_ENDPOINTS.rules, authoritative(options));
}
