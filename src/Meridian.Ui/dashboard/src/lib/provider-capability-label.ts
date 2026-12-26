/** Capability names arrive as PascalCase kinds; the operator reads them as words. */
export function capabilityLabel(capability: string): string {
  if (capability === "PnLStream") return "P&L stream";
  // The kind predates the separate margin requirements and financing terms; it is the loan alone.
  if (capability === "MarginAndFinancing") return "Margin loan";
  const words = capability.replace(/([a-z])([A-Z])/g, "$1 $2").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}
