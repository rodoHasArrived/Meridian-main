# Reconciliation Operations

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-14

This lane is the canonical operator procedure page for reconciliation exception response, recovery prioritization, and evidence capture.

## Canonical Scope

- Use this page for active reconciliation posture, break handling flow, and escalation routing.
- Use [reference lookup tables](../reference/reconciliation-break-taxonomy.md) for taxonomy, severity, and reason code definitions.
- Use [provider status artifacts](../reference/provider-integration-status.md) for provider-linked reconciliation impact.

## Broker cash against a statement

Use this comparison to investigate a statement charge, late receipt or missing transaction.
The comparison has no effect on journal balances, statement-to-book cases or close readiness.
A case you create from a finding is an ordinary reconciliation case, so it can hold a close.

1. Explicitly link the brokerage account in Portfolio. Run a scoped sync that retrieves
   portfolio and activity together. Request activity covering the statement period, allowing
   for nearby posting dates. Only the latest verified raw delivery is compared. A cumulative
   inbox, an old link and a failed refresh carrying forward earlier rows cannot supply it.
2. Import a separate statement through Accounting. Use the institution's configured provider ID,
   the exact external account identifier and the intended fund account. The institution and
   external identifier must also be bound to the account. Complete statement validation and
   retain the run with its book and accounting period. Broker activity JSON is refused even
   if renamed. Confirm independent origin with the issuer for other file types.
3. Open **Accounting → Reconciliation → Statement runs and import evidence**. Select the
   run, open **Cash**, check the fund account and inclusive dates, then choose **Compare broker cash**.
   The server takes account, book and period from the authorized run. It never calls a broker.
4. Filter **Findings** by category or investigation status. Search for a transaction ID or
   source row. Check both dates, currency, sign and source references. For example, a USD 2 fee
   debit on the statement and a USD 3.25 broker debit produce a difference of USD −1.25.
   **Claim investigation** records the signed-in operator and time. The difference stays open.
   **Create case** opens one reconciliation case with the amounts, currency, account, dates and a link
   to the finding. Each statement row has one open case, and so does each broker entry with no
   statement row. A later review shows that case even when the other side has arrived or changed, and
   says that the case keeps the earlier amounts. Close it before you create a case for the new
   difference. Creating a case creates no journal. A difference between two amounts in one currency
   can then take a linked draft journal.
   A finding with one side missing, or in two currencies, records the difference as unavailable.
   **Prepare a question for the broker or bank** previews the entry as text and CSV to copy or save.
5. For missing or stale activity, verify the range and refresh the scoped sync separately.
   Compare again. Select **Retained review** to check the previous evidence and claimant.
   Retrying identical inputs reopens the original review. New evidence creates a separate
   comparison. A later match never closes a previous exception.

### Reading the findings

- This is a provisional observation comparison. Counts cover the selected delivery only.
  A complete response page, an empty queue or zero differences cannot prove period coverage.
  A late posting can also appear in the next period. Never sum findings across reviews.
- The statement trade date determines membership. Broker dates use UTC. A shared transaction
  ID can link activity up to three calendar days outside the period for timing review only.
  Different trade, settlement or posting dates remain open. The three-day window is a search
  limit, independent of settlement policy.
- Unique, case-sensitive transaction IDs take precedence. Only a statement without an ID
  can fall back to a unique same-type, symbol, currency, date and signed-amount pair.
  Duplicate candidates stay visible. Different currencies are never converted or netted.
  Generic activity codes, conflicting evidence, reported zeroes without proof of presence
  and future postings require verification. Missing legs have no calculated difference.
- Standalone fees are signed cash movements. Embedded commissions stay separate and
  unverified because the broker cash row supplies no comparable commission field. Holdings,
  cash balances and security fills are outside this comparison. Review fill charges separately.

### Access and recovery

Reading requires reconciliation visibility, the authorized tenant and company, and scoped
`ViewTrades` access to the active fund account. Comparing and claiming also require a named
session and account-scoped `ManageDirectLending` or administrative authority. A conflict
requires reloading the review. The first investigator retains the claim. There is no dismiss,
resolve, adjustment or posting action here.

The workstation exposes GET and POST on
`/api/workstation/reconciliation/statement-runs/{runId}/broker-cash`. GET accepts an
optional `reviewId`. POST compares the retained inputs. POST to the same path plus
`/investigate` accepts only a review ID and row ID for the signed-in investigator.
Keep the host-local `reconciliation/broker-statement-cash` directory with the retained
statement and brokerage evidence in protected backups. Restore the complete partition
if an index or comparison fails integrity verification. Never delete an index to retry.

## Use a statement for the account balance

Accepting a brokerage or custody statement records its closing cash and positions as the account's
balance, so the account counts in the household total. It changes no tax lot, journal or period.

1. Import the complete statement and check its validation. When you export it, include the cash report,
   and open positions as a summary without tax lots.
2. Open **Accounting → Reconciliation → Statement runs and import evidence**, select the run and open
   **Positions**. Meridian shows the balance date, closing cash, positions, total, the balance now and
   the change. Nothing is saved yet.
3. Compare the figures with the statement, then choose **Accept statement holdings**. If the account or
   the statement changed since the figures were loaded, reload and check them again.
4. If accepting stops half way, the run says so. Choose **Finish accepting**. Accepting twice never
   counts a statement twice.

Meridian refuses the statement and says why when:

- closing cash is missing, or more than one cash balance is given,
- a position has no market value, or no positions are listed, and the statement gives no account value
  that settles it,
- one symbol is listed more than once,
- an amount other than zero is in a currency other than the account's,
- the amounts are dated on different days or outside the statement period,
- rows were excluded in review, or the original file no longer reads to the same rows,
- the parts do not add up to the account value the statement gives,
- the value of an option or bond contradicts its quantity and price, or nothing shows whether a bond's value
  already includes accrued interest,
- it holds a future or a contract for difference, whose stated value is exposure and not wealth,
- the account is a bank account, which has its own import.

A statement without an account value can be accepted, with a note that the total could not be checked.
A statement older than the current balance adds history and leaves the total alone. A second statement
for the same date replaces the first one's positions, and the first is kept.
A statement balance is marked out of date after 35 days; a synced balance after 2 days.
Accepting a statement you imported yourself is labeled self-attested and not independently reviewed.
An accepted statement never counts as Meridian's own books when they are compared with the institution.

After you accept, **Portfolio → Family office → Holdings** lists the statement's positions with their
account, value and share of net worth. Synced accounts list theirs too. If the positions do not add up to
the account's securities value, the difference has its own line. Check it against the statement; accrued
interest and holdings the institution could not price are common causes. An account whose positions cannot
be tied to its current balance shows one summary line instead.

### Options and bonds

- **Options:** the panel shows the contract size. Value is contracts × size × price, and a position you sold is
  negative. If the size is not stated, a standard contract is taken as 100 and an adjusted one is marked as unchecked.
- **Bonds:** quantity is the face amount, and the price is a percentage of it. Accrued interest has its own line and
  counts in the total, never in the bond's value. If the statement gives none, none is counted.
- When you export an Interactive Brokers Flex query, include asset class, multiplier, expiry, description, CUSIP, ISIN,
  accrued interest and principal adjust factor for open positions. Statements imported earlier use whatever
  their original file contains; you do not need to import them again.

Paper brokerage accounts and simulated strategy runs are listed in account coverage and never counted.

### Check an account against its statement

1. Accept the statement as described above.
2. Open **Portfolio → Family office → Statement check** and choose the account. The latest accepted
   statement date is filled in; choose another date if you need one, then **Compare**.
3. Review cash and each position quantity. A difference in value alone is only a note, because prices are read at
   different times. The page shows when the broker was read; a trade later that day shows as a difference.
4. Choose **Record this check**. Each difference becomes an open break. It closes only when a later check
   of the same date agrees. If a same-day trade explains the difference, choose another date instead of recording.

A match needs a separate record for the same date, normally a completed sync or an [accepted read-only balance](brokerage-account-sync.md#accept-a-read-only-balance). For an account that is only
imported, the check says there is nothing separate to compare. Account coverage shows the last recorded check and
its date, and asks for a new check when a balance or statement for that date arrives later.

GET and POST on `/api/fund-accounts/{accountId}/statement-tie-out` need `ViewTrades` and account-scoped
`ManageDirectLending`, or administrative authority. Recording also needs a named session.

### Value a private asset

Use this for something no institution reports on, such as property or a share in a private company.

1. Open **Portfolio**, then **Family Office**, and find **Private assets**.
2. If the asset is not listed, enter its name, choose its owner and select **Add asset**.
3. Select the button in the asset's **Valuations** column.
4. Enter the valuation date, value, currency and method, and attach the document. Select **Record valuation**.

Enter the value of the owner's own share. For a 40% share of a building worth 1,000,000, enter 400,000: Meridian
does not apply ownership percentages. The document can be a PDF, PNG, JPEG, Word, Excel, text or CSV file up to 10 MB.
Meridian refuses a value without one.

| In total | Meaning | What to do |
| --- | --- | --- |
| Included | Documented and at most 100 days old | Nothing |
| Included, out of date | More than 100 days since the valuation date; still counted | Record a newer value |
| No valuation | The value is unknown and adds nothing | Record the first value |
| Other currency, not counted | The value is not in the household's currency | Nothing; amounts are not converted |
| Document unavailable, not counted | The kept document is missing or has changed | Restore it from a backup, or correct the valuation and attach it again |

To fix a mistake, open the valuations, select **Correct**, attach the document and say what was wrong. The replaced value
stays listed. Recording needs permission to manage private capital records and access to the asset's owner; adding an
asset also needs permission to manage the fund structure.

A private asset that is also a private fund commitment is counted only from this list.

### Measure household returns

1. Open **Portfolio → Family office → Returns**. Leave the dates empty for the longest measurable period, or
   choose two dates on which every account has a balance.
2. Choose **Measure returns**. Each line shows its own period, opening and closing value, net money paid in and both returns.
3. Read **What limits these returns** first. It names the account and dates behind a short period or a withheld return.

| Message | What to do |
| --- | --- |
| Cash activity is not confirmed for a period | Sync the account, then measure again. |
| A transfer has no other side | Sync the other account, or choose dates that leave the transfer out. |
| Balances come from statements | Nothing yet. Statement deposits are not read for returns, so the total stays withheld while this account is counted. |
| Balances come from a read-only connection | Nothing yet. The connection reports no deposits, so the total stays withheld while this account is counted. |
| Fewer than two dates are shared | Wait for more synced days, or accept statements for the missing dates. |

`GET /api/workstation/family-office/returns` takes optional `familyOfficeId`, `from` and `to`. It needs a
family-office read permission plus `ViewTrades` and account access for every investment account in the household.

### Private asset API

Under `/api/workstation/family-office/{familyOfficeId}/private-assets`: `GET` lists assets and valuations, `POST` adds an
asset, `POST {privateAssetId}/valuations` records a value with its document, and
`GET {privateAssetId}/valuations/{valuationId}/document` returns the document after checking it is unchanged.
Repeating a request with the same `valuationId` records once.

### Statement holdings API

The workstation exposes GET and POST on
`/api/workstation/reconciliation/statement-runs/{runId}/holdings`. Reading needs reconciliation
visibility and `ViewTrades` on the account. Accepting also needs a named session and account-scoped
`ManageDirectLending` or administrative authority.

## Reconciliation Triage Sequence

For the new three-source workflow, see [Ledger, OMS and broker comparison](#ledger-oms-and-broker-comparison).

Complete [preflight](preflight-checklist.md) first. Use the signed-in Windows workstation or, for
API inspection, PowerShell 7 from the repository root with the preflight session in terminal 2.
Installed hosts use the supervisor-selected URL. Confirm the operator's company/tenant and the
fund/account, book, period, and provider connection for the affected case; visibility into another
workflow is not authority to change this one. Read permissions and mutation/approval permissions
are checked separately. For exact statement-to-report inputs, use the
[statement reconciliation procedure](statement-reconciliation-report-operations.md).

1. Identify break class and severity from latest operator inbox.
2. Confirm whether the break is:
   - ingest-only,
   - pricing/valuation mismatch,
   - workflow assignment mismatch,
   - provider outage/fallback drift.
3. Apply the fastest safe containment action:
   - pause affected non-verified routes,
   - disable auto-escalation for the queue when required,
   - isolate affected accounts/entities if blast radius is high.
4. Capture evidence:
   - break identifiers,
   - impacted scope and value,
   - root-cause hypothesis and confidence,
   - command history and operator actions.
5. Escalate for approval/reopen only when automated recovery would alter authoritative records.

## Work an open break

**Today** combines queue and inbox signals for the same run and break. Check the observation
time and source details. An open break calls for review. Use the close cockpit for the actual
gate outcome in the selected fund, book and period.

- **Import statement** lets you commit valid CSV rows to intake when the connector can identify
  every failed line and confirm its account. Keep the review ID. Repair the mapping and preview
  the original document again. Previously accepted rows must be identical. The full comparison
  starts after repair. See [quarantine and retry](statement-reconciliation-report-operations.md).
- **Re-run matching** checks the verified canonical rows against the current book and tolerance
  profile. Compare the new match and break counts with the retained result. This preview leaves
  the original match artifact, open cases, journals and close gates unchanged.
- **Match** lists eligible transaction records for the selected statement case. Select both
  sides of a settlement, check the currency, instrument, amount and quantity, and give a
  rationale. All selected cases must still have their reviewed versions. A confirmed group
  records the operator and member allocations. Review the resulting cases for sign-off.
- **Assign** the selected case to an eligible company operator, a team or both. Add a
  rationale and, if needed, an internal handoff comment and a follow-up date in UTC.
  Clearing the date removes the follow-up target. The policy SLA deadline stays unchanged.
  A team is a routing label. Assignment sends no notification and grants no access.
- **Export handoff CSV** includes the open and in-review cases matching the queue filters.
  Choose **My open cases** under **Case status** to restrict it to your own assignments.
  The file includes elapsed hours since detection, the service's SLA age band, both
  deadlines and case identifiers even when those columns are hidden. Blank deadlines mean
  no date was supplied. Check unknown SLA values before promising a deadline.
- **Resolve** shows the account and retained residual. If a correction is needed, prepare a
  linked draft from an eligible case. Review and post it through the journal workflow, then
  reload the case. Verify the debit, credit and projected residual before resolving.
  Resolution alone posts nothing. Ask another operator to sign off.

## Reconcile a period from multiple deliveries

Open **Accounting → Import statement → Period batches**. Choose the authorized account, broker
or custodian, and the exact start and end of the primary book's accounting period. Select
**Load period** to see prior versions, including cancelled and superseded batches. The server
checks company ownership, the active account, its entity and its primary book. To amend an
accepted period, select that batch and choose **Start replacement**. Only one pending delivery
can exist for the same account, institution, external account and period. After close, authorized
operators can inspect retained batches and source rows. To import replacement evidence, first
reopen the period through the accounting close controls.

1. **Create batch** starts a pending import. For each statement, enter its inclusive coverage
   dates, choose a connector and mapping if needed, then **Stage file**. Use the CAMT selector
   for a specific statement in an envelope. Files may arrive out of order. Exact repeated
   deliveries are idempotent. Place files with invalid rows back in the mapping or repair
   workflow. Bank CSV profiles still require their dedicated row approval under **File upload**.
2. **Find imported provider deliveries** reuses a verified, already imported document from the
   selected period. Match the schedule's account, source kind, ledger and tolerance profile.
   A full delivery passing controls without exclusions reuses its existing workflow receipt.
3. **Check period** identifies coverage gaps, mapping changes, duplicate candidates and required
   balances. Use **Inspect source rows** to see the original row number and outcome. The inspector
   pages through the active segments. Historical digests remain under **Review history and
   evidence references**. When replacing an incorrect file, select it under **Delivery action**.
   Replacing or adding a segment clears the working review and retains the earlier assessment.
4. Verify each independent report line. Leave symbol empty for cash. For positions, enter the
   instrument symbol and quantities. Keep each currency separate. The expected close equals
   opening plus gross increases less gross decreases. Enter decreases as positive magnitudes.
   Cash uses signed net cash, including any commission already in the amount. Position market
   values do not enter cash. Enter gross or count controls when independently available. A
   zero-activity period needs a dated closing observation, equal opening and closing, and an
   explicit count of zero. A missing balance or blank file cannot establish zero activity.
5. **Save decisions and recheck** applies controls and reviewer decisions. The screen shows
   up to 100 findings at a time. Resolve them and recheck. When a current batch follows a
   verified prior period, opening balances must agree with that close. If a subsequent revision
   breaks continuity, replace the affected batch and check its opening balances again.
6. **Review publication** shows the account, dates and selected row counts. Confirm **Publish to
   reconciliation** to send the single reviewed population through the statement report workflow.
   An **Accepted** batch identifies a retained run and Operations workflow. Follow its link to
   review reconciliation and close readiness. Journal posting and period lock remain separate
   actions. **Complete** only describes the batch checks. Pending work still blocks close.

### Resolve identity and delivery exceptions

| Observation | Action |
|---|---|
| Same provider ID and same economics | Check the repeat in the source inspector. One row contributes to the selection. |
| Same ID with different economics | Compare both rows before keeping the earlier row or accepting the incoming one. An amendment to an accepted ID requires a reason. |
| Same economics with distinct or weak IDs | Confirm whether both occurred or exclude the incoming duplicate. Keep the source evidence for both. |
| Missing previously accepted event | Include the original plus any reversal. Verify the reversal's reference, currency, quantity, instrument and opposite cash. |
| Missing date range or changed mapping | Obtain the missing segment, or review the changed profile and replace the affected delivery. |
| Another operator saved a newer version | Refresh history and inspect that version before applying further changes. Refreshing discards unsaved form edits. |
| Interrupted publication or lost response | Refresh history. Resume publication against the same retained manifest. The accepted version remains current until its replacement succeeds. |
| Unwanted draft | Cancel it before publication. The audit keeps the source and cancellation. An accepted import requires a replacement. |

### Recover scheduled retrieval

**Scheduled fetch** shows the attempt, retrieval and import separately. Schedule success does
not establish independent balance verification. Use **Period batches** for that check.

- If a provider fails before returning all pages, **Run now** requests the whole bounded window
  again. The supported connectors expose complete documents. A partial cursor cannot establish
  complete coverage. Check provider connectivity and credentials before retrying.
- If retrieval completed but import failed, **Run now** reauthorizes the account and replays
  the verified original document and mapping. If the provider issued a replacement or the
  mapping changed, review the original run, expand **Request a new delivery instead**, enter
  the reason and choose **Release failed delivery**. The next attempt fetches fresh bytes.
  Previously imported deliveries cannot be released.
- A second worker cannot claim the same schedule window while its reservation remains valid.
  After a process crash the reservation expires after 30 minutes. Retry the existing schedule
  with its original configuration. Coverage backfill keeps independent progress.

The batch journal and provider checkpoints use the reconciliation storage setting
`MERIDIAN_RECONCILIATION_CONNECTION_STRING` with `MERIDIAN_RECONCILIATION_SCHEMA`. Without that
setting they use `reconciliation/financial-imports` beneath the workstation data directory.
PostgreSQL installs the additive `002_financial_import_batches.sql` migration. Preserve the
journal, its evidence and the statement workflow store together. Switching persistence
settings does not transfer existing file evidence.

## Import Broker Or Custodian Statements

1. Open `Accounting` -> `Import statement`.
2. For multiple deliveries or independent control totals, use [Period batches](#reconcile-a-period-from-multiple-deliveries). For a single delivery choose the source path.
   - `File upload` for CSV, OFX/QFX, IB Flex XML, ISO 20022 camt.053, BAI2, or connector JSON; or
   - `Scheduled fetch` for a fetch-capable provider connection such as Alpaca or the IB Flex Web
     Service.
3. Review the detected canonical columns, per-column confidence, position/transaction/cash/fee/
   dividend record counts, sample rows, mapping-profile suggestion, and format-drift warnings. For
   brokerage sources, also review the provider account margin snapshot, activity subtype summary,
   paging-completeness posture, and retained option, tax-lot, and borrow counts.
   A saved fetch schedule covers one ledger period and fetches that period again at each cadence. Set
   **Move to the next period automatically** (`rollForward`) to follow the ledger: once the schedule
   has fetched its period successfully at least three days after the period ended, the next due run
   moves to the period that starts the following day. If the period is closed before that settled fetch,
   the schedule also moves on. It passes over any following periods that are already closed, one after
   another, to the first open one, but never across a gap in the calendar. It also stops when more than
   one period starts on the next day, open or closed, for example a month and a quarter. Its last result
   then says **Waiting** and gives that day; correct the ledger periods, or edit the schedule's period.
   Its last result keeps naming every period that closed without a settled fetch, also after later moves.
   Review their statement coverage; the schedule does not fetch them again. A period's warning ends when a
   coverage backfill of it succeeds at least three days after it ended. Saving the schedule ends all of
   them. At most the latest 12 periods are named and earlier ones are counted.
   Importing a statement file by hand does not end a warning, even when the period's coverage is then
   complete. To clear it, first review the coverage of every period the result names, because saving clears
   them all. Then choose **Edit** on the schedule and **Save fetch schedule**; you do not need to change
   anything. The save is refused while the schedule's own period is closed. If the result says **Waiting**
   on a closed period, save after the schedule has moved to an open one.
   While no open period follows, a schedule on an open period stays there and keeps
   fetching it. A schedule on a closed period fetches nothing: its last result says **Waiting** and names
   the closed periods, and it looks again at each cadence.
   A source declared with a rolling schedule stays bound to it for the periods it has left, so their
   coverage and accepted exceptions do not change when it moves or when you later turn the automatic move
   off. A coverage backfill fetches the coverage period and does not count as a fetch of the schedule's
   current period. A refused backfill says why, for example that the period is closed and must be reopened
   first.
4. For a new CSV or OFX layout, clone or create a declarative mapping profile, edit its field aliases
   and activity codes, save it, and confirm that live preview is ready before commit. This does not
   require a Meridian release.
5. For file import, select an authorized fund account and enter the institution, external account and statement
   period, then commit. For remote import, enter the same account scope, classify the statement as
   `Broker` or `Custodian`, preview the provider data, then save a cadence or select `Run now` on an
   existing schedule. Legacy schedules without this field remain classified as broker imports.
6. Open the returned Evidence Vault route to inspect retained source/canonical proof and open the
   returned reconciliation route for break or case review.

BAI2 statements in BYR, the retired Belarusian ruble, used to import at one hundredth of their value.
They now import in whole rubles. Statements imported before the correction keep their saved amounts,
so treat their breaks and cases as based on amounts that are 100 times too small. Importing one of
those files again does not replace the earlier import:

- For a bank account whose statement was published to bank records, the import is refused with "This
  statement revision conflicts with retained evidence. Verify the bank revision." The bank's file is
  not at fault. The published lines stay at the old amounts, and BAI2 has no way to supply a revision.
- Otherwise, importing from the browser creates a second run, because duplicate detection includes the
  converted amounts. Check for the earlier run first.
- An API import sent without a `reviewId` can return the earlier run, with the old amounts.

Do not retry a BYR delivery that was still unpublished when the correction was installed. Retry uses
the saved amounts, not the file. Preview and import the file again instead.

When a file is scoped to an external account, use the same account for preview, validation and
import. Meridian checks the account on canonical rows and account snapshots, and checks any explicit
account on tax lots and borrow positions. If an account conflicts, verify the selected account and
the institution's export before retrying. A file containing only supplemental evidence has no
canonical rows to reconcile. A remote fetch carries the requested external account into validation.
If the connector returns a different account, check the connection and account selection before retrying.

To check a local statement before import, run Meridian with
`--statement-validate --statement-broker <institution> --statement-source-path <file> --statement-external-account-id <account>`.
A successful validation checks the document. Import still requires the appropriate account scope.

OFX/QFX import blocks invalid UTF-8 bytes and unsupported or ambiguous encoding declarations
before producing statement rows. If blocked, obtain a UTF-8 export from the institution; Meridian
does not convert legacy non-ASCII encodings automatically. ASCII-only OFX 1.x exports declaring
`USASCII` and `1252` remain supported.

### Review a scheduled file or a REST delivery

Open **Accounting → Reconciliation → Import statement → File upload**. In **Statement inbox**,
choose the account and check the last pickup, its owner and any missing or changed files.
Select **Review**, enter the reporting period that covers every row and verify the account,
dates, currency, signs and totals before you commit. Meridian binds the original bytes and
account to that review. A pickup or REST handoff alone creates no run, portfolio change or
journal. You need access to the active account and its company. Bank accounts also require
the bank statement publication service.

After a commit, **Open receipt** shows the run, evidence and any breaks. If the browser lost a response, refresh
the inbox first. Use **Recover submission** to restore the original period and decisions.
Verify them again before confirming the retry.
A second period or excluding part of a retained delivery is refused. Ask for a revision if a
source row needs correction. Keep earlier runs and their evidence. For publication or
accounting conflicts follow the [statement recovery guide](statement-reconciliation-report-operations.md).

#### REST statements and positions

In provider integration settings, select a source run and check the destination before
handing it off. **Delivery results** lists the operator, source run, approval and reviewed
rows. Ordinary positions are read-only observations. A bond still needs the separate bond
import. Historical approvals without a named destination cannot prove consumption.
An unsupported kind or an incomplete cash statement cannot be handed off.

Use **Booked bank statement** for a complete, single-account REST run. Set the HTTPS
origin in the manifest's `auth.metadata.baseUrl` and configure a [scoped bearer token](provider-credentials.md#signing-in-to-a-custom-rest-source)
for the same tenant and origin. Activate the connection and mapping through normal approval.
Choose **Run due sync** to read the current statement under that version. The template is
eligible once a day and expects the whole statement, with no rows from earlier statements. Its example endpoint
is `GET /v1/statement` and its array is `transactions`. Each row must supply the account code,
Meridian account ID, institution, unique transaction ID, type, booked or posted status,
posting date, statement date, signed amount, currency and description. Use the account's base
currency and one statement date. No inferred currency, partial pages, pending items or
quarantined rows qualify. Deposits are positive, withdrawals and fees negative. Transfers
and interest retain their signed amount.

```json
{
  "transactions": [{
    "account_id": "OPERATING",
    "meridian_account_id": "764b85f7-df40-42a7-860d-00bd7dbdca8e",
    "institution": "Example Bank",
    "transaction_id": "D502",
    "type": "deposit",
    "status": "posted",
    "posting_date": "2026-06-29",
    "statement_date": "2026-06-30",
    "signed_amount": "25.00",
    "currency": "USD",
    "description": "June deposit"
  }]
}
```

After approval, choose **Open bank statement review** to open the exact account and delivery.

#### Configure file pickup on the host

File pickup starts disabled. Configure a dedicated, read-only drop directory for each feed.
Use the registered account code as `ExternalAccountId`. Verify the company owns the fund
and name the responsible operator. For example, the following host configuration checks a
local directory every 30 minutes and expects one named file per UTC day.

```json
{
  "StatementPickup": {
    "daily-bank": {
      "Enabled": true,
      "Owner": "treasury-operations",
      "TenantId": "example",
      "CompanyId": "sample-fund",
      "AccountId": "764b85f7-df40-42a7-860d-00bd7dbdca8e",
      "ExternalAccountId": "OPERATING",
      "Institution": "Example Bank",
      "Kind": "Local",
      "Location": "/srv/bank/drop",
      "ExpectedName": "closing-{yyyyMMdd}",
      "IntervalMinutes": 30
    }
  }
}
```

For SFTP, use a build with SFTP enabled. Set `Kind` to `Sftp`, `Location` to a URI such as
`sftp://files.example.com/incoming`, `Username` to the reader, `SecretRef` to an environment
variable reference such as `env:MERIDIAN_PICKUP_PASSWORD` and `HostKeySha256Fingerprint`
to the independently verified host key fingerprint. Never put credentials in a URL. Restart
the host after configuration changes. Check host logs if ownership cannot be established.

Use the bank CSV profile for cash and the canonical CSV profile for custody positions.
Include the account code and currency on every row. For example, a custody file can contain

```csv
account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency
CUSTODY01,TEST,4,15,0,position,2026-06-30,USD
```

Have the sender write to a temporary file and only publish the completed bytes. Name the
file `<label>.<lowercase SHA-256 of the file>.csv`. On the sending host, run

```bash
digest=$(sha256sum closing.part | cut -d' ' -f1)
mv -- closing.part "closing-$(date -u +%Y%m%d).$digest.csv"
```

Omit `ExpectedName` to accept any completed label. Identical content appears once per
account. A different digest for a used label is flagged. Use a new label for a revision,
updating the expected name if necessary. A checksum verifies completeness, so still secure
the directory and verify the sender. Meridian never moves or deletes source files.
Archive them at the source after review to limit subsequent reads. Retained files, status
and receipts live under the workstation data directory in `statement-inbox`. Apply the
same restricted access, backup and retention rules as for uploaded statements.

### Compare a bank's booked and available cash at close

Run this locally before importing a file. Console output includes financial amounts. Keep it
private. Supply the expected external account ID when you need validation against a known account.

```sh
Meridian --statement-validate --statement-compare-cash --statement-source-path ./bank.bai
```

For a multi-period camt.053 file, follow the selection procedure below and add
`--statement-selector` with the returned value. The source SHA-256 and selector identify the
delivery and statement. Save the original securely to repeat the check. No run, account link,
journal or cash movement is created. Only use local source path, broker label, connector ID,
external account ID and selector options with this check. The dates come from the file.

- A successful comparison shows the statement date, currency, booked and available amounts
  and **booked minus available**. For example, a booked 100.00 and available 75.25 produce
  24.75. A negative difference is possible. Ask the bank what explains it before attributing
  it to restrictions, float, credit or fees. Neither figure establishes current spending authority.
- The source must pass normal validation. BAI2 compares ledger status 015 with available
  status 045 in one account section, using the currency's minor units. Split continuations
  are unsupported. ISO 20022 camt.053 compares one unqualified ClosingBooked (CLBD) with
  one ClosingAvailable (CLAV) on the same calendar date in the same currency. The comparison
  requires plain signed-direction codes, date-only balances and at most 28 amount digits.
  Timestamp cutoffs, credit-line qualifiers and conflicting metadata need manual review.
- A valid import can still lack a comparable pair. The check returns a failure exit code with
  a reason, showing a missing figure as `unknown` where one side is usable. Read `valid`
  as file validation only. An available-only camt.053 file with no canonical entries still
  fails file validation. Request a complete statement or correct the selection and rerun.
  Plain validation and import keep their existing row counts and balance selection.

### Selecting one statement from a camt.053 delivery

Split mixed-account files by account at the source. For a delivery containing multiple statements
for one account, set that external account before previewing. Choose a statement from the returned
list, confirm its reporting period, and preview again before
committing. Each selection reconciles separately. Use the original delivery for retries.

From the CLI, run `--statement-validate --statement-broker custodian` with
`--statement-source-path` and `--statement-external-account-id`. A delivery requiring selection
returns a validation failure and prints a JSON object on each `statement-choice=` line. Pass the
chosen object's `Selector` value to `--statement-selector` and validate again. To import, use
`--statement-import` with the same file, selector and account, the target
`--statement-fund-account-id`, and `--statement-source-institution`. The CLI uses period bounds declared on the
selected statement. Supply missing bounds with `--statement-period-start` or `--statement-period-end` in YYYY-MM-DD format.
Explicit dates must agree with source dates where present. Multipart preview and commit requests
carry the chosen selector in `statementSelector`.

From the repository root, this Bash example uses the synthetic BANK-EUR delivery, an isolated
data directory and `jq`. Discovery reports January and February. The selected February statement
contains a EUR 1,085 closing balance and a EUR 40 debit.

```bash
camt_demo=$(mktemp -d)
camt_file="$PWD/tests/Meridian.Tests/TestData/Golden/statement-connectors/camt053-two-periods.xml"
printf '{"DataRoot":"%s/data"}\n' "$camt_demo" > "$camt_demo/config.json"
camt_cli=(dotnet run -c Release --project src/Meridian -- --config "$camt_demo/config.json"
          --statement-broker custodian --statement-source-path "$camt_file"
          --statement-source-institution "Synthetic Bank" --statement-external-account-id BANK-EUR)

# Discovery leaves the delivery pending selection.
"${camt_cli[@]}" --statement-validate > "$camt_demo/inventory.txt"
camt_selector=$(sed -n 's/^statement-choice=//p' "$camt_demo/inventory.txt" |
                jq -er 'select(.StatementId == "February") | .Selector')
"${camt_cli[@]}" --statement-validate --statement-selector "$camt_selector" &&
  "${camt_cli[@]}" --statement-import --statement-selector "$camt_selector" --statement-fund-account-id FUND
```

Selected validation reports `valid=True; rows=2`. Import prints the reconciliation run ID.
Repeating the import with the same file, selection and scope returns that run ID.

The canonical CSV retains `relatedTransactionId` for a receipt reversal's original provider payment.
Optional receipt evidence extends the existing ordered column suffix after `marketValue` and
`accruedInterest`: `securityId`, `receiptAllocations`, `obligationKey`, `projectedCashFlowId`.
Earlier column prefixes remain accepted; absent metadata leaves existing retained row hashes
unchanged. Supply either a single `obligationKey`, a single `projectedCashFlowId`, or a JSON
`receiptAllocations` array such as `[{"obligationKey":"receipt-key","amount":40}]` in a CSV-quoted
field. Each array leg requires exactly one of those identities and a positive amount; the legs
must total the absolute payment amount, including for reversals. Duplicate identities, malformed
IDs, conflicting allocation forms, and nonconserving amounts are refused during import. These
fields retain source attribution; the receipt queue still verifies the canonical security,
accepted obligation, currency, and original receipt before counting money.

In Casework, use **Previous case** and **Next case** or press **K** and **J** to traverse the filtered
queue. Press **Escape** to return to the queue. Use **Compare with an earlier retained case** when
the lineage includes an earlier observation. The copied case link carries the selected comparison.
The case rail holds the decision preview, affected outputs and retained activity. If the case changes
during review, reload it and open a fresh preview. If a request ends before confirmation, use
**Check outcome** with the retained command ID or **Check batch outcome** for a batch receipt.

Statement ingress is bounded, and a breach is refused rather than truncated — no partially imported
statement is ever committed. A refusal surfaces as a blocking issue on preview and validate, and as a
failed commit, carrying one of `STATEMENT_DOCUMENT_TOO_LARGE` (over 20 MiB),
`STATEMENT_TOO_MANY_RECORDS` (over 250,000 retained rows, counting the retained margin, activity,
tax-lot, and borrow evidence alongside canonical rows), `STATEMENT_LINE_TOO_LONG`,
`STATEMENT_TOO_MANY_LINES`, `STATEMENT_NESTING_TOO_DEEP`, `STATEMENT_SUBTREE_TOO_LARGE`,
`STATEMENT_TOO_MANY_NODES`, or `STATEMENT_TOO_MANY_DIAGNOSTICS` (over 25,000 retained parse issues —
a file failing that many rows is malformed at a scale no operator can reconcile row by row, so correct
the export or the mapping profile rather than reviewing the diagnostics). An IB Flex import reports
the same retained-row ceiling as
`ROW_LIMIT_EXCEEDED`. A refusal can reflect a large legitimate export or malformed input; verify
the source and row counts with the institution. Split a legitimate export only when each segment
can be imported under a valid, separately governed accounting scope. The statement-to-report
workflow requires exact ledger-period dates, so an arbitrary shorter window is not a substitute.
Otherwise repair the export/mapping or ask the deployment owner to assess the bound. Raising a
bound is a deployment change, not an operator
setting: it is a single registration documented in `src/Meridian.FinancialOperations/README.md`, and
it should be raised only for the bound that actually refused, with the reason recorded.

Scheduled-fetch credentials remain in the existing provider credential vault. The statement screen
never asks for, displays, or persists API keys. A transient fetch failure advances the schedule
watermark, so the next automatic retry respects the configured cadence; the schedule row shows a
stable failure type without exposing upstream exception text.

Alpaca activity fetches continue until the provider cursor is complete and fail closed when a page
token is missing or repeated. IB Flex fetches submit the configured query, poll its documented v3
retrieve URL with a bounded retry window, and retain the returned XML before mapping. Configure the
IB Flex `Token` and `QueryId` under provider id `ib-flex`; do not place either value in a schedule,
mapping profile, or uploaded file.

## Review And Certify Margin Evidence

1. Open `Accounting` -> `Margin control` after importing or fetching each account statement.
2. Confirm every expected provider, prime broker, and account is present. Missing accounts are a
   completeness issue, not a zero balance.
3. Compare provider-reported maintenance margin, excess liquidity, buying power, and restriction
   flags with the clearly labelled Meridian shadow estimate. The provider values are authoritative;
   the shadow is an operator diagnostic and must not drive liquidation or accounting entries.
4. Inspect activity-cursor alerts, short/borrow evidence, option lifecycle counts, tax-lot counts,
   and position-level shadow contributions before clearing a variance.
5. Treat intraday snapshots as provisional. Each account states whether the server would accept an
   end-of-day certification now. When it would not, the account shows **Not ready to certify** with
   the blocking prerequisite and the next step; the certify form appears only for a ready snapshot.
   The server checks, in order: already certified, intraday snapshot, stale evidence, incomplete
   provider activity, then a critical provider condition (a margin deficit or an account or trading
   block). The certification command applies the same rule, so it refuses (409) for the reason the
   account already showed. Certification is durable, permission checked, actor attributed, and
   scoped to the exact provider/account/as-of snapshot. A certified snapshot is not re-certified:
   the original certifier, time and note are kept. Margin Control treats evidence older than 72
   hours, or materially future-dated evidence, as stale and requires a fresh fetch before
   certification. The summary shows **EOD certification candidates** (snapshots awaiting
   certification) beside **Ready to certify** (those the server would accept now). A count reads
   **Not available** until the snapshots have been read; **0** means none were found.
6. The Windows desktop workstation has the same review and certification under
   `Accounting` -> `Fund Ops` -> `Margin control`, over the same routes and readiness. Its account
   detail shows the provider-reported securities borrow; the **Financing costs** tab reads the same
   provider charges by account and currency; the **Stress (hypothetical)** tab runs one scenario
   against the retained snapshots and never retains it. Multi-scenario stress, stress proposals and
   retaining or verifying runs are browser-only.

### Securities borrow on each account

Each account card shows a **Securities borrow (provider reported)** panel whenever the account
has a short position or the evidence has a borrow row. Every figure comes from the broker's borrow
section. Meridian estimates nothing in this panel and posts nothing to the ledger.

- **Daily borrow cost** and **Borrow collateral** are totals of the broker's figures. If any row is
  missing the figure, the panel shows `Not fully reported`. If the rows use different currencies,
  it shows `Mixed currencies (not totalled)`. An unreported cost is never shown as zero.
- **Shorts without borrow** lists each short symbol that has no matching borrow row.
- The panel flags recalled and unavailable borrows. `Recall due` means the broker reports the
  borrow as recalled, or its recall date is on or before the snapshot date. `Recall scheduled`
  means the recall date falls within the next 5 calendar days. `Unavailable` covers both
  `Unavailable` and `LocateRequired`.

The panel raises these alerts:

| Code | Severity | Meaning |
| --- | --- | --- |
| `BORROW_RECALLED` | Critical | The borrow is recalled or its recall date has passed. |
| `BORROW_RECALL_SCHEDULED` | Warning | The recall date falls within 5 calendar days. |
| `BORROW_UNAVAILABLE` | Warning | The borrow is unavailable or still needs a locate. |
| `SHORT_WITHOUT_BORROW` | Warning | The broker reports borrows, but none for this short. |
| `BORROW_NOT_REPORTED` | Info | The evidence has no borrow section, so the short is unverified. |
| `BORROW_COST_INCOMPLETE` | Info | Some rows report no cost, or rows use different currencies. |

A due recall raises a `Normal` account to `Warning`. It does not make the account `Critical`,
because only the broker's own margin figures do that, so an account with a due recall can still
be certified. Meridian never buys in or covers automatically. Confirm the borrow with the broker.

## Compare Financing Costs Across Accounts

The Margin Control Center (`/accounting/margin-control`) ends with **Financing costs by account**.
It reads the same retained statement evidence as the margin view and shows what each broker
reported charging: margin interest, stock borrow fees, credit interest and borrow rebates.

1. Import or schedule statements that include the account section and the interest and borrow-fee
   sections (Alpaca activity, or IB Flex `InterestDetails`, `InterestAccruals`, `BorrowFeeDetails`).
2. Optionally set **From** and **To** (both inclusive, by the UTC date of the event) and choose
   **Apply dates**. With no dates the panel shows every retained event.
3. Read **Charged net** per account and currency. Amounts keep the provider's sign (negative is
   cash out) and the provider's currency. Currencies are never added together.
4. Reconcile each account's charged amounts to the financing expense posted in the ledger. The
   panel posts nothing and does not create a break.

How to read it:

- **Not reported is not zero.** An empty amount means the provider reported no event of that kind.
  **Margin loan (latest)** is the balance on the most recent statement, not an average for the
  period, and the panel computes no interest rate from it.
- **Accrued, not charged** holds interest the provider reported as an accrual. It is kept out of
  **Charged net**, because the later charge for the same interest would count it twice.
- **Basis not stated** holds interest from statements imported before the source section was
  recorded. Re-import the statement to classify it.
- **Repeated events counted once.** Overlapping statement periods repeat events; each provider
  event id is counted once, from the most recently retained statement.
- **Activity-only statements count.** A scheduled fetch that pulls activity without an account
  section is attributed to the one account its rows name. If no retained statement carries that
  account's balances, the charges still show and the margin loan reads as not reported.
- **Events not tied to an account** come from a multi-account delivery whose event names no
  account, or names one with no account section in the same file. They are counted and excluded.

### Borrow fee check

Below the borrow positions, **Borrow fee check** compares two broker figures for each borrowed
symbol: the daily cost stated on the latest statement, and the borrow fee charged on the latest
fee date for that symbol within the selected dates. Fees from several rows on the same date are
added together. Earlier dates are never added, because the position may have been a different
size then. Meridian posts nothing and does not create a break.

| Check | Meaning |
| --- | --- |
| `Matched` | The latest daily fee is within 5% of the stated cost (at least 0.01). |
| `Differs` | It is not. Ask the broker about the rate, the quantity or a missed charge. |
| `No fee charged` | A borrow with a stated cost had no charged fee in the dates. Widen the dates, or check activity paging. |
| `Fee without borrow` | A fee was charged for a symbol with no borrow on the latest statement, often a short that has since closed. |
| `Cost not reported` | The borrow states no daily cost, so there is nothing to compare; it is not compared as zero. |
| `Dates too far apart` | The latest fee date is more than 5 days from the borrow statement date, so they describe different positions. |

Only charged fees count. Accrued borrow lines and fees in another currency never match a borrow.

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/financing-costs?from=2026-07-01&to=2026-07-31" -WebSession $operatorSession
```

Expected result: one entry per provider and account the caller's tenant owns, each with one row
per reported currency. A date that is not `yyyy-MM-dd`, or a start after the end, returns `400`.
Evidence imported for a fund account the caller does not own is never returned.

## Stress Margin Accounts Under Hypothetical Scenarios

The Margin Control Center ends with **Stress scenarios (hypothetical)**. It applies price and
financing shocks to the same latest retained account snapshots the screen shows and reports the
modeled outcome per account. Every figure is a Meridian model estimate: it is not a balance, not
a broker requirement and not a liquidation level, and nothing in the panel places orders, moves
cash or collateral, changes borrowing, posts to the ledger or certifies a snapshot.

1. Define one to eight scenarios: a name, a uniform price change in percent (`-20` is a 20% fall),
   optional `SYMBOL=change` overrides, an optional long maintenance rate, optional base and
   stressed annual financing rates, a horizon in days and an Actual/360 or Actual/365 basis.
2. Choose **Run scenarios**. All scenarios run against one identical set of baselines, so they
   compare. Tick **Retain this run** to keep the run, its baselines, assumptions, model identity
   and results.
3. Read each account row: modeled equity and change, modeled headroom (equity less modeled
   maintenance), whether it falls below modeled maintenance, extra financing over the horizon, the
   uniform price move at which modeled headroom reaches zero, and the break-even financing rate.
   Select an account for position-level effects and warnings.
4. Read **Modeled cure to zero headroom** where a scenario leaves the account short: the
   hypothetical cash deposit, or the pro-rata sale of every revalued long, at which that
   scenario's headroom is exactly zero (after horizon financing when the loan and stressed rate
   are known, otherwise before it).
5. Optionally add up to four **Proposals (hypothetical)** before running: a named set of cash
   deposits, withdrawals, percentage reductions or signed additions for one account. Each runs
   under every scenario on a copy of the same baseline and is shown beside the current outcome:
   headroom after financing, change, modeled breach before → after, financing cost change and the
   change in the uniform move to zero headroom.
6. **Verify** a retained run to recompute it from its own retained baselines with the current
   model, and to see whether each account's evidence has changed since.

How to read it:

- **Equity starts from the provider's reported equity.** Only revalued positions move it. Cash and
  the margin loan stay as reported; an asset loss never reduces what is owed.
- **Coverage.** Options (OCC symbols), positions reported in another currency and positions with
  no reported market value are listed but not revalued; the account reads **Partial**. A position
  with no reported value leaves modeled maintenance and headroom unavailable rather than zero.
- **Maintenance is modeled.** Defaults are Reg T 25% long and 130% short, portfolio margin 12%,
  cash accounts 0%; a scenario may override the long rate. Provider maintenance stays the
  authoritative figure above the panel.
- **The reverse-stress move is exact only within the linear model.** It assumes every revalued
  position moves by the same percentage and ignores symbol overrides.
- **Totals stay within one currency.** Accounts reporting in different currencies are never added.
- **Cures and proposals are hypothetical (model v3).** Trades are assumed at reported value with
  no costs, taxes or slippage. Deposits and long-sale proceeds repay the margin loan first;
  withdrawals and purchases use positive reported cash first and assume the rest is borrowed,
  which Meridian does not confirm (a cash account or an account with no reported loan refuses
  it). Short-sale proceeds stay as cash. The proposal's baseline clears the provider's
  maintenance and excess liquidity because they describe the reported account. A cure status of
  `ExceedsLongHoldings` means selling every long is not enough; `ReductionDoesNotHelp` means the
  scenario makes longs add headroom; `PrecisionUnrepresentable` means a sale cures only at exactly
  the point the loan is repaid, which no six-decimal percentage reaches (a deposit still works).
  Neither figure is a broker cure requirement or a
  recommendation, and no proposal becomes an order, transfer or borrowing.
- **Older runs keep their figures.** Runs retained by model v1 or v2 have no cure figures and are
  not enriched; verification compares only the figures they produced.
- **A retained run is never rewritten.** A later run against changed evidence is a new run;
  verification reports `Reproduced`, `NotReproduced`, `ModelVersionChanged` or
  `RetainedBaselineAltered`, and each account's evidence as `Unchanged`, `Changed` or
  `NotAvailable`.

```powershell
$body = @{ retain = $true; scenarios = @(@{ name = "Equity -20%"; equityPriceChangePercent = -20; horizonDays = 30; dayCountBasis = 360 }) } | ConvertTo-Json -Depth 5
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/margin-control/stress-runs" -Method Post -ContentType "application/json" -Body $body -WebSession $operatorSession
```

A proposal is added to the same body, for example
`proposals = @(@{ name = "Deposit 10k"; providerId = "ib-flex"; accountId = "U1"; adjustments = @(@{ kind = "CashDeposit"; amount = 10000 }) })`.
Adjustment kinds are `CashDeposit` and `CashWithdrawal` (positive `amount`), `ReducePosition`
(`symbol`, `reducePercent` above 0 and at most 100) and `AddPosition` (`symbol`, signed `amount`).

Expected result: one result per scenario and visible account. Invalid assumptions (a fall of 100%
or more, an unknown day-count basis, duplicate scenario or proposal names, a proposal for an
account outside the run, or an adjustment to a symbol the model does not revalue) return `400`; an account the caller
cannot see returns `404`. Retained runs are listed at `GET .../stress-runs`, read at
`GET .../stress-runs/{runId}` and re-verified at `POST .../stress-runs/{runId}/verify`, and a run
is shown only to callers who may see every account it was built from.

## Trace Transfers Between A Fund's Own Accounts

The Cash Ladder (`/portfolio/cash-ladder`) ends with **Cash in transit between accounts**. It pairs
the outflow one institution reported with the inflow another reported, for transfers between
accounts of the same fund: a bank wire to a broker, a broker withdrawal to the bank, or a journal
between two brokers.

Use it at a period end. A wire sent on the last day and credited on the first day of the next
period is in neither account's closing balance, so adding the balances understates the fund's cash
by that amount.

1. Sync the brokerage accounts, or import their activity statements (Alpaca activity or IB Flex).
   Broker deposits, withdrawals, cash transfers, ACATS cash and cash journals are the movements the
   trace starts from. A broker event retained by both a sync and a statement is counted once.
2. Keep bank lines current for the bank accounts (bank feed, Plaid sync, upload or a bank statement
   import).
3. Set **As of** to the period end and choose **Apply date**. With no date the position is stated
   at today.
4. Read **In transit** per currency. Then work the rows that are not **Both sides reported**
   against the source statements.

### Verify the bank evidence

Before relying on a transfer, check **Statement lines**, **Feed lines** and **Excluded lines**
in the account table. Those counts cover the booking window, including the matching days on
either side, before movement deduplication and filtering for amount and currency. Excluded
lines come from superseded revisions and feed transactions covered by a statement. Enable
the **Evidence** column on the transfer table to identify the bank batch and, for a complete
statement, its date and revision. A feed delivery date does not establish a closing balance.

For example, if the bank corrects a 250,000 USD wire to 249,975 USD, a broker deposit of
250,000 USD no longer pairs with the old debit. Check both institutions' records. Do not
assume the difference is a fee. The trace uses the latest retained evidence even when a
correction changes the booking date or arrives after period end.

**Conflicting bank statements** identifies competing batches at the highest revision that
could affect the window. Meridian withholds the whole affected fund because removing just
one potential counterparty could make an ambiguous transfer look certain. Other funds
remain visible. Compare the listed batches with the bank, obtain a verified replacement
with a higher revision for the same statement date, and reload. Repeat if another conflict
appears. The API returns the latest blocking date per affected account in `bankConflicts`.
Case requests repeat the check and refuse keys absent from the new trace. Existing cases
stay in the queue for review.

### Interpret the result

- **In transit** is confirmed by both institutions: out of one account on or before the date, into
  the other after it. **Received before sent** is the reverse; adding balances counts it twice.
- **Sent / Received, other side not seen** are one-sided observations. They are not added to
  **In transit**. The other side may be an investor, a vendor or an account Meridian does not
  observe.
- **Waiting for the other statement** means another account of the fund has no evidence yet for
  the days in which the other side could appear. Import that account's next statement and reload.
- **Several possible matches** means more than one movement fits and nothing was paired. That
  includes a sending account with two debits of the same amount when only one credit arrived: the
  bank does not say which debit was the transfer. Compare references on the source statements.
- **Other side not in these accounts** also names accounts that could not be checked because they
  have no cash evidence, or none in the last 60 days.
- **What pairs.** Same fund, same currency, exactly equal amount, booking dates within the window
  (5 days unless `windowDays` is given), and at least one side typed as a transfer by its
  institution. Two bank lines never pair with each other, because a bank does not say which lines
  are transfers to the holder's own accounts. A transfer credited net of a wire fee does not pair;
  it shows as two one-sided rows.
- **No currency stated** movements are counted and left out. They are never assumed to be in the
  account's currency.
- **Nothing is posted.** A pairing is evidence for review. It creates no journal, no break and no
  reconciliation decision. The trace uses everything retained today, including statements that
  arrived after the as-of date.

- **Live sync types.** A synced broker row is a transfer only when its type is a cash deposit,
  withdrawal, transfer, ACATS cash or cash journal (Alpaca codes `CSD`, `CSW`, `TRANS`, `ACATC`,
  `JNL`, `JNLC`). Interest, dividends, fees and any row naming a security are never transfers.

To work a transfer that is not **Both sides reported**, choose **Raise case** on its row. That adds
it to the reconciliation queue, where it is assigned, reviewed and resolved like any other case:

| Row status | Case category |
|---|---|
| In transit, Received before sent | Timing mismatch, for the as-of date shown |
| Several possible matches | Partial match |
| Waiting for the other statement | Missing external statement coverage |
| Other side not in these accounts | Missing cash coverage |

Raising a case posts and adjusts nothing. Choosing **Raise case** again for the same transfer finds
the existing case. An in-transit case belongs to its as-of date; the same wire viewed at an earlier
period end is a separate case. The case records who raised it and the matching window used.

These cases name external accounts, not a ledger book or accounting period, so the queue's
closed-period lock does not apply to them. A case is not withdrawn automatically if the transfer
later completes; resolve it in the queue.

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/cash-transfers?asOf=2026-06-30&windowDays=5" -WebSession $operatorSession
```

Expected result: one row per traced transfer, one position per fund and currency, and one coverage
row per account the caller's tenant owns. `asOf` must be `yyyy-MM-dd`, `windowDays` 1 to 30 and
`lookbackDays` 1 to 366 (default 60); anything else returns `400`. Accounts and evidence of a fund
the caller does not own are never read or returned.

## Servicer Statements: Imported Once, Applied Once

A statement row can identify a loan by its Security Master `securityId`. When several contracts share that ID, supply another matching loan reference. An unknown security ID, conflicting references, or a malformed or repeated CSV identifier column blocks the import. For a raw JSON statement, supply each loan or security ID property only once per row, including case variants. Correct the source row and preview the batch again.

### Configure the collection source

Set `MERIDIAN_DIRECT_LENDING_SERVICER_SOURCES` on the host to a JSON array. Replace all example
values with approved assignments. Restart the host after changes.

```json
[
  {
    "tenantId": "tenant-example",
    "entityId": "company-example",
    "sourceBindingId": "northwind",
    "sourceAccountId": "collections-001",
    "fundAccountId": "fund-direct-lending",
    "cashAccountId": "cash-operating",
    "loanIds": ["85d3d906-5a20-4d40-90dd-7ad8b7b33190"],
    "ledgerBookId": null,
    "stableEventIds": true,
    "authorizedActors": ["statement-loader", "loan-operator"],
    "trustedSubmitters": ["statement-loader"]
  }
]
```

- Match the authenticated tenant and company, the Direct Lending posting book (use `null` only
  for a host without a pinned book), the permitted facilities and the receiving accounts.
  Operators need Direct Lending view or management permission to read evidence. Mutations
  require a signed-in operator with `ManageDirectLending` and the appropriate fund scope.
- Preserve the source binding and original collection account across renames, target changes
  and mapping updates. Coordinate any scope migration before accepting new files. Changing a
  display name has no effect on payment identity.
- Set `stableEventIds` to `true` only when the provider guarantees a unique event ID, reused on
  retries, with reliable correction links. Limit `trustedSubmitters` to authorized actors who can
  attest to that provenance. For overlapping feeds or unverifiable identifiers set
  `stableEventIds` to `false`. Manual submissions outside the trusted list require review even
  when they include an ID. An unconfigured host cannot admit remittances via HTTP.

### Preview, import and review

Use `/api/loans/servicer-statements` as the base for these routes.

1. POST `/preview` with the source selectors `sourceBindingId` and `sourceAccountId`, plus
   either `rawPayload` or structured `rows`. Both selectors can be omitted when exactly one
   profile is authorized. Keep `sourceEventId` and optional `sourceRevision` as supplied. For
   a replacement ID, supply the previous ID in `correctsSourceEventId`. A row ID locates a
   row within the delivery. A servicer loan number helps locate the facility.
2. Inspect all validation issues and the suggested action for each row. Two equal payments
   on different facilities can both proceed with independent verified event IDs. A different
   loan on the same event requires investigation. Upload positions separately. Mixed files
   are blocked, including a remittance carrying position balances. A payment split across
   principal, interest, fees and penalties can still use `ApplyMixedPayment`. The lower-level
   `POST /api/servicer-reports` accepts positions only.
3. POST `/import`. A `201` returns the accepted batch. A `400` includes invalid submissions
   and proven duplicates. A `403` requires checking source and target permissions. On `409`,
   refresh the current evidence before taking further action. A held correction suspends
   application of the earlier version. Preserve each returned review ID.
4. GET `/reviews` for open cases. GET `/reviews/{reviewId}` to compare the proposed and prior
   evidence. POST to the individual case route with `decision`, the current `expectedVersion`,
   an independent `evidence` reference and a rationale in `note`. Use `LinkExisting` with
   `linkOwnerId` for a verified match,
   or `ConfirmDistinct` with a unique receipt for a separate payment. For an unapplied
   correction, use `AcceptReplacement` or `RejectCorrection` as supported by the evidence.
   Accepting a replacement requires a trusted submitter for a verified source.
   Review records a decision without posting. Escalate a correction to an applied payment
   for separately authorized reversal and rebooking.
5. GET `/{batchId}` for current eligibility. POST `/{batchId}/apply` with selected ready
   `rowIds` and the rationale. Check individual results and applied counts, including after
   partial success. Keep the original evidence and command references for reconciliation.

### Resolve unknown outcomes and incorrect mappings

When an attempt has no confirmed outcome, stop retries. Check the exact command and the
authoritative servicing receipt. A timeout or a loan balance alone cannot resolve the attempt.
POST `/{batchId}/rows/{rowId}/apply-outcome` with `attemptId`, `expectedVersion`, `wasApplied`,
`evidence` and `note`. Record a negative outcome only after establishing that the attempt
cannot commit. Refresh on a conflict. If the evidence is inconclusive, leave the hold in place.
Recording the outcome sends no new payment. For a proven non-commit, select the specific
row for retry. An empty selection skips these rows. For distinct payments on one facility,
a reused nonempty cash reference can still trigger the existing loan cash uniqueness check.
Inspect the command and the first posting before resolving the exception.

GET `/loan-numbers` to identify the row that established a servicer loan number. After verification,
DELETE `/loan-numbers?servicer=Northwind%20Servicer&number=SVC-000123` for an incorrect mapping.
Revalidate affected unapplied rows before applying them. A later independently identified
facility can establish the corrected mapping.

Production payments require durable loan servicing. The host rejects application to process-only
loans outside development and test environments. Database-backed loan commands use the loan
database for statement history. A standalone file deployment uses `direct-lending/servicer-statement-batches.json` under the workstation data
directory with one writer. Preserve existing history during upgrades. If history is unreadable
or an earlier file still requires migration, stop intake and restore or reconcile the history
before resuming. Never delete the history to clear a hold.

### Upgrade retained statement history

1. Drain every writer. Record a SHA-256 digest of the original file bytes, preserve an
   offline copy, and reconcile the batch, row, mapping, applied and open-attempt counts.
   Identify the authoritative target loan database and ledger book for each profile.
2. Apply forward migration 013 with the normal migration runner on a rehearsal database.
   Check the two compatibility views against the original 005 keys. If 006 contains a
   separate historical intake, or transaction reports have no corresponding evidence,
   stop and reconcile the competing histories before enabling intake.
3. From an offline maintenance host invoke `MigrateLegacyAsync(expectedSha256)` on the
   destination statement store. Use `FileServicerStatementBatchStore` for an isolated
   single-writer file, or `PostgresServicerStatementBatchStore` with the source directory
   for database cutover. The service has no automatic migration on read. Keep the
   `.backup-<digest>` copy, initialization marker and database cutover file together.
   After interruption, resume with the same digest. Do not start an old writer.
4. Compare IDs, report lines, counts, hashes and outcomes with the original evidence.
   Legacy payment rows stay read-only. An unscoped legacy history requires independent
   receipt evidence on new admissions. Reconcile open legacy attempts before cutover.
   After a v2 write, recover by restoring consistent evidence and rolling forward.

## Loan Servicing From The Loan Book

Open **Portfolio → Loan book**. Recording anything here needs `ManageDirectLending`;
`ViewDirectLending` shows the same record without the actions. Every command is recorded
bookkeeping. None of them sends money.

1. **Set up a facility.** Enter the borrower, commitment, dates and rate terms. This creates a
   draft. Rates are entered as percentages. Some hosts require a Security Master reference
   (`MERIDIAN_DIRECT_LENDING_REQUIRE_SECURITY_MASTER_REFERENCE`); enter it under **Security Master
   reference**.
2. **Activate facility.** Starts servicing from the activation date. Only a draft or approved loan
   can be activated. A later attempt is refused with `409` and the original date is kept. Use a
   status transition to return a suspended or impaired loan to Active.
3. **Book drawdown** and **Post accrual.** Drawdowns above the available commitment are refused. A host
   with a loan database also refuses commands that affect the ledger until its ledger database is
   configured.
4. **Record payment.** Enter the cash received and choose **Review allocation**. The screen shows
   where the loan's payment order sends the cash, any prepayment penalty and the balances
   afterwards. It warns when the bank reference is already on a retained receipt, the date is in
   the future or before the last accrual, or the loan is not active. **Record payment** checks the
   allocation again first. If the loan changed, nothing is recorded and the new allocation is shown.
5. **Cash and allocations** lists each retained movement and where it was applied.
6. **Servicing journals.** On a host with a loan database, a background worker drafts a balanced
   journal after each servicing event; use the header Refresh to see it. The worker acts only for the
   tenant whose command recorded the event. Under strict tenant reads it leaves events recorded
   before tenants were retained; the log says how many are held. Without a loan database nothing is
   drafted. **Mark posted** completes a draft's review and keeps the first posting time. It adds no
   general-ledger entry: when a posting book is configured, the ledger entry is written with the
   servicing event itself. Earlier releases requested no journal after a loan's first event; the
   missing drafts are not created on upgrade.
7. **Run reconciliation** compares projected cash due to date with recorded cash. If the loan has no
   projection, the run creates one. When the projection predates later servicing, the screen says so;
   choose **Update projected cash** before explaining differences. For each difference, record why it is accepted. The explanation
   names the signed-in operator, changes no balance or receipt, and cannot be overwritten.

If a response is lost, the screen says the outcome is unknown. Submit the same values again: the
request keeps its identity, so one that was already recorded is not applied twice. This holds while
the form stays open, including after a failed Refresh. After leaving it, check **Cash and allocations** before entering the payment again.

**Other servicing actions** lists the less frequent commands that apply to the loan now:

| Action | What it does |
| --- | --- |
| Charge a fee | Adds an amount owed; the next payment settles it in the loan's payment order. |
| Apply or record a refund of unapplied cash | Settles amounts owed from held cash, or records a refund already sent. Only while the loan is Active. |
| Add, revalue or remove collateral | Records the asset. It does not change what is owed. |
| Change PIK interest | Adds interest to principal instead of cash, or back, from the next accrual posted. A PIK capitalization policy keeps its own share and dates. Past capitalization is not reversed. |
| Change loan status | Needs a reason. Draft and approved loans start only by activation. A loan closes only when nothing is owed, including deferred PIK interest, and no cash or prepaid interest is held. No command refunds prepaid interest yet, so a loan repaid with some left cannot be closed; mark it Matured. |
| Restructure | Extends maturity, reduces a fixed rate or forgives principal. Other terms are kept, and it is refused if they changed after the form opened. A floating rate changes through a rate reset. The loan moves to Workout; change it back to Active to accrue or draw. |
| Write off principal | Reduces principal that will not be repaid, up to the amount outstanding. It also lowers the amount drawn, so that amount becomes available to draw again. |

Servicer statements have no workstation screen; use the API procedure in this guide.

The allocation review reads `POST /api/loans/{loanId}/payments/preview`, which records nothing and
uses the payment command's own calculation.

## Loan Due Obligations: Expected, Covered And Outstanding

`Portfolio → Loan book → Facility to service and review` and the desktop
`Direct Lending → Obligations` tab read `GET /api/loans/{loanId}/obligations?asOf=YYYY-MM-DD&horizonDays=90`.
For each obligation in the loan's latest **completed** projection run that is due on or before
`asOf + horizonDays`, it shows the expected amount, the retained receipts that cover it, what is
outstanding and how many days it is past due.

- **Expected is not received.** Expected amounts come from the projection run (run id, terms
  version and engine are shown). Covered amounts come only from retained, non-voided receipts
  settled on or before `asOf`. A passed due date never marks an obligation covered.
- **Several receipts, one obligation.** A 100 obligation that receives 60 shows 60 covered and 40
  outstanding. A later distinct 40 receipt covers it, and the row records how many days late the
  last receipt settled.
- **How receipts are attributed.** Each receipt is read through its retained allocations (the same
  slices loan reconciliation reads). Within one component (interest, principal, fees, commitment
  fee, penalty) and one currency, it covers the oldest-due obligation first. This is coverage for
  review (`oldest-due-first-by-component-and-currency/v1`). It does not change the servicing
  allocation, create a reconciliation run or case, or post anything.
- **Receipts not counted** are listed with a reason: received beyond every obligation in the
  window (an overpayment stays explicit), a different currency, no obligation in the window, held
  as unapplied cash or prepayment, no component named, an invalid allocation, reversed (voided),
  or a possible duplicate (same external reference, amount, currency and settlement date as an
  earlier receipt). A possible duplicate covers nothing until the intake is reviewed.
- **Amended terms.** When an earlier run was produced under different terms, each obligation shows
  the prior expected amount where it differed, and obligations the new terms no longer expect are
  listed separately. Both runs stay retained.
- **Unavailable is not zero.** With no completed projection run the view says obligations are
  unavailable. When a newer projection run did not complete, the earlier completed run is used and a
  warning says so.
- **Reconciliation context.** The latest loan reconciliation run's matched, unmatched and open
  exception counts are shown. A warning appears when that run used a different projection run.
  Loan reconciliation still pairs one projected flow with one receipt; a partly paid obligation
  appears there as missing cash plus unexpected cash, and here as partly covered.

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/loans/$loanId/obligations?asOf=2026-10-15&horizonDays=90" -WebSession $operatorSession
```

Expected result: `status` is `Current`, `Partial` (with `warnings`) or `Unavailable`. A horizon outside
0–3660 days returns `400`; an unknown loan returns `404`. Reading requires `ViewDirectLending` or
`ManageDirectLending` and changes nothing.

### Loans That Disagree With Their Security

A loan journal is refused with `422` when the loan's currency differs from its linked Security Master
security. Nothing is posted; correct the loan's security link, or whichever record is wrong, and submit the
event again.

`GET /api/loans/security-drift` lists every open loan that disagrees with its linked security, to find these
before a posting fails. It compares currency, maturity, asset class and, for floating loans, the spread in
basis points. Only a currency difference has `blocksPosting: true`. Coupon and fixed rates are not compared
because the two records do not state one unit for them.

- `loansCompared` counts loans that were checked; loans that agree are counted but not listed.
- `PartlyCompared` loans showed no difference, but the security does not state every compared field. `reason` names
  what is missing. They count under `loansNotCompared`, not as agreeing. A `Differs` loan can carry a `reason` too.
- `NotCompared` loans have no security link, a missing security, or a record that could not be read. They are
  not counted as agreeing.
- One report covers 1,000 open loans; `truncated` says when there are more. It changes neither record.

Reading requires `ViewDirectLending` or `ManageDirectLending`. A host without a Security Master returns `503`.

### Debt-Service Agenda Across The Loan Book

`Portfolio → Loan book → Debt-service agenda` reads
`GET /api/loans/obligations/agenda?asOf=YYYY-MM-DD&horizonDays=90&dueSoonDays=7`. It places every
facility's obligations from the view above on one dated list, so an operator can see what is past
due, due today or due soon across the book without opening each facility. Selecting a row (or a
facility under **Facilities to review**) opens that facility's own due obligations below the loan
table.

- **Same figures as the facility view.** Each row is the facility's own obligation view: same
  projection run, receipts, attribution method, duplicate and reversal handling. The agenda adds no
  calculation of its own.
- **Attention.** `Past due` (due before `asOf` with an amount outstanding), `Due today`, `Due soon`
  (outstanding and due within `dueSoonDays`, default 7), `Covered` (fully covered by retained
  receipts) or `Scheduled`. The default filter shows only the first three; `Outstanding` and
  `All in window` widen it. A passed due date never makes a row covered.
- **Totals by component and currency.** Expected, covered, outstanding, past-due outstanding and
  received-beyond-expected amounts are summed across facilities within one component and one
  currency. Currencies are never combined.
- **Unavailable is not zero.** A facility with no completed projection run is listed under
  **Facilities to review** as having no established obligations; a facility whose read failed is
  listed as could not be read. Neither adds a zero to the totals. The agenda `status` is `Current`,
  `Partial` (some facility is partial, unavailable or unreadable) or `Unavailable` (no facility's
  obligations could be established).

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/loans/obligations/agenda?asOf=2026-10-15&horizonDays=90&dueSoonDays=7" -WebSession $operatorSession
```

Expected result: a horizon outside 0–3660 days or a due-soon window outside 0–90 days returns `400`.
Reading requires `ViewDirectLending` or `ManageDirectLending`; it requests no projection, runs no
reconciliation, opens no case and posts nothing.

**Desktop.** `Direct Lending → Debt service` reads the same route for the next 90 days with a
7-day due-soon window and presents it through the shared `LoanObligationAgendaPresentation`
(`src/Meridian.Ui.Services/Services/DirectLending/`), so the desktop adds no figure of its own. It
offers the same three filters, shows each amount in the obligation's own ISO currency, lists totals
per component and currency, and lists facilities that could not be read, receipts held back as
possible duplicates, obligations retired by amended terms and open reconciliation exceptions as
notices. A refused (`403`), unconfigured (`503`) or unreachable read says so and never reads as
"nothing due". Selecting a row selects that loan (clearing list filters that hide it) and switches
to its `Obligations` tab; it changes no record. The agenda reloads with each portfolio refresh or
with **Refresh agenda**.

### Obligation Agenda Across Domains

`Portfolio → Obligations` in the browser and the desktop `Obligations` page (Portfolio workspace) read
`GET /api/workstation/obligation-agenda?asOf=YYYY-MM-DD&horizonDays=90&dueSoonDays=7&ledgerBookId=<optional>`.
The route places dated expectations and deadlines from several owning domains on one list. Each source
keeps its own figures and status vocabulary, and the page shows every source's availability.

| Source | Owning read model | Rows | Amounts |
| --- | --- | --- | --- |
| Loan debt service | The debt-service agenda above (`/api/loans/obligations/agenda`) | Every projected obligation in the window | Expected, covered by retained receipts, outstanding |
| Bond coupon and principal income | The latest **retained** book receipt run on or before `asOf` for the chosen ledger book | Coupon, interest and principal expectations | Expected, received (allocated receipts), remaining; the run's status is kept |
| Investor capital-call funding | Retained private-capital call plans and their posting receipts for the chosen ledger book (`/api/ledger/private-capital/workbench`) | One row per investor line of each call due in the window; fully funded calls stay for 30 days after their due date | Issued receivable, funded (posted funding receipts, each tied to a bank line), outstanding. A line whose issuance journal has not posted carries no amount (`NotIssued`); its planned allocation is in the detail. Postings effective after `asOf` are not counted |
| Cash dividends | The corporate-action calendar (retained proposals and cases) | Ex, record and payment dates and election deadlines for dividend actions | Not established: the calendar holds no holding-level amount or receipt status |
| Intercompany deadlines | The intercompany obligation monitor for the chosen ledger book | Findings that carry a due date (agreement expiry, pending amendment effective dates, coverage gaps) | None: deadlines only; posted balances stay in the monitor |
| Unsettled trades | None | None | Meridian keeps no per-trade record of expected settlement, confirmation or failure, so this source is always reported as having no source record. Account-level pending-settlement balances are not used to invent trade obligations. |

- **Reading changes nothing.** The agenda never runs the receipt queue (running it captures evidence and can
  open receipt exceptions), never requests a projection or reconciliation, and posts nothing. A stale receipt
  run is shown as `Partial` with the run's date; run the queue in Accounting → Reconciliation to refresh it.
- **Each source keeps its own permission.** Loans need `ViewDirectLending`; bond income and intercompany
  deadlines need a ledger book the operator can read with `ViewLedgerReports` (scoped to the book's
  entity); capital calls need `ManageDirectLending` (or `AdminMaintenance`) and a legal-entity ledger book owned
  by the operator's tenant and company, the same rule as the private-capital routes; dividends need
  `ViewCorporateActions`. A source the operator cannot read is listed as
  `NotAuthorized`, not hidden.
- **Attention.** `Past due` (an amount outstanding, or a deadline the source still reports as open, after its
  date), `Needs review` (the receipt queue reports a dispute, an unposted receipt or incomplete evidence),
  `Due today`, `Due soon`, `Covered`, `Scheduled`, and `Date passed, outcome not tracked` for a dividend date
  the calendar does not follow to receipt. A passed date never makes a row covered. For capital calls,
  `Needs review` also marks a call whose due date passed without a posted issuance, posted funding above the
  issued receivable (shown as `Overfunded` with the excess in the detail), or an issuance that differs from
  the planned allocation. Funding is counted per retained posting, so the same receipt read twice is counted
  once, and partial funding keeps the remainder outstanding.
- **Missing is not zero.** A missing amount reads `Not established`. Totals include only rows with an
  established amount and are per category and currency; currencies are never combined. A source that is
  not authorized, not configured, needs a ledger book, has no retained run or failed to read is listed with
  that status and contributes no rows. The agenda `status` is `Current`, `Partial` or `Unavailable`.
- **Drill-through.** Each row opens its owning screen: the loan book facility, Accounting → Reconciliation
  for the receipt queue, Accounting → Capital calls for investor funding, Data for corporate actions, or the monitor's own drill-through for intercompany.

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/workstation/obligation-agenda?asOf=2026-10-15&horizonDays=90&ledgerBookId=$ledgerBookId" -WebSession $operatorSession
```

Expected result: a horizon outside 0–3660 days, a due-soon window outside 0–90 days or an empty ledger
book id returns `400`. The dividend calendar is read for at most 367 days from 30 days before `asOf`; a
longer horizon marks dividends `Partial`.

## Mandatory Checks

- Confirm provider/provider-connection state is current.
- Validate queue age and source-of-failure for each impacted asset class.
- Ensure break evidence is attached before status transitions from `active` to `resolved`.
- Validate any manual correction has traceability in the promotion packet.

## Command references

Use [authenticated preflight](preflight-checklist.md#authenticated-evidence-collection) to define
`$meridianBaseUrl` and `$operatorSession` while the host runs in terminal 1. The current queue
summary route is `/queue-status`:

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/workstation/operator/inbox" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/queue-status" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/statement-connectors" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/statement-fetch-schedules" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/margin-control" -WebSession $operatorSession
```

- Support recovery commands follow per-provider policy in
  [provider validation evidence schema](../reference/provider-validation-evidence-schema.md).
- [Reconciliation API Authorization and Refusals](../reference/reconciliation-api-authorization.md)
  lists every reconciliation route with its required permission, the built-in roles that pass,
  and the refusal codes it can return.

## Expected results and failure recovery

Authenticated reads return the intended scope's queue/schedule/margin data; inspect blocking
findings even when HTTP status is `200`. A completed import retains source/canonical evidence and
a reconciliation route. A resolved break needs retained evidence and an accepted correction or
explanation; an empty queue or a successful fetch alone is insufficient.

Prime summaries group visible account snapshots by provider and reported currency. A provider can
have several rows. Each account contributes its latest retained snapshot, so the rows can span
different observation times. Inspect account timestamps and evidence before comparing amounts.
Unrecognized or absent currency produces a count-only row. A missing maintenance margin or excess
liquidity value withholds that subtotal for the group. A reported zero contributes zero. These are
native-currency subtotals with no FX conversion, netting agreement or transfer authority implied.
Completeness is measured against the retained snapshot fields. For example, an IB Flex snapshot
can already contain defaulted equity or calculated excess liquidity. Inspect the underlying
statement when distinguishing a provider observation from a connector fallback.

The margin control view and its certification require tenant and company scope. They show only
provider accounts whose external account id is bound to an active fund account owned by your
tenant and company (account code, custodian sub-account, bank account number or IBAN). A retained
statement that is missing from the view usually means that binding is absent: fix the fund
account's identifiers rather than the evidence.

| Symptom | Next action |
| --- | --- |
| `401/403` or missing expected scope | Reauthenticate and verify permissions/company assignment before changing records. Mutations need `AdminMaintenance`, `ManageDirectLending` or `ModifySecurityMaster`; see the [route permissions](../reference/reconciliation-api-authorization.md#permissions-and-roles). |
| Casework call returns `200` but the case did not change | Read `transitionStatus` and `errorCode` in the body. Only `Success` means the case changed; see [casework outcomes](../reference/reconciliation-api-authorization.md#casework-outcomes-arrive-in-the-body). |
| Import limit or mapping refusal | Preserve the source/refusal, correct the export or mapping, and repeat preview before commit. |
| Fetch failed or margin evidence stale/incomplete | Check the selected vault connection and provider completeness, then fetch again within the schedule policy. Keep certification blocked. |
| Break remains after a correction | Reopen its retained source and authoritative records; follow [Verified Outcome Recovery](verified-outcome-recovery.md) before retrying a mutation with an uncertain result. |

## Cross-Runbook Links

- [Operator Preflight Checklist](preflight-checklist.md)
- [Failover and Recovery](failover-and-recovery.md)
- [Provider Credential Operations](provider-credentials.md)
- [Fund Ops Persistence Cutover](fund-ops-persistence-cutover.md) for approval ownership,
  cutover evidence, and recovery rollback gates.

## Migration source

- Legacy source: [archive/docs/operations/reconciliation-operations.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/reconciliation-operations.md)  
- Archive copy: [archive/docs/operations/reconciliation-operations.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/reconciliation-operations.md)

## Break queue persistence

The reconciliation break queue (cases, casework receipts, audit evidence, bulk results and
close-scope checkpoints) has two interchangeable stores with the same casework behavior:

- **PostgreSQL** only when `MERIDIAN_RECONCILIATION_CONNECTION_STRING` is set. The ledger
  connection string is not a fallback, because switching stores starts an empty queue (see below)
  and must be deliberate. Tables live in the
  `reconciliation_casework` schema (override with `MERIDIAN_RECONCILIATION_SCHEMA`) and are created
  on first use by the `reconciliation-casework` migration set. Each case is one row with a version,
  so several hosts can work on different cases at the same time. A decision made against a version
  another host already changed is refused with the usual concurrency conflict, and the operator
  reloads the case. Audit evidence is append-only: the database rejects updates and deletes.
- **File** (`<DataRoot>/workstation/reconciliation-break-queue.json`) when that setting is not
  set, in production as well. That file is the queue's existing book of record, so a host
  without PostgreSQL keeps it. Hosts that share one file serialize every mutation.

Selecting PostgreSQL does not import an existing file queue. Finish or export open casework first,
or keep the file store until a reviewed migration path exists. Case identifiers stay unique across
tenants, case-insensitively, in both stores. Cases created without a tenant and company are stored
with empty scope columns and never appear in a tenant-scoped view.

## Reconciliation SLA calendar configuration

Named SLA calendars are operator-maintained at `<DataRoot>/reconciliation/sla-calendars.json`.
The configured SLA policy selects business/holiday IDs and timezone; the file supplies their
contents. Restart the host after a reviewed calendar change. Browser and WPF share this calculation.

```json
{
  "businessCalendars": [{
    "id": "operations", "validFrom": "2026-01-01", "validThrough": "2026-12-31",
    "weekendDays": ["Saturday", "Sunday"], "holidays": []
  }],
  "holidayCalendars": [{
    "id": "bank", "validFrom": "2026-01-01", "validThrough": "2026-12-31",
    "holidays": ["2026-12-25"]
  }]
}
```

Dates above illustrate the file shape; verify actual holidays for the calendars your policy names.
Validity bounds are required and inclusive. Every selected calendar must cover every traversed
local date, including closed days. IDs are unique within their list and case-insensitive. Missing
files support only unnamed calendars. An unnamed base uses Saturday/Sunday weekends; named
calendars never silently fall back. Holiday overlays exclude their dates without adding weekends.
The configuration rejects unknown properties, duplicate IDs, out-of-range holidays, invalid weekend
values and files above 4 MiB. A business calendar may explicitly use an empty weekend list.

SLA age starts at the retained occurrence's first observation (DetectedAt for untracked cases).
A recurrence starts another occurrence; previous clear intervals remain retained. Fractional hours
are preserved across daily close, and each date resolves its timezone offset. Invalid timezones,
overnight/non-positive shifts, negative or inverted thresholds, ambiguous/nonexistent local shift
boundaries and traversal beyond 36,600 dates are refused. Correct the named policy/calendar evidence,
restart the host, and retry; do not remove calendar IDs to make a refusal look on track. Existing
pause and stop rules remain casework decisions. Source clearing does not resolve, approve or sign
off a case, and does not remove close blockers.

SLA posture is projected at read time for Open and In review cases: a quiet case moves to Warning or
Breached as time passes without a write, and its breach time is pinned to the policy due time. Stopped
cases keep their stored posture, and the projection never changes the case version.

Choose **Draft adjusting journal** on a case with a monetary difference and a retained fund
and book. Check the accounting date, period, currency and amount. Choose the debit and credit
accounts, enter a rationale and save the linked draft. The journal and case each link to the
other. Open the journal for review, independent approval and posting. An outstanding draft
holds **Resolve**, **Sign off** and **Waive** until it is posted or rejected.

Reload the case and check the journal status and lines. The projected cash residual uses the
signed statement difference and one identifiable cash leg in the same currency, period and
date. For a cash discrepancy, **Resolve** and **Sign off** require a zero projected residual
when claiming a ledger adjustment through this journal. If the projection is unavailable,
check the cash account and rerun the comparison. Equal debit and credit totals can prove an
amount-only adjustment when each total matches the absolute difference. A projection never
replaces a fresh comparison. For a ledger or accrual adjustment, the service checks the
posted linked journal or a retained ledger event in the case's book and period. Pasting a
journal reference in a note cannot establish a correction.

After the linked journal is posted, an open statement or broker cash case offers **Check the match
again**. Meridian compares the case's whole statement with the current books and keeps the counts on
the case as evidence. The counts cover the statement, not only this case's difference, so check the
difference itself before you resolve. The check never resolves or closes a case. If the books cannot
be read, nothing is recorded.

**Prepare a question for the broker or bank** on a case with a statement comparison previews what
differs, with dates, amounts and the references on their statement. Copy it, or save it as text or
CSV. It leaves out notes, names, reasons and record numbers, and shows at most the last four
characters of the account. Meridian sends nothing.

When a difference persists into a later run, the new run's case inherits the open
prior case's owner, team and root cause, and links to it as `reconciliation-break://{priorId}`
evidence. The prior case stays open; an operator supersedes it. Case taxonomy version 2 adds the
root-cause codes `DuplicateSourceRecord`, `FxRateSource`, `TradeBookingError`, `PricingSource` and
`CounterpartyError`.

The calibration summary (`/api/workstation/reconciliation/calibration-summary`) also lists cases per
root-cause code under `rootCauses`, most cases first, with `Unassigned` last. Each row gives the case
count, the active count, how many differences recurred under that code, and up to five counterparties
and source systems with two or more cases. It counts cases only; variances are not summed, because a
break can be measured in quantity or currency.

## Ledger, OMS and broker comparison

The bounded three-way workflow compares posted journal cash and canonical lot quantities/basis,
independent per-account `PaperTradingPortfolio` observations, and normalized retained broker
observations. It does not use the broker-backed `BrokeragePortfolioState` as independent OMS
proof. The scope is one authorized USD primary book, account and accounting period, with long
cash equities and the gross-trade-value/fees-expensed book cost convention.

Use `POST /api/fund-accounts/{accountId}/brokerage-sync/reconcile-three-way` with `ledgerBookId`,
`accountingPeriodId`, a stable `operationId`, and an optional UTC `cutoffUtc` (defaults to the current
capture). The server derives tenant/company and validates account, entity, book, period and current
broker linkage. Request bodies cannot supply source balances or snapshots. Retrieve the latest
completed result using `GET /api/fund-accounts/{accountId}/brokerage-sync/three-way-reconciliation/latest`
with both `ledgerBookId` and `accountingPeriodId` query parameters.

### Accounts that trade at a broker

An account declared under [Post broker fills](./execution-evidence-review.md#post-broker-fills) has no
separate trading book, because its orders fill at the broker. For that account and ledger book the
comparison is ledger against broker only, and the OMS source says why it was left out. Every other
account still needs all three sources.

| Compared | How |
|---|---|
| Cash | Posted cash against the broker's cash. |
| Shares | The lots Meridian keeps for the account against the broker's positions. The ledger must carry the same cost as those lots, to USD 0.01; otherwise the run is `Blocked`. |
| Cost | `NotCompared` unless `BrokerCostBasisConvention` declares the broker's cost comparable. Meridian relieves the oldest lots first; a broker's average cost usually differs after a partial sale. |
| Fills and corporate actions | As below, but only those after the declaration's `AsOf`. Corporate actions start the next day. |

To set up an Alpaca account:

1. Turn on broker fill posting with `Store` set to `Postgres`, and declare the account's opening lots.
   This comparison cannot read the file ledger.
2. Post the opening cash and the cost of the opening securities to the ledger as of the same time,
   through the journal workbench. Without them the run stays `Blocked`. Lines need USD currency detail.
3. Link the fund account to the broker account and run one sync.
4. Add the account under `Reconciliation:ThreeWay:Schedules`, and set `BrokerRefreshInterval` so the
   schedule also syncs the broker.
5. Set `CashAccountPath` and `FeeExpenseAccountPath` so that missing fees can be drafted.

Only long USD equities without a margin debit are supported. A run is also `Blocked` while a fill
that has its lots but has not posted leaves the lots and the ledger at different costs, or when a split, merger or ticker leaves a holding uncertain; the ledger source
gives the reason. A buy and a sale of the same shares that are both unposted cancel out in that check, so
they appear as fills missing from the ledger instead.

### Runs and tolerances

Every run retains independent operands, their source times, evidence references, comparison results
and a recovery receipt. Quantity tolerance is zero and cash and cost-basis tolerance are USD 0.01 by
default; set `QuantityTolerance`, `CashTolerance` and `CostBasisTolerance` under
`Reconciliation:ThreeWay` to change them.
The default source-age limit is 30 minutes and pairwise timestamp drift is five minutes. Missing
opening cash, canonical lot history, independent OMS scope, source identity, freshness or cost
comparability produces `Blocked`, never a fabricated zero or a matched result. Decimal amounts are
serialized as exact strings. Paper and synthetic provenance remains visible in source, run and case
records. Replay returns the frozen completed receipt; an existing operation within its exact scope
cannot accept a changed cutoff. Use a new operation ID to compare newer source evidence.

Broker cost convention defaults to `Unknown`. Set
`Reconciliation:ThreeWay:BrokerCostBasisConvention` to `GrossTradeValueFeesExpensed` only where the
selected adapter's cost operands have that declared meaning. This setting does not establish live
provider verification. The server retains source history separately from the latest broker sync;
relinking the account creates a different evidence partition. Coherent historical journal and lot
capture is required; current lot basis is not substituted for historical basis.

Every link and relink also appends an immutable, effective-dated record under
`links/{fundAccountId}/history/` in the brokerage sync root; `links/{fundAccountId}.json` stays the
current link that sync, status and carry-forward read. Read the history with
`GET /api/fund-accounts/{accountId}/brokerage-sync/link/history`: each record carries the provider,
external account, optional connection ID, actor, `effectiveFrom` and the link it supersedes, and the
response derives each record's `effectiveTo` from its successor. A link made before history existed is
seeded once, from the current link, the first time the history is read or the account is relinked.

Daily execution shares the existing statement scheduler's minute tick. Configure an explicit list
under `Reconciliation:ThreeWay:Schedules`, each with `TenantId`, `CompanyId`, `FinancialAccountId`,
`LedgerBookId`, `AccountingPeriodId`, and `Enabled`. An empty list enables no background account
access. The worker reauthorizes each scope, retains current independent observations on each tick,
and after `DailyRunAfterUtc` (default `00:15:00`) compares the preceding UTC day's end under a stable
`daily:yyyy-MM-dd` identity. Missing cutoff observations remain blocked; the worker does not replace
them with a later snapshot. Period rollover requires updated explicit scope configuration. Restart
the host after changing this configuration.

Breaks enter the existing governed queue with stable subject identities, retained first-seen time,
source operands and suggested investigative actions. A complete subsequent comparison may clear the
source observation; it does not approve, resolve, waive or sign off casework. Missing fills should
be recovered through their retained posting workflow. Independently evidenced adjustments continue
through existing journal review and approval. Posting an adjustment alone does not prove agreement;
rerun the comparison. These development scenarios are synthetic verification, not live activation.

### Fill matching, broker refresh and monitoring

When both the ledger and broker captures carry complete fill evidence for the period, the comparison
also pairs each broker fill with a posted trade-fill journal. Pairing never crosses symbol or side:
an exact broker activity id wins, then the client order id (partial fills pair by quantity, then
time), then an economic match (same quantity, price within tolerance, execution within the drift
window). Each fill check carries a classification and trace ids for what it compared: `broker-activity:`,
`broker-order:`, `order:` (client order id), `fill:` (Meridian fill id) and `journal-entry:`. The queued
case keeps the same ids:

| Classification | Meaning | Status |
|---|---|---|
| `MissingFillInLedger` | Broker fill with no posted Meridian fill | Break (`MissingLedgerCoverage`) |
| `MissingFillAtBroker` | Posted fill with no broker fill | Break (`MissingExternalStatementCoverage`) |
| `QuantityMismatch`, `PriceMismatch`, `FeeMismatch` | Paired fill with different economics | Break (`AmountMismatch`) |
| `TimingOnly` | Economics agree; only observation or execution time differs | `Timing`, recorded, never queued |
| `FillCoverageUnavailable` | One source lacks trustworthy fill evidence | `NotCompared`, recorded, never queued |

Fee breaks are raised only when the broker reports a commission. Tolerances are
`Reconciliation:ThreeWay:FillPriceTolerance` (default `0.0001`) and `FillFeeTolerance` (default
`0.01`). When neither source captured fill evidence, the run is the balance-only comparison above.
For `MissingFillInLedger`, replay the retained fill handoff; do not hand-post the trade.

Set `Reconciliation:ThreeWay:BrokerRefreshInterval` (for example `00:15:00`) to have the schedule
worker run the same broker sync as the operator endpoint before each capture. Unset, nothing is
refreshed automatically. Each account is read as the tenant and company that own its accounting book,
so a connection that has an owner is refreshed only for that owner. A refresh that is refused, fails or
returns incomplete evidence logs a warning with the outcome; one stopped by an unexpected error logs the
type of error. Neither names the account: find it by its sync status. The retained broker observation
stays old and the source-age check then blocks the daily run instead of comparing stale evidence.

Prometheus at `/metrics` exposes `mdc_reconciliation_runs_total{status}`,
`mdc_reconciliation_checks_total{classification,status}`, `mdc_reconciliation_last_run_breaks{account}`,
`mdc_reconciliation_last_completed_cutoff_timestamp_seconds{account}` and
`mdc_reconciliation_health{account}` (0 healthy, 1 degraded: blocked or no run within 36 hours,
2 unhealthy: open `MissingFillInLedger` breaks in the latest run). After a restart the latest retained
run is republished, so an open break does not read healthy until the next run. The shipped rules in
`deploy/monitoring/alert-rules.yml` raise `MeridianReconciliationUnbookedFills`,
`MeridianReconciliationDegraded` and `MeridianReconciliationBreaksOpen`; the
[operator runbook](./operator-runbook.md#reconciliation-unbooked-fills) has a section for each. Without Prometheus, unbooked fills still raise an in-app alert through objective
[SLO-RC-001](./service-level-objectives.md#slo-rc-001).

### Unbooked corporate actions

Broker sync retains the splits, mergers, spin-offs, symbol changes, stock dividends, cash dividends and
withholding the broker reports. Each one effective in the period is checked against the ledger:

| Leg | Booked when | Otherwise |
|---|---|---|
| Cash | A posted journal names the broker activity id, or has the same symbol, an amount within `CashTolerance` and a date within `CorporateActionDateToleranceDays` (default 5). A dividend and its withholding may be booked as one net journal, including one that names only the dividend's activity id. | `UnbookedCorporateAction` break |
| Shares | Ledger and broker share counts agree, or a lot restatement for the symbol is posted within the same days. | `UnbookedCorporateAction` break |

A reversed journal never counts as booked, unless its reversal was itself reversed: the original then
counts again. A journal without a symbol is not matched on amount alone,
so a dividend posted that way is reported; record the broker activity id on it as `externalTransactionId`
or repost it with its symbol. If one source has no corporate-action evidence, or the cash is not USD,
the check is `NotCompared` and is not queued. The same applies when the broker was read later than the ledger by
more than `MaximumSourceDrift` (default five minutes): the ledger had no chance to book what the broker shows. When
the broker sync is the older one, cash legs are still compared, because the later ledger read should already hold the
journal. Share legs are not, because share counts read that far apart are not compared. Sync the broker and run the
comparison again. Existing accounts gain this evidence at their next
successful broker sync.

An unbooked cash leg also adds a `ManualReview` suggestion with the amount, direction and evidence ids.
It cannot be drafted or posted from the comparison; book it through its corporate-action case.

### Intraday comparison

Set `Reconciliation:ThreeWay:IntradayRunInterval` (for example `00:15:00`) to also compare each scheduled
account during the day under `intraday:yyyy-MM-ddTHH:mm`. Each run syncs the broker first. While a fill
newer than `MaximumSourceDrift` is on one side only, the run waits for the next minute rather than
raising false cash and share breaks; once that fill is older than the window it is reported. A run that
fails is logged and tried again in the next interval. The daily comparison is unaffected. Unset, only
the daily comparison runs.

### Evidence-backed missing-fee draft

The correction supports negative USD `FEE` activities with stable broker transaction IDs. Together, the
retained fees that are not yet posted must exactly explain the ledger-versus-broker cash difference, and
all fee-like posted cash activity must have transaction identity coverage. When there are several, the
oldest is offered first. Post its draft and compare again for the next one. For an account that trades at
a broker, fees from every retained sync since the declaration are considered, not only the latest. A fee the broker
dated without a time, on the day of the declaration, may already be in the opening cash. It is suggested
only when the exact difference needs it, and the suggestion asks you to confirm.

A fee charged in an earlier period is drafted into the selected period, dated its first day. The draft
states the original charge date, and approval works as for any other draft.

Duplicate IDs, unknown coverage, unsupported currency or an unexplained residual produce `InsufficientEvidence`; the system does not invent a balancing entry.

Configure `Reconciliation:ThreeWay:CashAccountPath` and `FeeExpenseAccountPath` with active chart
paths in the selected tenant/company/book. Cash and expense mappings must have the correct types,
no instrument symbol, and no conflicting financial-account binding. A ready proposal identifies
its source fee, retained evidence hash, and reviewed accounting-period version. The browser's
**Prepare draft** command calls
`POST /api/fund-accounts/{accountId}/brokerage-sync/three-way-reconciliation/adjustments/prepare`
with the retained `ledgerBookId`, `accountingPeriodId`, `operationId`, `checkId`,
`expectedPeriodVersion`, and `evidenceHash`. Changed current journal, cash, broker or period evidence
requires a new comparison and review before a new draft can be prepared.

Preparation saves an adjusting expense/cash draft in the existing journal workbench. It does not
submit, approve or post it. The draft retains its fee identity, original proof and simulation mark.
Its economic identity uses tenant, provider/external account, financial account, book and fee ID,
so a second comparison cannot create another monetary effect for the same fee. An uncertain
response can retry the same request to recover the existing draft. Changed evidence for that same
fee must be reviewed through the existing governed correction workflow. Independent journal
approval and posting remain required, followed by another three-way comparison.

## Strategy investigations

The [strategy investigation](strategy-run-evidence.md#investigate-accounting-evidence)
can inspect one selected statement run for current paper trade cash. Compare the
original row, journal, native cash line and retained rule. The difference uses
ledger minus statement, the opposite sign to the match artifact's source minus
ledger variance. Review the original break and case in reconciliation for any
later action. A three-way diagnostic
match or a closed case alone does not establish settlement.

The outstanding commission in a paper run measures an expected charge against its
effective posting. It is independent of any statement variance. Keep the retained
statement exception open for investigation until allocation evidence is available.
