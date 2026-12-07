# Security Master Exchange Package

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-07

`meridian.security-master-exchange` v1 is Meridian's portable, versioned contract for instrument
reference data. It moves instrument definitions and their external identities between Meridian
installations, and to or from any other system that writes the contract. The receiver can
check that nothing was altered and see exactly what the importable part leaves out.

## Shape

| Section | Contents |
| --- | --- |
| `schema`, `schemaVersion` | `meridian.security-master-exchange`, `1`. Any other version is refused before interpretation. |
| `scope` | Export as-of time, whether inactive securities were read, securities in scope. |
| `contentSha256` | SHA-256 over the canonical serialization of every section below. A mismatch refuses the whole package. It detects alteration in transit or by hand; it is not a signature, so it does not prove who produced the package. |
| `securities` | The importable part: exactly the `CreateSecurityRequest` list the Security Master JSON import reads. Security ids are preserved. |
| `crosswalk` | Every identifier and alias with its namespace, provider, primary flag, validity window, whether it is current, and whether it also travels in `securities`. |
| `omissions` | One entry per security and field the importable part leaves out, with a stable code and reason. |
| `controlTotals` | Securities by asset class, native currency and status. Currencies are never combined. |
| `notes` | Package-wide limitations (restamping, current version only, no amendments). |

## What the importable part leaves out, and why

The governed import gives every identifier a validity start of the import time, discards providers,
and creates securities as active. So the importable part carries only what that import can
reproduce faithfully:

| Code | Left out | Reason |
| --- | --- | --- |
| `identifier-not-current` | Expired or not-yet-valid identifiers | Importing would restamp a retired identity as current. |
| `identifier-provider-scoped` | `ProviderSymbol` identifiers | The provider is part of the identity; the import discards it. |
| `identifier-unknown-kind` | Kinds this build does not recognise | They are never re-persisted. |
| `alias-not-importable` | Aliases | A security create carries no aliases. |
| `security-inactive` | Inactive securities | A create would make them active. |
| `no-current-primary-identifier` | Securities with no current, importable primary identifier | They cannot be created. |
| `csv-not-representable`, `csv-formula-text` | Rows a CSV rendering cannot carry | CSV renderings only; see below. |

Every omitted identity is still in `crosswalk`. Revision history, field provenance, conflicts and
governed drafts stay with the exporting installation.

## Routes and consumers

| Surface | Behaviour | Writes |
| --- | --- | --- |
| `GET /api/security-master/exchange/package?format=json` (`includeInactive=true` optional) | The package. Response headers `X-Meridian-Exchange-Schema` and `X-Meridian-Exchange-Content-Sha256`. | Nothing |
| `GET …/exchange/package?format=import-csv` | Securities in the CSV import layout (`Ticker,Name,AssetClass,Currency,Exchange,ISIN,CUSIP,FIGI`). It includes only identifier-only importable classes with no asset-specific terms, a single ticker primary and no other identifier kinds. `X-Meridian-Exchange-Rows-Omitted` reports the rows left out. | Nothing |
| `GET …/exchange/package?format=crosswalk-csv` | The full crosswalk as CSV, one row per identity and validity window. | Nothing |
| `POST /api/security-master/exchange/reconcile` `{ "packageContent": "…" }` | Verifies the package, runs the import dry run (`Create` / `Unchanged` / `AmendProposal` / `Ambiguous` / …) and reconciles it against this installation. Responds `422` with the refusal reasons when the package does not verify. | Nothing |
| `POST /api/security-master/import` and `/import/plan` and the WPF *Import Securities* file picker | Accept a package wherever a JSON import file is accepted. The package is verified first; one that fails verification imports nothing. | Governed import (creates only) |

CSV renderings never rewrite a value. A cell that a spreadsheet would evaluate as a formula (leading `=`, `+`, `@`,
tab or line break, or `-` not followed by a digit or `.`) leaves its row out, and the JSON package
remains the faithful copy.

## Reconciliation outcomes

| Outcome | Meaning |
| --- | --- |
| `Matched` | Same security id, asset class and terms; every exported identifier held and current; active. |
| `Differs` | Same security id; `differingFields` and/or `missingIdentifiers` say what. |
| `MatchedUnderDifferentId` | The id is absent but the identifiers resolve to exactly one other security. |
| `Ambiguous` | The identifiers resolve to more than one security; nothing is picked. |
| `Missing` | Neither the id nor any identifier is known. |

`isComplete` is true only when every row is `Matched` and every asset-class/currency control total
agrees. Matching record counts alone never make a migration complete, and the reconciliation never
creates or amends anything to make totals agree.

Source: `src/Meridian.Contracts/SecurityMaster/SecurityMasterExchangeModels.cs`,
`src/Meridian.Application/SecurityMaster/SecurityMasterExchange*.cs`,
`src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.Exchange.cs`. Tests:
`tests/Meridian.Tests/SecurityMaster/SecurityMasterExchangeTests.cs`.
