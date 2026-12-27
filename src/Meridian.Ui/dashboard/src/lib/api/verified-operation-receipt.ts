// Reads the operation receipt a command endpoint returns with a refusal status (423, 409, 404,
// 500, 503). The receipt carries the reason; the bare status does not.
import { isApiError } from "@/lib/api-errors";
import type { VerifiedOperationOutcome } from "@/types";

function isReceipt(value: unknown): value is VerifiedOperationOutcome {
  if (!value || typeof value !== "object") return false;
  const candidate = value as Record<string, unknown>;
  return typeof candidate.operationId === "string"
    && typeof candidate.operationKind === "string"
    && typeof candidate.state === "string"
    && Array.isArray(candidate.issues);
}

/** The receipt in a failed response's body, or null when the body is not a receipt. */
export function readRefusedOperationReceipt(error: unknown): VerifiedOperationOutcome | null {
  if (!isApiError(error) || !error.responseBody) return null;
  try {
    const parsed: unknown = JSON.parse(error.responseBody);
    return isReceipt(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/** Sends a command and returns its receipt whether the service completed it or refused it. */
export async function sendForOperationReceipt(send: () => Promise<VerifiedOperationOutcome>): Promise<VerifiedOperationOutcome> {
  try {
    return await send();
  } catch (error) {
    const receipt = readRefusedOperationReceipt(error);
    if (receipt) return receipt;
    throw error;
  }
}
