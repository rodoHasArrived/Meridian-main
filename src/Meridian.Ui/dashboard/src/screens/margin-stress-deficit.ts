/** Exact v3 solver verdict. An unsolved sale still means the account has a deficit. */
export function cureDeficit(status: string): boolean | null {
  switch (status) {
    case "NoDeficit": return false;
    case "Solved":
    case "ExceedsLongHoldings":
    case "ReductionDoesNotHelp":
    case "NoLinearLongs":
    case "PrecisionUnrepresentable": return true;
    default: return null;
  }
}
