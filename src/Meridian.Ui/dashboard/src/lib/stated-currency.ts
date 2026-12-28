/**
 * A currency code as typed, ready to send. Case is folded except where it carries meaning: "GBp" is
 * pence and "ZAr" is cents, so upper-casing them would name a unit a hundred times larger. The server
 * keeps pence as GBX and refuses minor units without an accepted code.
 */
export function statedCurrencyCode(text: string): string {
  const stated = text.trim();
  return /^[A-Z]{2}[a-z]$/.test(stated) ? stated : stated.toUpperCase();
}
