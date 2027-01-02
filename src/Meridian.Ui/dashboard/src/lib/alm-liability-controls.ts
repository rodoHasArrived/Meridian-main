import { equalExactDecimals, formatExactDecimal, sumExactDecimals } from "./exact-financial-value";
import { isIsoDate } from "./reporting-periods";
import type { AlmLiabilityCashFlow, AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";

type Payment = Omit<AlmLiabilityCashFlow, "category" | "note">;
type Run = Pick<AssetLiabilityAnalysisResult, "analysisStart" | "horizonEnd" | "ladders">;

// Never recover precision by stringifying a legacy JSON number.
function exact(value: unknown): value is string {
  return typeof value === "string" && /^\d{1,29}(?:\.\d{1,28})?$/.test(value);
}

function subtotal(rows: Payment[]) {
  const amounts = rows.map(row => row.amount).filter(exact);
  return { count: rows.length, missing: rows.length - amounts.length,
    known: amounts.length || !rows.length ? sumExactDecimals(amounts) : null };
}

export function liabilityControls(flows: Payment[], run?: Run) {
  const ids = new Set<string>();
  const groups = new Map<string, Payment[]>();
  if (!Array.isArray(flows) || !flows.length || (run && (!isIsoDate(run.analysisStart) ||
    !isIsoDate(run.horizonEnd) || run.analysisStart > run.horizonEnd || !Array.isArray(run.ladders) ||
    run.ladders.some(l => !l || typeof l.currency !== "string" || !/^[A-Z]{3}$/.test(l.currency))))) return null;
  for (const flow of flows) {
    if (!flow || typeof flow.flowId !== "string" || !flow.flowId.trim() || ids.has(flow.flowId) ||
        !isIsoDate(flow.paymentDate) || typeof flow.currency !== "string" || !/^[A-Z]{3}$/.test(flow.currency) ||
        !["Contractual", "Projected"].includes(flow.basis) ||
        (flow.amount !== null && !exact(flow.amount))) return null;
    ids.add(flow.flowId);
    const key = flow.currency + " " + flow.basis;
    const group = groups.get(key) ?? [];
    group.push(flow);
    groups.set(key, group);
  }
  const rows = [...groups].map(([key, group]) => ({
    key, all: subtotal(group),
    included: run && subtotal(group.filter(f => f.paymentDate <= run.horizonEnd)),
    later: run && subtotal(group.filter(f => f.paymentDate > run.horizonEnd))
  }));
  return { rows, issues: run ? checkPeriods(flows, run) : [] };
}

// Compare the base ladder only. Equal lifetime totals can hide a shift between periods.
function checkPeriods(flows: Payment[], run: Run) {
  const issues: string[] = [];
  const byCurrency = new Map<string, Payment[]>();
  for (const flow of flows) {
    const list = byCurrency.get(flow.currency) ?? [];
    list.push(flow);
    byCurrency.set(flow.currency, list);
  }
  const currencies = new Set([...byCurrency.keys(), ...run.ladders.map(l => l.currency)]);
  for (const currency of currencies) {
    const ladders = run.ladders.filter(l => l.currency === currency);
    const buckets = ladders[0]?.buckets;
    if (ladders.length !== 1 || !Array.isArray(buckets) || !buckets.length || buckets.some(b => !b) ||
        buckets[0].start !== run.analysisStart || buckets.at(-1)?.end !== run.horizonEnd ||
        buckets.some((b, i) => !isIsoDate(b.start) || !isIsoDate(b.end) || b.end < b.start ||
          (i > 0 && Date.parse(b.start) - Date.parse(buckets[i - 1].end) !== 86_400_000))) {
      issues.push(currency + " · Missing, duplicate or discontinuous ladder");
      continue;
    }
    const payments = (byCurrency.get(currency) ?? []).sort((a, b) => a.paymentDate.localeCompare(b.paymentDate));
    let index = 0;
    for (const bucket of buckets) {
      const from = index;
      // The first period also takes every overdue payment.
      while (index < payments.length && payments[index].paymentDate <= bucket.end) index++;
      const { known, missing } = subtotal(payments.slice(from, index));
      // AssetLiabilityEngine.Ladder rounds once per bucket, away from zero at the midpoint.
      // An all-missing period has an empty known component and a separate missing count.
      const rounded = formatExactDecimal(known ?? "0", { currency })?.replaceAll(",", "");
      if (missing !== bucket.unavailableLiabilityFlows || !exact(bucket.knownLiabilityPayments) ||
          !equalExactDecimals(rounded, bucket.knownLiabilityPayments)) {
        issues.push(currency + " · Period ending " + bucket.end + " differs. Schedule vs ladder, known " +
          (rounded ?? "unavailable") + " vs " + (exact(bucket.knownLiabilityPayments) ? bucket.knownLiabilityPayments : "unavailable") +
          ", missing " + missing + " vs " + bucket.unavailableLiabilityFlows);
      }
    }
    if (payments.length - index !== ladders[0].liabilityFlowsBeyondHorizon)
      issues.push(currency + " · Payment count after the horizon differs");
  }
  return issues;
}
