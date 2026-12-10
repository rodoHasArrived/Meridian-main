import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { qualityDropsEndpoint } from "@/lib/workstation-endpoints";

/** `GET /api/quality/drops`: pipeline events discarded under backpressure since the host started. */
export interface QualityDroppedEvents {
  /** False when the host keeps no drop audit trail; the zero total then means "not counted". */
  configured?: boolean;
  totalDropped: number;
  dropsBySymbol: Record<string, number>;
  /** Dropped events counted in the total that have no line in the audit file. */
  auditRecordsNotWritten?: number;
  auditFilePath?: string;
  message?: string;
  timestamp: string;
}

/** Events the pipeline discarded under backpressure since the host started. */
export function getQualityDroppedEvents(options: ApiRequestOptions = {}): Promise<QualityDroppedEvents> {
  return apiGetJson<QualityDroppedEvents>(qualityDropsEndpoint(), { ...options, allowDevelopmentFallback: false });
}
