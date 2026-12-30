import { currencyMinorUnits, exactDecimalText, parseExactDecimal } from "./exact-financial-value";
import { isIsoDate } from "./reporting-periods";
import type { AssetLiabilityAnalysisResult, AlmCurrencyLadder, AlmFundingStressCurrency } from "@/types/asset-liability.types";

// Common scale covers every .NET decimal. Reject lossy legacy JSON numbers.
const scale = 28;
function units(text: unknown) {
  if (typeof text !== "string" || text.length > 60 || !/^-?\d+(?:\.\d+)?$/.test(text)) return null;
  const n = parseExactDecimal(text);
  return n && n.scale <= scale ? n.coefficient * 10n ** BigInt(scale - n.scale) : null;
}

export function amount(coefficient: bigint) {
  return exactDecimalText({ coefficient, scale }).replace(/0+$/, "").replace(/\.$/, "");
}

function required(slack: bigint, quantum: bigint) {
  return slack >= 0n ? 0n : ((-slack + quantum - 1n) / quantum) * quantum;
}

function validate(row: AlmCurrencyLadder | AlmFundingStressCurrency, start: string, end: string, quantum: bigint) {
  const funding = row.retainedFunding;
  if (!row.isComplete || !funding || funding.currency !== row.currency ||
      !Array.isArray(funding.observations) || funding.observations[0]?.date !== start) return null;
  const reserve = units(funding.minimumReserve);
  if (reserve === null) return null;
  const points: { date: string; slack: bigint }[] = [];
  let peak = 0n;
  for (const point of funding.observations) {
    if (!point || !isIsoDate(point.date) || point.date <= (points.at(-1)?.date ?? "") || point.date > end) return null;
    const slack = units(point.reserveRelativeBalance);
    if (slack === null) return null;
    const gap = required(slack, quantum);
    const next = gap > peak ? gap : peak;
    if (units(point.increment) !== next - peak || units(point.requiredToDate) !== next) return null;
    points.push({ date: point.date, slack });
    peak = next;
  }
  if (units(funding.requiredFunding) !== peak) return null;
  return { reserve, points, peak };
}

// Check every dated close against its signed movements. Matching only the peak
// would miss a missing positive trough that constrains a proposed outflow.
function reconciles(run: AssetLiabilityAnalysisResult, ladder: AlmCurrencyLadder,
  path: NonNullable<ReturnType<typeof validate>>, stress?: AlmFundingStressCurrency, name?: string) {
  const opening = units(ladder.openingLiquidity);
  if (opening === null) return false;
  const { analysisStart: start, horizonEnd: end } = run;
  const movements = new Map<string, bigint>([[start, 0n]]);
  function add(date: string, value: bigint) {
    movements.set(date, (movements.get(date) ?? 0n) + value);
  }
  if (stress) {
    if (!Array.isArray(stress.movements)) return false;
    for (const flow of stress.movements) {
      if (flow.scenario !== name || flow.currency !== ladder.currency) return false;
      const date = flow.stressedEffectiveDate;
      if (date === null) {
        if (flow.securityId == null || flow.stressedAmount !== null) return false;
        continue;
      }
      if (!isIsoDate(date) || date < start) return false;
      if (date > end) continue;
      const value = units(flow.stressedAmount);
      if (value === null) return false;
      add(date, value);
    }
  } else {
    for (const asset of run.assets) {
      if (asset.currency !== ladder.currency) continue;
      if (asset.cashFlowsUnavailable || !Array.isArray(asset.cashFlows)) return false;
      for (const flow of asset.cashFlows) {
        if (flow.currency !== ladder.currency || flow.securityId !== asset.securityId || !isIsoDate(flow.paymentDate)) return false;
        if (flow.paymentDate <= start || flow.paymentDate > end) continue;
        const interest = units(flow.interest);
        const principal = units(flow.principal);
        if (interest === null || principal === null) return false;
        add(flow.paymentDate, interest + principal);
      }
    }
    for (const flow of run.liabilities) {
      if (flow.currency !== ladder.currency) continue;
      if (!isIsoDate(flow.paymentDate)) return false;
      if (flow.paymentDate > end) continue;
      const value = units(flow.amount);
      if (value === null) return false;
      add(flow.paymentDate < start ? start : flow.paymentDate, -value);
    }
  }
  if (movements.size !== path.points.length) return false;
  let slack = opening - path.reserve;
  return path.points.every(point => {
    const change = movements.get(point.date);
    if (change === undefined) return false;
    slack += change;
    return slack === point.slack;
  });
}

export function paymentEvidence(run: AssetLiabilityAnalysisResult, currency: string) {
  const { analysisStart: start, horizonEnd: end } = run;
  if (!isIsoDate(start) || !isIsoDate(end) || end < start || !/^[A-Z]{3}$/.test(currency) ||
      !Number.isFinite(Date.parse(run.generatedAt)) || !Number.isFinite(Date.parse(run.context.asOf)) ||
      !run.liabilityProfileId || !run.liabilityProfileVersion || !run.runId || !run.scope.accountId || !run.scope.bookId || !run.scope.tenantId || !run.scope.companyId ||
      !run.holdingsBatchId || !run.holdingsContentHash || !run.liabilityProfileContentSha256) return null;
  const precision = currencyMinorUnits(currency);
  const quantum = 10n ** BigInt(scale - precision);
  const bases = run.ladders.filter(row => row.currency === currency);
  if (bases.length !== 1) return null;
  const base = validate(bases[0], start, end, quantum);
  if (!base || !reconciles(run, bases[0], base)) return null;
  const paths = [{ ...base, name: "Base" }];
  const names = new Set(["base"]);
  for (const stress of run.fundingStresses ?? []) {
    const rows = stress.currencies.filter(row => row.currency === currency);
    const name = stress.definition.name.trim();
    if (rows.length !== 1 || !name || names.has(name.toLowerCase())) return null;
    const path = validate(rows[0], start, end, quantum);
    if (!path || path.reserve !== base.reserve || !reconciles(run, bases[0], path, rows[0], stress.definition.name)) return null;
    paths.push({ ...path, name });
    names.add(name.toLowerCase());
  }
  return { paths, start, end, quantum, precision, reserve: base.reserve };
}

type Evidence = NonNullable<ReturnType<typeof paymentEvidence>>;

export function comparePayment(evidence: Evidence, date: string, input: string) {
  const { start, end, quantum, paths } = evidence;
  const payment = units(input);
  if (!isIsoDate(date) || date < start || date > end || payment === null ||
      payment <= 0n || payment % quantum !== 0n || input.length > 30) return null;

  const rows = paths.map(({ name, points, peak }) => {
    let index = 0;
    while (index + 1 < points.length && points[index + 1].date <= date) index++;
    let low = points[index].slack;
    let binding = date;
    let breach: string | null = null;
    let earliest: string | null = date;
    // No cash change between observations. Each failed close rules out every
    // earlier proposal, including temporary recoveries that precede another dip.
    for (let i = index; i < points.length; i++) {
      const point = points[i];
      if (point.slack < low) {
        low = point.slack;
        binding = point.date;
      }
      if (point.slack < payment) {
        breach ??= i === index ? date : point.date;
        earliest = points[i + 1]?.date ?? null;
      }
    }
    const gap = required(low - payment, quantum);
    const after = gap > peak ? gap : peak;
    return { name, binding, low, breach, earliest, peak, after, margin: low - payment,
      atSettlement: points[index].slack - payment, carriedFrom: points[index].date };
  });
  const worst = rows.reduce((a, b) => a.low <= b.low ? a : b);
  const limit = worst.low < 0n ? null : (worst.low / quantum) * quantum;
  const earliest = rows.reduce<string | null>((latest, row) =>
    !latest || !row.earliest ? null : latest > row.earliest ? latest : row.earliest, date);
  return { rows, earliest, limit, binding: rows.filter(row => row.low === worst.low),
    remainder: earliest && limit !== null && limit > 0n && limit < payment ? payment - limit : null };
}
