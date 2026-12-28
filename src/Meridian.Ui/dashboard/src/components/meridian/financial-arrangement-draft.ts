import type { ArrangementDelayedDrawDraft } from "@/components/meridian/financial-arrangement-delayed-draw";
import { type ArrangementFeeDraft, feeChargeOptions } from "@/components/meridian/financial-arrangement-fee-rows";
import {
  ARRANGEMENT_DAY_COUNTS,
  type ArrangementFee,
  type ArrangementFloorCapBasis,
  type ArrangementPerspective,
  type ArrangementRateUnit,
  type ArrangementRepaymentKind,
  type FinancialArrangementDefinition,
  type FinancialArrangementTemplate
} from "@/types/financial-arrangement.types";

/** Payment frequencies the form offers, by months. */
export const ARRANGEMENT_FREQUENCIES = [["1", "Monthly"], ["3", "Quarterly"], ["6", "Semi-annual"], ["12", "Annual"], ["0", "Single period"]] as const;

/** One observed reference rate or contractual spread step beyond the first. */
export interface ArrangementFixingDraft { date: string; rate: string; source: string }
export interface ArrangementSpreadStepDraft { date: string; spread: string; reason: string }
/** One call or put beyond the first, or one dated change of a fixed rate. */
export interface ArrangementExerciseDraft { date: string; price: string }
export interface ArrangementRateRevisionDraft { date: string; rate: string; reason: string }

/** One editable explicit principal repayment row; values stay as typed until the server validates them. */
export interface ArrangementInstallmentDraft { paymentDate: string; amount: string }

export interface ArrangementDraft extends ArrangementDelayedDrawDraft {
  templateId: string;
  name: string;
  currency: string;
  startDate: string;
  maturityDate: string;
  /** End of a short first period; blank means every period is regular from the start date. */
  firstRegularDate?: string;
  paymentCalendarIds?: string;
  businessDayConvention?: string;
  accrualAdjusted?: boolean | null;
  paymentLag?: string;
  principal: string;
  paymentMonths: string;
  dayCount: string;
  rateUnit: ArrangementRateUnit;
  fixedRate: string;
  indexName: string;
  spread: string;
  floor: string;
  cap: string;
  /** What the floor and cap bound; optional so drafts saved before the choice existed stay assignable (all-in). */
  floorCapBasis?: ArrangementFloorCapBasis;
  fixingDate: string;
  fixingRate: string;
  fixingSource: string;
  repayment: ArrangementRepaymentKind;
  interestOnlyPeriods: string;
  /** Optional so drafts built before explicit schedules existed stay assignable (no rows). */
  installments?: ArrangementInstallmentDraft[];
  upfrontFee: string;
  firstCallDate: string;
  callPrice: string;
  /** Optional so drafts saved before puts existed stay assignable. */
  firstPutDate?: string;
  putPrice?: string;
  /** One optional contractual spread step (for example a margin step-up) from an accrual period start. */
  spreadStepDate?: string;
  spreadStepRate?: string;
  spreadStepReason?: string;
  /** Observations and spread steps after the first; optional so earlier drafts stay assignable. */
  moreFixings?: ArrangementFixingDraft[];
  moreSpreadSteps?: ArrangementSpreadStepDraft[];
  /** Fees without a dedicated field, further calls and puts, and dated fixed-rate changes. */
  otherFees?: ArrangementFeeDraft[];
  moreCalls?: ArrangementExerciseDraft[];
  morePuts?: ArrangementExerciseDraft[];
  rateRevisions?: ArrangementRateRevisionDraft[];
  chargeOpeningBalanceFee: boolean;
  openingBalanceFeeId: string;
  openingBalanceFeeRate: string;
  prepaymentPermitted: boolean;
  prepaymentFeeRate: string;
  /** Optional so drafts saved before payment-in-kind terms existed stay valid. */
  pikSharePercent?: string;
  perspective: ArrangementPerspective;
}

export const initialDraft: ArrangementDraft = {
  templateId: "", name: "Hypothetical arrangement", currency: "USD", startDate: "", maturityDate: "", firstRegularDate: "", principal: "",
  paymentCalendarIds: "", businessDayConvention: "", accrualAdjusted: null, paymentLag: "",
  paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "", indexName: "", spread: "", floor: "", cap: "",
  floorCapBasis: "AllInRate", spreadStepDate: "", spreadStepRate: "", spreadStepReason: "", moreFixings: [], moreSpreadSteps: [], otherFees: [], moreCalls: [], morePuts: [], rateRevisions: [],
  fixingDate: "", fixingRate: "", fixingSource: "", repayment: "Bullet", interestOnlyPeriods: "", installments: [], upfrontFee: "", firstCallDate: "", callPrice: "", firstPutDate: "", putPrice: "",
  chargeOpeningBalanceFee: false, openingBalanceFeeId: "", openingBalanceFeeRate: "",
  prepaymentPermitted: false, prepaymentFeeRate: "", pikSharePercent: "", perspective: "Lender", commitmentTerminationDate: "", draws: [], reductions: [], commitmentFeeRate: "", drawFeeRate: "", cancellationFeeRate: ""
};

const optional = (value: string) => (value.trim() === "" ? null : value.trim());

export const PAYMENT_RULES = [
  ["Unadjusted", "Unadjusted"], ["Following", "Following"], ["ModifiedFollowing", "Modified following"],
  ["Preceding", "Preceding"], ["ModifiedPreceding", "Modified preceding"]
] as const;

const calendarIds = (draft: ArrangementDraft) => draft.paymentCalendarIds?.trim()
  ? draft.paymentCalendarIds.split(",").map((id) => id.trim()) : [];

/** Validate form syntax only. Installed calendars, coverage and adjusted dates belong to the server. */
export function calendarInputError(draft: ArrangementDraft): string | null {
  const ids = calendarIds(draft);
  const rule = draft.businessDayConvention;
  const lag = draft.paymentLag;
  if (rule && !PAYMENT_RULES.some(([value]) => value === rule)) return "Choose a supported business-day convention.";
  if (lag && (!/^\d{1,4}$/.test(lag) || Number(lag) > 3660)) return "Use a whole payment lag from 0 through 3660 business days.";
  if (ids.some((id) => !/^[a-z][a-z0-9]{1,15}$/i.test(id))) return "Enter calendar IDs of 2 to 16 letters or digits starting with a letter, separated by commas.";
  if (new Set(ids.map((id) => id.toUpperCase())).size !== ids.length) return "Enter each payment calendar ID only once.";
  const rolls = rule && rule !== "Unadjusted";
  if ((rolls || Number(lag) > 0) && !ids.length) return "Name the installed payment calendar for adjustment or payment lag.";
  if (draft.accrualAdjusted && !rolls) return "Choose a business-day adjustment for accrual boundaries or leave them unadjusted.";
  return null;
}

/** Builds the portable definition exactly as entered; the server validates every component. */
export function toArrangementDefinition(draft: ArrangementDraft, template: FinancialArrangementTemplate | undefined): FinancialArrangementDefinition {
  const floating = template?.floatingRate ?? false;
  const fixings = [
    ...(draft.fixingDate && optional(draft.fixingRate) ? [{ date: draft.fixingDate, rate: draft.fixingRate, source: draft.fixingSource }] : []),
    ...(draft.moreFixings ?? [])
  ].map((row) => ({ resetDate: row.date, rate: row.rate.trim(), source: row.source.trim() }));
  const spreadSteps = [
    ...(draft.spreadStepDate && optional(draft.spreadStepRate ?? "")
      ? [{ date: draft.spreadStepDate, spread: draft.spreadStepRate ?? "", reason: draft.spreadStepReason ?? "" }] : []),
    ...(draft.moreSpreadSteps ?? [])
  ].map((row) => ({ effectiveDate: row.date, spread: row.spread.trim(), reason: row.reason.trim() }));
  const fees: ArrangementFee[] = [];
  if (optional(draft.upfrontFee)) {
    fees.push({ feeId: "upfront", kind: "Upfront", basis: template?.usesDelayedDraw ? "PercentOfCommitment" : "PercentOfOriginalPrincipal", amount: draft.upfrontFee.trim() });
  }
  if (template?.usesDelayedDraw && optional(draft.commitmentFeeRate ?? "")) {
    fees.push({ feeId: "commitment", kind: "Commitment", basis: "AnnualRateOnUndrawnCommitment", amount: (draft.commitmentFeeRate ?? "").trim() });
  }
  if (template?.usesDelayedDraw && optional(draft.drawFeeRate ?? "")) {
    fees.push({ feeId: "draw", kind: "PerDraw", basis: "PercentOfEventAmount", amount: (draft.drawFeeRate ?? "").trim() });
  }
  if (template?.usesDelayedDraw && optional(draft.cancellationFeeRate ?? "")) {
    fees.push({ feeId: "cancellation", kind: "PerCancellation", basis: "PercentOfEventAmount", amount: (draft.cancellationFeeRate ?? "").trim() });
  }
  if (draft.chargeOpeningBalanceFee && template?.calculableFees.includes("AnnualOpeningBalance")) {
    fees.push({
      feeId: draft.openingBalanceFeeId.trim(),
      kind: "AnnualOpeningBalance",
      basis: "AnnualRateOnLoanAccrualPeriods",
      amount: draft.openingBalanceFeeRate.trim()
    });
  }
  for (const row of draft.otherFees ?? []) fees.push({ feeId: row.feeId.trim(), kind: row.kind, basis: row.basis, amount: row.amount.trim() });
  const exercises = (date: string | undefined, price: string | undefined, more: ArrangementExerciseDraft[] | undefined) =>
    [...(date && optional(price ?? "") ? [{ date, price: price ?? "" }] : []), ...(more ?? [])].map((row) => ({ date: row.date, price: row.price.trim() }));
  const calls = template?.allowsCalls ? exercises(draft.firstCallDate, draft.callPrice, draft.moreCalls) : [];
  const puts = template?.allowsPuts ? exercises(draft.firstPutDate, draft.putPrice, draft.morePuts) : [];
  return {
    templateId: draft.templateId,
    name: draft.name.trim(),
    currency: draft.currency.trim().toUpperCase(),
    startDate: draft.startDate,
    maturityDate: draft.maturityDate,
    principal: draft.principal.trim(),
    paymentMonths: Number.parseInt(draft.paymentMonths, 10),
    dayCount: draft.dayCount,
    rateUnit: draft.rateUnit,
    repayment: {
      kind: draft.repayment,
      interestOnlyPeriods: draft.repayment === "InterestOnlyThenEqualPrincipal" ? Number.parseInt(draft.interestOnlyPeriods, 10) : null,
      // Stated only for explicit schedules, so other definitions keep their portable JSON and hash.
      ...(draft.repayment === "ExplicitSchedule"
        ? { schedule: (draft.installments ?? []).map((row) => ({ paymentDate: row.paymentDate, amount: row.amount.trim() })) }
        : {})
    },
    fixedRate: floating ? null : optional(draft.fixedRate),
    floating: floating
      ? {
        indexName: draft.indexName.trim(),
        spread: draft.spread.trim(),
        floor: optional(draft.floor),
        cap: optional(draft.cap),
        floorCapBasis: draft.floorCapBasis ?? "AllInRate",
        fixings: fixings.length ? fixings : null,
        // Stated only when entered, so definitions without a step keep their portable JSON and hash.
        ...(spreadSteps.length ? { spreadSteps } : {})
      }
      : null,
    fees: fees.length ? fees : null,
    calls: calls.length ? calls.map((row) => ({ firstCallDate: row.date, cleanPricePercentOfPar: row.price })) : null,
    ...(!floating && draft.rateRevisions?.length
      ? { rateRevisions: draft.rateRevisions.map((row) => ({ effectiveDate: row.date, rate: row.rate.trim(), reason: row.reason.trim() })) }
      : {}),
    // Puts and prepayment are only stated when chosen, so definitions without them keep their portable JSON and hash.
    ...(puts.length ? { puts: puts.map((row) => ({ firstPutDate: row.date, cleanPricePercentOfPar: row.price })) } : {}),
    ...(template?.allowsPrepayment && draft.prepaymentPermitted
      ? { prepayment: { feeRate: optional(draft.prepaymentFeeRate) } }
      : {}),
    // Likewise only stated when entered: a blank share means all interest is paid in cash.
    ...(template?.allowsCapitalizedInterest && draft.repayment === "Bullet" && optional(draft.pikSharePercent ?? "")
      ? { capitalizedInterest: { capitalizedSharePercent: (draft.pikSharePercent ?? "").trim() } }
      : {}),
    ...(template?.usesDelayedDraw
      ? { delayedDraw: {
        commitmentTerminationDate: draft.commitmentTerminationDate ?? "",
        draws: (draft.draws ?? []).map((row) => ({ date: row.date, amount: row.amount.trim() })),
        ...(draft.reductions?.length
          ? { reductions: draft.reductions.map((row) => ({ date: row.date, amount: row.amount.trim(), reason: row.reason.trim() })) }
          : {})
      } }
      : {}),
    ...(draft.firstRegularDate || draft.businessDayConvention || draft.paymentCalendarIds?.trim() || draft.paymentLag || draft.accrualAdjusted != null
      ? { conventions: {
        businessDayConvention: draft.businessDayConvention || null, accrualAdjusted: draft.accrualAdjusted ?? null,
        paymentCalendars: calendarIds(draft), paymentLagBusinessDays: draft.paymentLag ? Number(draft.paymentLag) : null,
        rollConvention: null, endOfMonthRule: null,
        firstRegularDate: draft.firstRegularDate || null, lastRegularDate: null, direction: null, stubPolicy: null, couponRateUnit: null, couponCashBasis: null
      } }
      : {}),
    perspective: draft.perspective,
    schemaVersion: 1
  };
}

/** A saved definition read from a file: always complete, and with a form draft only when the form can hold every term. */
export interface OpenedArrangementDefinition {
  definition: FinancialArrangementDefinition;
  draft: ArrangementDraft | null;
  /** Terms the form cannot hold; empty exactly when `draft` is present. */
  unmapped: string[];
}

const JSON_TOKEN = /"(?:[^"\\]|\\.)*"|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g;
const JSON_STRING = /"(?:[^"\\]|\\.)*"(\s*:)?/g;

type Json = string | boolean | null | Json[] | { [key: string]: Json };

/**
 * Parses JSON keeping every number as its literal text, because a browser number cannot hold every
 * contractual decimal. Repeated property names are refused: a parser would silently keep only one.
 */
function parseExact(text: string): Json {
  const parsed = JSON.parse(text.replace(JSON_TOKEN, (token) => (token.startsWith("\"") ? token : `"${token}"`))) as Json;
  JSON.parse(text);
  const keys = [...text.matchAll(JSON_STRING)].filter((match) => match[1] !== undefined).length;
  const count = (value: Json): number => Array.isArray(value) ? value.reduce<number>((sum, item) => sum + count(item), 0)
    : value && typeof value === "object" ? Object.values(value).reduce<number>((sum, item) => sum + 1 + count(item), 0) : 0;
  if (count(parsed) !== keys) throw new Error("The file states the same term more than once.");
  return parsed;
}

/** Every stated value by path. Absent and null are the same; an empty object or list is still a statement. */
function flatten(value: unknown, path = "", into = new Map<string, string>()): Map<string, string> {
  if (value == null) return into;
  if (typeof value !== "object") return into.set(path, String(value));
  into.set(path, Array.isArray(value) ? "[]" : "{}");
  for (const [key, item] of Object.entries(value))
    flatten(item, Array.isArray(value) ? `${path}[${key}]` : path ? `${path}.${key}` : key, into);
  return into;
}

const SERVER_DEFAULTS: ReadonlyArray<[path: string, value: string, parent: string]> = [
  ["schemaVersion", "1", ""], ["perspective", "Lender", ""], ["floating.floorCapBasis", "AllInRate", "floating"]
];

/**
 * Stated terms the server did not return. The server ignores members it does not know, so a result
 * missing one was not calculated from the whole definition.
 */
export function ignoredTerms(sent: FinancialArrangementDefinition, returned: FinancialArrangementDefinition): string[] {
  const known = flatten(returned);
  const missing = [...flatten(sent).keys()].filter((path) => !known.has(path));
  return missing.filter((path) => !missing.some((other) => path.startsWith(`${other}.`) || path.startsWith(`${other}[`)));
}

/** Terms whose saved value differs from what the form would send back. */
function differences(definition: FinancialArrangementDefinition, draft: ArrangementDraft, template: FinancialArrangementTemplate): string[] {
  const saved = flatten(definition);
  const rebuilt = flatten(toArrangementDefinition(draft, template));
  // The shared server record also serializes this derived member. It is never an input.
  if (saved.get("conventions.isEmpty") === "false" && rebuilt.has("conventions")) saved.delete("conventions.isEmpty");
  for (const [path, value, parent] of SERVER_DEFAULTS)
    if (saved.has(parent) && !saved.has(path)) saved.set(path, value);
  const paths = [...new Set([...saved.keys(), ...rebuilt.keys()])].filter((path) => saved.get(path) !== rebuilt.get(path));
  // A missing block explains its own members, so only the outermost differing path is listed.
  const outer = paths.filter((path) => !paths.some((other) => other !== path && (path.startsWith(`${other}.`) || path.startsWith(`${other}[`))));
  if (calendarInputError(draft)) outer.push("conventions");
  if (!template.repayments.includes(draft.repayment)) outer.push("repayment.kind");
  if (!ARRANGEMENT_FREQUENCIES.some(([months]) => months === draft.paymentMonths)) outer.push("paymentMonths");
  if (!ARRANGEMENT_DAY_COUNTS.some((dayCount) => dayCount === draft.dayCount)) outer.push("dayCount");
  // A row's choice list shows only what the template calculates; any other pair would display as a different charge.
  const charges = feeChargeOptions(template);
  (draft.otherFees ?? []).forEach((fee) => {
    const index = (definition.fees ?? []).findIndex((row) => row.feeId === fee.feeId);
    if (!charges.some((option) => option.kind === fee.kind && option.basis === fee.basis)) outer.push(`fees[${index}]`);
  });
  for (const [path, value] of saved)
    if (/^-?\d[\d.]*[eE][+-]?\d+$/.test(value) && !/(?:name|indexName|source|reason|feeId)$/.test(path)) outer.push(`${path} (written with an exponent)`);
  return [...new Set(outer)].sort();
}

/** Reads a downloaded definition whole, with every number as exact text. The server judges the terms. */
export function parseExactArrangementDefinition(text: string): FinancialArrangementDefinition {
  let parsed: Json;
  try {
    parsed = parseExact(text);
  } catch (reason) {
    throw new Error(reason instanceof SyntaxError ? "The file is not valid JSON." : (reason as Error).message, { cause: reason });
  }
  if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) throw new Error("The file is not an arrangement definition.");
  if ("contentHash" in parsed || "request" in parsed) throw new Error("This is an evidence file. Open it as arrangement evidence in the builder instead.");
  if (typeof parsed.templateId !== "string" || !parsed.repayment || typeof parsed.repayment !== "object") throw new Error("The file is not an arrangement definition.");
  if ((parsed.schemaVersion ?? "1") !== "1") throw new Error(`Definition version ${String(parsed.schemaVersion)} is not supported here.`);
  const definition = parsed as unknown as FinancialArrangementDefinition;
  const integers: Array<[Record<string, unknown> | null | undefined, string]> = [
    [parsed, "paymentMonths"], [parsed, "schemaVersion"], [parsed.repayment as Record<string, unknown>, "interestOnlyPeriods"],
    [parsed.conventions as Record<string, unknown> | null | undefined, "paymentLagBusinessDays"]
  ];
  for (const [owner, key] of integers) {
    const value = owner?.[key];
    if (typeof value === "string" && /^-?\d{1,9}$/.test(value)) owner![key] = Number(value);
  }
  return definition;
}

/**
 * Reads a downloaded arrangement definition. The form receives it only when rebuilding the definition
 * from the form states exactly the same terms, so reopening can never drop or alter one. Otherwise the
 * definition is still returned whole, with the terms the form cannot hold.
 */
export function readArrangementDefinition(text: string, templates: readonly FinancialArrangementTemplate[]): OpenedArrangementDefinition {
  const definition = parseExactArrangementDefinition(text);
  const template = templates.find((t) => t.templateId === definition.templateId);
  if (!template) throw new Error(`Template ${definition.templateId} is not available on this server.`);

  const word = (value: unknown) => (typeof value === "string" || typeof value === "number" ? String(value) : "");
  const list = <T,>(value: T[] | null | undefined): T[] => (Array.isArray(value) ? value.filter((row) => row && typeof row === "object") : []);
  // The dedicated fee fields are always written first and in this order with fixed identifiers. A saved fee uses one only from
  // that position; every other fee becomes a row, so neither its identifier nor its place in the list changes.
  const otherFees: ArrangementFeeDraft[] = list(definition.fees).map((row) => ({ feeId: word(row.feeId), kind: row.kind, basis: row.basis, amount: word(row.amount) }));
  const take = (kind: string, basis: string, feeId?: string) =>
    otherFees[0]?.kind === kind && otherFees[0].basis === basis && (feeId === undefined || otherFees[0].feeId === feeId) ? otherFees.shift() : undefined;
  const upfront = take("Upfront", template.usesDelayedDraw ? "PercentOfCommitment" : "PercentOfOriginalPrincipal", "upfront");
  const commitment = take("Commitment", "AnnualRateOnUndrawnCommitment", "commitment");
  const drawFee = take("PerDraw", "PercentOfEventAmount", "draw");
  const cancellation = take("PerCancellation", "PercentOfEventAmount", "cancellation");
  const opening = take("AnnualOpeningBalance", "AnnualRateOnLoanAccrualPeriods");
  const [fixing, ...moreFixings] = list(definition.floating?.fixings).map((row) => ({ date: word(row.resetDate), rate: word(row.rate), source: word(row.source) }));
  const [step, ...moreSpreadSteps] = list(definition.floating?.spreadSteps).map((row) => ({ date: word(row.effectiveDate), spread: word(row.spread), reason: word(row.reason) }));
  const [call, ...moreCalls] = list(definition.calls).map((row) => ({ date: word(row.firstCallDate), price: word(row.cleanPricePercentOfPar) }));
  const [put, ...morePuts] = list(definition.puts).map((row) => ({ date: word(row.firstPutDate), price: word(row.cleanPricePercentOfPar) }));
  const draft: ArrangementDraft = {
    ...initialDraft,
    templateId: definition.templateId, name: word(definition.name), currency: word(definition.currency),
    startDate: word(definition.startDate), maturityDate: word(definition.maturityDate), firstRegularDate: word(definition.conventions?.firstRegularDate),
    paymentCalendarIds: Array.isArray(definition.conventions?.paymentCalendars) ? definition.conventions.paymentCalendars.map(word).join(", ") : "",
    businessDayConvention: word(definition.conventions?.businessDayConvention),
    accrualAdjusted: typeof definition.conventions?.accrualAdjusted === "boolean" ? definition.conventions.accrualAdjusted : null,
    paymentLag: word(definition.conventions?.paymentLagBusinessDays),
    principal: word(definition.principal), paymentMonths: word(definition.paymentMonths), dayCount: word(definition.dayCount),
    rateUnit: definition.rateUnit ?? "Percent", fixedRate: word(definition.fixedRate),
    indexName: word(definition.floating?.indexName), spread: word(definition.floating?.spread), floor: word(definition.floating?.floor), cap: word(definition.floating?.cap),
    floorCapBasis: definition.floating?.floorCapBasis ?? "AllInRate",
    fixingDate: fixing?.date ?? "", fixingRate: fixing?.rate ?? "", fixingSource: fixing?.source ?? "", moreFixings,
    spreadStepDate: step?.date ?? "", spreadStepRate: step?.spread ?? "", spreadStepReason: step?.reason ?? "", moreSpreadSteps,
    repayment: definition.repayment.kind, interestOnlyPeriods: word(definition.repayment.interestOnlyPeriods),
    installments: list(definition.repayment.schedule).map((row) => ({ paymentDate: word(row.paymentDate), amount: word(row.amount) })),
    upfrontFee: upfront?.amount ?? "", commitmentFeeRate: commitment?.amount ?? "",
    drawFeeRate: drawFee?.amount ?? "", cancellationFeeRate: cancellation?.amount ?? "",
    chargeOpeningBalanceFee: opening !== undefined, openingBalanceFeeId: opening?.feeId ?? "", openingBalanceFeeRate: opening?.amount ?? "",
    otherFees,
    firstCallDate: call?.date ?? "", callPrice: call?.price ?? "", moreCalls,
    firstPutDate: put?.date ?? "", putPrice: put?.price ?? "", morePuts,
    rateRevisions: list(definition.rateRevisions).map((row) => ({ date: word(row.effectiveDate), rate: word(row.rate), reason: word(row.reason) })),
    prepaymentPermitted: definition.prepayment != null, prepaymentFeeRate: word(definition.prepayment?.feeRate),
    pikSharePercent: word(definition.capitalizedInterest?.capitalizedSharePercent),
    commitmentTerminationDate: word(definition.delayedDraw?.commitmentTerminationDate),
    draws: list(definition.delayedDraw?.draws).map((row) => ({ date: word(row.date), amount: word(row.amount) })),
    reductions: list(definition.delayedDraw?.reductions).map((row) => ({ date: word(row.date), amount: word(row.amount), reason: word(row.reason) })),
    perspective: definition.perspective ?? "Lender"
  };
  const unmapped = differences(definition, draft, template);
  return { definition, draft: unmapped.length === 0 ? draft : null, unmapped };
}
