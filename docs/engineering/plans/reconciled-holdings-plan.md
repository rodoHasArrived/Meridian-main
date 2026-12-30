# Reconciled Holdings Delivery Plan

**Status:** active; all eight slices implemented, none accepted against a real statement yet
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-28 (source read at `6ec1c0fff`, before slice 1)
**Audience:** implementers of the shared read models, statement import and the browser Portfolio workspace

This plan delivers `W15-HOLDINGS-001`: every account and entity in one view that matches its statements,
with true returns. The [roadmap registry](../../roadmap/README.md) owns status and exit criteria.
Connector facts below come from source. They say what the code can do, not which institutions anyone uses.

## 1. The main finding

This section describes the source before slice 2, which closed the gap.

Most of the parts exist, but they do not meet. **A brokerage statement can be imported, checked and
reconciled today and still never reach the total.**

The consolidated view (`FamilyOfficeReadService`) values an account from its latest balance snapshot, or
from a strategy run when there is no snapshot. Only three paths write a snapshot:

| Path | Source | Limit |
| --- | --- | --- |
| Live brokerage sync | `BrokeragePortfolioSyncService.EnrichSharedReadServicesAsync` | Skipped for read-only comparison connections |
| Bank balance read | `PlaidWorkstationService.Balances` | Bank accounts only |
| Manual entry | `POST /api/fund-accounts/{accountId}/balance-snapshots` | No source document is required |

`StatementImportService` is not one of them. Its publication step accepts bank statements only and refuses
position rows (`StatementPublicationPlanBuilder`).

## 2. What exists and what is missing

This section describes the source before slice 1.

| Exit criterion | Exists | Missing |
| --- | --- | --- |
| Every account appears, or is listed as missing | Warnings count accounts with no balance or no securities value | Warnings are counts, not a list. An account outside the selected client is never mentioned |
| Statement import can feed totals | Connectors that yield positions and cash; retained, hash-bound evidence; custodian position storage | The step from a committed import to a snapshot and position lines |
| Read-only connection can feed totals after review | Comparison observations, kept out of totals by design | A recorded promotion |
| Positions and cash agree with the statement | Account reconciliation, breaks, custodian positions | Household status rests on the latest run of any date, not on a declared statement date |
| Inter-entity balances not counted twice | Intercompany agreements and confirmations in the ledger | The consolidated view does not read them and shows no unresolved state |
| Returns per account, entity and total | Tested return kernel (`ReturnMeasurement`); per-account brokerage returns | Entity and total levels |
| Dated private valuations | Private-asset rows | Every value is a hard-coded zero from an assignment reference; there is no valuation store |
| Position detail | Positions from strategy runs; positions in the sync projection | Synced and imported accounts collapse to one "marketable securities" line |

Three hazards to design around:

1. **Two consolidated totals.** `GetHouseholdAsync` in the brokerage sync service totals sync projections
   by currency and flags duplicate links. `FamilyOfficeReadService` totals snapshots and does not check
   for duplicates. Two fund accounts linked to one external account would be counted twice.
2. **Zero in place of missing.** The Flex connector's account snapshot sets equity and cash to `0` when
   the report omits them. Promotion must read the canonical position and cash rows, not that snapshot.
3. **Client type.** The view selects only clients whose segment is `FamilyOffice`. `IndividualInvestor`
   exists in the contract and is ignored.

## 3. Design

### 3.1 One total

`FamilyOfficeReadService` is the only consolidated total. The brokerage household view stays as a
connection view and is labeled that way. The consolidated view asks it for duplicate links and
comparison status, so the rule has one owner.

### 3.2 Every account has an inclusion state

The overview has an additive `AccountCoverage` list with one row per account:

| State | Meaning | In total |
| --- | --- | --- |
| `Included` | Current balance in the base currency | Yes |
| `CashOnly` | Securities value was not reported | Cash only |
| `Stale` | Balance is older than the declared age | Yes, flagged |
| `Missing` | No retained balance | No |
| `OtherCurrency` | Listed in its own currency | No |
| `ComparisonOnly` | A read-only observation exists and nobody has accepted it | No |
| `DuplicateLink` | Shares an external account with another row | Neither, until resolved |
| `CurrencyUnknown` | The balance declares no currency | No |
| `Unassigned` | Linked to no client | No |
| `Paper` | A paper brokerage account or a simulated strategy run | Never |

Each row carries the owner entity, source, as-of date, reconciliation state and the next action. The
screen states "7 of 9 accounts included" beside the total.

An account that belongs to another client is not listed, because that would disclose one client's accounts
in another client's view. In a multi-tenant deployment, an
account with no structural link at all is also not listed, because nothing proves whose it is.
Duplicate detection comes from the brokerage service and needs a completed sync,
so two links that have never synced are not yet compared.

### 3.3 Statement promotion

`StatementHoldingPromotionService` in `src/Meridian.Application/Integrations/` turns one committed
statement import into account state. Preview first, then accept.

1. **Preview** reads the import through `StatementHoldingEvidenceReader`. Excluded rows are not recorded in the
   retained evidence, so it reads the original file again and requires the same rows. Preview shows closing cash, each
   position, the securities total, the change from the current snapshot, and every refusal.
2. **Accept** binds to the preview hash, the import's source hash and the current snapshot. If any of
   them changed, the operator previews again.
3. **Write** records position lines through `IngestCustodianStatementAsync` with
   `CustodianStatementAuthorityDto` as a full snapshot, then one balance snapshot. The snapshot's source is
   `statement:<connector>` and its external reference is the import id. Both identities derive from the
   import, so a retry after an interruption completes the pair and never duplicates it.

It refuses, and names the reason, when:

- the statement account does not match the fund account,
- closing cash is absent or given twice, or a position value is absent (never treated as zero),
- one symbol is listed twice, the rows carry different dates, or a quantity and value contradict each other,
- it lists no positions and states no account value that proves there are none,
- a position or cash row uses a currency other than the account's (first release),
- rows were excluded or quarantined, so the statement is not complete,
- the report states an ending equity and the parts do not add up to it,
- an option or bond value contradicts its quantity and price, or a position is a future (Section 3.3e).

A connector reports a missing equity as zero, so zero is read as not stated and shown as a caution. When
the report states an equity, each row may be rounded by up to one cent.

A statement never replaces a newer balance: the store already orders by as-of date. On the same date the
later record wins, so preview shows what it would replace. Promotion changes no lot, journal or period.

### 3.3e Options and bonds

`StatementHoldingValuation` checks each position in its own units. An option is priced per share and a bond as a
percentage of face, so a wrong unit changes a value by a factor of 100.

- **Where the terms come from.** The Flex and Alpaca readers attach the asset class and the terms the source gives
  to each position while reading. The terms are never retained with the import or rendered into its canonical rows, so evidence
  hashes are unchanged and statements imported earlier supply them too. A mapped CSV has no terms; only an
  option symbol identifies one.
- **Options.** The value must equal quantity × contract size × price, within the rounding of the price. Without a stated
  size, a standard symbol means 100; an adjusted contract is left unchecked with a caution. A short position is
  negative in quantity and value.
- **Bonds.** The quantity is face. The value must equal face × outstanding share × price ÷ 100, either without the
  accrued interest or with it; the interest is then taken out. It is saved in the balance's accrued interest,
  never in the securities value, so it counts once.
- **The stated account value decides.** If the parts add up to it, a value that its price does not explain is a
  caution instead of a refusal. If they add up only without the interest, the interest is not counted. If nothing shows whether a value includes
  the interest, the statement is refused.
- **Futures and contracts for difference** are refused, because their stated value is exposure, not wealth.
- **Synced balances** keep accrued interest apart only when every position reports it. Read-only connections do
  not report it, so it stays inside the securities value of an accepted read-only balance.
- **Matching.** The statement check treats a padded and a compact option symbol as one contract, and a CUSIP
  and the US or Canadian ISIN that contains it as one bond. Other names for one bond do not match.

### 3.3c Read-only promotion

A comparison observation can be accepted as the account's balance, one observation at a time. There is no
standing approval: the next sync is again only a comparison until someone accepts it.

- **Where.** A partial of `BrokeragePortfolioSyncService`, which owns the observation, its tenant scope and
  the retained read. It is not in `StatementHoldingPromotionService`, because no statement evidence exists.
- **What is written.** The reviewer's name beside the evidence, then one balance snapshot. Its source is
  `read-only:<provider>` and its external reference is the checksum of the retained read. If the second write
  fails nothing is counted, and accepting again completes it. Positions are not copied into statement
  lines, because that would replace a real statement's lines for the same date; they are read back from the
  retained read, after its checksum is verified.
- **Review token.** It binds the read, the figures and the current balance. A newer sync or balance needs a new review.
- **Refused:** a read that describes a day more than 2 days ago, however recently it was synced; missing
  cash, total or currency; a currency other than the account's; a bank or paper account; a retained read
  that no longer verifies. A position without a value is a caution, because the provider's total stands on its own.
- **Afterwards.** The balance goes stale after 2 days like a synced one. It can serve as the separate balance
  in a statement check. It never counts as Meridian's own books, and the manual balance form cannot use its source name.
- **Returns.** Read-only observations supply balances. They also need complete, reviewed cash activity for
  the measurement period. Without it the account and the groups that include it have no return.

### 3.3d Private asset valuations

`PrivateAssetValuationService` keeps a dated value, its method and its document for one private asset.
The asset itself is a fund-structure assignment of type `PrivateAssetMark` under a client, entity or portfolio.

- **Record.** Rows are only added, in the tenant and company partition the private capital records already use, on
  files or PostgreSQL. The document goes to the evidence vault first, so no stored value lacks one.
- **Current value.** The latest valuation date counts, not the latest entry. A date has one value; replacing it is
  a correction that says what was wrong, and the replaced row stays listed.
- **Age.** It runs from the valuation date. After 100 days the value is flagged and stays in the total.
- **Document proof.** Each read checks the current document against its recorded hash. If it is missing or
  changed, the value is not counted, and the asset is named as needing its document.
- **Not counted:** an asset with no valuation, which is unknown rather than zero, and a value in another currency.
- **Kept apart.** The reported net asset value of a private fund commitment is not added to the total, so an
  asset recorded in both places is not counted twice. Returns still leave private assets out.
- **Ownership share.** Structure percentages are not applied. The value entered is the owner's own share.

### 3.3a Position detail

The holdings list shows an account's positions only when they came with the balance that is being counted:

- **Statement balance:** the accepted lines must name the same import and date as the balance.
- **Synced balance:** the retained sync must have the same external account, currency, cash and equity.
- **Accepted read-only balance:** the retained read with the balance's checksum must verify and give the same cash and total.

Otherwise the account keeps one summary line, as before. Position detail never changes a total. The
lines add up to the account's securities value: whatever the positions do not explain is its own line,
with a cent per position allowed for rounding. A position with no usable value is listed without one, and
a position in another currency keeps its own currency; neither is added in, so both appear in the
difference. A statement line has no cost, so its gain is unknown.

### 3.3b Statement check

`StatementTieOutService` compares one account with its accepted statement for a date the operator declares.
Reading the comparison records nothing. Recording it keeps a reconciliation run under the operator's name.

- The statement is compared with a balance recorded separately for the same date: a synced one first, then
  an accepted read-only one, then any other that is not a statement. A statement is never compared with itself.
- Cash and the quantity of every position must agree exactly. The positions come from the snapshot
  retained by that day's sync, matched to the balance by cash and equity.
- If quantities were compared, a difference in value alone is a note, because prices were read at different times. If no
  positions were retained, the total value is compared instead.
- When the broker did not certify a complete position list, a missing position is not compared.

| Result | Meaning |
| --- | --- |
| `Matches` | Everything was compared and agrees |
| `Differences` | At least one line differs; each is an open break once recorded |
| `Incomplete` | Nothing differs, but part could not be compared |
| `NothingToCompare` | The statement is the only record for the date |
| `StatementMissing` | No statement was accepted for the date |
| `CheckAgain` | A balance or statement for the date arrived after the check was recorded |

The coverage row shows the last recorded check and its date. From then on that check decides the account's reconciliation status,
except that an open break from any date still shows as open. The run each sync makes no longer replaces it.
A break closes only when a later check of the same date agrees.

### 3.4 Returns above the account

`HouseholdReturns` measures the total, each owner and each account with `ReturnMeasurement`; no second
calculator. It covers the investment accounts counted in the total. Bank accounts, private assets and paper accounts
are left out, and the answer names any investment account that is not counted.

- **Values.** Accounts are added together only on dates when every account in the group has a balance with a
  securities value. When an account has several balances for a day, the last synced one is used, and a
  statement only when nothing else exists.
- **Period.** Without chosen dates, a figure ends at the latest confirmed shared date and starts at the earliest date
  from which every account's cash activity is confirmed. What prevents an earlier start is named with its account and dates.
- **Transfers.** Both sides must explicitly identify a transfer. Opposite, equal amounts in the same currency in
  different accounts within five calendar days are candidates. The retained observations in the authorized
  household must establish exactly one complete pairing among competing candidates. Each side can be used once.
  Posted transfers are matched first using the shared journal and reciprocal account, event and revision
  references. Broker evidence cannot substitute for a missing or superseded posted side.
  An ordinary deposit and withdrawal remain separate dated flows, even when the amounts cancel.
- **Scope and timing.** A match within a group and valuation interval cancels. When the money is in transit at
  a balance date, both dated flows stay in the calculation. A match across the opening date, closing date or
  ownership boundary affects only the side in the measured scope. Each account sees its own cash movement.
- **Review.** A missing side, competing matches, an unsupported split, duplicate identity, unverified transfer
  description or exhausted search budget withholds the affected group's rates and net paid in. Each reason
  identifies the account and transaction or transfer date. Amount and date alone never authorize a posting.
- **Gaps.** If one account cannot be measured, the group has no figure. It is never measured without that account.

For incomplete sync histories, use accepted cash-controlled batches or complete enrolled statement activity
linked to accepted holdings. Recheck the active selection, classification and posted journals on each request.
An independently approved accounting exclusion can supply an explicit activity type. An approved duplicate
contributes no cash and must reference the retained revision. A broker row bearing the copy's ID can confirm
the original after matching its date, amount, currency and activity. A partial broker day can confirm an existing
movement. Only complete broker days can introduce new cash. When both sources cover a day, reconcile any
capital movement missing from either. An independently excluded purchase or sale with a verified activity
type and direction can explain investment cash. It cannot establish a posting or a lot. Unknown movements, conflicting identities,
unsupported currencies and gaps withhold the affected period. A holdings snapshot alone cannot establish cash coverage.

Reconcile cash between each pair of closing balances after merging broker and statement transactions by
account and transaction identity. The value bridge adds external capital, investment cash and the change in
securities and accruals to opening equity. Trading cash offsets changes in holdings. Explain unresolved cash
by amount, currency and date. Explicit endpoints require matching valuations and confirmed intervening activity.
Compare accepted cash controls at the start and end of the batch, including boundaries between balance dates.
A disagreement between a selected balance and an accepted statement for that day requires reconciliation.
For posted trades, verify the execution or statement receipt and use the signed net cash once, including fees.
A matched broker fill and a statement cannot both contribute the same cash. Missing or disputed receipt evidence
withholds the affected figure. Keep journal and review references on the internal history. The family view reports financial amounts and reasons.

### 3.5 Balances between entities

Start with display, not elimination. A balance tagged to an in-scope counterparty is listed as
unresolved, excluded from both sides' totals, and shown with its amount. Confirmed agreements can clear it.
Consolidation (`W10-CONSOL-001`) stays paused and is not needed for this.

## 4. Delivery slices

Each slice is one pull request with synthetic fixtures. Slices 1 to 4 make the first usable release.

| Slice | Delivers | Main files | Proof |
| --- | --- | --- | --- |
| **1. Coverage** | Inclusion states, shared duplicate check, `IndividualInvestor` support, "n of m" beside the total | `FamilyOfficeReadService`, `FamilyOfficeContracts`, `family-office-screen` | A test per state; a duplicate link no longer counts twice; existing totals unchanged otherwise |
| **2. Statement promotion** | Preview and accept for a statement with positions and cash | New service, endpoint, import screen action | Each refusal; retry after a failure between the two writes; tenant and account scope; file and PostgreSQL stores |
| **3. Position detail** | Real positions for synced and imported accounts | `FamilyOfficeReadService.BuildPublicAssets` | Positions plus cash equal the account total, or the difference is shown as its own line |
| **4. Statement tie-out** | A declared statement date per account; differences are open breaks | `StatementTieOutService`, coverage row, statement check panel | Matching, differing and missing statement cases |
| **5. Returns** | Entity and total returns | `HouseholdReturns`, returns panel | Worked examples: transfers between accounts, one-sided transfer, missing history |
| **6. Read-only promotion** | Reviewed promotion of a comparison observation | `BrokeragePortfolioSyncService.ObservedBalance`, comparison panel | Unpromoted stays excluded; stale observation refused |
| **7. Private valuations** | Value, date, method and document per asset; age flag | `PrivateAssetValuationService`, private assets panel | No value without a document; an aged value is flagged |
| **8. Options, then bonds** | Contract multiplier, short positions, accrued interest, percent-of-par | `StatementHoldingValuation`, statement holdings panel | Separate acceptance per asset type |

Slice 5 needs balances over time, so it is useful only after slices 1 to 4 have been running. Promoting older
statements supplies that history sooner. Inter-entity display (Section 3.5) joins whichever slice first has an account
with a tagged counterparty.

## 5. Risks

| Risk | Handling |
| --- | --- |
| Changing totals people already rely on | Slice 1 changes a total only for duplicate links; the change is listed in the pull request |
| Two writes in slice 2 are not one transaction | Import-derived identities make a retry safe; the statement run shows a half-finished promotion and offers to finish it |
| Multi-currency accounts | Refused by name in slice 2; per-currency balances need their own design |
| Real statements reaching the public repository | Synthetic fixtures only (`RISK-PRIVATE-DATA-001`); the data root stays outside the checkout |
| Read-only connection behavior is unproven against live accounts | Slice 6 comes after statements, which can check it |
| Paper and live brokerage accounts in one household are summed | Slice 2 lists paper accounts and simulated runs and never counts them. If brokerage links cannot be read, the view says paper accounts may be included |
| A sync taken before a same-day trade differs from the statement | The comparison is shown before anything is recorded, with the time the broker was read; the operator can choose another date |
| Overlap with open work on statement files (#5027) | Merged before slice 2, which builds on it |

## 6. Owner decisions

Accepted by the owner on 2026-12-28.

| Decision | Outcome | Applies from |
| --- | --- | --- |
| D1. Who may promote a statement when one person runs the office? | The same person, labeled self-attested and not independently reviewed (`W14-ATTEST-001`) | Slice 2 |
| D2. How old may a balance be before it is flagged? | 2 days for synced accounts, 35 days for statement accounts, 100 days for private assets | 2 and 35 days since slice 2; 100 days since slice 7 |
| D3. Should a stale balance stay in the total? | Yes, flagged. Removing it would make net worth jump for no real reason | Slice 1 |

## 7. Not in this plan

Tax lots and entity closes ([`W15-BOOKS-001`](entity-books-plan.md)), decision records (`W15-DECIDE-001`), any order routing, new
broker connections, currency conversion, WPF screens and consolidation accounting.
