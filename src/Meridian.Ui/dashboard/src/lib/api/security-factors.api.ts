import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { getJson, postJson, postJsonDocument } from "./http-client";

export type FactorInput = { effectiveDate: string; factor: string; source: string; evidenceRef: string };
export type FactorObservation = {
  observationId: string; securityId: string; effectiveDate: string; factor: number;
  source: string; evidenceRef?: string | null; recordedAt: string; recordedBy: string;
};
type FactorReceipt = {
  observation: FactorObservation;
  caseStatus: "NotRequired" | "Opened" | "AlreadyRecorded" | "Unconfirmed";
  isRestatement?: boolean; priorFactor?: number | null; recovery?: string;
};

const endpoint = (id: string) => routeWithParam(UI_API_ROUTES.SecurityMasterFactorObservations, "securityId", id);
export const validFactor = (text: string) => /^(?:0(?:\.\d{1,12})?|1(?:\.0{1,12})?)$/.test(text);

function assertObservation(id: string, row: FactorObservation) {
  if (!row?.securityId || row.securityId.toLowerCase() !== id.toLowerCase() || !row.observationId
      || !row.effectiveDate || !Number.isFinite(row.factor) || row.factor < 0 || row.factor > 1
      || !row.source || !row.recordedAt || !row.recordedBy) {
    throw new Error("The response does not identify a complete observation for this security.");
  }
}

export async function listPoolFactors(id: string, signal: AbortSignal) {
  const rows = await getJson<FactorObservation[]>(endpoint(id), { signal, requireCompleteResponse: true, allowDevelopmentFallback: false });
  rows.forEach(row => assertObservation(id, row));
  return rows;
}

function verifyReceipt(id: string, result: FactorReceipt) {
  assertObservation(id, result?.observation);
  if (!["NotRequired", "Opened", "AlreadyRecorded", "Unconfirmed"].includes(result.caseStatus))
    throw new Error("The review case outcome could not be confirmed.");
  return result;
}

export async function recordPoolFactor(id: string, input: FactorInput) {
  if (!validFactor(input.factor)) throw new Error("Enter a fraction from 0 to 1 with at most 12 decimal places.");
  // The validated decimal is sent exactly as entered. Only non-numeric fields are JSON strings.
  const fields = JSON.stringify({ effectiveDate: input.effectiveDate, source: input.source.trim(), evidenceRef: input.evidenceRef.trim() || null });
  const payload = fields.slice(0, -1) + ',"factor":' + input.factor + '}';
  const result = verifyReceipt(id, await postJsonDocument<FactorReceipt>(endpoint(id), payload));
  if (result.observation.effectiveDate !== input.effectiveDate || result.observation.source !== input.source.trim()
      || result.observation.factor.toFixed(12) !== Number(input.factor).toFixed(12))
    throw new Error("The recorded factor differs from the requested observation.");
  return result;
}

export async function recoverPoolFactorCase(id: string, observationId: string) {
  const route = routeWithParam(UI_API_ROUTES.SecurityMasterFactorRecoverCase, "securityId", id);
  const result = verifyReceipt(id, await postJson<FactorReceipt>(routeWithParam(route, "observationId", observationId)));
  if (result.observation.observationId !== observationId) throw new Error("Unexpected recovery receipt.");
  return result;
}
