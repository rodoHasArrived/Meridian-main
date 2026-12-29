---
title: Statement Reconciliation Report Operations
status: active
owner: financial-operations
reviewed: 2026-12-28
audience: operators
---

# Statement Reconciliation Report Operations

Use this authoritative intake adapter for retained broker or custodian statement ingestion,
server-resolved accounting scope, Evidence Vault linkage, publication into the canonical
reconciliation queue, Operations Continuity linkage, and hash-verifiable JSON/CSV reconciliation
support artifacts. It is not end-to-end statement-to-delivery automation.
For bank statements, start with the [bank statement lifecycle](#bank-statement-lifecycle-at-a-glance),
which covers preview, publication, recovery, ledger comparison and casework.

The adapter automatically starts or reuses the exact non-closed Operations Continuity workflow and
publishes statement break/case obligations into the existing governed queue. It does not perform
accounting posting, ledger or close controls, reporting certification, maker-checker approval,
client PDF/XLSX rendering, release, distribution, or delivery-receipt retention. A `Completed`
response proves the bounded intake and casework handoff described below; it does not prove any of
those downstream outcomes.

## Prerequisites and execution context

- Start the intended host and sign in using [Operator Preflight](preflight-checklist.md#authenticated-evidence-collection).
  The examples below use PowerShell 7 in that procedure's second terminal, with its
  `$meridianBaseUrl` and in-memory `$operatorSession`. For an installed release, use the existing
  host URL; do not launch a second process against the same data root.
- Start/resume requires one of `AdminMaintenance`, `ManageDirectLending`, or
  `ModifySecurityMaster`. Status/artifact reads also accept `ViewDirectLending` or
  `ViewSecurityMaster`. The account must have the intended tenant and company, and own the
  referenced fund-account scope. An API key alone does not establish those identities.
- Confirm the active account/institution/external-account binding, exactly one primary ledger
  book, and the exact open accounting period before upload. Collect the original statement and
  approved connector/mapping/tolerance choices; do not modify the file to force an import.
- For production, satisfy the [statement authority prerequisites](#production-persistence-and-restart-authority)
  and retain the coordinated database/file recovery set. Identify a restricted evidence directory
  and the operator responsible for resolving the resulting queue items.

## Start the workflow

Send authenticated `multipart/form-data` to
`POST /api/workstation/reconciliation/statement-reconciliation-report`. The workstation session
supplies the tenant, company, and operator identity; never send an actor or tenant override in the
form.

Required form fields:

- `file`: non-empty statement file accepted by the statement-connector ingress policy.
- `sourceInstitution`: broker or custodian name.
- `fundAccountId`: Meridian fund-account scope.
- `externalAccountId`: provider-side account scope.
- `periodStart` and `periodEnd`: `YYYY-MM-DD`; end must not precede start.

Optional fields are `sourceKind` (`broker` by default), `connectorId`, `mappingProfileId`, and
`toleranceProfileId`. Connector, mapping, and tolerance policy are part of the workflow identity, so
changing one creates a distinct workflow even when the statement bytes are unchanged.
An optional exact-scope constraint may be supplied only as the complete set `fundProfileId`,
`ledgerBookId`, `accountingPeriodId`, and `asOfDate`; partial scope input is rejected.

Start probes the canonical scoped identity plus retained pre-rename and pre-scope compatibility
identities. Exactly one matching retained workflow is reused after its input hash and tenant/company
scope are verified; a newly resolved accounting scope is bound atomically when the retained
workflow predates that field. Multiple matching authorities or a conflicting retained identity or
scope fail closed instead of selecting one by search order.

Before retaining the input, the server confirms that `fundAccountId` is active and bound to the
submitted institution and external account, resolves its authenticated tenant/company-owned fund,
selects exactly one primary ledger book, and requires one open ledger period whose dates exactly
match the statement period. A caller-supplied accounting scope is a constraint to verify, not an
authority override. Record the returned `accountingScope` and `operationsWorkflowId` with the
workflow evidence.

The start response is `201` when the reconciliation report completes immediately, `202` when
reconciliation or another durable stage remains, or `500` with the retained workflow projection
when a durable stage fails. Pre-retention account, ledger-book, or period mismatch or ambiguity
returns `409`; a missing intake-authority dependency, missing production statement authority, or
unavailable production authority returns `503` without falling back to local files. A closed or ambiguous exact
Operations workflow or incomplete queue publication fails after retention and returns the retained
`Failed` projection with `500`. Record `workflowId`, `statusRoute`, and `resumeRoute` from the
response when a workflow was retained.

### Authenticated upload example

This request retains the submitted statement and can create reconciliation casework. Use the
reviewed statement and exact account/period values from the prerequisites. The HTTP client builds
the multipart boundary; do not set `Content-Type` manually. Cookie-authenticated mutations also
require the `mdc-csrf` cookie value in `X-CSRF-Token`; keep both session and token in memory.

```powershell
$statementCsrfToken = $operatorSession.Cookies.GetCookies([uri]$meridianBaseUrl)['mdc-csrf'].Value
if (-not $statementCsrfToken) { throw 'Sign in again to obtain the CSRF cookie.' }
$statementForm = @{
    file = Get-Item -LiteralPath (Read-Host 'Approved statement file path') -ErrorAction Stop
    sourceInstitution = Read-Host 'Retained institution name'
    fundAccountId = Read-Host 'Meridian fund-account ID'
    externalAccountId = Read-Host 'Provider account ID'
    periodStart = Read-Host 'Exact period start (YYYY-MM-DD)'
    periodEnd = Read-Host 'Exact period end (YYYY-MM-DD)'
}
$statementWorkflow = Invoke-RestMethod `
    "$meridianBaseUrl/api/workstation/reconciliation/statement-reconciliation-report" `
    -Method Post -WebSession $operatorSession -Form $statementForm `
    -Headers @{ 'X-CSRF-Token' = $statementCsrfToken } `
    -SkipHttpErrorCheck -StatusCodeVariable statementHttpStatus -ErrorAction Stop
$statementHttpStatus
$statementWorkflow
```

Add optional connector/mapping/tolerance or complete exact-scope fields to `$statementForm` before
sending when the review requires them. `-SkipHttpErrorCheck` preserves a retained `Failed` response
for inspection; it does not make an HTTP error successful. For `400`, correct the named form or
ingress-policy error. For `401/403`, check the current session, matching CSRF token, permission, and scope. For `409/503`,
follow the authority recovery steps below. After `500`, inspect the returned workflow and use its
recorded resume route once the failure is corrected. For `429`, respect the retry interval. A lost
response leaves the outcome uncertain: repeat the exact original content and scope so identity
reuse can recover retained state; do not change the file or business identity to force a new run.

## Choose and change tolerance profiles

A tolerance profile decides how far a statement row may differ from Meridian's records and still
match. It is part of the workflow identity, and each run records the profile id **and version** it
was matched with, so a later change never alters what an earlier run meant.

**Choose.** Leave `toleranceProfileId` empty to use the built-in `statement-default` profile, or
name another profile. List what exists, with versions and thresholds, under
**Settings → Operations → Statement tolerance profiles** or with
`GET /api/reconciliation/tolerance-profiles` (statement-run readers may call it). A run or fetch
schedule that names an unknown profile is refused when the schedule is saved.

**Create.** One person with `ModifyConfig` can create a new profile with any limits, however wide, and
statement runs and fetch schedules can name it straight away. No second person approves it; only
loosening an existing profile needs that. The reason and author are kept in the audit trail, so review
new profiles there.

**Change.** Changing a profile needs `ModifyConfig`. It never edits a version; it adds one:

1. Open the profile in **Settings → Operations** and select **Preview impact** (or call
   `POST /api/reconciliation/tolerance-profiles/{profileId}/preview`). The preview lists each
   threshold that becomes tighter or looser, the fetch schedules that name the profile, how many
   retained imports used it, and what it cannot establish. It saves nothing.
2. Give a reason. It is retained with the version.
3. If any threshold widens what matches, confirm the loosening. Without that confirmation the save
   is refused with `loosening_not_acknowledged`. A looser profile can turn differences that are
   breaks today into matches on later runs.
4. Save. A change that only narrows what matches becomes the next version at once. It keeps the
   effective date of the version it narrows, so statement periods before that date stay on the version
   already in force for them. A confirmed
   loosening does not: it waits as a **pending** revision and changes no run until someone else
   approves it (`POST /api/reconciliation/tolerance-profiles/{profileId}/pending/approve`). Its maker
   cannot approve it (`self_approval`), and only one loosening can wait at a time
   (`pending_revision_exists`). Withdraw it with `.../pending/withdraw` and a reason. When a later
   version is approved but not yet in force, the pending loosening also lists its change from the
   version in force today (`inForceVersion`, `changesFromInForce`), so the approver sees what today's
   limits would become if they approve it from today.
5. The approver chooses an **effective date**: the first statement period end the new version applies
   to. Left blank, it is the later of the approval date and the date the current version starts
   (`defaultEffectiveFrom`), so approving a second change never brings an earlier, future-dated
   loosening forward. An earlier date must be confirmed (`acknowledgeEarlierPeriods`). Without that the
   approval is refused with `effective_date_in_past` when it reaches periods that have already ended, or
   `effective_date_before_current_version` when it only starts before the current version does. Before
   confirming, read the changes shown for that date: they compare the proposal with the version in force
   on it and every later version it replaces (`inForcePeriods`). The refusal message lists the same
   changes, and the audit trail records the confirmation. The next statement run for a period on or after that date uses the new version without a
   restart. Runs already retained keep their recorded version; rerun a statement deliberately if the
   new thresholds should apply to it.

If a save returns `stale_version`, someone else added a version first: reload and preview again. If an
approval or withdrawal returns `stale_pending_revision`, reload first. If a different proposal is now
waiting, review its thresholds before deciding; your earlier decision was not applied. If the profile
changed after the loosening was proposed, withdraw it and propose it again against the current version.

**Profile-wide settings.** Two settings sit beside the rules:

- **Candidate window** (`candidateDateWindowDays`, default 2): business days either side of a trade date
  within which an unmatched transaction pair is still offered to an operator as a candidate. Widening
  it is a loosening.
- **Limit on differences accepted inside tolerance** (`absorbedVarianceCap`, default none): the most one
  run may accept inside tolerance in total, summed over the absolute money differences of its
  within-tolerance matches. Each run's detail shows that total, how many matches made it up and the
  largest one. A run above the limit raises one `TOLERANCE_AGGREGATE_EXCEEDED` break that cites every
  absorbed match; the matches stay matched and nothing posts. Raising or removing the limit is a
  loosening. Totals are kept per currency: a match with no FX rate to the base currency stays in its own
  currency and is never added to the base-currency total. When a limit is set and some differences cannot
  be converted, the run raises `TOLERANCE_AGGREGATE_NOT_COMPARABLE` instead, because the limit could not
  be checked. Load the missing rate and rerun, or review the cited matches.

**Position value.** A position rule can allow a value difference as a fixed amount, as basis points of
Meridian's value (`basisPointMarketValueTolerance`), or both; the larger applies. For example, `1` and
`10` allow the larger of 1.00 and 0.10%. Price is compared too. With basis points set, a stated price may differ
by the same basis points, or by the price tolerance if that is larger. The fixed amount never widens a stated
price, so on a small position a price difference can still be a break when the value difference is allowed.
Prices worked out from value and quantity on both sides are not checked again. Without basis points, a price
tolerance of zero still rejects any value difference, because the implied price differs as well. The built-in profile allows no value difference.
Adding or raising the basis points is a loosening.

Check two things before approving basis points on a rule that had none:

- **It also switches on the whole fixed amount.** Without basis points, a price tolerance of zero stops the
  fixed amount from allowing anything. Once they are set, even at 0.01, prices worked out on both sides are no
  longer checked, so a rule with a fixed amount of `1000` starts allowing differences up to 1000. The proposed
  change shows only the basis points (none to 0.01), so read the rule's fixed amount as well.
- **A price beside a stated market value is not checked.** When the statement file has its own market value
  column, its price may be per 100 face, so Meridian works the price out from value and quantity instead.

The setting has no effect on a position for which
Meridian holds no market value; those still match on quantity alone.

**Which currency limits are in.** Broker and custodian runs compare in US dollars, so their rule amounts
and the run limit are US dollar amounts. A bank-statement run compares in the account's own currency, so
a cash rule of 100 on a yen account allows 100 yen. The run limit is different: it stays in the base
currency of the ledger book the statement belongs to. When the account is in another currency, the run
converts its total at the reconciliation rate for the period end and states that rate on the break. With
no dated rate, or no known base currency, it raises `TOLERANCE_AGGREGATE_NOT_COMPARABLE` for review.

**Business days.** Settlement windows of a day or more and the candidate window count business days
(weekends excluded), so a Friday settlement booked on Monday is one day apart. This applies to every
profile, existing ones included, without a new version or an approval: an existing profile with a
one-day settlement window now matches a Friday settlement booked on Monday, which it used to break.
A bank run checks connected bank-feed payments over the same window. Statement runs use the
weekends-only calendar, not the holiday file, so a later holiday edit cannot change how a retained run
replays. Runs recorded before this change (matcher revision v6 and earlier) keep calendar-day windows
when they are verified or replayed.

**What a profile does not change.** Once a row is a break, its severity and whether it becomes a
queue case come from fixed materiality thresholds, not from the profile; see
[Statement break severity](../reference/reconciliation-break-taxonomy.md#statement-break-severity).
Severity thresholds compare amounts in the row's own currency.

**Upgrading from `reconciliation/tolerance-profiles.json`.** Hosts that used the older hand-edited
file import it once, at the versions it declared, into `reconciliation/tolerance-profile-store.json`
under the data root. Review the **From earlier configuration** notes on the settings card after the
first start: they list duplicate ids, unrecognized settings and thresholds that a new version would
refuse. After that import, edits to the old file are ignored and reported as a note. Include
`tolerance-profile-store.json` in the coordinated recovery set.

## Bank statement lifecycle at a glance

Bank statements follow a longer path than the broker and custodian intake above. The sections
below describe each step; this overview shows what each step records and what it does **not**
establish. No step posts a journal, approves an item, resolves a break or certifies a close on
its own.

```mermaid
flowchart LR
    P["Preview mapping<br/>and control totals"] -->|commit with previewId| S["Staged<br/>file and mapping retained"]
    S --> PUB["Published<br/>receipt, batch, movements"]
    S --> RT["Retryable<br/>storage failure"]
    S --> RO["Review only<br/>quarantined rows"]
    S --> CF["Conflict<br/>differs from retained revision<br/>or states a minor unit"]
    RT -->|retry with reason<br/>and expectedVersion| PUB
    RT --> CF
    PUB --> M["Compare with posted<br/>ledger activity"]
    M --> C["Break casework<br/>category suggestions"]
    C --> J["Suggested fee or<br/>interest journal (preview)"]
    M -.->|payment, journal or<br/>statement changes| R["Resume comparison"]
    R --> M
```

| Step | Where | Records | Does not establish |
| --- | --- | --- | --- |
| [Preview](#review-a-bank-statement-csv) | **Accounting → Statement import**; `POST /api/workstation/data/uploads/bank-statements/import` with `previewOnly=true` | Sample lines, issues and control totals for comparison with the bank's figures | Any run, movement or journal |
| [Publish](#recover-a-retained-bank-statement) | Same route with `previewOnly=false` and the `previewId` | A delivery in one of five statuses: `Staged`, `Published`, `Retryable`, `ReviewOnly` or `Conflict`. A published receipt, batch, movements and affected dates commit together | A journal, a cleared case or close evidence. A balance observation never creates a cash movement |
| [Recover](#recover-a-retained-bank-statement) | **Load bank statement history**; `GET /api/workstation/data/uploads/bank-statements/{accountId}/publications` and its `/{runId}/retry` route | A retry against the retained plan, file bytes and mapping, after rechecking account ownership and binding | A newer mapping or a fresh provider read |
| [Compare](#reconcile-bank-activity-to-the-ledger) | **Accounting → Reconciliation** statement run | Matches to posted activity in the exact account, currency, book and period, and the breaks that remain | Missing ledger entries. The bank feed never adds cash to a journal |
| [Classify](#review-a-proposed-bank-category) | Case detail, **Bank activity at reconciliation** | A suggested category, its rule and an explanation | A booking, approval or resolution |
| [Suggest a journal](#review-a-missing-bank-fee-or-interest-entry) | Case detail, **Suggested bank journal** | A balanced two-line proposal for a verified, uniquely identified fee, interest, [transfer](#record-a-transfer-between-two-of-the-funds-accounts), [capital-call deposit](#link-a-deposit-to-a-capital-call) [accrual payment](#link-a-payment-to-an-accrual) or [loan cash](#link-a-bank-line-to-loan-activity) movement. **Save linked draft** records it as a draft journal linked to the case | A posting or a cleared case. Submission, approval and posting stay in the journal workflow |
| [Resume](#resume-a-bank-comparison-after-a-correction) | **Resume statement report** | A new comparison against the same receipt when evidence changed, or reuse of the existing run | Closure of casework from earlier comparisons |

Bank statement import, history and retry require `AdminMaintenance` or `ManageDirectLending`.
History and retry also require the workstation tenant and company scope and PostgreSQL
fund-account storage; without that storage they return `501`. A suggested journal additionally
requires journal and reconciliation casework access.

## Review a bank statement CSV

In **Accounting → Statement import**, choose **Custodian or bank** (desktop and API
value `custodian`). Select the authorized bank account and reporting period.
Choose **Bank statement CSV v1** for a UTF-8 statement with ISO dates and signed
amounts. The required columns are `transaction_date`, `amount`, `currency`,
`transaction_type` and `description`. Credits increase cash. For another layout,
clone the profile. Set the encoding, delimiter, quote, culture, date formats and
sign convention. Choose either a signed amount or separate debit and credit
columns. Increase the profile version before changing a saved bank mapping.

Map `transaction_id` only to a stable bank identifier. Repeated identical IDs count
once and conflicting IDs block the file. Equal amounts with separate IDs or no
ID remain separate entries. Map `line_sequence` when the file is out of posting
order. Only the final sequence can supply a closing balance. Supply the statement
date and revision when the bank issues corrections.

Compare the received, accepted, duplicate and rejected counts, currency, inflows,
outflows and closing balance to the bank's own figures. Resolve unexpected columns,
signs and dates before committing. Preview again after changing a mapping, file,
account or period. A preview alone creates no reconciliation run or journal.

For multipart clients, `POST /api/workstation/data/uploads/bank-statements/import`
with `previewOnly=true` and optional `mappingProfileId` returns sample lines,
control totals and issues. Send the same file and account fields with
`previewOnly=false` and the returned `previewId` to commit. A missing token,
changed input or stale mapping requires another preview. Omitting all three
review fields retains the original one-step CSV interface.

## Recover a retained bank statement

With PostgreSQL fund-account storage, select the bank account in **Statement import**
and choose **Load bank statement history**. In Fund Ledger use **Refresh statements**.
Check the source, statement date, revision, row counts and closing balance. Open the
delivery to compare the source digest and receipt with your records.

| Status | Next step |
| --- | --- |
| Staged | The file and reviewed mapping were retained. Refresh before acting in case publication is still running. |
| Retryable | Correct the storage problem, enter a reason and choose **Retry publication**. |
| Published | Keep the receipt and batch IDs. Resume any interrupted reconciliation separately. |
| Review only | Repair quarantined rows or review the complete file again. Excluded rows prevent the bank statement from completing matching. |
| Conflict | Verify the prior statement with the bank. An actual correction requires a new statement revision. |
| Conflict, minor unit | The retained file states pence or another minor unit, so nothing was published. Ask the bank for a statement in the account currency. The reissue can use the same date and revision. |

An earlier import that stopped before it was compared is normally finished when the file is sent again. If the
file states a minor unit such as pence, it is not finished, because its retained amounts were read as pounds.
A pence bank file that an earlier version already imported returns its retained statement with a warning that
the amounts may be 100 times too large. It adds no delivery to the history.

The history endpoint is `GET /api/workstation/data/uploads/bank-statements/{accountId}/publications`.
It accepts `offset` and `limit` (up to 100). To recover a staged or retryable delivery,
send `expectedVersion` from the current history and a nonempty `reason` of up to 500
characters to `POST /api/workstation/data/uploads/bank-statements/{accountId}/publications/{runId}/retry`.
Refresh after an interrupted response or version conflict. Recovery rechecks account
ownership and binding, file bytes, mapping evidence, totals and all row outcomes.
It uses the retained plan without reading the provider or applying a newer mapping.

The receipt, batch, movements and affected dates commit together. A bank balance
observation never creates a cash movement. BAI2 available cash (045) cannot prove a
booked closing balance (015). A published statement does not post a journal, clear a
case or certify a close. Local and SFTP schedules require the owning fund, tenant and
company and an approved mapping version. A changed layout needs a fresh review.
When local removal is configured, a failed publication or changed file stays in place.
Treat retained source bytes and the database backups containing them as sensitive
financial records. Standalone in-memory sessions have no durable recovery history.

## Reconcile bank activity to the ledger

For an authorized bank statement with a publication receipt, open **Accounting**
and select the statement run in **Reconciliation**. Check the receipt and the
number of statement movements matched to the ledger. A second count shows how
many of those matches the bank feed also confirms. One split counts as the
number of statement movements it covers. The bank feed never adds cash to a
journal or supplies a missing ledger entry.

The comparison uses the exact account, tenant, company, currency, book and
period. Only posted activity contributes. The matcher checks transaction IDs,
then bank references, then the exact signed amount on an eligible booking or
value date. The transaction profile controls the date allowance. A single
statement movement may also match a unique set of two to four same-direction
bank movements. More than 24 eligible split candidates requires review.
Competing assignments, reused identifiers and conflicting amounts or dates
remain open for investigation. Without a registered feed the statement can
still be compared directly to journals.

In a case, read **Bank activity at reconciliation** separately from the
statement and ledger records. The bank difference equals the signed statement
amount less the booked bank amount, in the original currency. Open **Bank and
ledger identifiers** to trace statement batches and lines, feed receipts and
revisions, and journal entry IDs. Fund Ledger shows this evidence in statement
run and break details. Investigate unallocated bank movements even if the
statement totals agree. Resolve the source discrepancy through the appropriate
bank, import or journal workflow before completing casework.

Use the statement booking date to determine which period contains a movement.
A payment from outside the period cannot claim a movement through its value
date. An FX conversion cannot make a different currency eligible for a bank
match. A bank account may use a different currency from its reporting book.

### Review a proposed bank category

Open a statement run to see category counts across its matched and unmatched
statement movements. A split counts once per statement line. Feed-only and
ledger-only items have no statement category. Counts describe the retained
comparison, even when the run is now stale. Earlier runs may have no categories.

In the browser, open the case and read **Bank activity at reconciliation**.
In Windows, select the break in the fund ledger. Check the signed amount,
booking and value dates, rule and explanation against the source. The rule
uses a mapped transaction type and checks the direction. For example, a
negative fee with independent bank confirmation can suggest **Bank fee**.
A positive fee needs review. An exact description alone can suggest a
category for investigation. Free text stays with the original statement.

Follow **Review required** back to the source. Identify both sides of transfers,
link refunds to the original entry and check dividends against investment
records. Generic rows, including those without a retained specific bank
code, remain unclassified. A suggestion never books, approves or resolves an
item. A classification review count is separate from the open break count.

### Review a missing bank fee or interest entry

Open an individual bank case in the reconciliation queue. Operators with
casework and journal access can inspect a **Suggested bank journal** before
deciding how to handle the break. The proposal reads the verified statement
run, original account, active chart and open primary period again. Viewing it
changes nothing.

The two lines use the statement booking date and exact amount in the book
currency. A fee or interest expense credits cash and debits an expense.
Interest income debits cash and credits revenue. The zero difference between
the statement and the feed means they agree. It says nothing about whether
the journal was recorded. The proposal therefore requires an available ledger
population, a missing entry and a unique matching bank transaction ID.

Check the cash account and eligible offset accounts against the source.
Split allocations, amount-only matches, conflicting ledger entries, unsupported
types and foreign currency amounts require investigation. If evidence has
changed, resume the report. If the chart is ambiguous, check the book's account
setup. The free-form adjustment form cannot supply a bank journal.

To record the entry in the browser, choose the **Offset account**, enter an
**Adjustment rationale** and select **Save linked draft**. The service derives
the proposal again and refuses the save if the evidence, chart, period or case
version changed since it was shown. Reload the case and review the current
proposal. Each case has one adjusting journal, so a repeated save returns the
same draft.

A resumed report opens a new case for a movement that is still missing. The save
is refused while a journal from the earlier case is awaiting posting or already
posted for the same bank transaction. Complete that journal, or submit and
reject it, before drafting from the new case.

Submission, approval and posting repeat that check and also read the posted
ledger. They are refused when a posted journal already uses the bank
transaction ID, or moves the same amount on that bank account on the booking or
value date. A journal belongs to that bank account when it names the Meridian
account, its ledger reference or the statement's account number, as in the
statement comparison. Reversed journals do not count. An unposted draft with this problem
can be rejected without submitting it: select **Validate**, then **Reject**. Its
case can then be resolved. If the posted journal is the wrong one, reverse it
instead and submit the draft again.

A posted journal with the same cash amount and date that names no bank account
gives a warning, not a refusal. Check that it is a different movement before
approving.

The draft carries the bank transaction ID, booking date, value date and bank
account. You can add dimensions, or split or re-code the offset side. Changing
the cash line, booking date, currency or settlement reference blocks
submission. If the bank terms are wrong, reject the draft.

Submit, approve and post the draft in **Journal Entries**. The case stays open
and cannot be resolved until the journal is posted or rejected. After posting,
resume the statement report. The new comparison can match the entry by its bank
transaction ID. Dividends and other deposits still need manual
review. The Windows workstation shows the proposal but cannot save it.

### Record a transfer between two of the fund's accounts

A transfer that is missing from the ledger opens a case on each account: cash
out of one and into the other. One journal corrects both. Open either case to
see a **Suggested bank journal** that names the other account and its bank
transaction ID.

The proposal appears only when both sides are certain:

- Each account's statement has been reconciled, and its bank feed confirms the
  movement by transaction ID.
- Both banks describe the movement as a transfer.
- The amounts are equal and opposite, in the book currency, and booked on the
  same day.
- Exactly one open movement in the fund's other accounts fits.
- Both accounts belong to the same legal entity, ledger book and period.

Otherwise the case states what is missing. If the other account has no open case,
reconcile its statement, or check whether the ledger already holds that side on its
own. If the banks booked the transfer on different days,
cash was in transit between them, so record each side on its own date. If the
accounts belong to different legal entities, record an intercompany transfer.

Check both accounts against their statements, enter an **Adjustment rationale**
and select **Save linked draft**. The draft debits cash on the receiving account
and credits cash on the sending account. When the chart has one shared cash
account, both lines use it, and each line carries its own bank account. Both cases
link to the draft, whichever one it was saved from. Saving from the other case
returns the same draft. If a save stops after linking one case, open the unlinked
case and save again.

The checks described above for a posted or repeated bank transaction apply to
both sides. A transfer draft keeps exactly two lines. Record a wire fee from its
own case. Neither case can be resolved until the journal is posted or rejected.
After posting, resume both statement reports.

### Link a deposit to a capital call

A deposit shows that cash arrived, not why. The case suggests a journal only
when a posted capital call can explain it, and you choose the call.

The proposal lists each investor's call when all of these are true:

- The statement and the independent bank feed agree on the deposit.
- The bank's own code says it is a deposit. A wire coded as a transfer, or a
  line coded only as a credit, is not covered.
- The call was posted on this ledger book, in this currency and accounting
  period, with a notice date on or before the booking date.
- The investor still owes at least the deposit amount.
- The bank account and ledger book belong to the same legal entity.
- The chart has one **Cash** account and one **Capital Call Receivable** account.

Compare the payer and reference on the statement with the call. Select it under
**Capital call**, even if only one is listed, enter an **Adjustment rationale**
and select **Save linked draft**. The draft debits cash on this bank account and
credits the investor's receivable. A smaller deposit leaves the rest of the call
open. You need `AdminMaintenance` or `ManageDirectLending`.

Saving keeps the confirmed bank line as the evidence of receipt, so you do not
upload a separate bank observation. It moves no money and does not fund the
call. The call's open balance changes when another person approves the journal
and it is posted. Posting reads the bank evidence and the call again. One bank
transaction can fund only one call.

If you linked the wrong call, submit the draft and have it rejected. The case
then lists the open calls again, and saving prepares the same journal with your
new choice. The journal keeps the earlier rejection and attachments. A different
call cannot be saved while the draft is still active.

If the call is funded another way first, the draft can no longer be submitted or
posted. Another person can reject it as it stands, and you can choose again.

If funding with the same amount and date was already posted from an uploaded
bank observation, the case is blocked because it may be the same cash. The
reverse is blocked too. Check the posted funding first. If the deposits really
are separate, record the second one the same way as the first. Only equal
amounts are compared, so a deposit already uploaded as two smaller observations
is not detected. Check the posted funding for the call before you save.

If the call and the deposit fall in different accounting periods, or one deposit
covers several investors, record it manually. A posted funding journal cannot
yet be reversed, so check the investor before approving.

### Link a payment to an accrual

A payment shows that cash left, not why. The case suggests a journal only when a
posted accrual can explain it, and you choose the accrual. The entry clears the
liability, so the expense is not recorded twice.

The proposal lists each accrual when all of these are true:

- The statement and the independent bank feed agree on the payment, and the
  bank's own code says it is a payment, direct debit or check.
- The accrual is posted on this ledger book, dated on or before the booking date,
  to **Accrued Expenses Payable**, **Management Fee Payable** or **Performance Fee
  Payable**. It can be in an earlier accounting period.
- At least the payment amount is still unpaid.
- The accrual belongs to the same legal entity as the bank account. If neither
  the accrual nor its ledger book names an entity, it is listed, so check it.
- The chart has one cash account and one account for that payable.

Compare the payee and reference on the statement with the accrual. Select it under
**Accrued payable**, even if only one is listed, enter an **Adjustment rationale**
and select **Save linked draft**. A smaller payment leaves the rest open.

The unpaid amount comes from posted journals: the accrual, its linked payments and
any reversals. A payment journal that names no accrual, such as one entered by
hand, reduces the oldest accrual on that account first. A hand entry often leaves
the fund off the payable account. It then counts against any accrual with the
same account name. If the entry and an accrual name the same legal entity, it
counts against that entity's accruals first. It never counts against an accrual
with a different entity ID. A typed name cannot be compared with an ID, so it may
be any entity. After a rebook, the corrected entity and description apply.

Posting checks the unpaid amount again, also when you reverse a reversal or rebook
a payment, and refuses to pay more than is owed. If a draft can no longer be posted
for that reason, another person can reject it as it stands, and you can choose
again.

If a posted cash payment names no accrual and is dated within 25 days of the bank
booking date, the case is blocked when its cash or the payable it cleared equals
the bank amount. It may be the same cash, such as a check that cleared late. If it
is the same payment, do not record it again. If it is a different one, record the
second payment by hand. A different settlement reference does not unblock the
case, because Meridian fills one in on some hand entries. An entry whose payable
line holds another legal entity's ID is not compared. A typed entity name does not
unblock the case. If the payment was rebooked, both its first and its corrected
date count.

If you linked the wrong accrual, submit the draft and have it rejected. The case
then lists the open accruals again.

If you reverse an accrual that was already paid, the overpayment reduces the
other accruals on that account until you record its refund or correct the payment.

Record a payment by hand if it covers several accruals, has no accrual, or pays a
tax, commission, distribution or redemption. For a loan drawdown, see the next
section.

### Link a bank line to loan activity

The loan book posts each drawdown, repayment and refund in full when it is
recorded, and holds the cash under the loan. The bank line shows which account
paid or received that cash. The case moves it there. The journal has two cash
lines and does not change principal, interest, fees or any other loan balance.

Record the drawdown or repayment in the loan book first. The case then lists each
loan activity when all of these are true:

- The statement and the independent bank feed agree on the line. The bank's own
  code says it is a deposit for a repayment, or a payment, direct debit or check
  for a drawdown or a refund of unapplied cash.
- The activity is posted on this ledger book, in this currency, and dated on the
  booking date or up to 90 days before it.
- At least the bank amount of its cash has not been moved yet.
- The bank account belongs to the same legal entity as the ledger book. If the
  book names no entity, the activity is listed, so check it.
- The chart has one cash account for the bank account and one for the loan's cash.
  They can be the same account. Each line keeps its own bank account or loan.

Compare the borrower and reference on the statement with the loan. Select it under
**Loan activity**, even if only one is listed, enter an **Adjustment rationale**
and select **Save linked draft**. Equal amounts are listed first. If the deposit
could also fund a capital call, or the payment could also settle an accrual, one
list shows both under **What this cash was for**. You need `AdminMaintenance` or
`ManageDirectLending`. Without either, a payment case still lists accruals.

A smaller bank line leaves the rest of the cash to be moved. A journal that moves
the loan's own cash account without naming an activity reduces the oldest activity
in that direction first. Posting checks the remaining cash again, also when you
reverse a reversal or rebook a move. If a draft can no longer
be posted, or names the wrong activity, have it rejected and choose again.

A cash journal entered on the Journal Entries page cannot name the loan. Two rules
stop its cash from being moved twice:

- If it moves the bank amount in the same direction, uses the loan's accounts and
  is dated within 25 days of the booking date, the case is blocked because it may
  be the same cash. If it is, do not record it again.
- If it moves any amount between the loan's cash account and another cash account,
  activity recorded on or before the journal's date is not offered, because what is
  left of it is not known. That has no time limit. To use the case, reverse that
  journal first.

If the journal was rebooked, both its first and its corrected date count. The same
rules apply when you undo the reversal of a linked move, or rebook one.

Record the line by hand if it covers several loan activities, the activity is
dated after the booking date, or it is more than 90 days old. The case does not
split a bank line. If the bank kept a fee, the bank line can be smaller than the
recorded cash. Correct that difference separately.

### Resume a bank comparison after a correction

1. Refresh the selected run after a payment changes, a journal is posted, or
   a report becomes unavailable. **Re-run matching** previews what would change.
   The preview leaves the retained comparison and report history intact.
2. Verify the payment, posted journal, statement and account binding. Restore
   any missing evidence. An interrupted import can be retried with the same
   reviewed file and operator. The retry verifies its original receipt and
   continues the retained checkpoint. If the statement itself changed, review
   the new statement revision through the import workflow.
3. For a changed comparison, select **Resume statement report** in the browser
   run detail or in **Match statement transactions** in Fund Ledger. The
   action uses the same permissions as the [report resume route](#resume-and-retrieve-artifacts).
   For an older import without a linked action, use the original report's
   recorded resume route.
4. Check the returned run ID. If the bank or journal evidence changed, the
   service saves a new comparison against the same receipt, with its own
   evidence and casework. Retrying with unchanged inputs reuses that run.
   If publication stopped after the service saved a comparison, the first
   resume completes that exact comparison. If the underlying activity changed
   again during recovery, resume once more to compare the newer evidence.
   Selecting a historical run opens the latest comparison.
5. Complete outstanding casework from both the current and earlier comparisons.
   Earlier obligations continue to block report publication. The workflow
   archives superseded reports and checks current evidence before allowing
   another download. A missing ledger population or a superseded statement
   cannot certify a report.

For closing balances and coverage rules, see [bank activity and statement
comparisons](./plaid-provider-operations.md).

## Match a statement that names securities differently

A statement can name a holding or trade by CUSIP or ISIN while the book uses a ticker. When the host has a
Security Master, each identifier on both sides is looked up at its own date (the statement or trade date, and
the book's own date) and rows that resolve to one security are compared with each other. The lookup tries
CUSIP, ISIN, SEDOL, FIGI and OCC option symbol where the text has that format, then ticker.

| Security Master answer | Comparison | If the row stays unmatched |
|---|---|---|
| One security | By security | An ordinary break. A reused ticker does not match its later owner. |
| No record for that date, but only one security was ever recorded with the identifier | By security. The run retains `AssumedFromCurrentRecord` | An ordinary break. |
| Recorded for other dates only, and which security it named is not certain | By text, as before | An ordinary break whose case says for how many securities the identifier is recorded, and from when. |
| Several securities, or none | By text, as before | Break classified `security-mapping`, shown as a security identifier mismatch. The case names the identifier, date and reason. |
| Not looked up, because the run needed more than 5,000 lookups | By text, as before | An ordinary break whose case says so. |
| Could not be read | None. The run stops before a comparison is retained. | No break. The import fails and names the Security Master. |

Imports and provider feeds date an identifier from the day it was loaded, so an older statement usually has no
record for its date. A ticker is then used only if every record of it starts later and the security did not
carry another ticker before, because tickers are reused. Duplicates that were merged count as the survivor.
A retired security no longer answers for a ticker after it ended once another security is recorded with it.
Trades that share an external ID but name different instruments get the same explanation.

A completed comparison is never made again. Importing the same file for the same account and period returns the
original run (`status: Duplicate`) with its original breaks, even after the Security Master has been corrected. For
a `security-mapping` break:

1. Add or correct the identifier in the Security Master. Later statements then match by security.
2. Select **Re-run matching** on the run. It compares the statement with the current mapping and leaves the run
   and its casework unchanged, so use it to confirm that the correction pairs the rows.
3. Resolve the break as casework, with the Security Master revision as evidence. It blocks close until it is resolved.

An outage is different: nothing was compared, so nothing is kept. The statement itself is retained, the run is shown
as `Failed`, and the report workflow is `Failed` with the reason. When the Security Master is available again, resume
the workflow or import the same file again; the run then compares the statement for the first time. A coverage
backfill does the same, even when the provider's refetched file differs only in its envelope. The run is finished as it
was first imported: the first operator, institution spelling and tolerance profile are kept, whoever retries it, and the
result says so when another tolerance profile was requested. It is compared under that profile's version in force for
the statement period when it is resumed. Until then its evidence is `Blocked`, and a report workflow
over it waits instead of certifying a reconciliation.
**Re-run matching** also gives no result while the Security Master cannot be read.

Match evidence shows the identifier each side stated. When the two differ, it also shows the label they were compared
under (`comparedAs`).

Each run keeps the answers it used (`securityResolutions` in its match artifact). A resumed run uses those
answers even if the Security Master has changed since. Earlier runs, bank statement comparisons and hosts
without a Security Master compare text only, and clearing is not inferred between the two kinds of run.

## Repair a partial CSV import

In **Accounting → Statement import**, select the authorized fund account, verify the source
institution and external account, and review the period and mapping. When the server can identify
every rejected mapping by source line and account, confirm the quarantine and choose **Commit valid
rows**. File structure, account, limit and other statement-wide errors still require a corrected
preview. This option applies to mapped CSV uploads only.

The **Quarantined** receipt records the accepted rows, failed line numbers, original file and
operator in the retained intake review. It creates no matching run, journal or close evidence.
Consult the close cockpit separately for readiness. Keep the review ID and original file if you
need to leave the screen.

Fix the profile, preview the original file and select **Retry quarantined rows and run matching**.
After a reload use **Resume a saved quarantine** with the review ID and original account and period.
Meridian verifies the accepted records and all previously rejected lines before matching the
complete statement once. A changed accepted record requires a new full review. **Re-run matching**
on a completed import compares current results with the immutable run and leaves casework intact.

## Use compatibility ingress and fetch schedules

`POST /api/workstation/reconciliation/statement-imports/commit` remains available for existing
statement-connector clients, but it is an adapter over this same workflow. It accepts the same
authenticated tenant/company, account-ownership, exact-period, and optional exact-scope
constraints. An explicit partial commit sends the retained `reviewId` and preview's
`quarantineToken` and returns `status: Quarantined`. Submit `retryReviewId` for the original
quarantine on both the repaired preview and its commit. A completed import also carries
`statementReconciliationReportWorkflowId`, `statementReconciliationReportStatusRoute`,
`operationsWorkflowId`, and `accountingScope`. The route returns an error instead of raw-import
success when the workflow, exact accounting authority, Operations Continuity link, or canonical
casework handoff is unavailable.

Fetch schedules use
`/api/workstation/reconciliation/statement-fetch-schedules`. Saving a schedule requires
`periodStart` and `periodEnd`; the server verifies account ownership, resolves the exact fund,
ledger-book, accounting-period, and as-of scope, and retains that scope with the authenticated
tenant and company. List, run, and delete operations expose only schedules owned by that same
tenant/company. A scheduled run verifies the retained scope before remote fetch and then enters this
same statement reconciliation report workflow. It never commits through a separate raw-import
path.

### Review source coverage before period close

Use `/api/workstation/reconciliation/source-coverage` with the authenticated tenant and company.
Declare the accounts and datasets independently of what arrived. The review covers **every declared
account in the fund, book and period**. An undeclared selected account blocks close.

1. With `ManageLedgerReports`, POST to `/expectations` under that route with query parameters
   `fundProfileId`, `ledgerBookId` and `periodId` (the ledger period GUID). Supply `accountId`,
   `institution`, `externalAccountId`, `dataset` (`Activity`, `Positions` or `Cash`), inclusive
   `start` and `end` dates within the period and an ISO 8601 `deadlineUtc`. Optionally pin the executed
   `mappingFingerprint` or bind an activity `scheduleId`. Exact repeats reuse the declaration.
   Declarations remain in force for that period even if a schedule disappears.
2. GET the base route with the same query parameters and `fundAccountId`. Ledger readers can
   inspect import IDs, cursor evidence, exceptions and dispositions. A missing declaration returns
   HTTP 404 with incomplete coverage. The shared close decision lists the affected accounts,
   datasets and dates. Missing or incomplete windows block immediately and become stale after
   the deadline. A late arrival retains its deadline exception.
3. POST `snapshotId` and `exceptionId` as JSON to `/backfill` for a scheduled activity gap.
   This requires ledger management and reconciliation mutation authority. The server reauthorizes
   the bound schedule and requests its exact ledger period. Exact retries reuse the import.
   A refused backfill returns HTTP 409 with the reason in plain words: the period is closed, the account
   or period could not be authorized, the provider returned nothing usable, or the import did not finish.
   Changed documents with overlapping or ambiguous provider event IDs are refused as a whole.
   Resolve those against the original run. For file sources, use governed statement intake.
4. Refresh the snapshot. To accept a remaining exception, a ledger manager posts the current
   `snapshotId`, `exceptionId` and nonblank `rationale` to `/accept`. The server retains the actor
   and time. Changed source evidence requires fresh decisions. An accepted exception leaves
   `complete` false even when `canClose` becomes true. No zero balance or transaction is created.
5. Use the close package's `coverage:` and `coverage-disposition:` references for review.
   Add `snapshotId` to the scoped GET to read the retained decision. Preserve
   `reconciliation/source-coverage.json` alongside the statement artifacts when backing up the workstation.

The WPF desktop evaluates the same coverage in its close readiness. It reads the declarations, imports
and dispositions under its configured data root, so point the desktop at the workstation's storage root.
A desktop that cannot bind a declared source to its accounting scope reports the source as unbound and
close stays blocked.

### Check balances between statement files

Period close checks that statements imported as single files roll forward. Source coverage only
shows that the dates are present. This check compares the balances the statements state:

- An opening balance must equal the preceding closing balance for the same institution, account
  and currency. The preceding close can come from another file or an accepted batch, including
  one in the previous period.
- The opening balance plus the activity in the file must equal its closing balance.

A difference blocks close under **Sources** and names the file, the dates and both amounts.
Import the missing or corrected statement, then use **Refresh controls**. A later file replaces
an earlier one when its stated balances cover the same dates and currencies. An accepted batch
replaces the files it covers.

Only camt.053 and BAI2 files state an opening balance that Meridian reads. Other formats, files
without balances, summary-only files, the first statement for an account, and openings more than
five days after the last close are reported as **not verified**. That note does not block close.
Compare those balances yourself, or import the statements as a batch with control totals. The
check reads the retained original file. An altered original makes the check unavailable.

### Continue the browser close handoff

After a file import, **Continue trusted close** opens Close for the exact workflow, fund,
account, entity, ledger book, period and as-of date when the intake authority has verified active
account membership in the book. The receipt records the Operations workflow version observed at
intake. The browser retrieves current workflow details on arrival. A saved link never grants
permission to publish or lock a period.

For earlier imports and accounts without verified entity membership the link opens the exact
Operations casework. Resolve account membership and select the full scope in Close before
publication. If either the workflow or the retained accounting period is missing, return to the
statement workflow and review its status. Do not choose an unrelated workflow to clear the warning.

Resolve the projected cases, retain correction and approval evidence, then complete the close
checklist. The Operations package records the workflow decision. Confirm the separate controller
lock in the Accounting close cockpit before treating the ledger period as `HardClosed`.

Legacy schedules without retained tenant/company, exact period, or accounting scope cannot run.
Re-create or re-save the known schedule with the same connector/account identity and exact period
so the server can bind current authority; do not edit the schedule file or infer a period from the
last-run timestamp.

### Review period controls and return from a blocker

1. In **Accounting → Close**, confirm the account, book, period end and workflow version.
   **Change account or period** clears the previous selection. If a saved link has a different
   date or workflow version, review the current details before choosing **Use verified account and period**.
2. Review source completeness, reconciliation cases, outstanding journals, readiness, ledger
   status and report certification separately. A missing control is unverified. A journal can
   block the period by its accounting date even when its period reference is missing.
3. Open the blocker link to review its underlying record. Review each pending journal, resolve
   its validation issues, and follow the existing approval and posting workflow. Reject an
   invalid draft with a reason. Do not post a balancing plug to remove a discrepancy.
4. Choose **Return to period close and refresh evidence**. After a workflow mutation, review
   the new version. Compare total debits and credits with the gross totals of the period trial
   balance, including when temporary account balances are zero. Use the ledger's soft close
   before requesting the governed lock.
5. Hard close checks the retained control revisions again after the reconciliation freeze.
   If the population changed, the uncommitted freeze is released. Refresh the controls and
   repeat affected reviews. If the ledger already shows **Hard closed** and report evidence
   retention failed, retry the original command to recover the receipt. Do not reopen the
   book solely to reproduce a receipt.

The Operations package retains a server-calculated `close-controls:` reference. It identifies
the reviewed financial evidence for the selected scope. Package publication, hard close,
report certification, release and delivery have separate authorities. Inspect **Check report
release history** to confirm the actual release and delivery status.

## Interpret status

| Status | Operator action |
| --- | --- |
| `InputRetained`, `Importing`, `RenderingReconciliationReport` | Poll the status route; do not upload a modified file under the same business event. |
| `AwaitingReconciliation` | Work the canonical queue entries. Resolve or govern disposition and complete their source/Operations evidence handoff, then call the resume route. If a completed case was governed-reopened, current `retainedArtifacts` are empty and the superseded generation is retained in `artifactHistory`. |
| `Failed` | Preserve `failureReason`; correct the named dependency and use the existing resume route. Do not begin an unrelated replacement import. |
| `Completed` | Retrieve every retained artifact and retain the workflow response, exact accounting scope, Operations workflow link, and queue evidence. Do not treat it as posting, close, reporting certification, or delivery proof. |

The coordinator persists the input before import. In production, it checkpoints a committed import
only after the raw statement, canonical statement records, and statement-run evidence have all
been retained in the same durable reporting authority. The intake authority then starts or reuses
the exact Operations Continuity workflow, attaches stable statement evidence, and projects every
source break/case into the canonical queue with fund, book, period, and as-of scope. A retry after
those checkpoints resumes from retained state rather than repeating the import. Concurrent
processes serialize work on the same content-and-scope identity. Local file-backed compatibility
composition retains source evidence through its existing Evidence Vault bridge and does not satisfy
the production durable-composition readiness gate.

Queue replay validates an already retained destination-scoped break directly. It does not seed an
unscoped compatibility case when a process stops after the queue commit but before the statement
workflow records `operationsWorkflowId`; immutable source or scope conflicts still fail through the
queue's create-replay validation.

### Production persistence and restart authority

Production requires the PostgreSQL statement-reconciliation authority installed by reporting
migration `013_reporting_statement_reconciliation_authority.sql`. Every lookup and write uses the
complete `(tenant_id, company_id, workflow_id, document_key)` key. Document mappings refer to the
existing tenant-scoped, content-addressed `reporting_artifact_blobs`; reads verify retained size and
SHA-256 before workflow code receives bytes.

Reporting deployment readiness remains blocked until the live schema probe verifies
`reporting_statement_reconciliation_documents`,
`reporting_statement_reconciliation_document_revisions`, all six migration-owned document,
revision, and truncate-guard triggers, both UTF-8 composite-identity constraints, and the exact
`reporting-statement-reconciliation-authority:v1` compatibility marker. Composition must also
resolve the concrete `PostgresStatementReconciliationReportAuthorityStore` together with the
statement evidence retainer and workflow bound to that same PostgreSQL artifact authority. The
presence of migration 013 or a durable store registration alone is not production-readiness
evidence.

Uploaded input, statement evidence, and historical artifact generations are immutable mappings.
`workflow.json` and the current artifact mappings may advance, but each version points to immutable
blob bytes and the append-only document revision history preserves superseded hashes. A PostgreSQL
advisory lease serializes a workflow across hosts. The workflow snapshot mapping is written only
after its input, evidence, manifest, and artifact mappings, so a restart cannot observe a checkpoint
that refers to unretained bytes.

Rendering still uses the existing statement workflow and renderer. For production it operates on a
service-owned runtime cache hydrated from verified authority bytes under the exact workflow lease.
Hydration reconstructs that cache exactly and removes unlisted local remnants before continuation;
a file created by an interrupted attempt is not imported into authority on resume. Do not back up,
restore, inspect, or repair this runtime cache as workflow truth.

## Resume and retrieve artifacts

- Read current state with `GET {statusRoute}`.
- Resume a paused or failed workflow with `POST {resumeRoute}`.
- Download an artifact from the `downloadRoute` in each `retainedArtifacts` entry.

For a retained start response in the same PowerShell session, poll with:

```powershell
if (-not $statementWorkflow.statusRoute) { throw 'No retained workflow status route was returned.' }
$statementWorkflow = Invoke-RestMethod "$meridianBaseUrl$($statementWorkflow.statusRoute)" `
    -WebSession $operatorSession -ErrorAction Stop
$statementWorkflow
```

Use only routes returned by this host and retain the workflow ID for later sessions. Resume is a
mutation; send the current CSRF header with the session and invoke it only after the named
reconciliation or dependency blocker is resolved. A status
read returning HTTP `200` can still describe an incomplete or failed workflow.

Artifact downloads are served only inside the authenticated tenant/company scope. The server hashes
the retained bytes again and refuses delivery if their length or hash differs from the current
descriptor. Only a `Completed` workflow's `retainedArtifacts` authorize download. A governed reopen
removes that current authority before any replacement render.

`artifactGeneration` is the monotonic number of the latest generated set. After a governed reopen,
the service copies every formerly current byte and the exact `manifest.json` into
`artifacts/history/generation-<number>/` with atomic file writes, writes an immutable hash-addressed
archive receipt, and then atomically checkpoints one `artifactHistory` entry in the existing
workflow/status response. That entry preserves the generation's exact descriptors, manifest length
and hash, generation and archive timestamps, and audit evidence. The descriptors' original
`downloadRoute` values are historical audit metadata; do not use them to request superseded bytes.
Current download authority remains exclusively in `retainedArtifacts`.

Resuming the same reopened checkpoint is idempotent: it reuses the existing archive receipt and
does not append another history entry. Once casework is resolved again, rendering creates the next
generation at the normal current paths while all prior generation bytes, manifests, descriptors,
hashes, and receipt evidence remain unchanged. The workflow retains:

- `statement-reconciliation-report.json` with scope, period, run, reconciliation, case lineage, and
  Evidence Vault references;
- `statement-kind-summary.csv` with canonical record counts; and
- `manifest.json` beside the artifacts with descriptors, hashes, and evidence references.

These files are not governed Reporting artifacts, a certified reporting dataset, a release
authorization, or a recipient package. Their retained Operations and queue links carry evidence
forward without changing those downstream authority boundaries.

## Handoff to governed accounting and reporting

Continue through the existing governed seams; do not create a parallel renderer or delivery path:

1. The intake adapter resolves and persists the exact fund, ledger-book, accounting-period, and
   as-of scope before importing the statement.
2. It retains the statement run and Evidence Vault identity, starts or reuses the exact Operations
   Continuity workflow, and publishes each retained source obligation into
   `IReconciliationBreakQueueRepository`.
3. Queue-owned terminal casework synchronizes the disposition back to the statement break/case and
   attaches the same evidence to Operations Continuity. This synchronization does not post, approve,
   close, release, or otherwise advance a human gate.
4. Operations Continuity and its existing reconciliation, accounting, ledger, approval, and close
   services remain authoritative for the committed close/reconciliation receipt.
5. Start a separate governed Reporting run through canonical readiness, certification, governance,
   and release. Statement JSON/CSV is support evidence only and is not a certified run input by
   itself.
6. Capital-account `Pdf`, `Xlsx`, and `ClientPackage` outputs use the same canonical renderer and
   certified-artifact producer. Standalone formats select their exact document from the canonical
   PDF/XLSX pair; `ClientPackage` retains both primary outputs from the same certified manifest.
   Secure Reporting distribution remains authoritative for grants, delivery jobs, provider
   receipts, and audited downloads after release, and it rejects a PDF-only or XLSX-only primary
   subset of a `ClientPackage`.

The automatic transition ends at scoped Operations Continuity and canonical queue handoff. Verify
posting, close, Reporting, release, and distribution independently in
[Governed Reporting Operations](./governed-reporting-operations.md).

## Recovery and escalation

1. Reuse the recorded workflow ID and status route after process restart.
2. If reconciliation is pending, resolve or disposition every linked break/case before resume.
3. If statement authority, Evidence Vault linkage, or storage was unavailable, restore PostgreSQL
   reporting authority and call resume; verify the statement-run ID did not change. A `503` is an
   availability stop, not permission to switch production to a file store.
4. If scope resolution reports no match, ambiguity, or a closed ledger period, repair the
   fund-account ownership, primary ledger-book, or exact ledger-period configuration. Reopen a
   period only through governed accounting close controls; do not choose an approximate period or
   copy an Operations workflow ID from another scope.
5. If intake reports a closed exact Operations workflow, reopen it only through governed close
   controls before retrying the statement handoff.
6. If a current artifact, historical generation, manifest, or archive-receipt hash fails, stop
   downstream delivery, retain the workflow snapshot and affected bytes, and escalate as a
   durability incident. Do not replace the bytes, descriptor, manifest, or archive receipt.
7. If access is denied, confirm the authenticated company and tenant rather than copying artifacts
   across scopes.

Local/development compatibility composition retains workflow state under
`reporting/statement-reconciliation-report/<workflowId>/`. Treat `workflow.json`, `input/`,
`artifacts/`, `artifacts/history/`, authority metadata, and the lock file as service-owned data.
Include that directory in a local-development backup only when that environment intentionally uses
file authority; operators must not edit it directly or restore a historical generation
independently of its workflow snapshot. Production recovery instead restores the PostgreSQL
statement document mappings, append-only revisions, and referenced `reporting_artifact_blobs` as
one coordinated authority. The production data-root runtime workspace is disposable cache and must
not be used as backup or recovery evidence.
The canonical casework handoff is retained separately under
`<DataRoot>/workstation/reconciliation-break-queue.json`. That integrity-validated snapshot also
retains command receipts, audit evidence, and any exact close-scope checkpoint frozen before hard
close. Preserve the adjacent `reconciliation-break-queue-audit.jsonl` legacy migration sidecar and
`reconciliation-break-queue.lock` coordination file when present, but never edit, replay, or
restore either one independently of the current queue snapshot and coordinated recovery point.
Persisted legacy `statement-report-*` workflows can resume from the retained
`reporting/statement-to-report/` directory. All callers use the current Statement
Reconciliation Report routes; the pre-rename HTTP routes and service contracts were removed on
2026-11-25.

For break/case handling, see [Reconciliation Operations](./reconciliation-operations.md). For general
receipt and artifact failure rules, see [Verified Outcome Recovery](./verified-outcome-recovery.md).

## Executable PostgreSQL workflow evidence

`StatementLedgerReconciliationPostgresTests` in `tests/Meridian.Tests/Integration/` exercises the
retained BAI2 intake through the production scope resolver, PostgreSQL journal source, deterministic
matcher, statement/report authority, Operations Continuity, and canonical casework queue. The
resolved fund, primary book, exact period, and as-of date travel with the population query; another
book's journals cannot participate merely because the external account and effective dates match.

The scenario distinguishes the persistence boundaries: journal and statement/report authority are
PostgreSQL-backed, while immutable match artifacts, statement-run recovery records, and source
casework use their production durable file stores. Preserve both authorities for recovery. Deleting
the statement/report runtime workspace tests cache hydration; it does not establish recovery from
loss of the durable reconciliation files.

From the repository root in Bash, with the .NET 10 SDK and an isolated PostgreSQL endpoint
configured in `MERIDIAN_LEDGER_CONNECTION_STRING` and `MERIDIAN_REPORTING_CONNECTION_STRING`, run
the following engineering verification. Do not point this integration test at retained operator
data; it is separate from production acceptance:

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release \
  --filter "FullyQualifiedName~StatementLedgerReconciliationPostgresTests"
```

The existing **Production Certification** workflow runs this class through its `Integration`
category and rejects failed or skipped deterministic cases. The **Targeted Test** workflow has no
database service and is insufficient for this database proof. W9-INGEST-009 / issue #2634 remains
subject to operator acceptance. Statement admission, OFX containment, and publication durability
changes in #2928, #2929, and #2930 retain their separate review and validation requirements.
