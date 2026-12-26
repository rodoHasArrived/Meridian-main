/**
 * Pure state for the governed creation draft (Security Master review Priority 3): what the operator
 * types, the checks the browser can make before the server validates it as the create would, and the
 * request the draft posts. The server stays authoritative; these checks only spare a round trip.
 */

import type { SecurityAssetClassDefinition, SecurityAssetTermFieldDefinition } from "@/lib/api/security-master-schema.api";
import type { ProposeSecurityCreationInput } from "@/lib/api/security-master-workbench.api";
import type { SecurityMasterDraftProposal } from "@/types";
import type { SecurityInstrumentTermField, SecurityInstrumentTerms } from "@/types/security-instrument-terms";
import type { SecurityValidationIssue } from "@/types/security-master-trust";
import { formatEnumLabel } from "@/lib/display-labels";
import { toExactJsonNumber } from "@/lib/exact-json";
import { statedCurrencyCode } from "@/lib/stated-currency";
import { buildSchemaFieldGroups, validateSchemaFieldValue } from "./security-passport-schema-fields.view-model";

/** The required terms this form has no control for: a list or nested block, such as a swap's legs. */
export function unenterableRequiredTerms(definition: SecurityAssetClassDefinition): string[] {
  return definition.fields.filter((field) => field.required && !field.scalarEditable).map((field) => field.label);
}

/**
 * The classes the picker offers, from the served registry: a create form can be built from the term
 * schema, and every required term has a control. Anything else would be a dead end after filling a form.
 */
export function creatableAssetClasses(definitions: readonly SecurityAssetClassDefinition[]): string[] {
  return definitions
    .filter((definition) => definition.supportsSchemaDrivenCreate === true && unenterableRequiredTerms(definition).length === 0)
    .map((definition) => definition.assetClass);
}

export interface CreateDraftIdentifier {
  kind: string;
  value: string;
}

export interface CreateDraftForm {
  assetClass: string;
  displayName: string;
  currency: string;
  /** Primary identifier first; the remaining rows are secondary identifiers. */
  identifiers: CreateDraftIdentifier[];
  /** Asset-specific term values keyed by term key, as typed. */
  terms: Record<string, string>;
  /** The unit of the coupon rate, for a class that states it in its schedule conventions. */
  couponRateUnit?: string;
  effectiveFrom: string;
  justification: string;
  evidenceReference: string;
  /** Fields whose value came from another security and has not been edited since ("term:couponRate"). */
  copied?: string[];
  /** What the source records that this form could not or should not copy. */
  notCopied?: string[];
  /** The security the form was started from. */
  startedFrom?: string;
}

export function emptyCreateDraftForm(today = new Date().toISOString().slice(0, 10)): CreateDraftForm {
  return {
    assetClass: "Equity",
    displayName: "",
    currency: "USD",
    identifiers: [{ kind: "Ticker", value: "" }],
    terms: {},
    effectiveFrom: today,
    justification: "",
    evidenceReference: ""
  };
}

/** The typed currency as the server stores it: "GBp" is pence, which has the code GBX. */
export function createDraftCurrency(typed: string): string {
  const stated = statedCurrencyCode(typed);
  return stated === "GBp" || stated === "GBx" ? "GBX" : stated;
}

/** Prefills the form from a "Master this" coverage draft, primary identifier first. */
export function createDraftFormFromCoverageDraft(draft: SecurityMasterDraftProposal, today?: string): CreateDraftForm {
  const identifiers = [...draft.identifiers]
    .sort((a, b) => Number(b.isPrimary) - Number(a.isPrimary))
    .map((identifier) => ({ kind: identifier.kind, value: identifier.value }));
  return {
    ...emptyCreateDraftForm(today),
    assetClass: draft.assetClass || "Equity",
    displayName: draft.displayName ?? draft.symbol,
    currency: createDraftCurrency(draft.currency ?? "USD"),
    identifiers: identifiers.length > 0 ? identifiers : [{ kind: "Ticker", value: draft.symbol }],
    justification: `Mastering ${draft.symbol}, active in market data but not yet in the Security Master (${draft.provenance}).`
  };
}

/**
 * Terms that describe one contract, holding or deal and not its kind: never carried to another
 * security. Sizes and valuations belong here as much as dates and prices do.
 */
const ISSUE_SPECIFIC_TERMS = new Set([
  "cusip", "isin", "contractMonth", "optChainId", "poolId",
  "currentFactor", "inflationBaseIndexValue", "inflationIndexRatio", "currentIndexRate", "currentCouponRate",
  "weightedAverageMaturityDays", "weightedAverageMaturityMonths", "weightedAverageLoanAgeMonths", "weightedAverageCoupon",
  "tranche", "attachmentPoint", "detachmentPoint", "factorSchedule", "isRollTarget",
  "addressOrMarket", "ownershipPercent", "debtStack", "round", "collateral",
  "costBasis", "latestValuation", "appraisalValue",
  "commitment", "committedAmount", "fundedAmount", "unfundedAmount",
  "originalFace", "principal", "notional", "premiumAmount", "forwardRate", "upfrontPoints"
]);

function isIssueSpecific(field: SecurityAssetTermFieldDefinition): boolean {
  return field.editor === "Date" || ISSUE_SPECIFIC_TERMS.has(field.key) || /price$/i.test(field.key);
}

/** The conventions block that holds a bond's coupon unit, and the units it accepts. */
const CONVENTIONS_KEY = "scheduleConventions";
export const COUPON_RATE_UNITS = ["Fraction", "Percent"] as const;

/** True when the class states its coupon unit inside the conventions block, so the form shows a control for it. */
export function usesCouponRateUnit(schema: SecurityAssetClassDefinition | null): boolean {
  const keys = new Set(schema?.fields.map((field) => field.key));
  return keys.has(CONVENTIONS_KEY) && keys.has("couponRate") && !keys.has("rateUnit");
}

/** Why a creation cannot be started from this record, or null when it can. */
export function similarSourceRefusal(source: SecurityInstrumentTerms, sourceName: string): string | null {
  if (source.schema.profileId) return `${sourceName} is defined by an approved profile, not by its asset-class terms, so its terms cannot be copied here.`;
  return source.status === "Unsupported" ? `The recorded terms of ${sourceName} cannot be interpreted, so they cannot be copied.` : null;
}

/**
 * Prefills the form from a security of the same kind. The name, identifiers, every date, any price and
 * the amounts of one deal are left blank; each copied value is marked until the operator edits it.
 * Values stay the source's own text, a copied rate brings its declared unit, and every other recorded
 * term is named as not copied, including the common terms (lot size, exchange) this form has no field for.
 */
export function createDraftFormFromSimilar(
  source: SecurityInstrumentTerms,
  sourceName: string,
  schema: SecurityAssetClassDefinition,
  today?: string
): CreateDraftForm {
  const held = source.fields.filter((field) => field.state !== "Missing" && field.state !== "Null"
    && (field.children.length > 0 || Boolean(field.valueText?.trim())));
  const recorded = held.filter((field) => field.path.startsWith("/assetSpecificTerms/") && field.group !== "Envelope");
  const terms: Record<string, string> = {};
  const notCopied: string[] = [];
  const named = new Set<SecurityInstrumentTermField>();
  const rates: SecurityInstrumentTermField[] = [];
  const fields = [...schema.fields].sort((a, b) => a.order - b.order);
  for (const field of fields) {
    const spellings = new Set([field.key, ...field.aliases].map((key) => key.toLowerCase()));
    const values = recorded.filter((value) => !named.has(value) && spellings.has(value.key.toLowerCase()));
    if (values.length === 0) continue;
    values.forEach((value) => named.add(value));
    const [value] = values;
    if (values.length > 1 || value.state !== "Present") {
      notCopied.push(`${field.label} (recorded value not recognized)`);
    } else if (!field.scalarEditable || isIssueSpecific(field) || !value.valueText?.trim()) {
      notCopied.push(field.label);
    } else {
      terms[field.key] = value.valueText.trim();
      if (value.unitStatus === "Explicit" && COUPON_RATE_UNITS.some((unit) => unit === value.unit)) rates.push(value);
    }
  }
  for (const value of recorded) if (!named.has(value)) notCopied.push(value.label);
  // The currency is copied and the form asks for a new name; nothing else in the common terms reaches the request.
  for (const value of held) {
    if (value.path.startsWith("/commonTerms/") && !["displayname", "currency"].includes(value.key.toLowerCase())) notCopied.push(formatEnumLabel(value.label));
  }

  // A rate means nothing without its unit. Where the class has no such term, the unit is named instead.
  let couponRateUnit: string | undefined;
  const rate = rates[0];
  if (rate?.unit && !terms.rateUnit) {
    if (fields.some((field) => field.key === "rateUnit" && field.choices.includes(rate.unit!))) {
      terms.rateUnit = rate.unit;
    } else if (usesCouponRateUnit(schema)) {
      couponRateUnit = rate.unit;
      const block = fields.find((field) => field.key === CONVENTIONS_KEY)!.label;
      if (notCopied.includes(block)) notCopied[notCopied.indexOf(block)] = `${block} (only the coupon rate unit was copied)`;
    } else {
      const label = fields.find((field) => field.key === rate.key)?.label ?? rate.label;
      notCopied.push(`${label} unit (recorded as ${rate.unit})`);
    }
  }

  return {
    ...emptyCreateDraftForm(today),
    assetClass: schema.assetClass,
    currency: source.currency,
    identifiers: [{ kind: schema.preferredIdentifierKinds?.[0] ?? "Isin", value: "" }],
    terms,
    ...(couponRateUnit ? { couponRateUnit } : {}),
    justification: `Started from ${sourceName}, version ${source.version}.`,
    copied: ["currency", ...Object.keys(terms).map((key) => `term:${key}`), ...(couponRateUnit ? ["couponRateUnit"] : [])],
    notCopied,
    startedFrom: sourceName
  };
}

/** The form after an edit: a field the operator changed is no longer marked as copied. */
export function markEdited(form: CreateDraftForm, field: string): CreateDraftForm {
  return form.copied?.includes(field) ? { ...form, copied: form.copied.filter((copied) => copied !== field) } : form;
}

/** The form field a server issue belongs on, or null when the form does not show that field. */
export function createDraftFieldKey(affectedField: string, schema: SecurityAssetClassDefinition | null): string | null {
  const path = affectedField.replace(/^commonTerms\./, "");
  if (path === "displayName" || path === "currency" || path === "justification" || path === "assetClass" || path === "effectiveFrom") return path;
  if (path === "identifiers" || path.startsWith("identifiers.") || path.startsWith("primaryIdentifier")) return "identifiers";
  if (path === "assetSpecificTerms.scheduleConventions.couponRateUnit") return usesCouponRateUnit(schema) ? "couponRateUnit" : null;
  const term = /^assetSpecificTerms\.([A-Za-z0-9]+)/.exec(path)?.[1];
  return term && termFields(schema).some((field) => field.key === term) ? `term:${term}` : null;
}

export interface CreateDraftRefusal {
  /** Issues by form field, each shown on that field. */
  byField: Record<string, SecurityValidationIssue[]>;
  /** Issues about nothing this form shows. */
  general: SecurityValidationIssue[];
}

/** Places each server issue on the fields it names. */
export function placeRefusal(issues: readonly SecurityValidationIssue[], schema: SecurityAssetClassDefinition | null): CreateDraftRefusal {
  const byField: Record<string, SecurityValidationIssue[]> = {};
  const general: SecurityValidationIssue[] = [];
  for (const issue of issues) {
    const keys = new Set(issue.affectedFields.map((field) => createDraftFieldKey(field, schema)).filter((key) => key !== null));
    if (keys.size === 0) general.push(issue);
    for (const key of keys) (byField[key] ??= []).push(issue);
  }
  return { byField, general };
}

function termFields(schema: SecurityAssetClassDefinition | null): SecurityAssetTermFieldDefinition[] {
  return buildSchemaFieldGroups(schema).flatMap((group) => group.fields);
}

/** Problems the operator can fix before staging, keyed by form field ("displayName", "term:maturity", …). */
export function validateCreateDraftForm(
  form: CreateDraftForm,
  schema: SecurityAssetClassDefinition | null
): Record<string, string> {
  const problems: Record<string, string> = {};
  if (!form.assetClass.trim()) problems.assetClass = "Choose an asset class.";
  if (!form.displayName.trim()) problems.displayName = "A display name is required.";
  const currency = createDraftCurrency(form.currency);
  if (/^[A-Z]{2}[a-z]$/.test(currency)) {
    problems.currency = `${currency} is a minor unit with no accepted code. Only pence (GBX) is supported; enter the major currency and record prices in it.`;
  } else if (!/^[A-Z]{3}$/.test(currency)) problems.currency = "Currency must be a three-letter ISO code, such as USD.";
  const primary = form.identifiers[0];
  if (!primary || !primary.kind.trim() || !primary.value.trim()) problems.identifiers = "A primary identifier is required.";
  if (!/^\d{4}-\d{2}-\d{2}$/.test(form.effectiveFrom)) problems.effectiveFrom = "Effective date must be YYYY-MM-DD.";
  if (!form.justification.trim()) problems.justification = "Explain why this security is being created.";
  for (const field of termFields(schema)) {
    const problem = validateSchemaFieldValue(field, form.terms[field.key] ?? "");
    if (problem) problems[`term:${field.key}`] = problem;
    // The server reads a declared unit only with the terms that anchor the coupon schedule.
    else if (statesCouponRateUnit(form, schema) && (field.key === "issueDate" || field.key === "paymentFrequency") && !form.terms[field.key]?.trim()) {
      problems[`term:${field.key}`] = `${field.label} is required with a coupon rate unit.`;
    }
  }
  return problems;
}

/** The unit is a statement about the coupon rate, so it is only sent with one. */
function statesCouponRateUnit(form: CreateDraftForm, schema: SecurityAssetClassDefinition | null): boolean {
  return usesCouponRateUnit(schema) && Boolean(form.couponRateUnit) && Boolean(form.terms.couponRate?.trim());
}

/** A typed term value: numbers and toggles as JSON numbers and booleans, everything else as text. */
function termValue(field: SecurityAssetTermFieldDefinition | undefined, raw: string): unknown {
  const trimmed = raw.trim();
  switch (field?.editor) {
    case "Decimal":
    case "Integer":
      return toExactJsonNumber(trimmed);
    case "Toggle":
      return trimmed === "true";
    default:
      return trimmed;
  }
}

/** The asset-specific terms document the form describes, with only the values the operator filled in. */
export function buildAssetTerms(form: CreateDraftForm, schema: SecurityAssetClassDefinition | null): Record<string, unknown> {
  const fields = new Map(termFields(schema).map((field) => [field.key, field]));
  const terms: Record<string, unknown> = {};
  for (const [key, raw] of Object.entries(form.terms)) {
    if (raw.trim() === "") continue;
    terms[key] = termValue(fields.get(key), raw);
  }
  if (statesCouponRateUnit(form, schema)) terms[CONVENTIONS_KEY] = { couponRateUnit: form.couponRateUnit };
  return terms;
}

/** The creation-draft request; the server derives the proposer and assigns the security id. */
export function buildCreateDraftRequest(
  form: CreateDraftForm,
  schema: SecurityAssetClassDefinition | null
): ProposeSecurityCreationInput {
  const validFrom = `${form.effectiveFrom}T00:00:00Z`;
  return {
    security: {
      securityId: null,
      assetClass: form.assetClass.trim(),
      commonTerms: { displayName: form.displayName.trim(), currency: createDraftCurrency(form.currency) },
      assetSpecificTerms: buildAssetTerms(form, schema),
      identifiers: form.identifiers
        .filter((identifier) => identifier.kind.trim() && identifier.value.trim())
        .map((identifier, index) => ({
          kind: identifier.kind.trim(),
          value: identifier.value.trim(),
          isPrimary: index === 0,
          validFrom
        })),
      effectiveFrom: validFrom,
      sourceSystem: "workbench",
      updatedBy: "",
      sourceRecordId: null,
      reason: form.justification.trim()
    },
    evidenceReference: form.evidenceReference.trim() || null,
    justification: form.justification.trim()
  };
}
