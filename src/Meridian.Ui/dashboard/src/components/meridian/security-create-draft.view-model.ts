/**
 * Pure state for the governed creation draft (Security Master review Priority 3): what the operator
 * types, the checks the browser can make before the server validates it as the create would, and the
 * request the draft posts. The server stays authoritative; these checks only spare a round trip.
 */

import type { SecurityAssetClassDefinition, SecurityAssetTermFieldDefinition } from "@/lib/api/security-master-schema.api";
import type { ProposeSecurityCreationInput } from "@/lib/api/security-master-workbench.api";
import type { SecurityMasterDraftProposal } from "@/types";
import { buildSchemaFieldGroups, validateSchemaFieldValue } from "./security-passport-schema-fields.view-model";

/** Asset classes offered in the picker; the served schema supplies each one's term fields. */
export const CREATE_DRAFT_ASSET_CLASSES = [
  "Equity", "Bond", "DirectLoan", "Swap", "Deposit", "Repo", "TreasuryBill", "CommercialPaper",
  "CertificateOfDeposit", "MoneyMarketFund", "FxSpot", "Future", "Option", "OtherSecurity"
] as const;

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
