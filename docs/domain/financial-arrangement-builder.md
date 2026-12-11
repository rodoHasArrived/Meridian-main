# Financial Arrangement Builder

**Status:** calculation capability with portable evidence; hypothetical only, no server persistence or posting
**Owner:** Security Master / Direct Lending (shared contractual cash-flow engine)
**Reviewed:** 2026-12-10

The builder lets an analyst describe a supported financial arrangement — a fixed-rate bullet bond or
loan, an amortizing loan, an interest-only-then-amortizing loan, or a floating-rate loan — from a
small set of explicit economic components, and calculate it with the same
[`ContractualCashFlowEngine`](contractual-cash-flow-projection.md) that projects Security Master and
direct-lending terms. It adds templates, explicit rate units, component-combination rules, fee
obligations, a capability statement, comparison and amendment previews. It does not add a second
calculation engine, a contract language, or any store.

A *financial arrangement* here is a structured economic description. It is not a legal agreement,
not a Security Master record, not a loan, and never a source of trading, settlement, cash or posting
authority.

## Concepts

| Concept | Representation |
| --- | --- |
| Template | `FinancialArrangementTemplates`: a bounded list of accepted rate kinds, repayments, fees and call rights, with stated limitations. |
| Contract definition | `FinancialArrangementDefinition` (schema version 1): portable, hashable JSON. |
| Economic components | Principal, fixed or floating interest (reference + spread, all-in floor/cap, observed fixings), repayment, fees, issuer calls, dated rate revisions. |
| Calculation contract | The definition maps to one `ContractualCashFlowContract` stream (`main`). |
| Contract revision | `ArrangementRateRevision` (effective date, rate, reason) → engine rate steps. |
| Projected cash flow | `ArrangementCashFlowLine` per component, signed for the perspective. |
| Capability assessment | `ArrangementCapability` rows: what is supported, partial, or unsupported. |
| Portable calculation evidence | `FinancialArrangementEvidencePacket`: exact request, complete preview including fees, retained calendar/curve inputs, supported method versions and content digest. |

## Supported combinations

| Template | Interest | Repayment | Fees | Calls |
| --- | --- | --- | --- | --- |
| `fixed-rate-bullet` | Fixed, optional dated revisions | Bullet | Upfront, periodic fixed, exit | Bermudan issuer call from a first call date (retained, never assumed) |
| `fixed-rate-amortizing-loan` | Fixed, optional dated revisions | Equal principal, level payment, explicit schedule (residual is a disclosed balloon) | Upfront, periodic fixed, exit | — |
| `interest-only-then-amortizing-loan` | Fixed, optional dated revisions | N interest-only periods, then equal principal on the engine's payment dates | Upfront, periodic fixed, exit | — |
| `floating-rate-loan` | Reference + spread, all-in floor/cap, observed fixings with provenance, pinned forward curves | Bullet, equal principal, explicit schedule | Upfront, periodic fixed, exit | — |

Everything else is refused with a typed diagnostic (`Error` or `Unsupported`) rather than
approximated: commitment fees (no drawdown model), a floor or cap on the reference rate alone, calls
outside the bullet template, rate revisions on a floating arrangement, explicit repayments above the
principal, and unknown templates.

## Methodology

- **Rate units.** Every rate, spread, floor, cap, fixing and percentage fee is stated in the
  definition's `rateUnit` (`Fraction`, `Percent` or `BasisPoints`). Without it the definition is
  invalid; a normalized magnitude above 100% is rejected as a probable unit mistake.
- **Interest, principal, schedules, calendars, day counts, PIK, fixings and curves** are the engine's
  (see the [projection page](contractual-cash-flow-projection.md) and [contractual schedule](contractual-schedule.md)).
  Accrual and payment adjustment are declared separately in `conventions`; a declared calendar that
  cannot be resolved blocks the calculation.
- **Floors and caps** bound the all-in rate (reference plus spread), matching the engine.
- **Missing fixings.** A reset on or before the as-of date needs an observed fixing; a later reset
  needs a pinned forward curve known at the as-of date and knowledge cutoff. Otherwise the
  calculation is blocked and no cash is shown; zero is never substituted. A "fixing" dated after the
  as-of date is flagged and not used.
- **Fees** are computed outside the engine as separate lines: upfront on the start date, periodic on
  each engine payment date, exit on the final payment date; percentage fees apply to original
  principal. Fees never change the principal balance. No accounting recognition is implied.
- **Totals** are unsigned for the perspective. Weighted-average life is principal-weighted
  Act/365F years from the as-of date.
- **Comparison** (same currency and perspective only; no FX conversion) reports component totals and
  deltas against the first alternative, an optional present value at one user-supplied
  annual-compounded rate (Act/365F), and an effective annual cost that equates start-date net
  proceeds (principal less start-date fees) with later payments. This is analytical, not fair value.
- **Amendments** are previews. A rate change becomes a dated rate revision; a maturity change is
  limited to bullet repayment. The original definition is returned unchanged; any change to cash
  dated before the effective date is refused as a history rewrite. `accountingImpact` is always
  `NotDetermined`.

## Evidence and reproducibility

Each preview carries the definition hash, the engine result with its input/output hashes,
calendar snapshots and curve versions, with `sourceVersion = financial-arrangement-builder-v1` and
`hasContractOverride = true`. The definition round-trips through `FinancialArrangementJsonContext`
and reproduces identical lines and output hash. The engine contract does not include arrangement fee
lines, so an engine-only run packet cannot establish the complete arrangement result.

`FinancialArrangementEvidence.Export` calculates no new financial methodology: it verifies the
complete preview against its request and retained dependencies, then writes a bounded package.
The versioned packet includes the request, definition, component lines, totals, diagnostics,
capabilities, assumptions and the engine's retained curves and calendars. All financial decimals
are invariant JSON strings. The content digest covers the entire arrangement, including fees and
the source calculation culture. Replay uses that retained culture in a synchronous calculation
scope and restores the caller's culture afterward. Existing engine identifiers and previously
retained security/loan runs are not reformatted.

Export admits the original request before ordinary DTO binding: required economic members must
be present, unknown clauses and duplicate names are refused, and the existing exact schedule-decimal
parser rejects values that CLR decimal would round. Explicit zero remains distinct from omission.
String amounts use ungrouped invariant decimal literals; grouping, trailing signs and surrounding
whitespace are refused. Exact JSON-number exponent notation remains supported.
These admission checks apply to the new export endpoint; they do not change older preview binding.

`FinancialArrangementEvidence.Replay` validates the package and reproduces it with the existing
builder using only retained dependencies. It never looks up a current curve or installed calendar.
Curves must match their immutable pins, content digests, currency, as-of and knowledge-cutoff rules.
The engine's existing replay calendar enforces the retained query window and preserves original
coverage warnings. Unsupported package/builder/engine/schedule versions, missing or duplicate
properties, unknown fields, invalid dependency metadata and altered output are refused. Packages
larger than 4 MiB are refused. Failure exposes diagnostics without an accepted packet or financial
preview. A matching result establishes internal consistency, not source authenticity, approval or
legal enforceability. Supplied fixing source text still lacks independent publication-time evidence.

The portable workflow refuses negative fixed/rate-revision terms or evaluated negative interest,
including negative floating outcomes. The baseline builder's absolute component totals do not
establish a signed negative-interest payment methodology. This export boundary preserves existing
preview behavior while leaving that financial-methodology correction to its owning work. Zero
interest remains supported.

Open **Portfolio → Loan book → Model a hypothetical loan or bond**, calculate supported terms and
choose **Download arrangement evidence**. Download recalculates the captured terms against the
currently installed dependencies before saving those exact inputs. **Open arrangement evidence**
replays a saved file and shows its amounts, component lines, diagnostics, calculation warnings,
assumptions, source culture, limitations and retained evidence.
The original file can be downloaded again unchanged. Imported advanced schedules, calls, calendar
conventions and revisions remain complete in the saved JSON; this increment inspects them without
converting them into the simpler editable form. Editing terms in the form requires a fresh preview
before export. No server draft is retained, and the user-held file is the persistence boundary.

## API

All routes require View Security Master or View Direct Lending and change nothing.

- `GET /api/financial-arrangements/templates`
- `POST /api/financial-arrangements/preview` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "rateScenario", "curvePins" }`
- `POST /api/financial-arrangements/compare` — `{ "alternatives": [...], "discountRate", "discountRateUnit", ... }`
- `POST /api/financial-arrangements/amendments/preview` — `{ "original": {...}, "amendment": { "effectiveDate", "reason", "newRate", "newMaturityDate" } }`
- `POST /api/financial-arrangements/evidence/export` — the same request as preview; returns the complete package as JSON bytes after successful calculation and reproduction.
- `POST /api/financial-arrangements/evidence/replay` — `{ "packageJson": "<original file text>" }`; returns `verified`, `packet`, `replay` and diagnostics. Monetary operands in this response are exact strings.

The `contract` member of a preview is a `ContractualCashFlowContract` and can be supplied as the
explicitly hypothetical `contractOverride` of the Security Master or direct-lending projection
preview. That engine override excludes separately composed arrangement fees and does not establish
complete fee-inclusive evidence; use the complete arrangement package for that purpose.

## Not supported

Fair value, option value or exercise optimization, risk and exposure, treasury cash-ladder
inclusion, accounting accrual or fee amortization, drawdowns and revolving balances, commitment
fees, multi-currency or multi-leg arrangements, server persistence or lossless editing of imported
drafts, document ingestion, and any
transaction authority.

## Validation

`FinancialArrangementBuilderTests` (`Meridian.Contracts.UnitTests`) carries hand-worked fixtures:
bullet, amortizing, floating with fixing, missing fixing, all-in floor and cap, interest-only,
fees, call retention, invalid and balloon principal schedules, rate and maturity amendments,
unsupported combinations, currency refusal, round-trip replay, hypothetical isolation, business-day
adjustment and comparison present value / effective cost. `FinancialArrangementEndpointTests`
(`Meridian.Tests`) covers the HTTP routes, permissions, and curve-pin cutoff resolution.

`FinancialArrangementEvidenceTests` adds actual file round trips, fee-complete amortization,
separate amendment files, retained calendar and forward-curve replay, exact decimals beyond
JavaScript integer precision and malformed/tampered package refusal.
`FinancialArrangementEvidenceAdmissionTests` checks literal JSON economics before calculation:
required fields, duplicate/unknown terms, exact decimal admission, explicit zero and numeric exponents.
`FinancialArrangementEvidenceEndpointTests` exercises export, file persistence, a fresh HTTP host,
replay and the existing comparison consumer, plus cutoff/currency/permission/cancellation failures.
The browser evidence panel and API tests verify raw-byte preservation and stale-result rejection.
The [implementation assessment](../engineering/financial-arrangement-replay-assessment.md) records
the reviewed baseline, ownership, opportunity portfolio, selected scope and executed validation.
