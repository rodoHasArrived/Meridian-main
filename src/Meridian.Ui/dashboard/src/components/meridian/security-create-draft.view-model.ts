/**
 * Pure state for the governed creation draft (Security Master review Priority 3): what the operator
 * types, the checks the browser can make before the server validates it as the create would, and the
 * request the draft posts. The server stays authoritative; these checks only spare a round trip.
 */

import type { SecurityAssetClassDefinition, SecurityAssetTermFieldDefinition } from "@/lib/api/security-master-schema.api";
import type { ProposeSecurityCreationInput } from "@/lib/api/security-master-workbench.api";
import type { SecurityMasterDraftProposal } from "@/types";
import type { SecurityInstrumentTerms } from "@/types/security-instrument-terms";
import type { SecurityValidationIssue } from "@/types/security-master-trust";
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

/** Prefills the form from a "Master this" coverage draft, primary identifier first. */
export function createDraftFormFromCoverageDraft(draft: SecurityMasterDraftProposal, today?: string): CreateDraftForm {
  const identifiers = [...draft.identifiers]
    .sort((a, b) => Number(b.isPrimary) - Number(a.isPrimary))
    .map((identifier) => ({ kind: identifier.kind, value: identifier.value }));
  return {
    ...emptyCreateDraftForm(today),
    assetClass: draft.assetClass || "Equity",
    displayName: draft.displayName ?? draft.symbol,
    currency: draft.currency ?? "USD",
    identifiers: identifiers.length > 0 ? identifiers : [{ kind: "Ticker", value: draft.symbol }],
    justification: `Mastering ${draft.symbol}, active in market data but not yet in the Security Master (${draft.provenance}).`
  };
}

/** Terms that describe one issue, not its kind: never carried to another security. */
const ISSUE_SPECIFIC_TERMS = new Set([
  "cusip", "isin", "currentFactor", "inflationBaseIndexValue", "inflationIndexRatio", "currentIndexRate"
]);

function isIssueSpecific(field: SecurityAssetTermFieldDefinition): boolean {
  return field.editor === "Date" || ISSUE_SPECIFIC_TERMS.has(field.key) || /price$/i.test(field.key);
}

/**
 * Prefills the form from a security of the same kind. The name, identifiers, every date and any price
 * are left blank; each copied value is marked until the operator edits it. Values stay the source's own
 * text, so no number is rounded on the way.
 */
export function createDraftFormFromSimilar(
  source: SecurityInstrumentTerms,
  sourceName: string,
  schema: SecurityAssetClassDefinition,
  today?: string
): CreateDraftForm {
  const recorded = new Map(
    source.fields
      .filter((field) => field.state === "Present" && field.path === `/assetSpecificTerms/${field.key}`)
      .map((field) => [field.key, field])
  );
  const terms: Record<string, string> = {};
  const notCopied: string[] = [];
  for (const field of [...schema.fields].sort((a, b) => a.order - b.order)) {
    const value = recorded.get(field.key);
    if (!value) continue;
    if (!field.scalarEditable) {
      if (value.children.length > 0) notCopied.push(field.label);
    } else if (isIssueSpecific(field) || !value.valueText?.trim()) {
      notCopied.push(field.label);
    } else {
      terms[field.key] = value.valueText.trim();
    }
  }

  return {
    ...emptyCreateDraftForm(today),
    assetClass: schema.assetClass,
    currency: source.currency,
    identifiers: [{ kind: schema.preferredIdentifierKinds?.[0] ?? "Isin", value: "" }],
    terms,
    justification: `Started from ${sourceName}, version ${source.version}.`,
    copied: ["currency", ...Object.keys(terms).map((key) => `term:${key}`)],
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
  if (!/^[A-Z]{3}$/.test(form.currency.trim())) problems.currency = "Currency must be a three-letter ISO code, such as USD.";
  const primary = form.identifiers[0];
  if (!primary || !primary.kind.trim() || !primary.value.trim()) problems.identifiers = "A primary identifier is required.";
  if (!/^\d{4}-\d{2}-\d{2}$/.test(form.effectiveFrom)) problems.effectiveFrom = "Effective date must be YYYY-MM-DD.";
  if (!form.justification.trim()) problems.justification = "Explain why this security is being created.";
  for (const field of termFields(schema)) {
    const problem = validateSchemaFieldValue(field, form.terms[field.key] ?? "");
    if (problem) problems[`term:${field.key}`] = problem;
  }
  return problems;
}

/** A typed term value: numbers and toggles as JSON numbers and booleans, everything else as text. */
function termValue(field: SecurityAssetTermFieldDefinition | undefined, raw: string): unknown {
  const trimmed = raw.trim();
  switch (field?.editor) {
    case "Decimal":
    case "Integer":
      return Number(trimmed.replace(/,/g, ""));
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
      commonTerms: { displayName: form.displayName.trim(), currency: form.currency.trim() },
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
