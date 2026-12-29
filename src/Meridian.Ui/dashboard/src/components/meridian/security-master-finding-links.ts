/**
 * Where a data-quality finding is fixed (Security Master review Priority 3): a finding that names one
 * term opens the passport editor on the asset detail screen with that term preselected, so the operator
 * stages the governed field edit directly instead of hunting for the field.
 */

const FINDING_FIELD_PATHS: Readonly<Record<string, string>> = {
  MA001: "assetSpecificTerms.maturity",
  MA002: "assetSpecificTerms.couponRate"
};

/** The term a finding is about, or null when the finding does not name a single term. */
export function findingFieldPath(ruleCode: string | null | undefined): string | null {
  return ruleCode ? FINDING_FIELD_PATHS[ruleCode.trim().toUpperCase()] ?? null : null;
}

/**
 * Lists and nested blocks, with their aliases. The passport editor offers single values only, so it
 * cannot select these. The parity fixture keeps this list in step with the served term schema.
 */
const BLOCK_TERMS: ReadonlySet<string> = new Set([
  "preferredTerms", "convertibleTerms", "stepSchedule", "principalSchedule", "scheduleConventions", "callSchedule", "putSchedule",
  "factorScheduleEntries", "legs", "swapLegs", "cashFlowLegs", "covenants", "bondWorkflow", "cashFlowContract",
  "profileFields", "profileApproval", "evidenceLinks"
]);

/**
 * The asset detail passport tab with one term preselected, or null when the path is not a term the
 * editor can select, such as a schedule or a value inside one ("assetSpecificTerms.legs[0].notional").
 */
export function passportFieldHref(securityId: string, fieldPath: string | null | undefined): string | null {
  const term = /^assetSpecificTerms\.([A-Za-z][A-Za-z0-9]*)/.exec(fieldPath?.trim() ?? "")?.[1];
  if (!term || BLOCK_TERMS.has(term)) return null;
  const query = new URLSearchParams({ securityId, tab: "passport", field: `assetSpecificTerms.${term}` });
  return `/portfolio/asset-detail?${query.toString()}`;
}

/** The asset detail passport tab with the finding's term preselected, or null when the finding names none. */
export function findingPassportHref(securityId: string, ruleCode: string | null | undefined): string | null {
  return passportFieldHref(securityId, findingFieldPath(ruleCode));
}
