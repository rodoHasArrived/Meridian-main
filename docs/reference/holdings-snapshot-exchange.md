# Holdings Snapshot Exchange (`meridian.holdings-snapshot` v1)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

This contract moves one external account's holdings, as of one date, into or out of Meridian as a
plain CSV file or an Excel workbook ([Exchange Workbooks](exchange-workbooks.md)). Use it to migrate an account from a legacy portfolio system, a spreadsheet or a
custodian export, to compare two systems' holdings, or to carry an account's opening state to
another Meridian installation.

It carries an **opening state only** (`historyClaim: OpeningStateOnly`). It never claims
transaction, lot or cost-history completeness, and acceptance never fabricates history.

Source: `src/Meridian.Application/Subscriptions/HoldingsMigration/`.
Routes: `src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs`.

## Columns

One row is either one instrument position or one native-currency cash balance.

| Column | Position | Cash | Meaning |
| --- | --- | --- | --- |
| `schema_version` | optional | optional | `1`. Any other value rejects the row; other versions are not reinterpreted. |
| `record_type` | `position` | `cash` | Profiles may map source vocabularies (for example `SEC` → `position`). |
| `account_id` | required | required | External account identifier. One account per file. |
| `as_of_date` | required | required | Observation date, in the profile's exact date format. One date per file. |
| `instrument_id_type` | required | ignored | `TICKER`, `ISIN`, `CUSIP`, … Acceptance resolves `TICKER` only. |
| `instrument_id` | required | must be empty | Upper-cased. Formula-looking text is rejected. |
| `asset_class` | required | ignored | No default. Openings accept unit-priced equities only. |
| `quantity` | required | must be empty | Signed (negative = short) or unsigned with a mapped `side` column. |
| `side` | profile-dependent | ignored | `long` / `short` after value mapping. Must agree with a signed quantity. |
| `currency` | required | required | ISO 4217 alphabetic code; native currency of the row. |
| `cost_basis_per_unit` | optional | must be empty | Empty means **unknown**, never zero. |
| `market_value` | optional | must be empty | Observation only; empty means unknown. |
| `amount` | must be empty | required | Cash balance in `currency`. Explicit `0` is evidence; a missing row is not. |
| `source_record_id` | optional | optional | Source system's row identity; must be unique in the file. |

Numbers are plain decimals under the profile's convention (`Point` = `1234.56`, `Comma` =
`1234,56`). Grouping separators, currency symbols, percent signs and parentheses are rejected,
not guessed. Values keep their written scale (`1000.10` stays `1000.10`).

## Mapping profiles

A profile maps one source system's columns to the fields above. It declares the source-system
namespace, delimiter, exact date format, decimal convention, quantity convention and explicit
value maps for record types and sides. Context fields (`record_type`, `account_id`, `as_of_date`,
`instrument_id_type`, `asset_class`, `currency`) may be declared as file-wide constants; quantities
and monetary values never can. No expression is evaluated.

Saving an identical profile returns the existing revision; any change creates the next revision.
Earlier revisions stay readable. The built-in profile `meridian-holdings-snapshot-v1` reads the
canonical columns directly.

## Lifecycle

| Step | Route | Effect |
| --- | --- | --- |
| Save profile | `PUT /api/portfolio/holdings-migrations/profiles/{profileId}` | Retains a profile revision. No financial effect. |
| Read profile | `GET …/profiles/{profileId}` (optional `revision`) | Returns the current revision, or the requested earlier one. |
| Stage | `POST /api/portfolio/holdings-migrations/stages?profileId=…&fileName=…` (body: file bytes, ≤ 16 MiB, ≤ 200,000 rows) | Retains a read-only preview: rows, row/field diagnostics, unmapped columns, per-currency control totals and opening blockers. Identical bytes through the same profile revision return the same stage. |
| Read stage | `GET …/stages/{stageId}` | Returns the retained stage. |
| List stages | `GET …/stages?limit=…` (1 to 100, default 25) | Headers of the most recently staged files, newest first, so a stage can be reopened without its id. The content hash is checked when a stage is opened. |
| Rejected rows | `GET …/stages/{stageId}/rejections.csv` | Rejected and duplicate rows with codes, messages and original values, formula-neutralized, for correction and restaging. |
| Accept | `POST …/stages/{stageId}/accept` (JSON body: `runId`, `expectedStageHash`, `financialAccountId`, `ledgerBookId`, `periodId`; optional `prepareOpeningBalances`, `subscribeTrades`, `subscribeDepth`, `createWatchlist`) | Requires a human-operator origin and a fund-scoped write tenant. Requires the previewed `expectedStageHash`, a `Ready` stage, an unchanged profile revision, the account bound to the file's `account_id`, and the file's as-of date. Runs the governed account import with `broker: "file"`; with `prepareOpeningBalances`, queues an opening-balance **draft** that still needs human approval before posting. Retrying with the same `runId` repeats nothing. |
| Reconcile | `GET …/reconciliations?sourceStageId=…&destinationStageId=…` or `&destinationRunId=…`, with optional `&identityBasis=…` | Read-only comparison against another stage or an account-import run (broker or file). |
| Export | `GET …/stages/{stageId}/holdings.csv`, `GET …/runs/{runId}/holdings.csv`, or `holdings.xlsx` on either route | Canonical v1 CSV. Headers `X-Meridian-Exchange-Schema`, `X-Meridian-Exchange-Content-Hash` and `X-Meridian-Exchange-Omitted-Fields` state what the file cannot carry (for example broker buying power or unrealized P&L). |

## Rules that hold

- **Partial populations are not accepted.** Any blocking diagnostic blocks the whole stage, because an
  opening from an incomplete account would be wrong. Correct the rows and restage.
- **Duplicates are not summed.** Repeated position identities (`instrument_id_type:instrument_id:currency`),
  repeated cash currencies and reused `source_record_id`s all become `Duplicate` and block the stage.
- **Currencies stay native.** Control totals are per currency. Accepting multi-currency cash, or positions in a
  currency other than the cash currency into an opening, needs FX evidence this import does not infer.
- **A changed profile invalidates its previews.** Acceptance re-checks the profile's current revision and hash.
- **Evidence is retained.** Stages are content-hashed and tamper-evident. The opening draft cites
  `HoldingsFileOpeningSnapshot` evidence tagged with the stage id, source content hash and `profile@revision`.

## Reconciliation semantics

Instruments are compared by identity and quantity; cash and cost basis per currency, at zero tolerance.
A missing balance is reported as one-sided, not as zero. Cost basis is compared only when both sides
state every position's cost; otherwise it is reported as unverified and the status is `NotComparable`.
Different as-of dates are `NotComparable`. Matching record counts never imply a match: a run with the
same counts but different values reports `Breaks`. Breaks are reported, never adjusted. Market values
are observations and do not affect the status.

Identifiers are compared as written unless `identityBasis` asks for the Security Master. The choices and
their limits are the same as in the
[activity roll-forward](account-activity-exchange.md#matching-instruments).

## Not covered

Multi-account files, FX conversion, non-equity openings and
non-ticker instrument resolution.

Transaction history after an opening snapshot travels in the
[account activity exchange](account-activity-exchange.md), whose roll-forward checks that an opening
stage plus the supplied activity explains a closing stage.

The lots behind these positions, with their acquisition dates and costs, travel in the
[open lot exchange](open-lot-exchange.md), which ties them to a snapshot of the same date.
