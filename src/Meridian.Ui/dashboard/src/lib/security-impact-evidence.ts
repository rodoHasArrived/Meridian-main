import type { SecurityImpactPreviewReceipt } from "@/lib/api/security-impact-preview.api";
import { fromISO } from "@/lib/local-date";

// Keep wire tokens beside their original objects, never in the DTO or a subsequent command.
const numericTokens = new WeakMap<object, Map<string, string>>();

export function decodeImpactReceipt(body: string): SecurityImpactPreviewReceipt {
  return JSON.parse(body, function (this: object, key: string, value: unknown, context?: { source?: string }) {
    if (typeof value === "number" && context?.source) {
      let tokens = numericTokens.get(this);
      if (!tokens) {
        tokens = new Map();
        numericTokens.set(this, tokens);
      }
      tokens.set(key, context.source);
    }
    return value;
  });
}

/** Undefined denotes an absent field. Null means the browser could not reproduce an original numeric token. */
export function impactValueText(value: unknown, owner?: object, key?: string): string | undefined | null {
  if (value === undefined) return undefined;
  if (typeof value === "number") return owner && key != null ? numericTokens.get(owner)?.get(key) ?? null : null;
  const { rawJSON } = JSON as JSON & { rawJSON?: (token: string) => unknown };
  let missing = false;
  const rendered = JSON.stringify(value, function (this: object, field: string, child: unknown) {
    if (typeof child !== "number") return child;
    const token = numericTokens.get(this)?.get(field);
    if (token && rawJSON) return rawJSON(token);
    missing = true;
    return null;
  }, 2);
  return missing ? null : rendered;
}

// The host retains DateTimeOffset ticks. UTC-equivalent offsets may differ, including trailing fractional zeroes.
function impactInstant(value: string) {
  const match = /^(\d{4}-\d{2}-\d{2})T((?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d)(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})$/.exec(value);
  if (!match || !fromISO(match[1])) return null;
  const seconds = Date.parse(`${match[1]}T${match[2]}${match[4]}`);
  return Number.isFinite(seconds) ? `${seconds}.${(match[3] ?? "").padEnd(7, "0")}` : null;
}

export function matchesImpactInstant(actual: string, expected: string) {
  const requested = impactInstant(expected);
  return requested !== null && impactInstant(actual) === requested;
}
