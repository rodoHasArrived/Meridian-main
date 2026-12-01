import { apiGetJson } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

/** One date where a declared factor schedule disagrees with another source (Security Master Priority 5, B1). */
export interface SecurityFactorDriftDate {
  asOfDate: string;
  scheduleFactor: number;
  paydownFactor?: number | null;
  paydownCorpActId?: string | null;
  currentFactor?: number | null;
  observedFactor?: number | null;
  maxDifference: number;
}
export interface SecurityFactorDriftRow { securityId: string; displayName: string; dates: SecurityFactorDriftDate[] }
export interface SecurityFactorDriftReport {
  generatedAt: string;
  assetClass: string;
  securitiesScanned: number;
  securitiesWithDrift: number;
  datesWithDrift: number;
  truncated: boolean;
  rows: SecurityFactorDriftRow[];
}

/** Read-only factor-drift report over StructuredCredit records. */
export function getSecurityFactorDrift(signal?: AbortSignal): Promise<SecurityFactorDriftReport> {
  return apiGetJson<SecurityFactorDriftReport>(UI_API_ROUTES.SecurityMasterFactorDrift, { signal, allowDevelopmentFallback: false }).then(report => {
    if (!report || !Array.isArray(report.rows)) throw new Error("The factor-drift report is incomplete.");
    return report;
  });
}
