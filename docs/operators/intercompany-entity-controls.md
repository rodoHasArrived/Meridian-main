# Intercompany and entity controls

**Status:** active procedure

**Owner:** Accounting and Ledger

**Reviewed:** 2026-11-18

Use Accounting's entity/intercompany and consolidation views to inspect the shared entity timeline,
agreements, books, source evidence, counterpart proposals and consolidation output. Desktop uses
the same host APIs. Open a retained source before approving a material journal; a proposal or
preview is not a posted balance.

1. Establish the tenant-owned organization and entity/book mappings. Retain evidenced lifecycle
   windows and successor identities. Uncovered history remains unknown.
2. Configure chart roles and append bindings for stable chart nodes. Keep old ledger names as
   historical aliases when renaming. Use one unambiguous output account per elimination role.
3. Create and review legal terms and exact retained agreement evidence in the
   canonical agreement registry. In Accounting profiles, select that exact approved legal version
   and hash, then configure the party books, accounting template and stable account mappings.
   Legal terms are read-only there. Approve the exact profile revision before governed posting.
   Configuration owner approval cannot approve or amend the legal agreement.
   Guarantees remain record-only; loan counterpart templates support principal.
4. For existing books, inspect `LegacyWarning` decisions. Use legacy-attribution candidates to
   obtain exact source digests and retain approved attribution evidence. Do not edit old journals
   to populate new dimensions. Prepare controls preflight and activate only its current version
   and digest after all required evidence is resolved. New books begin enforced.
5. Source posting retains counterpart work durably. Review delivery failures, retry the same
   proposal, or explicitly link a supported existing counterpart with evidence. The destination
   reviewer uses the ordinary journal workbench. Compare transaction identities; equal amount and
   period alone do not establish a duplicate. Split source journals that mix several event groups
   with unattributed cash or other contra legs; proposals never allocate shared legs by guesswork.
   An automatic reversal uses the original reviewed economics and rate and requires an isolated,
   posted two-leg event with retained party, book and chart identity. A broader manually linked
   journal or an existing target correction requires explicit manual correction/linking; a second
   automatic inverse is refused.
6. For consolidation, select the organization, root, dedicated elimination book, period and date.
   The book's exact policy version selects v1/v2/v3/v4 behavior. Configure approved rate-set and FX
   policy revisions before v3/v4. Retain historical/opening facts and any declared average period;
   a missing rate blocks eliminated output rather than producing a misleading mismatch.
7. For an owned-member change, create a distinctly named empty dedicated reporting book in the same
   fund/root, configure its role/FX authority and period, and prepare the reporting transition.
   Inspect the member diff, old history, new sources and fingerprint. An independent reviewer reopens
   the retained preview ID and approves that exact fingerprint. Use the old book before cutover and
   the new book at/after it. The new target never imports old overlays; former-member external
   exposures remain gross and non-eliminable. A changed operand requires a new preview.
8. Inspect gross, proposed, posted, actual and preview columns, directed intercompany breaks,
   translation reserve, economic translation differences and rounding separately. Create drafts,
   obtain normal independent review, and post through the existing workbench. A changed source or
   authority requires a rerun. Corrections are new linked adjustments; process elimination dates
   in order.

For structured legal terms, retain a new native proposal rather than editing an approved version
or an accounting profile. Declare annual decimal rates, basis-point spreads, schedules, calendar
and allocation references explicitly. Use the date preview to inspect boundaries and payment dates;
it calculates no interest, fees or ledger due dates. Legacy calendar-day settlement terms are not
converted to business days automatically. A missing calendar or an unstructured agreement remains
unavailable for date preview.

## Tracking agreement lifecycle work

Open the **Obligation monitor** in Accounting's entity operations view, or the desktop
**Lifecycle queue** tab. Select the owned book, as-of date and expiry horizon, then load the queue.
Loading reads current observations and retained cases without changing history.

1. Track a current finding explicitly, with a reason. Its first-seen time begins with that retained
   observation. Refreshing the observation preserves the owner and earlier history.
2. Assign or reassign an owner, add a note and evidence references, or mark follow-up as awaiting
   review. These actions require ledger-report management permission for the agreement's parties.
3. Resolve with a reason and evidence only after reviewing the underlying work. Resolution records
   an operator disposition; an agreement that still needs amendment or termination uses its existing
   legal workflow. Reopen a case when follow-up is required again.
4. If another operator or a source changed, refresh the queue and inspect the current case before
   retrying. The expected case version, record hash and source fingerprint protect every update.

An absent finding can mean the selected date or horizon changed; it does not clear the retained
case. Stale, partial or unavailable source evidence prevents case mutation. Case age uses the first
retained observation, while overdue days use the due date and selected as-of date.

The guarantee register shows the applicable approved terms, declared parties/roles, beneficiary,
currency, cap and dates. **Measured exposure is unavailable** until a reviewed underlying exposure
source exists. A cap must not be read as an outstanding balance. Queue actions and guarantee
disclosure do not generate repayment journals, change a close decision or authorize cash movement.

## Accruing loan interest

Interest on an intercompany loan can be calculated from its approved structured terms: fixed-rate,
floating-rate (from approved rate fixings) or periodically compounding. It needs two approved
accounting profiles of the same legal agreement: the `Loan` profile that carries posted principal,
and a `LoanInterest` profile that maps interest receivable and payable and puts interest income on
one party against interest expense on the other.

1. Preview with `POST /api/ledger/intercompany/accruals/preview`, giving the source book, the two
   profile IDs and the window. `accrualTo` is exclusive: June is `2026-06-01` to `2026-07-01`.
   Nothing is saved. The response shows each slice, the rounded amount, the draft that would be
   retained and an evidence digest.
2. Draft with `POST /api/ledger/intercompany/accruals/drafts`, sending the same selection and the
   digest from the preview. If terms, profiles, principal or FX changed in between, the request is
   refused and you preview again.
3. Review the draft in the source book's journal queue like any other entry. It is dated on the last
   accrued day and is not submitted, approved or posted for you.
4. After it posts, the counterpart arrives as a proposal draft in the other entity's review queue.

Both routes need ledger management permission. You cannot supply a rate, day count, principal or
amount; they are resolved from approved records. Do not edit the computed lines. If the amount is
wrong, correct the terms, profile or principal and recompute: a draft that has not yet been submitted
is refreshed in place, and edited lines block review.

An accrual is unavailable, with the reason stated, when a day in the window has no approved
`LoanInterest` profile revision or falls outside the declared schedule; when the loan is
unstructured; when a floating-rate period has no approved fixing at its observation date; when a
compounding window is not covered by posted, unreversed earlier accruals or crosses a period; when
no principal is posted under the `Loan` profile;
when a posted accrual already covers part of the window (reverse it first); when the source book has
no open period containing the last accrued day; or when a cross-currency loan has no approved FX
configuration. After an amendment, approve a `LoanInterest` profile revision that pins the amended
legal version before accruing the affected days; the days on each side of the amendment then use
their own rate.

### Amending or renewing an agreement (ADR-036)

1. In the obligation monitor, choose **Start amendment** on an expiring or expired-exposure finding.
   It opens the amendment draft pre-filled from the current approved version. Nothing is saved until
   you save it, and the draft still needs independent legal review.
2. While a proposal is open, the monitor shows an advisory *amendment pending* finding. Use
   **Changed fields** on the proposal to review exactly what differs from its base version.
3. After legal approval, use **Draft re-pinned profile revisions** on the agreement. It drafts a
   successor revision, pinned to the approved version, for every accounting profile of the agreement.
   Profiles with a submitted or open draft revision, or that are retired, are skipped with the reason.
   Each draft still needs its own accounting review before accruals can use it.
4. Until those drafts are approved, the monitor reports a *profile coverage gap* for the days accruals
   would refuse. The gap clears once an approved revision pinned to the version in force covers them.

Desktop offers the same steps in the agreements workspace: **Start amendment from selected
finding**, **Show changed fields of the pending proposal** and **Draft re-pinned profile
revisions**. A renewal with the same parties is an amendment; new parties need a new agreement.

Floating-rate loans use reviewed rate fixings. Propose a fixing for the index and observation date
with `POST /api/ledger/intercompany/rate-fixings`; someone else approves it. A correction is a new
approved value, never an edit. Each accrual period uses exactly the approved fixing observed the
agreement's fixing lag before the period starts, plus the spread.

A fixed management fee declared on an agreement is accrued the same way, through
`POST /api/ledger/intercompany/fees/preview` and `/drafts` under the `ManagementFee` profile.
Percentage fees and loan commitment or utilisation fees are not calculated.

A book can opt in to scheduled accruals. Propose a schedule for one loan-interest profile and its
principal profile with `POST /api/ledger/intercompany/accrual-schedules`; someone else approves it.
An active schedule drafts each completed period that ends after approval and enters it in ordinary
review; nothing posts, and existing drafts are never recomputed.

With a ledger database configured, journal drafts and their command receipts are kept in
PostgreSQL, so two hosts cannot change the same draft at once. To link an existing posted
counterpart instead of a generated one, choose the counterpart book and then the journal from the
list of posted journals that reciprocate the source; linking re-checks the choice.

## Confirming intercompany balances

Each side confirms the due-to/due-from balance of an approved accounting profile at a date, from
posted journals only. Load the book's confirmations for the period end, then:

1. Pin the current balances with `POST /api/ledger/intercompany/confirmations`. Both sides' posted
   balances are recorded with a balance digest.
2. Confirm or dispute this book's side. The same person cannot confirm both sides, and an
   unbalanced pair cannot be confirmed.
3. A dispute needs a reason and is resolved, with a reason, by someone other than the disputer.
4. After a resolution, **Draft adjustment** pre-fills a balanced journal draft in this book: enter
   the signed amount for this book's intercompany receivable or payable and a non-intercompany
   offset account. It lands in the journal entry review queue linked to the dispute; nothing is
   submitted or posted. Review and post it there, then pin the corrected balances again.

The other book may belong to another company of your tenant, when the approved accounting profile
maps it. Both companies see the confirmation, and each acts only on its own side. A dispute between
two companies is resolved only when each side has recorded its own resolution ("Record this book's
resolution"). `DEC-IC-CONFIRM-003` (ADR-035) records this decision, accepted by the repository
owner on 2026-11-25.

Open findings appear in the close advisory as `intercompany.confirmation.not-proposed`,
`awaiting-confirmation`, `disputed`, `balances-changed`, `resolved-awaiting-proposal` or
`unavailable`. These warnings do not change close eligibility.

A book can adopt one **confirmation close policy** (ADR-032) on the same screen. Choose which of
the findings above (except `unavailable`) block close and give a reason; a different reviewer
approves it, and it can be rejected or disabled with a reason. While it is active, a listed finding
at the close period end adds an `intercompany-confirmation` close-readiness blocker, and
confirmation status that cannot be read stops close until it can. Disabling the policy makes
confirmation advisory again. `DEC-IC-CONFIRM-002` records this decision, accepted by the
repository owner on 2026-11-25.

Ordinary legal approval retains the independent-reviewer rule. To attest an external legal review,
select the exact submitted hash and accepted retained review document, identify the distinct
external reviewer and date, and supply the attestation rationale. The preparing Meridian operator
may record this separate decision; the audit identifies the external reviewer and authenticated
attester separately. The same evidence-bound option applies to legal lifecycle revisions. It does
not authorize self-approval of a journal.

Existing legacy-attribution review stays independent by default. Explicit operator-reviewed mode
requires the same retained preparing/reviewing operator, evidence and review rationale. Inspect the
exact source digest and legal/profile/account pins before recording it; a correction appends a new
attribution rather than changing the posted line.

To retract an active assertion, append a reviewed successor with `Revoked = true`, the exact
expected prior attribution and a review rationale. Preserve every source, legal/profile, account
and transaction pin; do not use revocation to relink an assertion. The active projection excludes
the retracted assertion, and its immutable history remains available.

Evaluate obligation advisories for the selected book/fund and as-of date. The default expiry horizon
is the tenant's reviewed default, or 30 calendar days when none is active; a horizon you enter for
one evaluation still wins. To change the default, propose it with a reason under **Tenant default
expiry horizon**; it applies only after a different operator approves it, and approval supersedes
the previous default. Inspect expiry, coverage, lifecycle and guarantee findings and their source
versions; refresh stale results and investigate unavailable authority. These advisory findings do
not change close-readiness blockers or posting eligibility. Existing blocking balance-schedule
requirements, controlled-close rules and any active confirmation close policy remain authoritative.

For WindingDown, use a retained controlled-close authorization for the exact settlement, closing
expense, tax, revaluation or correction obligation. New commitments remain blocked. Dissolved and
Merged entities remain readable; exceptional correction requires separately approved evidence.
Do not remove an owned entity merely to make a perimeter preview succeed.

Prepare, submit and approve a closing or correction draft before obtaining its exact controlled-close
authorization. Review checks legal, profile, account and FX authority without granting posting
eligibility or requiring a posting approval in advance. Actual append always rechecks lifecycle
status and the final retained approval and authorization; a successful review posts nothing.

The shared API families are `/api/fund-structure/intercompany-agreements`,
`/api/ledger/intercompany-accounting-arrangements`, entity
`/lifecycle` and `/timeline`, `/api/ledger/intercompany/account-bindings`,
`/api/ledger/intercompany/legacy-attributions`, `/api/ledger/intercompany/proposals`,
`/api/ledger/intercompany/accruals`, `/api/ledger/intercompany/accrual-schedules`,
`/api/ledger/intercompany/fees`, `/api/ledger/intercompany/rate-fixings`,
`/api/ledger/intercompany/confirmations`, `/api/ledger/intercompany/confirmation-close-policies`,
`/api/ledger/intercompany/breaks`, book `/controls`, `/api/ledger/consolidation`, and its `/transitions` preview/activation/history routes.
Use the host's authenticated capability responses; service absence is an unavailable capability.
The native agreement `/{id}/schedule` read selects an approved version or proposal for dates-only
preview. `/api/ledger/intercompany/obligations` requires an owned ledger book and explicit as-of
date, with optional `expiryHorizonDays` defaulting to 30. The response retains schedule/guarantee
observations and source fingerprints without granting financial authority.
Decimal amounts on this new monitor response are exact strings. The existing canonical balance
schedule's numeric JSON and fingerprint remain unchanged; clients must not reserialize the
monitor response to manufacture a canonical schedule hash.
PostgreSQL is the governed multi-resource commit authority. File stores are durable local/demo
counterparts and do not establish production certification or cross-process transactional fencing.
With a ledger database configured, journal drafts and their command receipts are also kept in
PostgreSQL (ledger migration 077), so two hosts cannot change the same draft at once.

Canonical legal-reference postings require the ledger-owned standalone transaction or the
sealed native producer that retains authority through its outer commit. Generic caller-owned
transactions and ordinary atomic-lot append APIs refuse those references; acquiring a caller
lease does not override that capability boundary. Native legal-only journals remain valid,
but governed role-based elimination requires reviewed accounting-profile attribution first.

See the [domain dictionary](../domain/intercompany-agreements-and-entity-lifecycle.md),
[versioned consolidation scope](../domain/intercompany-consolidation.md) and
[implementation sequence](../engineering/plans/intercompany-entity-controls.md) for evidence and
unsupported boundaries. Retain exact check results and Windows limitations with the change.
