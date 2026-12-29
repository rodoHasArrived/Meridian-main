import type { InactiveRiskControl } from "@/types";

/** Names the limits that check nothing, so an unset limit is not read as a passed one. */
export function describeInactiveControls(inactive: InactiveRiskControl[] | undefined): string {
  if (!inactive?.length) return "";
  const names = inactive.map((control) => `${control.ruleName}${control.requiredForLive ? " (required for live)" : ""}`);
  return ` Not enforcing because no value is set: ${names.join(", ")}.`;
}
