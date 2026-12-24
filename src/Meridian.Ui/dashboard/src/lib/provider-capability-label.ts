/** Capability names arrive as PascalCase kinds; the operator reads them as words. */
export function capabilityLabel(capability: string): string {
  if (capability === "PnLStream") return "P&L stream";
  const words = capability.replace(/([a-z])([A-Z])/g, "$1 $2").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}
