---
title: Financial Visualization Workflows
status: active
owner: core-team
reviewed: 2026-11-12
audience: operators
---

# Financial visualization workflows

The browser workstation adds graphical investigation to existing operational tables and
inspectors. Read the source, currency, observation date, coverage and finality alongside each
view. A plotted point is an investigation target; it does not grant execution or accounting authority.

| Question | Browser surface | Meaning |
| --- | --- | --- |
| Where do loan maturities concentrate? | Portfolio → Loan Book | Exact server-reported outstanding principal grouped by contractual maturity quarter and currency, with signed bars around zero; not scheduled repayments or forecast refinancing. Select a bar to filter the facility table. |
| What is due on a loan and what has been received? | Portfolio → Loan Book → selected facility → Due obligations | Each obligation in the latest completed projection run beside the retained receipts covering it, outstanding amount and days past due, per component and currency. Coverage for review, not a posting or reconciliation result; see [loan due obligations](reconciliation-operations.md#loan-due-obligations-expected-covered-and-outstanding). |
| What is past due or due soon across all loans? | Portfolio → Loan Book → Debt-service agenda | Every facility's obligations on one dated list, past due and due soon first, with totals per component and currency and facilities whose obligations are unavailable listed rather than counted as zero. Selecting a row opens the facility's due obligations. The desktop shows the same agenda under Direct Lending → Debt service; see [debt-service agenda](reconciliation-operations.md#debt-service-agenda-across-the-loan-book). |
| What is due, overdue or soon due across loans, bond income, dividends and intercompany deadlines? | Portfolio → Obligations (browser and desktop) | One dated list from each owning domain with its own status, per-source availability (including sources Meridian cannot establish, such as unsettled trades), and totals per category and currency for rows with established amounts; see [obligation agenda](reconciliation-operations.md#obligation-agenda-across-domains). |
| Which exercise governs a bond? | Security Master → Evidence → Bond analytics | Server-calculated discrete exercise yields. Yield to worst considers issuer calls and maturity, excluding holder puts. The payment strip retains signed contractual maturity payments per 100 face, using separate interest and principal zero lines. |
| How large is a quantity relative to the book? | Data → Market data → Quotes | Illustrative consumption of the returned bid/ask snapshot. Beyond displayed levels is a coverage limit, not proof of market-wide exhaustion or predicted execution. |
| Where does margin disagree? | Accounting → Margin Control | Broker requirements versus Meridian estimates, grouped by currency, with a zero excess-liquidity boundary. Broker authority remains explicit. |
| Why does the tax result differ? | Posted journal → disposal tax details | Retained holding-period days and economic gain/loss. Select a parcel for recognized gain, deferred loss, character and provisional/settled evidence. |
| What happened to an order? | Trading → selected order | Explicitly linked audit events and fills, with expandable evidence and source availability. An unrecorded check is unknown; sequence jumps are not proof of missing order events. |
| Through which entities is an asset held? | Portfolio → Family Office | Authorized legal ownership relationships at the selected structure date (current by default). Financial balances retain their own source dates. Account/custody association and economic exposure remain distinct. Multiple clients require explicit selection. |
| What dates occur this week? | Corporate-action inbox → Calendar | Ex, record, payment and separately sourced election deadlines. The calendar describes retained events in scope; it does not promise a complete external market feed. |
| Which accounts are in the household total? | Portfolio → Family Office → Account coverage | One row per account linked to the selected client, plus accounts linked to no client. Out-of-date balances stay in the total and are flagged after 2 days. Missing balances, read-only comparisons, other currencies and possible duplicate links are left out, each with its reason. |
| Where is private capital committed and returned? | Portfolio → Family Office → Private-capital lifecycle | Separate source-reported commitment, called, unfunded, distributions and NAV amounts. No currency conversion or consolidated-total inclusion is inferred. |
| Which option contracts and strategies warrant review? | Data → Market data → Options | Contract screening by DTE/delta and liquidity criteria, plus an explicit strategy basket and dated imported broker assessments. Contract filter results are distinct from whole-basket assessment. |

## Private-capital source observations

`ViewPrivateCapitalRecords` permits reads. `ManagePrivateCapitalRecords` permits registration and
source observation imports, subject to authorized entity/security and evidence scope. Standard
accounting roles receive the latter; technical and viewing roles do not inherit it.
The permission must also authorize the holder's `LegalEntity` scope. Read grants cannot accept
observations; entity choices and entry controls show only holders with a management grant.

1. Retain the source document in Evidence Vault. Record its vault ID, document ID and SHA-256.
2. Register the holder entity, `PrivateFundInterest` security and currency explicitly. Each distinct
   commitment receives its own identity; names and legacy assignment references are not identity joins.
3. Enter an observation or import canonical CSV with existing commitment IDs. Preserve the financial
   as-of date and separate NAV valuation date. Blank amounts mean unavailable, including when other
   amounts are reported as zero.
4. Preview and review the source values, evidence and correction references, then explicitly accept.
   Acceptance sends the preview identity and fingerprint; the service retains the source input and receipt.
5. Correct an observation by explicitly superseding its retained snapshot with a rationale. The prior
   version remains in history and cannot reappear as current evidence at an earlier financial date.

Canonical observation CSV headers:

```text
commitment_id,as_of_date,nav_valuation_date,commitment_amount,called_amount,unfunded_amount,cumulative_distributions,nav_amount,source_reference,supersedes_snapshot_id
```

These are holder-side source observations. They are separate from issuer-side commitment approval,
capital-call capacity, notices, funding intake and posted capital accounts. Called and unfunded
are not forced to partition commitment; source-reported recallable distributions may matter.
Distributions and remaining NAV stay separate. Lifecycle values do not enter consolidated totals
until explicit reconciliation and representation mapping prevents duplicate counting.

## What a corporate-action proposal could affect

Choose **Accept canonical fact** in the corporate-action queue. Before you confirm, the window lists
what the proposal could affect. Reading it changes nothing, and accepting changes no lot and no
journal. You need corporate-action and ledger report access to see the list.

| Shown | Meaning |
| --- | --- |
| Replaces / Proposed | For a correction, a short summary of the accepted action beside the new one |
| Changed terms | For a correction, each term that differs, such as the pay date. The screen says so if the event's detailed terms also differ but are not shown |
| Lots | Long and short lots open at the end of the day before the ex-date. If the correction moves the ex-date, both days are listed; a lot held on both has two rows and counts once |
| Cost on that date | The lot's cost at the end of the day shown, before any later change such as a return of capital. **Unknown** if the retained history cannot prove it |
| Recorded link | The journal names this action: an automated dividend entry, the entry posted by a case, or a reversal or adjustment of either |
| No recorded link: check | The journal touches the same security, or only the same ticker. A person must decide whether it belongs |

For a correction, journals are searched by accounting date from the earliest ex-date in the chain. Only
a journal posted by a corporate-action case can be older. A new action lists lots only.

**The list is a starting point, not proof.** A lot saved with no security is never listed. If its ticker
matches the security, or it has no ticker, its book is named and the list is marked **Incomplete**; a lot
under any other ticker cannot be found. Manual and imported entries do not record the corporate
action, and an entry with no security on any line cannot be found. Only books your company owns and
you can read are searched. **Incomplete** means something could not be read or matched, and the message names it.
**Unknown** never means zero or none. The preview is taken when the window opens, so do not keep it as
approval evidence. If it cannot be read, you can still accept: the server checks are unchanged.

## Election-deadline evidence

Record deadlines on an existing legitimate corporate-action case. Terms-resolution or election
permission is required; recording a deadline does not submit an election or alter financial terms.
Use the source's issuer, broker or custodian cutoff kind and the exact account/intermediary scope.
Retain the original source text, evidence reference, digest and rationale.

A date-only cutoff means its time was not supplied. A timed cutoff requires an explicit offset;
a supplied named timezone must agree. Never substitute an offer expiration, case creation time or
`ElectionPending` state for a deadline. Corrections and withdrawals append evidence to the same
deadline series. Frozen cases retain their existing governed reopen/restatement requirement.

The CSV editor exposes the canonical header and validates the same rules as manual capture.
Imports report each committed row and any failed row. After an uncertain or partial response,
retry the exact original request with its retained command identity rather than starting another import.
Calendar coverage stays partial until every page loads; a changed revision requires a fresh range read.

Validated source-reported cutoffs also appear with their original offset and source evidence,
separately from operator-captured deadline history. Their account/intermediary applicability is
unreported when the source companion supplies no scope. Cutoff metadata does not change economic
identity. Changed source facts under the same provider event/version are rejected as an immutable
source conflict; use the existing source-correction/version path or append separately reviewed case
evidence, without replacing the retained source payload. Cutoff/provenance changes invalidate an
open calendar cursor even when economic terms are unchanged.

Pre-existing source versions that included this companion in their stored economic fingerprint
retain that fingerprint and payload. They may require governed source correction/review before
canonical acceptance under the separated projection; do not rewrite retained records to bypass
that check. Existing case deadline capture/history remains independent of those source records.

## Imported broker option assessments

Construct the exact basket first: resolved contracts and deliverables, sides, opening/closing intent,
ratios, quantity, optional equity legs, net order terms, account and margin regime. Import reviewed
normalized fields plus the original broker report using manual entry or the canonical CSV template.
`ManageOptionAssessments` is separate from market-data access and order-execution permission.

An assessment matches only its complete basket/account fingerprint and observation context.
The display says **Broker assessed as of …**. Any changed leg, size, terms or account invalidates
the match. Account permissions and restrictions are separate evidence. Missing or incomplete
coverage means **Cannot assess**, even if an import succeeded. A retained what-if report does not
establish current collateral, broker acceptance or future execution; no capacity is reserved.

## Recovery and verification

Inspect the retained source and receipt before replacing a request whose outcome is uncertain.
Scope changes discard obsolete responses and drafts. Failed authoritative reads do not substitute
development fixtures. Synthetic browser checks demonstrate interaction behavior only; persisted
service/store tests separately establish restart, replay and correction behavior.
