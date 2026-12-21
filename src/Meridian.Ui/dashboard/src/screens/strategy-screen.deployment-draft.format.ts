import { isApiError } from "@/lib/api-errors";

export const DRAFT_READINESS: Record<string, { label: string; severity: "ready" | "review" | "info" }> = {
  citable: { label: "Can be cited", severity: "ready" },
  blocked: { label: "Blocked", severity: "review" },
  "gate-blocked": { label: "Promotion gate refuses the run", severity: "review" },
  approved: { label: "Cited by a promotion", severity: "info" },
  withdrawn: { label: "Withdrawn", severity: "info" }
};

export const DRAFT_SEVERITY: Record<string, { label: string; severity: "ready" | "review" | "info" }> = {
  blocking: { label: "Blocks citation", severity: "review" },
  review: { label: "To review", severity: "info" },
  information: { label: "Note", severity: "info" }
};

export interface DeploymentDraftForm {
  name: string;
  plannedCapital: string;
  currency: string;
  lossTolerance: string;
  feedReference: string;
  evaluationSchedule: string;
  parameterChanges: string;
  notes: string;
}

export interface BuiltDeploymentDraft {
  name: string;
  plannedCapital: number;
  currency: string | null;
  lossTolerance: number | null;
  feedReference: string | null;
  evaluationSchedule: string | null;
  parameterOverrides: Record<string, string>;
  notes: string | null;
}

/** Plain decimals only: Number() would also accept "0x10" and "1e3". Blank is null, never zero. */
function readAmount(text: string, name: string, errors: string[]): number | null {
  const trimmed = text.trim().replaceAll(",", "");
  if (!trimmed) return null;
  const value = /^\d+(\.\d+)?$/.test(trimmed) ? Number(trimmed) : Number.NaN;
  if (!Number.isFinite(value)) {
    errors.push(`${name} is not an amount.`);
    return null;
  }
  return value;
}

/**
 * Reads the form into a request. Parameter changes are one `name=value` per line. A blank loss
 * tolerance states none; text that is not a number is an error, never a silent zero.
 */
export function buildDeploymentDraft(form: DeploymentDraftForm): { draft: BuiltDeploymentDraft | null; errors: string[] } {
  const errors: string[] = [];
  const name = form.name.trim();
  if (!name) errors.push("Name the draft.");
  const plannedCapital = readAmount(form.plannedCapital, "Planned capital", errors);
  if (plannedCapital === null && !errors.some((error) => error.startsWith("Planned capital"))) errors.push("State the planned capital.");
  if (plannedCapital !== null && plannedCapital <= 0) errors.push("Planned capital must be greater than zero.");
  const lossTolerance = readAmount(form.lossTolerance, "Loss tolerance", errors);

  const parameterOverrides: Record<string, string> = {};
  for (const line of form.parameterChanges.split("\n").map((item) => item.trim()).filter(Boolean)) {
    const at = line.indexOf("=");
    const key = at > 0 ? line.slice(0, at).trim() : "";
    const value = at > 0 ? line.slice(at + 1).trim() : "";
    if (!key || !value) errors.push(`"${line}" is not a parameter change. Write name=value.`);
    else if (key in parameterOverrides) errors.push(`Parameter ${key} is listed more than once.`);
    else parameterOverrides[key] = value;
  }

  if (errors.length > 0 || plannedCapital === null) return { draft: null, errors };
  return {
    draft: {
      name,
      plannedCapital,
      currency: form.currency.trim().toUpperCase() || null,
      lossTolerance,
      feedReference: form.feedReference.trim() || null,
      evaluationSchedule: form.evaluationSchedule.trim() || null,
      parameterOverrides,
      notes: form.notes.trim() || null
    },
    errors
  };
}

/** The reasons the server gave for refusing a draft command, or the fallback when it gave none. */
export function draftErrorMessages(error: unknown, fallback: string): string[] {
  if (isApiError(error) && error.responseBody) {
    try {
      const body = JSON.parse(error.responseBody) as { errors?: unknown; error?: unknown };
      if (Array.isArray(body.errors)) {
        const messages = body.errors.filter((item): item is string => typeof item === "string" && item.trim().length > 0);
        if (messages.length > 0) return messages;
      }
      if (typeof body.error === "string" && body.error.trim()) return [body.error];
    } catch {
      // Not JSON: fall through to the status-based message.
    }
  }
  if (isApiError(error) && error.status === 403) return ["Recording a deployment draft needs permission to manage strategies."];
  return [fallback];
}
