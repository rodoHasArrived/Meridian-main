---
title: External GL posting, import and export review
status: active
owner: core-team
reviewed: 2026-12-28
---

# External GL posting, import and export review

Xero (`xero`) and NetSuite (`netsuite`) provide credentialed, read-only accounting
evidence through the same accounting-system endpoints as QuickBooks Online.
The `xero-fixture` and `netsuite-fixture` providers remain separate demo sources.
Import adapters advertise `SupportsPosting=false`. The gross-total export review
workflow retains a review artifact. The journal posting workflow below uses a
separate, approved package derived from the immutable Meridian ledger.

## Check whether the evidence can support close

Use a connected accrual ledger for a Primary or GAAP book. Inspect the provider,
external company, reporting currency and full period before approving a mapping.
Meridian retains the posting source, journal and line counts, gross debit and credit
totals and a digest of the import. Equal ending balances alone can conceal an invoice
and credit that offset each other.

| Provider | Evidence required for a mandatory review |
| --- | --- |
| QuickBooks Online | The accrual General Ledger and Trial Balance must agree on period and currency. Report details must match totals. Manual JournalEntry records must match the ledger by account, amount and dimensions. Other posting types stay in the population. |
| Xero | Use the selected organisation, complete journal history through the terminal page and the accrual YTD trial balance. Check the fiscal year and system retained earnings account. |
| NetSuite | Use one account, subsidiary and primary accounting book. Page counts must agree with SuiteQL result totals. A change in subsidiary or book changes the connection identity. |

Demo fixtures, trial balance files, headerless previews and old imports without a
coverage receipt remain useful for inspection. They cannot support mandatory close
or reviewed journal transfers. Import a fresh complete period and, where applicable,
the preceding balance. Refresh the mapping and obtain independent certification.
If a mandatory source has no verifiable connection, keep the control open and escalate
to the accounting administrator. Changing the source or reducing the requirement
does not repair historical evidence.

## Review more than one accounting period

Open **Accounting → Reconciliation → External GL → Review external ledger periods**.
The review uses the signed-in tenant and company, the registered fund owner and a
book belonging to that fund. A link from Close pins the book and its period.
Operators with fund management or administrator access can review retained
history, import, compare, resume and verify. Administrators prepare and certify
mapping versions and prepare, approve and download transfers. One person cannot
approve their own mapping or file.

1. Select a book, provider and accounting period. **Import selected period** reads
   the provider and retains a new revision. Opening this page never triggers a
   new provider read. The import number is local to the source history. The
   revision ID identifies the exact retained payload even if the provider
   reuses an import ID. Inspect the connection, date, chart and journal counts
   before preparing a mapping. Use the file intake screen for trial balance files.
2. Inspect a retained import, choose **Prepare a mapping**, and enter the period
   dates, Meridian account names and provider accounts. Several Meridian accounts
   may feed a single provider balance. The reverse allocation is undefined.
   Add dimension rules for lines that require them. QuickBooks uses `class` and
   `department` identifiers. NetSuite also supports `location`. Xero uses
   `tracking:<category-id>` and the option identifier, or the option text when
   no identifier is supplied. A mismatch or uncovered dimension needs review.
   A mapping is valid for one provider company, chart, book currency, accounting
   basis and policy version.
3. Select **Require reconciliation before closing this book** for a mandatory
   control. A second administrator checks the mapping and provides an approval
   reference. A file-only trial balance cannot serve as a mandatory journal
   control. The mapping must cover each affected accounting period in full. Certified
   dates cannot overlap. Replace an existing policy for the same dates to
   change its rules. Replacement preserves mandatory close controls and retains
   the previous version for inspection.
4. Choose an exact retained source or an explicit provider read for each period,
   then **Add period**. For cumulative balances supply the preceding day's
   closing evidence or retain it before comparison. A review can span 36
   periods. Successful periods keep their source and ledger revisions if a
   subsequent read fails. Open **Review history** and **Resume unfinished
   periods** after restoring connectivity or waiting out a provider rate limit.
   An interrupted request may have succeeded. Check history before starting
   another run. If a retained import itself is wrong, capture a replacement and
   start a new review.
5. A completed comparison can still contain differences. Check the first
   affected date, journal IDs and each account's opening, debits, credits and
   closing. Balances use debit less credit. Differences show provider less
   Meridian. Unexplained amounts are closing less opening less debits plus
   credits. Equal closing balances can hide missing offsetting debit and credit
   activity. Missing opening evidence is distinct from zero. A trial balance
   file without journals cannot establish a complete journal population.
   Resolve foreign currencies, chart changes, unsupported fiscal boundaries,
   duplicate identities and missing evidence at source. The review never
   invents an exchange rate or an adjustment.
6. Return to Close and refresh. Each required provider needs a current,
   reconciled comparison and current verification for every approved transfer.
   A change to the company, chart, approved policy, opening import, current
   import or local journal population invalidates the prior proof.

## Verify a reviewed file transfer

Use this workflow for operator-managed transfers. Books using the direct
posting workflow cannot generate a parallel reviewed CSV. The file is a
deterministic UTF-8 journal interchange file for mapping at the destination.
It does not initiate a provider upload. Confirm the destination's import
format, permissions, dates and control evidence before using the file.

1. Expand **Source revisions and posted journals** for a period with differences.
   Select whole journals that explain the missing provider activity exactly.
   Check both sides of every account and dimension after adding the proposed lines.
   A transfer that balances in aggregate can still leave a class or department wrong.
   Resolve those differences and refresh the proposal before approval or download.
   Supply evidence references, one per line. Provider-specific checks still apply,
   including the current NetSuite intercompany schedule and mapping controls.
   The file cannot be prepared with missing mappings, a suspected existing
   posting, an unexplained opening balance or a plug to force agreement.
2. A second administrator checks every line, both totals and the file digest.
   Enter the approval reference and choose **Approve this file**. Only an approved
   package with unchanged inputs can be downloaded. Journal IDs are protected
   against approval in a second transfer.
3. Preserve the generated `MRD-` reference exactly in the provider's PrivateNote
   (QuickBooks), Memo (NetSuite) or Reference (Xero). Preserve account IDs,
   currency, posting dates, dimensions and all lines, including separate lines
   on the same account. These are the keys used to identify changed or duplicate
   results. A download alone is never proof of posting.
4. Import the same period again and compare the latest revision. Choose the
   post-approval import in **Reviewed CSV transfers** and **Verify re-import**.
   Check missing, partial, duplicate and amended journals alongside the new trial
   balance. If the ledger changed, run the comparison again before verifying.
   Investigate at the destination before retrying an uncertain upload. Correct
   the source, retain another import and verify again. Earlier failed checks
   remain available in verification history.

The authenticated API is rooted at `/api/accounting-system/review`. Supply
`fundProfileId`, `ledgerBookId` and `providerId` as query parameters. GET
returns the workspace and paged revision summaries. Read a historical payload
through `/revision?revisionId=…` or a run through `/run?runId=…`. POST
`/imports?periodId=…`, `/policies/draft`, `/policies/certify`, `/runs` and
`/runs/resume?runId=…` perform the corresponding operator actions. Reuse the
same request ID and period selections on transport retry. Use POST
`/transfers/prepare`, `/transfers/approve` and `/transfers/verify` for transfers.
GET `/download?packageId=…` and `/verifications?packageId=…` retrieve the
approved CSV and its verification history. Supply the scope parameters on
every request. The server derives the actor and ownership from the session.

## Post Meridian journals to QuickBooks Online

The posting workflow is in **Accounting → Reconciliation → External GL**. It uses
a PostgreSQL-backed ledger and an explicitly owned QuickBooks Online connection.
Meridian's posted journal remains the accounting authority. The adapter creates
one QuickBooks JournalEntry for each approved Meridian journal.

### Set the book policy

1. In Settings, retain and verify a tenant-owned QuickBooks connection with access
   to the intended realm. Review the realm and sandbox or production environment.
   Enable `WarnDuplicateJournalNumber` in QuickBooks so ambiguous creates can
   be recovered using both the request ID and the journal number.
2. In the posting panel, select the Meridian book and open **Book posting policy**.
   Enter the verified connection ID and save. An administrator can require confirmation
   for final close and final reporting on this book. Confirmation is optional by default.
   The destination is pinned after the book has an approved package.
3. Certify the account and dimension mapping through
   `POST /api/accounting-system/mapping-profiles` with the ledger book, fund, and
   exact `postingDestination` returned by the book policy. The destination includes
   the provider ID, connection ID, realm and environment. Account mappings use QuickBooks account IDs. Certified
   dimension rules match Meridian line scope and emit `class` or `department`
   IDs in `externalDimensions.externalGlDimensions`. Rules can explicitly emit
   an empty dimension map. Scoped mapping revisions are retained in PostgreSQL.

### Prepare, certify and approve

Select a retained period and certified mapping. Prepare the package from all
unassigned originals and rebooks in the period or specify exact journal IDs.
Start a posted reversal from its fully accepted predecessor package. The preview
shows the mapping version, Meridian line IDs, proposed accounts and dimensions,
and exact debit and credit totals. Internal period-close transfers and their
reversals are excluded from the export and the confirmation requirement.

Use **Certify exact package** after reviewing those details. A second operator can
then use **Approve and queue posting**. Both decisions bind the same payload hash. Approval and provider submission require a current book of record.
Approval and enqueue commit in one database transaction. The worker uses only
that retained package, including after a process restart.

**Fully accepted** requires the provider document and all expected Meridian line
identities to match the account, dimensions and amounts. **Partially accepted**
means the package has terminal accepted and rejected results. **Pending** covers
queued work or an acknowledged provider operation awaiting a receipt. An uncertain
submission or mismatched receipt is **Outcome unknown** and remains in recovery.

The worker queries QuickBooks by the deterministic journal document number and
verifies the full Meridian key on the returned document. For an ambiguous create,
a successful empty lookup can authorize a replay using the identical
`requestid` and body while QuickBooks duplicate journal number protection is
enabled. Duplicate faults and mismatched documents stay in recovery. Use the
provider trace ID and the exact Meridian key when investigating an exception.

### Correct, reverse or retain evidence

- **Create corrective package** starts a separately certified and approved package
  for definitively rejected journals. Select a certified mapping and enter the
  reason for the correction. Accepted or uncertain journals remain outside it.
- **Create reversal package** takes the ID of an approved and posted Meridian
  reversal of a fully accepted journal. The new package reuses the original
  external accounts and dimensions and retains both journal identities. Create
  and approve the ledger reversal through the governed Meridian journal workflow.
- **Download audit package** exports a versioned JSON snapshot of the retained
  payload, decisions, document keys, provider receipts and line outcomes. The
  filename includes a digest prefix and the response includes the full
  `X-Content-SHA256`. A later observation creates a new audit snapshot.
- A book that requires confirmation needs full receipts for all eligible journals
  in the period before hard close or final report certification/release. Fiscal close
  applies the check to its constituent periods. This includes journals posted after an earlier export. Soft close and draft reports
  continue under their existing accounting controls.

The first QuickBooks posting adapter covers US, single-currency USD realms and
exact cent amounts. It supports a class per line and one location throughout a
journal where the provider preferences allow them. Accounts requiring a customer,
vendor, or tax treatment are outside this posting contract. QuickBooks single
creates return document IDs and trace IDs. The provider batch ID is empty.

Provider evidence is **synthetic-verified** for the PostgreSQL outbox and HTTP
recovery cases and **live-untested** for Intuit sandbox and production. See the
[JournalEntry reference](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/journalentry)
and [Intuit request ID guidance](https://static.developer.intuit.com/output_html/qbo/docs/learn/learn-basic-field-definitions.html).

## Bounded onboarding

Accounting → External GL reconciliation includes **Bounded onboarding**. Create a workspace for
one retained entity and ledger book, an explicit financial account population (account GUIDs), and
an inclusive date range. Account membership and the book profile's tenant/company ownership must
already be established. The signed-in creator becomes the onboarding owner; scope stays fixed.

The owner defines required dates, balance/position/NAV tolerances, required comparison categories,
coverage threshold, independent reviewer identities and review criteria. Every required date needs
a retained comparison under the current criteria. Missing required sources always block readiness,
including when the configured coverage floor is below 100 percent.

1. Prepare one required date at a time: retain its external import, certify its mapping and run
   the existing account opening and provider/ledger reconciliations. Onboarding source selection
   lists the current retained import and mapping content versions; it does not fetch new data
   automatically.
2. Capture that date before refreshing source workflows for the next date. The onboarding
   selector uses current inputs and retains every captured payload. Inspect source payloads,
   hashes, mapping identity, coverage and balance, position and NAV differences. Assign owners and
   supporting retained evidence, then repeat for the next required date.
3. Correct exceptions in their owning workflow, then capture again. A correction appends a new
   result; it never rewrites the earlier comparison. Missing rows or sources cannot mark an
   exception resolved. A clean later date does not clear an unresolved earlier required date.
   To correct an earlier date, prepare that date's source inputs again before the corrective capture.
4. Designated reviewers sign in and record **Approved** or **Changes requested**, with rationale
   and retained evidence. Difference-owner changes, criteria changes and new comparisons invalidate previous
   revision approvals. The owner cannot act as an independent reviewer.
5. Freeze and download the readiness packet. It contains the fixed scope, criteria history, full
   snapshots, comparisons, unresolved differences by required date, missing sources, assignments
   and reviewer decisions. A blocked packet remains visibly blocked. Subsequent work does not
   change its contents or SHA-256 hash. Use **Replay retained comparison** to verify historical
   results without reading newer imports or mappings.

The executable multi-period example is `OnboardingWorkspaceServiceTests`: January starts with
balance/position differences and missing NAV, February retains a balance difference and introduces
a NAV difference while the position resolves, and March clears the differences. January and
February then receive corrective captures before independent review. Reopening the durable store
and changing subsequent inputs, assignments or criteria leaves prior results and the frozen packet
unchanged. `AccountingSystemIntegrationServiceTests.Onboarding` verifies real GL reconciliation
capture and full-precision mapping/source retention.

Run the onboarding acceptance cases with
`dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~Onboarding`.
The cases also check foreign-scope refusal, concurrent updates, missing sources, retained-content
corruption, historical economic dates and exact-decimal packet downloads.

A readiness packet supplies evidence for an accounting-authority decision. Journal posting uses
the book policy and governed package approvals above.

## Prerequisites and execution context

Complete [preflight](preflight-checklist.md) and use a signed-in operator in the intended company,
fund/account, ledger book, and accounting period. Provider connection changes require
`ManageCredentials`. Import preview/reads require `AdminMaintenance` or `ManageFundStructure`;
creating and certifying export packages require `AdminMaintenance` plus the scoped workflow
evidence described below. Possessing a provider credential does not grant Meridian workflow access.

The procedure uses the Windows browser/WPF workstation and its current loopback host. For API
inspection, use PowerShell 7 and the [preflight operator session](preflight-checklist.md#authenticated-evidence-collection)
in a separate terminal. Perform mutations through the governed UI or a client that supplies the
session's CSRF protection and the exact request scope; a bare endpoint path is not a complete request.

## Configure and verify

Save credentials through Settings / provider connections. The provider credential
catalog supplies the required fields; the encrypted provider vault owns secrets.
Refresh tokens rotate in that vault before further reads. Do not put secrets in
configuration JSON, evidence links, source control, or support packets.

Rotation retains a complete credential snapshot, including credentials initially
read from environment variables, in both the encrypted primary and recovery vault.
Once a replacement token arrives, caller cancellation does not cancel its save.
The vault must be writable; a failed rotation save stops the import before further
provider reads. Repair storage access and verify the retained credentials before
retrying; obtain fresh consent if the provider has invalidated an unretained token.

| Provider | Required fields | Provider prerequisites |
| --- | --- | --- |
| Xero | `ClientId`, `ClientSecret`, `RefreshToken`, `TenantId` | OAuth consent for the selected organisation, `offline_access`, `accounting.settings.read`, `accounting.journals.read`, `accounting.reports.read`; authorising user and app must have Journals/report access. |
| NetSuite | `ClientId`, `ClientSecret`, `RefreshToken`, `AccountId`, `SubsidiaryId`, `AccountingBookId` | OAuth 2.0 REST Web Services access and a role allowed to query the account, subsidiary, currency, primary accounting book, transaction and accounting-line records through SuiteQL. |

`CompanyName` is optional. NetSuite account IDs such as `123_SB1` resolve only to
their account-specific `suitetalk.api.netsuite.com` host; arbitrary URLs are not
accepted. Subsidiary/book identifiers must be positive integers. Configure one
credential record per provider deployment. Multiple simultaneous external
connections for a single provider are outside this adapter's current scope.

Connection verification exchanges the token and reads the selected organisation
or subsidiary/book. It does not certify all import permissions. Run a complete
import for the intended period to verify journal/report access.
The connection lifecycle records one verification result with the requesting
operator's identity. Imports record their own verification result. Replacing any
credentials clears verification, including replacements that keep the same external
company. Successful verification or a complete successful import is required before
export review can resume.
Token saves compare the expected connection atomically under the vault writer lock.
Every credential save changes an opaque generation identifier; import and verification
results can only update that same generation. Replacing credentials during an in-flight
request therefore preserves the operator's replacement and blocks the stale operation.
Retry the import or verification against the current connection after replacement.

## Import semantics and boundaries

Use `POST /api/accounting-system/import/preview` with an explicit provider, ledger book,
accounting/access scope, and inclusive `PeriodStart` / `PeriodEnd`. Retained imports
must use `PersistPreview=true` before export review. Preview-only results do not
replace retained evidence. The integration service supplies scoped content hashes.

Retained imports, mapping profiles and export packages (with their certifications) are written
under `workstation/accounting/external-gl/` in the configured data root and reloaded at startup,
so they survive a host restart. Each collection has an atomically replaced index over
immutable documents in the `revisions` directory. Existing single-version collections are
readable as the first revision and migrate on the next successful write. A legacy source
without a verified company identity needs a fresh import before policy certification.
Back up the registration, indexes and revision files together. A missing or unreadable
registered collection or document blocks the affected workflow. Restore the complete
snapshot before continuing. This is single-host storage. Keep one data root per deployment
and do not share it between hosts.

- Xero reads the chart, accrual Journals and TrialBalance report. Journals are
  scanned by journal-number offset, including backdated entries, then filtered to
  the requested accounting dates. Report account attributes identify accounts;
  the YTD debit/credit columns provide balances in organisation base currency.
  The organisation's financial year-end determines the income-statement start.
  Account `SystemAccount=RETAINEDEARNINGS` identifies prior-year carry-forward;
  income-statement imports require that identity to be unambiguous.
  The import does not substitute manual journals for full GL journal access.
- NetSuite reads posted accounting lines for one subsidiary and its primary
  accounting book, in subsidiary base currency. Its standard date-based accrual
  Trial Balance uses calendar-year-to-date balances for Income, Expense, Other
  Income, Other Expense and Cost of Goods Sold. Prior-calendar-year net income or
  loss is added to cumulative direct postings in the system retained-earnings
  account. Other balance-sheet accounts remain cumulative through the end date.
  The adapter reads cumulative and prior-year amounts together under the same
  subsidiary, book and end-date filters. The requested journal start does not
  change the trial-balance year boundary, including when a request spans years.
  Period-end journals (`PEJrnl`) are excluded from both populations because they
  belong to the separate post-closing report.
- NetSuite identifies system retained earnings from Account `sspecacct`
  (`RetEarnings`), not an account name, account number or a residual used to force
  balance. Missing, ambiguous, inactive or non-equity system identity fails the
  import. The role must expose that metadata and all accounting rows in the
  selected scope; use an unrestricted accounting role for report comparison.
  Report basis and retained-earnings identity appear in trial-balance evidence.
  Report customisations, consolidated eliminations, secondary books, cash-basis,
  period-based and post-closing reporting remain unsupported. Reconcile to the
  provider's standard Trial Balance for the same subsidiary, primary book and
  As of date, with Report by Period disabled, before certifying a review package.
- NetSuite SuiteQL uses POST only for read queries; no record-write URL exists in
  this adapter. Pages use a fixed 1,000-row limit and locally computed offsets.
  The chart includes only accounts assigned to the selected subsidiary, or to an
  ancestor with Include Children enabled. The role must expose the ancestor chain;
  unavailable or cyclic hierarchy evidence fails the import. Accounts without a
  number use the stable `netsuite-account:{internalId}` code. Xero accounts without
  a code similarly use `xero-account:{accountId}`. Map these codes explicitly in
  Meridian; ambiguous duplicate codes are rejected.
- Xero GET reads retry HTTP 429 responses at the same cursor when `Retry-After`
  supplies a valid delay or HTTP date. Each read allows up to three retries and a
  maximum two-minute delay per retry. Waiting is cancellable. Missing or invalid
  hints, longer daily-limit delays and exhausted retries fail the import. Token
  exchanges and NetSuite requests are not automatically retried.
- Unrecovered rate limits, expired consent, permission errors, malformed amounts, duplicate
  identities, incomplete pagination, unbalanced journals or trial balances, and
  negative or two-sided trial-balance amounts fail the entire
  import. No partial result replaces the last retained import. Requests are
  cancellable. HTTP timeouts record a sanitized provider failure; cancellation
  requested by the caller remains cancellation. A failed or cancelled read may
  already have rotated a refresh token.
- Xero imports stop with an error after 1,000 nonempty journal pages; NetSuite
  stops with an error if additional rows remain beyond the REST SuiteQL
  100,000-row ceiling. Narrow or repair the provider source before retrying;
  these limits never return a silently truncated success.

Retained imports carry a typed trial-balance basis separately from the requested
journal/export dates. Reconciliation reads Meridian history through the as-of
date, keeps cumulative balance-sheet activity, and moves income/expense activity
before the provider's report year into retained earnings for comparison. This is
a report projection, not a ledger mutation. Date filtering applies to each journal,
using its accounting effective date, with UTC event dates only for legacy entries.
This includes late-posted journals and periods that cut through a month. Export review uses only
gross activity within the requested inclusive dates; opening balances and report
carry-forward amounts never become generated export activity. The import and
reconciliation hashes retain this distinction and invalidate stale certifications.
Provider and Meridian ledger-book currencies must match, including for zero balances
omitted from a provider report. Equal numeric amounts in different currencies remain
reconciliation breaks. Export review retains Meridian's currency and provider
certification blocks mismatches even when balanced reconciliation is not requested;
this adapter does not perform currency conversion.
Both provider reports use accrual accounting. Reconciliation and each export boundary
require a resolved Meridian book with Primary or Gaap accounting basis. Cash, Tax,
Statutory and unresolved book bases are unsupported and are rejected even when
numeric balances match or balanced reconciliation is not requested. Xero wage and
superannuation expense account types participate in the income-year roll-forward.
Meridian's period-close closing journals and their reversals are excluded from both
provider-basis totals and export activity. The report projection derives retained
earnings from underlying income activity, so a completed monthly close cannot erase
current-year income or double-count earlier carry-forward.

Certified account mappings resolve imported account identities to Meridian account
names before comparison, including income and retained-earnings classification.
Thus `Assets:Cash` can reconcile with a differently numbered Xero/NetSuite account.
Mappings must belong to the same provider, fund, ledger book and access scope.
Current support requires unambiguous one-to-one mappings; many-to-one allocations,
missing external identities and collisions with other account names are rejected.
Export creation, certification and manifest reads use the package's selected mapping
profile even when another certified profile is newer.

## Reconcile a trial-balance file from any general ledger

Ledgers without a connector can still be reconciled. Export a trial balance to CSV or Excel (`.xlsx`) and
exchange it through the `meridian.trial-balance` v1 contract, provider id `trial-balance-file`.
The file is retained as external evidence only. Accepting it never posts, adjusts or
restates Meridian journals, and posting stays disabled for this provider.

### In the workstation

Open **Accounting → Trial balance file** (`/accounting/reconciliation/trial-balance-file`).

1. Choose the ledger book. The link keeps the book, so a saved link returns to its current comparison.
2. Choose the CSV or Excel file and the accounting period. State whether the amounts are balances at the period
   end or activity during the period, and how amounts are written.
3. Match source columns to fields when the file does not use the contract's column names. Select
   **Use** to take a column whose heading matches a known name; nothing is filled in for you. The next file
   starts from the last accepted choices, except the period dates. A heading that states which balance it holds,
   such as *Closing balance* or *YTD debit*, is never suggested, because you state what the balances measure.
4. Preview. Fix anything marked *Must fix*, then select **Accept as evidence**.
5. Read the comparison. It lists only accounts that differ until you include the ones that agree.
6. Under **Account pairings**, pair accounts that do not share a code, enter a review reference and
   certify them. Certifying needs the `AdminMaintenance` permission; the other steps need
   `AdminMaintenance` or `ManageFundStructure`.

**Accepted files** lists every receipt with its rows. **Export Meridian's trial balance** writes posted
balances in the same format. The desktop application does not have this page.

**How pairings apply.** Only a certified mapping for the same book is used, for both balance scopes.
A paired account that is absent from a file is skipped, because files often leave out zero balances;
its Meridian balance is then reported as missing from the file. Two Meridian accounts paired with one
external account stop the comparison with `409` until the pairing is corrected. The comparison names
the mapping it used in `AppliedMappingProfileId` and counts the paired accounts in `MappedAccountCount`.

### Routes

| Step | Route | Effect |
| --- | --- | --- |
| Preview | `POST /api/accounting-system/trial-balance-files/preview` | Read-only. Returns rows, findings by row and field, totals per currency, a classification and a `PreviewToken`. |
| Inspect | `POST /api/accounting-system/trial-balance-files/inspect` | Read-only. Returns a file's columns, first five rows and column suggestions. Keeps nothing. |
| Accept | `POST /api/accounting-system/trial-balance-files/accept` | Retains a receipt, then publishes the file as the scope's latest `trial-balance-file` import. |
| Reconcile | `GET /api/accounting-system/reconciliation/latest?providerId=trial-balance-file&fundProfileId=…&ledgerBookId=…` | Uses the existing comparison against posted balances. |
| Receipts | `GET /api/accounting-system/trial-balance-files/receipts` | Lists every accepted file for the scope, newest first, including superseded revisions. |
| Export | `POST /api/accounting-system/trial-balance-files/export` | Read-only. Writes Meridian's posted balances in the same contract, on the reconciliation basis, with stated limitations. Set `includeParquet` to also receive the rows as Parquet with exact decimals. |

**Contract.** Each row is one account's balance in one native currency on one as-of date.
Columns: `account_code`, `account_name`, `account_type`
(`Asset|Liability|Equity|Revenue|Expense`), `currency` (ISO 4217) and `as_of_date`
(`yyyy-MM-dd`, equal to `PeriodEnd`). The default `DebitCreditColumns` convention also
needs `debit` and `credit`. The `SignedBalanceDebitPositive` and
`SignedBalanceCreditPositive` conventions need one `balance` column instead.
`schema_version`, `external_account_id` and `source_record_id` are optional. When
`external_account_id` is blank, the account code is used. Vendor layouts bind through
`ColumnMap`, which maps a contract field to a source header. The map does no evaluation
or expression transformation. Columns outside the contract are reported as unread.

**Excel workbooks.** Send the bytes as `workbookBase64` and leave `content` empty. The first visible
worksheet is read under the limits in [Exchange workbooks](../reference/exchange-workbooks.md), and the
findings say which one. Typed dates and numbers are read exactly. A formula, an error or an inexact number
in a column that is read rejects its row (`FORMULA_CELL`, `CELL_ERROR`, `INEXACT_NUMBER`), so the file is
blocked until values are pasted in. The export is still CSV or Parquet.

**Reading rules.**
- Amounts must be invariant decimals. Grouping separators, currency symbols, parentheses
  and exponents are rejected rather than guessed.
- A blank amount is missing. It is never read as zero.
- The source states the account type; the parser never infers it from the account name.
- An account code appears once. Repeats are rejected, never aggregated.
- Totals are kept per currency and must balance per currency. USD and EUR are never added together.
- Any rejected row blocks acceptance, because a partial trial balance is not a trial balance.
  Fix the file and preview it again.
- Limits: 5 MiB, 50,000 rows and 64 KiB per line.
- Text that starts with `=`, `+` or `@` is kept as literal text with a warning.

**Balance scope.** You state the scope; it is not inferred.
- `PeriodActivity` compares activity between `PeriodStart` and `PeriodEnd`.
- `CumulativeBalances` compares balances at period end. It needs `FiscalYearStart`.
  When the file has revenue or expense rows, it also needs an Equity
  `RetainedEarningsAccountCode`. It also needs a Primary or Gaap ledger book.
  Earlier-year results roll into retained earnings, and period-close journals are
  excluded, as in connector reconciliation.

**Binding, duplicates and corrections.** The `PreviewToken` hashes all of the following.
Acceptance with anything different is refused as stale until you preview again.
- the file bytes
- every interpretation choice: column map, sign convention, scope, fiscal-year start and
  retained-earnings account
- the destination: fund, ledger book, period and tenant/company from the session
- the scope's retained trial balance

Preview classifies the file:
- `New`: no file has been accepted for this period.
- `Unchanged`: this file and reading are already the current trial balance. Accept returns
  the existing receipt with `AlreadyAccepted=true` and writes nothing.
- `Revision`: a different file was accepted for the same period end. Accepting supersedes
  it for reconciliation. The original receipt and its rows stay retained, and the new
  receipt records `SupersedesContentSha256`.

**Scope and currency checks.** A ledger book from another fund profile is refused.
Balances in a currency other than the book currency are accepted with a warning. They
show as currency variances and are never converted. Equal row counts do not mean a
match: every account is compared by amount.

Receipts are retained with the other external-GL state in `trial-balance-file-receipts.json`.
Each receipt keeps the column map, fiscal-year start and retained-earnings account the file was read
with. Receipts accepted before these fields existed do not have them.
A receipt is written before its import is published. If the process stops between the
two writes, preview and accept the same file again to republish it.

## Provider-owned export checks

Normal mapping certification, human-origin checks, exact package/period/book
approval evidence, generated-line provenance, and reconciliation safeguards still
apply. The provider additionally requires a retained live import for the current
external connection, same ledger book and exact period, and balanced export lines
targeting active imported accounts in the imported currency. Export review lines
retain gross account activity, so a line can contain both debit and credit totals;
this does not make it an external posting instruction.

Each required control must have its own exact retained approval reference:

```text
approval:external-gl-provider:{provider}:{control}:import:{importId}:ledger-book:{ledgerBookId}:{yyyy-MM-dd-start}:{yyyy-MM-dd-end}
```

| Provider | Required control identifiers |
| --- | --- |
| Xero | `tracking-category-options`, `contact-mapping`, `tax-rate-mapping`, `bank-account-scope` |
| NetSuite | `subsidiary-scope`, `classification-segments`, `entity-mapping`, `intercompany-controls` |

These references represent retained human review evidence, including a documented
not-applicable conclusion where appropriate. Their presence validates the review
contract; it is not a claim that Xero or Oracle has approved the integration.
Supply them when creating the review package. The existing certification action
still requires the human approver's package-specific certification evidence.
Do not invent approval references to make a blocked package appear ready.

The provider checks run at package creation, certification, and manifest read.
All three boundaries require the current credential record to be verified; replacing
the client ID, client secret or refresh token blocks even a previously certified
package until verification succeeds. A failed verification also blocks review.
Changing the external connection or retaining a new import invalidates old
provider-control references; create a new review package with fresh evidence.
Live posting stays disabled even after successful certification.

## Expected result and failure recovery

A successful retained import identifies the provider connection generation, exact scope/period,
and content hashes. Reconciliation matches the provider's stated trial-balance basis; an export
review package retains its own mapping and approval references. Certification still leaves
`SupportsPosting=false`. Retain the import/reconciliation/package identifiers and evidence before
replacing credentials or importing a new period.

| Failure | Next action |
| --- | --- |
| `401/403` or missing accounting scope | Correct the operator session, permissions, company/fund/book assignment, and exact period. |
| Token rotation cannot be retained | Repair primary/recovery vault storage; verify the retained credential generation before another provider read. |
| Expired consent or provider permission/entitlement error | Restore the selected organisation/subsidiary/book access, verify the connection, then rerun the full period import. |
| Incomplete pages, unsupported report basis, unbalanced totals, or currency mismatch | Preserve the failed evidence and repair/narrow the source or supported scope. No partial import can replace the last accepted one. |
| Review invalidated after credential/import replacement | Verify the current generation and create fresh package-specific review evidence; stale approvals cannot certify the replacement. |

## Validation evidence

`ExternalGlLiveProviderTests`, `ExternalGlFailureBoundaryTests`, `NetSuiteTrialBalanceTests`,
`ExternalGlCredentialRecoveryTests`, `ExternalGlConnectionLifecycleTests`,
`ExternalGlRateLimitTests`, `ExternalGlScopeTests`, and the shared
`AccountingSystemIntegrationServiceTests` live-provider/period cases exercise credentialed HTTP
request/response contracts, pagination, safe failure, scoped evidence, and the
controlled export path without tenant secrets. They are transport contract tests,
not a live customer-tenant attestation. Deployment owners must retain the actual
credentialed import and provider-report reconciliation evidence before approving
their own export package. Multi-year regressions cover all five income-statement
types, calendar-year boundaries, profit and loss carry-forward, direct retained
postings, offsetting prior-year accounts, account renaming, scope filters,
period-end journal exclusion, invalid identity and malformed aggregates. The
normalization creates report evidence only; no synthetic closing journal is posted.
Additional regressions cover cancellation immediately after token rotation followed
by primary-vault corruption, environment credential migration, unnumbered charts,
inherited subsidiary accounts, multi-period reconciliation, Xero fiscal boundaries,
partial-month exports, and certification invalidation after gross activity changes.
Credential replacement regressions cover creation, certification and manifest reads;
real-vault tests require one verification audit event with the requesting actor.
Rate-limit regressions cover delta and HTTP-date delays, unchanged pagination cursors,
retry exhaustion, daily limits, malformed hints and cancellation during the wait.
`ExternalGlCredentialConcurrencyTests` pause token exchanges and provider reads while
another vault instance replaces credentials, proving that stale rotations and
verification results cannot overwrite or verify that replacement. Reconciliation
tests use real period-close projections and reversals, different internal/external
account names, and a competing certified mapping profile.

`TrialBalanceFileParserTests` and the `TrialBalanceFile_*` cases in
`AccountingSystemIntegrationServiceTests` cover the trial-balance file contract. They test
balanced and unbalanced journals, separate USD and EUR totals, a blank amount read as
missing rather than zero, and non-invariant amounts. They also cover signed conventions,
repeated accounts, vendor column maps and layout drift, stale previews, repeated accepts,
revisions that keep the original receipt, equal row counts with different amounts,
out-of-scope ledger books, foreign-currency balances, restart persistence, and
Meridian export → re-import → zero-break reconciliation for both balance scopes.

Issue #2752 originally referred to `docs/status/accounting-productization-checklist.md`.
That historical snapshot is retained in the [archived checklist](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/summaries/accounting-productization-checklist.md).
Current acceptance detail is retained in the [production-readiness history](../product/history/production-readiness-2026-11-14.md#acct-checklist-06-external-gl-provider-depth); open work is tracked in the [production-readiness TODO](../product/implementation-todo-list.md).
Implementation acceptance requires passing validation on the current PR head;
contract tests do not constitute customer-tenant smoke tests or vendor approval.

Protocol references: [Xero Accounting OpenAPI](https://github.com/XeroAPI/Xero-OpenAPI/blob/master/xero_accounting.yaml),
[Xero journal pagination](https://developer.xero.com/documentation/best-practices/api-call-efficiencies/rate-limits),
[NetSuite SuiteQL REST](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/section_157909186990.html),
[NetSuite Trial Balance semantics](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/section_N1520986.html),
[NetSuite system retained earnings](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/section_N1457773.html),
[NetSuite Account analytics metadata](https://www.netsuite.com/help/helpcenter/en_US/srbrowser/Browser2020_2/analytics/record/account.html),
[NetSuite subsidiary account assignments](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/section_N1440518.html),
[NetSuite multiselect filtering](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/article_1029114633.html),
[NetSuite reports and period-end journals](https://docs.oracle.com/en/cloud/saas/netsuite/ns-online-help/section_1513210940.html),
and [NetSuite OAuth](https://blogs.oracle.com/developers/netsuite-as-oidc-provider).
