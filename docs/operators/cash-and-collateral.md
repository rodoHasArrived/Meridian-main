# Cash and Collateral

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-27

Use this guide to find a cash, margin or collateral figure and to tell what it rests on. Meridian
shows these figures in several places, and each comes from a different source: a reported balance,
a broker snapshot, a projection or the ledger. Two figures that look alike can differ for that
reason alone.

## Purpose and scope

The guide covers reading and checking cash and collateral. Meridian does not execute payments or
move collateral. The only transfer path is Plaid's sandbox transfer, which is off by default and
needs an approved Meridian payment. The design charter rates Treasury and Payments as a
**supported foundation**, with live payment execution left for later work.

## Where each figure comes from

| Figure | Where to read it | Source | What it does not do |
| --- | --- | --- | --- |
| Reported account balance over time | `GET /api/fund-accounts/{accountId}/balance-snapshots`, `GET /api/fund-accounts/{accountId}/balance-snapshots/latest` | Balance observations, entered manually or from Plaid | It is not ledger cash. A snapshot is the provider's figure at its read time. |
| Bank balance review | `GET /api/fund-accounts/{accountId}/bank-balance-review` | Latest eligible balance snapshot plus bank statement lines | Bank accounts only. Other account types return `null`. |
| Brokerage cash flow | `GET /api/fund-accounts/{accountId}/cash-flow?from=&to=` | The brokerage-sync projection, a broker snapshot | Warns when no sync projection exists. Falls back to USD when the broker gives no currency. See [Brokerage and Bank Account Sync](brokerage-account-sync.md). |
| Treasury summary: total cash, pending settlement, margin balance | `GET /api/fund-structure/workspace-view?fundProfileId=` | Bank, broker and custodian observations grouped by currency | Does no FX conversion, freshness check or ledger comparison. An account with no observation is left out, not counted as zero. Margin is the broker-reported debit for brokerage and prime-broker accounts only; buying power is excluded. |
| Cash-flow view: realized and projected cash by scope | `GET /api/fund-structure/cash-flow-view?scopeKind=` | Balance history, bank statement lines and Security Master cash-flow terms | Returns `409` when bank statement evidence is unavailable. Defaults to USD when no currency is requested. |
| Cash-balance continuity and cash forecasts | `/api/ledger/books/{ledgerBookId}/accounts/{accountId}/cash-reconciliation/runs` and `/api/ledger/books/{ledgerBookId}/accounts/{accountId}/cash-forecasts` | Ledger book compared with reported balances; forecasts from Evidence Vault sources | Does not post journals, approve close or execute payments. See [Bounded Account Oversight](account-oversight.md). |
| Portfolio cash ladder | `GET /api/portfolio/cash-ladder` | Projection from Security Master terms and projection runs | A projection, not observed cash. |
| Provider margin and certification | `GET /api/workstation/reconciliation/margin-control` | Retained statement-connector evidence | Provider figures are authoritative. Meridian's shadow figures are diagnostics only. A certification is valid for 72 hours. |
| Margin stress | `POST /api/workstation/reconciliation/margin-control/stress-runs` | Hypothetical scenarios on retained evidence | Changes no financial state. |
| Financing charges | `GET /api/workstation/reconciliation/financing-costs` | Provider-reported charges | Read-only. |
| Collateral exposure | `POST /api/workstation/collateral/ingest`, `GET /api/workstation/collateral/exposure` | Rows ingested by the operator | Deliveries persist in tenant and company scope. The current view keeps up to 20,000 rows. Currencies stay separate. |
| OTC collateral balances and margin calls | `/api/security-master/...` OTC collateral routes | Security Master agreements in PostgreSQL | Mapped only when the Security Master database stores are registered. Haircuts come from the agreement's eligible-collateral line. |

Paper-trading margin models (`src/Meridian.Execution/Margin`) apply to simulated portfolios only.
They have no operator route and do not represent a broker's margin.

## Permissions

| Area | Read | Write |
| --- | --- | --- |
| Fund-account balances and brokerage cash flow | `AdminMaintenance` or `ManageDirectLending`; brokerage cash flow also checks brokerage-sync access | Same, to record a balance snapshot. Validated Plaid sources are reserved and refused with `400`. |
| Fund-structure treasury and cash-flow views | `ManageFundStructure`, `ManageDirectLending` or `AdminMaintenance` | — |
| Account oversight | `AdminMaintenance`, `ManageDirectLending`, `ViewLedgerReports` or `ManageLedgerReports`, with tenant and company scope | `AdminMaintenance`, `ManageDirectLending` or `ManageLedgerReports`. The book must belong to exactly that account, otherwise `403`. |
| Portfolio cash ladder | `ViewTrades` | — |
| Margin control, financing costs | View or manage direct lending, view or modify Security Master, or `AdminMaintenance` | Certification: `AdminMaintenance`, `ManageDirectLending` or `ModifySecurityMaster` |
| Collateral exposure | The margin read permissions | Ingest: `AdminMaintenance`, `ManageDirectLending` or `ModifySecurityMaster` |

## Procedure: check a cash figure before you rely on it

1. **Identify the source.** Use the table above. If two screens disagree, confirm they read the
   same source and currency before treating the gap as a break.
2. **Check the currency.** Treasury totals are per currency. A missing currency shows as
   `UNSPECIFIED`, not as USD.
   Treasury and cross-fund totals count a broker account once when it is linked to two fund accounts,
   and leave paper or test balances out once any real balance exists. This holds for every account type,
   for example a custody and a brokerage account linked to the same broker account. Margin debits come
   from brokerage, prime broker and margin accounts only. A note names the accounts left out.
   When the two links hold balances from different days, the later one counts.
   The current accounts view on the Reporting screen lists every account, adds the same ones as the
   treasury total and says beside each other account why it is left out.
   A cross-fund row decides this from its own accounts. When one broker account is linked in two funds,
   each fund row shows its balance and says that the account is shared; the company row counts it once
   and says how many links it leaves out. Fund rows can therefore add up to more than the company row.
   Cross-fund notes give account codes only in the rows of the fund you opened. An account of another
   fund is counted, for example "1 account in another fund". Exports carry the same text.
   After you link a fund account to another broker account, its last balance stays the old link's until
   the new one syncs. If the old link was paper, that balance is still treated as paper. If the old
   link did not state whether it was paper or live, the balance is left out until the new link syncs.
   A balance that came through the link in force always counts by that link. If it did not, and the saved
   link records cannot be read, the balance is left out and the note says so; syncing the current link
   replaces it.
   Broker cash is already net of a margin debit when the broker reports negative cash, so do not take
   the margin balance off it again. Cross-fund rows give fund accounts and strategy runs side by side
   and never add them. A row with strategy runs only shows **Strategy runs only** and is not marked ready,
   because its account figures are unknown, not zero. The desktop's cross-fund item counts such rows
   separately, and they do not block it. The cross-fund export has separate `strategyRun…`
   columns for the runs' money.
   The observed account amount for a past date uses the balances and broker links of that date, and
   includes accounts closed since. An account without a balance by then does not count if it was
   opened later or is a paper or test account. If it is a real account that was already open, the amount is
   unavailable. If a link of that date is no longer on record, the balance is counted
   and a note says that it may be a repeat or paper.
3. **Check the observation time.** Balance snapshots and broker snapshots are the provider's figure
   when it was read. A brokerage sync more than 30 minutes old is `Stale`.
4. **Compare with the ledger.** Run a cash-balance continuity check through
   [Bounded Account Oversight](account-oversight.md), or reconcile broker cash with
   `POST /api/fund-accounts/{accountId}/brokerage-sync/reconcile-ledger`.
5. **Work differences as breaks.** Use [Reconciliation Operations](reconciliation-operations.md).
   Correcting the books is a journal workflow with its own approvals. See
   [High-Consequence API Contracts](../reference/high-consequence-api-contracts.md#posting-and-close).

## Review outside borrowing, reported cash and pledges

On **Margin Control Center**, select the fund profile and choose **Review treasury**.
The treasury review requires a signed-in operator with `AdminMaintenance` or
`ManageDirectLending`, the owning tenant and company, and access to the fund accounts.
Broker detail and pledges also require trade visibility. Ledger comparison checks ledger access.

### Outside borrowing

1. Choose **Add facility** for a new obligation. Enter its lender, type, currency, as-of date
   and source. Leave any unreported amount or term blank. A known zero is a separate observation.
   Check the dates, units and source before recording.
2. For a later statement on the same facility choose **Review** and **New observation**.
   Use **Correct observation** to replace a mistake. The prior observation remains in history.
   If principal is missing for some facilities, the known total in that currency is a minimum.
   Keep limits, principal, accrued interest, broker margin and cash separate.
3. To import a statement, choose **Preview lender CSV**. Use **CSV header and accepted terms**
   for the exact template. Supply one UTF-8 row, one stable observation UUID, the existing
   facility UUID for an update, ISO dates, decimal percentages and an evidence reference.
   Leave unknowns empty. Retain the original statement in the approved evidence store.
   Check the preview before **Approve lender observation**. A repeated observation ID with
   different content is refused. Preview and review create no journal.
4. **Compare with ledger** reads the selected dedicated liability account in the fund's ledger
   book through the observation date. Choose the financial account dimension when needed.
   The difference is observed principal less posted principal. Check the currency, dimensions,
   dates, included journals and any missing evidence before investigating a difference.
   No conversion, adjusting entry or automatic account assignment is made.

### Review a physical account

In **Cash and margin**, select the name of a bank, brokerage, margin, prime broker or
custody account. Ledger control and unclassified rows have no profile. You need access
to the account, its fund and any assigned legal entity. Meridian must be able to verify
the owning tenant and company.

1. Check the account code, institution, operating status and currency. Review any
   readiness issues and open reconciliation breaks. **Account assignments and evidence**
   includes the record IDs and dates for the observations you can see.
2. Compare the balance date with the broker report and margin snapshot dates. A retained
   balance can predate a change of provider. If the link is unverified, check the source
   before relying on the amount. **Refresh profile** rereads Meridian's records without
   contacting the institution.
3. Check the trading and transfer flags separately. **Blocked** records a broker restriction.
   **Not blocked** means the broker reported that flag as false. **Not reported** leaves
   the restriction unknown. A stale report can describe an earlier state. If Meridian
   cannot verify a unique broker link, it withholds the broker report.

Neither a clear transfer flag nor a buying power or settled cash figure establishes how
much you can withdraw. The profile cannot authorize a transfer or change account terms.

### Cash, margin and institution totals

Open **Cash and margin** to trace a reported amount to its dated balance snapshot and
prior reads. **Selected less this read** compares the selected snapshot with an earlier
reading for the same account and currency. Plaid comparisons also require the same
verified environment and external account. Cached balances cannot establish this.
The difference does not explain the cash movement.
A sync observation, a statement and a ledger posting can describe different
moments. Choose **Review bank balance** on a bank account to check the statement batch,
revision and closing balance. If the current bank review has moved to a different snapshot,
refresh treasury. **Find account cash cases** lists accessible ledger books for the selected
account, fund and currency. Open a book to inspect cases and supporting evidence in
[Account Oversight](account-oversight.md). A matching book alone does not identify a journal.

Under **Institutions**, confirm the legal counterparty for each account and facility.
Use the same verified identifier for the same legal entity. A similar name alone is
insufficient. Check unmatched accounts and revisit confirmations after a link changes.
A new Plaid account or environment requires a new confirmation. Institution totals require
verified production deposits from Plaid or a confirmed live link for broker cash.
Paper balances remain visible on the account even when every broker is in paper mode.
Read totals by measure and currency. Never subtract outside debt from cash or treat
reported margin as a second cash balance.

### Pledged holdings and the funding calendar

- Select a current holding under **Pledged holdings**, choose a facility and record its
  dated pledged quantity and evidence. If pledges exceed the holding, check the source,
  account and units. A warning does not prevent orders. Only record a release when supported
  by evidence. Recording a release changes no lender instruction or legal right.
  If several fund accounts point to the same broker account, verify their links first.
  Meridian withholds holdings and free quantities while those links are ambiguous.
- Review **Funding calendar** for known reset and maturity dates. Add expected flows with
  the account, signed amount, due date and source. Revise or close a flow as evidence changes.
  Recheck entries flagged after relinking. Forecast flows do not increase available cash
  or initiate transfers.

## Recover collateral observations

The workstation keeps accepted deliveries in the `collateral` directory under its data root.
Back up this directory with the other workstation data. A restart rebuilds the bounded exposure
view from the saved batches and checkpoint. If storage or verification fails, restore the
tenant and company data from a consistent backup and review the original delivery.
Keep failed deliveries for investigation. Do not delete a damaged batch, assume an empty
position or repeatedly submit an uncertain batch. Pre-upgrade observations held only in memory
need their original source to be imported again.

## In the desktop app

| Task | Desktop location |
| --- | --- |
| Fund cash, financing and liquidity | **Accounting › Fund Ops › Fund cash and financing** |
| Bank readiness and cash accounts | **Accounting › Fund Ops › Fund banking** |
| Cash ladder for a strategy run | **Accounting › Run Inspectors › Run cash flow**. It shows one run, with a portfolio-wide comparison to the previous month-end. |
| Direct-lending collateral coverage | **Portfolio › Specialty › Direct lending** |
| Margin control, collateral exposure, OTC margin calls | Not available in the desktop app. Use the browser **Accounting › Margin control** screen (`/accounting/margin-control`). |

## Related references

- Source: `src/Meridian.Ui.Shared/Services/TreasuryCashBasis.cs`, `TreasuryMarginBasis.cs`,
  `MarginControlCenterReadService.cs`, `CollateralExposureService.cs`, and
  `src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs`.
- [Plaid Provider Operations](plaid-provider-operations.md) for bank balances and transfer guardrails.
- [Bond Workflows](bond-workflows.md) for coupon, interest and principal cash.
