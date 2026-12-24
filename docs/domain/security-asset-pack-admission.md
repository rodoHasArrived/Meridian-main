# Security asset-pack admission

**Status:** active guidance
**Owner:** core-team
**Reviewed:** 2026-12-24

The asset-pack registry participates in canonical Security Master create and amend commands.
`SecurityAssetPackAdmission` first resolves a modeled class to its registered packs. Every matching
pack must carry that class's current writable contract, derived from `SecurityAssetTermsSchema`:
field keys and types, serialized-presence rules, vocabularies, aliases and registered nested item
shapes. A pack cannot replace a date with a string or claim a different terms version while retaining
an otherwise plausible policy description.

The Write-mode mapping validates each supplied raw member before tolerant decoding can discard
malformed array items or coerce wrong types. This pass preserves caller compatibility for omitted
members whose typed codec supplies defaults. After decoding, the canonical create/amend service
validates the complete serialized structure, including required inner members, before it appends
an event or writes a projection or conflict record. Errors name the affected term or item path.

This gate follows ADR-024: fields introduced above the node's write version do not enter the
writable schema. Existing read/write-version guards remain in force, and read reconstruction is
unchanged. Profile envelopes use the existing approved-profile validation path; the flat-class
schema does not interpret their dynamic fields. Dated schedule write semantics are checked by the
shared schedule write-rule helper after supplied shape validation.

`AssetPackContractSchema.AssetClassTerms` exposes these per-class executable structures. The older
`Terms`, `Counterparties`, `Dates`, `Currencies`, `Ownership`, `Seniority`, `Collateral`, `Rates` and
`OptionalAttributes` lists remain descriptive compatibility metadata. They do not validate a record.
Likewise, prose accounting policies and journal-template descriptions do not authorize posting,
certify evidence or grant approval. Those operations retain their own accounting and governance gates.

These descriptive lists, `ValidationRules`, `ReportingTaxonomy`, `AdmissionPolicy` and the other prose
policies are deprecated (2026-12-24): add no readers or phrases. They stay only because planned roadmap
item `W11-PACK-001` names this registry as the first source for a runtime pack's schema, validations
and reporting taxonomy. What a class is and does (derivative, tradeable, lot tracked, coupon-paying,
multiplier) is answered by `SecurityAssetClassBehavior`, derived from the asset-class catalog.

The operational coverage response explicitly reports `admissionEnforcement` as
`CanonicalCreateAndAmend` and `admissionSchemaSource` as `SecurityAssetTermsSchema`. Existing metadata
and aliases remain available to older consumers. Pack membership may overlap where the catalog
intentionally assigns one class to several operational groups; every matching contract is checked.

Relevant proof is in `SecurityAssetPackAdmissionTests`, `SchemaTermsValidationTests`,
`SecurityAssetClassParityGuardTests` and the existing canonical create/amend suites. This document
states the implemented boundary; deployment and a passing hosted integration gate remain separate
proof.

## Polygon ticker onboarding

Run `--security-master-ingest --provider polygon --dry-run` with optional `--exchange`
and `--type` filters before importing. This reads Polygon and prints both admission rates
without writing files or securities. Both policies evaluate all fetched rows.
Completion is the fraction eligible for a create request. Exceptions are the remainder.
The previous policy required a supported type, ticker and nonblank `currency_name`.
The proposed policy preserves the type and ticker requirements and checks currency
evidence. These rates exclude downstream domain validation, storage and duplicate checks.

The [ticker contract](https://massive.com/docs/rest/stocks/tickers/all-tickers) identifies
the trading currency separately from the base currency. A recognized code from
`currency_symbol` or `currency_name` is observed, including after trimming and uppercasing.
A supported explicit currency name such as Euro maps to a derived ISO code. Missing,
unrecognized or conflicting evidence leaves currency unresolved. No default is enabled.
A default requires an independent provider guarantee for that instrument and a recorded
derivation rule. Locale, exchange, security type and base currency cannot establish it.

Without `--dry-run`, the command repeats the comparison and saves a batch under
`<data root>/security-master/polygon/<batch id>.json` before calling Security Master.
Inspect `Rows` with status `Incomplete` or `Unsupported` and their `ReviewAction`.
Each row retains the original ticker object in `Evidence` and the resolved code,
status and reason in `Currency`. Obtain corrected provider evidence and rerun the import.
Staged rows never reach creation. The command reports a validation failure if any row
was staged, even when other rows were imported. Use the import summary for actual writes.

Evidence scope is synthetic-verified and live-untested. The eight-row
`MixedBatch_ComparesAdmissionBeforeWrites_AndRetainsStagedEvidence` fixture gives
4/8 completion (50%) and 4/8 exceptions (50%) under the legacy policy.
The proposed policy gives 3/8 completion (37.5%) and 5/8 exceptions (62.5%).
It admits two observed codes and one derived code, staging absent, null, blank,
unrecognized and contradictory currency evidence. The fixture deliberately
overrepresents exceptions. Use a representative dry run to assess rollout impact.
