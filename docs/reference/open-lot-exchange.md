# Open Lot Exchange (`meridian.open-lots` v1)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

This contract moves one external account's open tax lots, as of one date, into or out of Meridian as CSV or
an Excel workbook ([Exchange Workbooks](exchange-workbooks.md)). Use it to:

- bring lots, with their acquisition dates and costs, from a broker, custodian or legacy system,
- check that the lots add up to the account's holdings,
- check that two systems hold the same lots, for example after a migration.

It carries open lots only (`historyClaim: OpenLotsOnly`). A stage is evidence: nothing here creates or changes
a lot of record, a holding or a journal.

Source: `src/Meridian.Application/Subscriptions/HoldingsMigration/LotExchange*.cs`.
Routes: `src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs`.
Workstation: **Portfolio → Tax lots** (`/portfolio/tax-lots`). It needs the Admin maintenance or Manage fund
structure permission. There is no desktop page yet.

## Columns

One row is one open lot. A file holds one account and one date.

| Column | Meaning |
| --- | --- |
| `schema_version` | Optional. `1`. Any other value rejects the row. |
| `account_id` | Required. External account identifier. |
| `as_of_date` | Required. The date the lots were open. |
| `instrument_id_type`, `instrument_id` | Required. `TICKER`, `ISIN`, `CUSIP`, … and the identifier, upper-cased. |
| `lot_id` | Optional. The source's own lot identity, kept as text. Unique per instrument; a repeat blocks the file. |
| `acquisition_date` | The column is required. An empty cell means **unknown** and is counted, never guessed. It cannot be after `as_of_date`. |
| `holding_period_start` | Optional. An earlier start of the holding period, for example after a wash sale. Empty means it starts at acquisition. |
| `quantity` | Required. Units still open, signed: negative is a short lot. Zero is rejected, because a closed lot does not belong here. |
| `cost_per_unit`, `cost_total` | State either or both. `cost_total` is the cost of the whole open lot, as a magnitude; for a short lot it may carry the quantity's sign. Empty means **unknown**, never zero. |
| `currency` | Required. ISO 4217 code of the cost. Never converted. |

If both costs are stated and disagree by more than rounding, the total is used and the row carries a
`CostTotalDifference` warning. That usually means a contract multiplier or a price per 100. A cost of zero
is accepted with a `ZeroCost` warning.

Rows without a `lot_id` that are otherwise identical are all kept, because two equal purchases on one day
are possible. The stage says `IdenticalLots`, and the tie-out shows whether one was a repeat.

Text with a line break or another control character is rejected (`ControlCharacter`), and so is a number of more
than 28 digits (`InexactNumber`).

Any blocking diagnostic blocks the whole stage. Part of an account's lots cannot be tied to its holdings.

## Mapping profiles

A profile names the source system, the column for each field, the delimiter, the exact date format and the
decimal convention. The date format must state a day, a month and a year. `account_id`, `as_of_date`, `instrument_id_type` and `currency` may be stated once for the
whole file. Lot identities, acquisition dates, quantities and costs must come from the source. No expression is
evaluated. Any change creates the next revision. The built-in profile `meridian-open-lots-v1` reads the
canonical columns.

## Routes

| Step | Route | Effect |
| --- | --- | --- |
| Save or read a profile | `PUT` / `GET /api/portfolio/lot-exchange/profiles/{profileId}` | Saving retains a revision. |
| List profiles | `GET …/profiles` | The built-in profile and the current revision of each saved one. |
| Stage | `POST …/stages?profileId=…&fileName=…` (body: file bytes, ≤ 16 MiB, ≤ 200,000 rows) | Retains a read-only preview. Identical bytes through the same profile revision return the same stage. |
| Read or list stages | `GET …/stages/{stageId}`, `GET …/stages?limit=…` | The content hash is checked when a stage is opened. |
| Rows not read | `GET …/stages/{stageId}/rejections.csv` | With codes, messages and original values, formula-neutralized. |
| Export | `GET …/stages/{stageId}/lots.csv` or `lots.xlsx` | Canonical v1, for a `Ready` stage only: part of a file would stage again as a whole one. Carries the same `X-Meridian-Exchange-*` headers as the other exchanges; characters outside printable ASCII appear as `\uXXXX`. |
| Tie to holdings | `GET …/tie-outs?lotStageId=…&holdingsStageId=…` | Read-only. |
| Compare two files | `GET …/comparisons?sourceStageId=…&destinationStageId=…&matchBasis=LotId\|AcquisitionDate` | Read-only. |

Both reads take an optional `identityBasis`, with the same choices and limits as the
[activity roll-forward](account-activity-exchange.md#matching-instruments).

## Tie-out to holdings

Both stages must be `Ready` and describe the same account and date. For each instrument and currency:

- **Units.** The signed sum of the open lots must equal the position exactly. A position without lots, or
  lots without a position, is a `Break`.
- **Cost.** Compared only when units agree and every lot and the position state a cost. One unknown cost makes
  the instrument's cost `NotComparable`; a partial total is not shown as the cost.
- **Long and short lots at once.** Units are netted, but one net cost does not describe both, so cost is
  `NotComparable`.

A holdings file states an average cost per unit, which is already rounded. Costs therefore agree when they
differ by no more than half the last decimal of each per-unit cost, for every unit it applies to. At least
two decimals are assumed. The difference is always shown. Two stated totals must agree exactly.

Rounding never excuses two things. A stated cost of zero has no room, because systems write zero for "no cost".
And when the rounding is more than 1% of the cost, as for units worth cents, the cost is `NotComparable`.

A tie-out shows that the lots add up on one date. It does not show that acquisition dates are right.

## Comparing two systems

Matching totals can hide lots that changed: a new acquisition date moves no units and no cost. The comparison
checks units, acquisition dates, holding-period starts and costs. State how lots are paired:

| `matchBasis` | Use it when |
| --- | --- |
| `LotId` | Both systems carry the same lot identities. Refused if any lot has none. |
| `AcquisitionDate` | The systems number or split lots differently. Lots with the same acquisition date and holding-period start are compared together, long and short apart, so differences that cancel between two such lots are not seen. A security listed under two identifiers in one file is `NotComparable`. |

Unknown dates and costs are `NotComparable`, never a match. The two account identifiers may differ; the report
says so.

## Not covered

Creating or changing Meridian's own lots, comparison with the ledger's lots of record, closed lots and
realized gains, relief methods, long- or short-term classification, cost adjustments by reason (wash sale,
return of capital, amortization), face-value and factor terms of debt lots, FX conversion and multi-account files.
