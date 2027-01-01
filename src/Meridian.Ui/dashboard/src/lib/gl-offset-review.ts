import { exactDecimalText, parseExactDecimal } from "@/lib/exact-financial-value";
import type { AccountingSystemReconciliationSummary } from "@/types";

// Match the contract's decimal scale. Never reconstruct exact fields from JSON numbers.
function units(value: string | null | undefined) {
  if (typeof value !== "string" || !/^-?\d{1,29}(?:\.\d{1,28})?$/.test(value)) return null;
  const parsed = parseExactDecimal(value);
  return parsed && parsed.coefficient * 10n ** BigInt(28 - parsed.scale);
}

function amount(coefficient: bigint) {
  return exactDecimalText({ coefficient, scale: 28 }).replace(/0+$/, "").replace(/\.$/, "");
}

const magnitude = (value: bigint) => value < 0n ? -value : value;
const smaller = (a: bigint, b: bigint) => a < b ? a : b;

export function reviewGlOffsets(run: AccountingSystemReconciliationSummary) {
  const scope = [run.providerId, run.fundProfileId, run.importId, run.reconciliationId,
    run.periodStart, run.periodEnd, run.generatedAtUtc];
  const unavailable = (reason: string) => ({ kind: "unavailable" as const, reason });
  if (!scope.every(value => value?.trim()) || !run.rows.length || run.periodStart > run.periodEnd)
    return unavailable("A dated reconciliation with provider, fund, import and rows is required.");

  const codes = new Set<string>();
  const ids = new Set<string>();
  const lines = [];
  let currency = "";
  let positive = 0n, negative = 0n, within = 0n, matched = 0;
  let ed = 0n, ec = 0n, md = 0n, mc = 0n;
  for (const row of run.rows) {
    const code = row.accountCode?.trim().toUpperCase();
    const id = row.rowId?.trim();
    if (!code || !id || codes.has(code) || ids.has(id))
      return unavailable("Missing or duplicate account codes or row IDs. Check the mapping.");
    codes.add(code);
    ids.add(id);
    if (!["Matched", "Variance", "ReviewRequired"].includes(row.status))
      return unavailable(code + " needs two comparable source rows. Check missing accounts and status.");
    const unit = row.externalCurrency?.trim().toUpperCase();
    if (!unit || !/^[A-Z]{3}$/.test(unit) || unit !== row.meridianCurrency?.trim().toUpperCase()
      || unit !== row.currency?.trim().toUpperCase() || (currency && unit !== currency))
      return unavailable(code + " lacks a common currency. Check both sources and separate currencies.");
    currency = unit;
    const a = units(row.externalDebitExact), b = units(row.externalCreditExact);
    const c = units(row.meridianDebitExact), d = units(row.meridianCreditExact);
    if (a === null || b === null || c === null || d === null)
      return unavailable(code + " needs exact debit and credit amounts from both sources.");
    ed += a;
    ec += b;
    md += c;
    mc += d;
    const debit = a - c, credit = b - d, net = debit - credit;
    if (net !== units(row.varianceExact))
      return unavailable(code + " has a missing or inconsistent variance or status. Review the source row.");
    if (row.status === "Matched") matched++;
    // Same-sign debit and credit differences cancel inside one account before accounts are added.
    const internal = (debit > 0n) === (credit > 0n) ? smaller(magnitude(debit), magnitude(credit)) : 0n;
    within += internal;
    if (net > 0n) positive += net;
    else negative -= net;
    if (debit || credit || row.status !== "Matched") {
      lines.push({ row, debit: amount(debit), credit: amount(credit), net: amount(net), internal: amount(internal) });
    }
  }
  if (matched !== run.matchedCount || run.breakCount !== run.rows.length - matched)
    return unavailable("Row counts disagree with the reported status counts. Check the full run.");
  const totals = [run.totalExternalDebitsExact, run.totalExternalCreditsExact,
    run.totalMeridianDebitsExact, run.totalMeridianCreditsExact].map(units);
  const gaps = [ed, ec, md, mc].map((sum, i) => {
    const total = totals[i];
    return total == null ? "unknown" : amount(total - sum);
  });
  if (gaps.some(gap => gap !== "0"))
    return unavailable("Reported totals less rows (external debit, external credit, ledger debit, ledger credit) in "
      + currency + ": " + gaps.join(", ") + ". Check exact totals and coverage.");
  return { kind: "review" as const, scope: scope.join(" · "), mapping: run.appliedMappingProfileId,
    currency, lines, positive: amount(positive), negative: amount(-negative), within: amount(within),
    across: amount(smaller(positive, negative)), net: amount(positive - negative) };
}
