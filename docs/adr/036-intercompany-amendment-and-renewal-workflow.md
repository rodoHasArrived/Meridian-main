# ADR-036: Intercompany Amendment and Renewal Workflow from Obligation Findings

**Status:** Proposed; first increment implemented, awaiting owner acceptance
**Date:** 2026-11-30
**Owner:** Accounting and Ledger
**Reviewed:** 2026-11-30
**Deciders:** Repository owner (`DEC-IC-AMEND-001`, proposed)
**Supersedes:** None. It extends the obligation monitor and work queue, and works beside ADR-028 and ADR-031.
**Superseded by:** None

## Context

The obligation monitor flags an expiring agreement within a 30-day horizon, and the work queue keeps a case for it.
Nothing linked the finding to the fix. An amendment meant four manual steps:

1. Draft a new legal proposal.
2. Have it approved.
3. Revise every dependent accounting profile (`Loan`, `LoanInterest`, `ManagementFee`) to pin the new version and
   payload hash.
4. Have each profile revision approved.

Until the last step, accruals refuse any day with no single approved profile revision pinned to the version in force.
That refusal surfaced only when someone tried to accrue, often mid-close. The 30-day horizon was also fixed per request,
with no reviewed tenant default.

## Decision

1. **Findings lead to the next step.**
   - Expiring and expired-exposure findings offer **Start amendment**. It opens the existing pre-filled amendment draft
     from the current approved version.
   - A new advisory finding, `intercompany.agreement.amendment-pending` (severity Info), reports an open amendment or
     termination proposal and offers **Review pending proposal**.
   - Nothing is saved or submitted until the operator does so.
2. **Field-level changes.** A proposal's changes against the approved version it was based on are listed field by
   field, keyed by JSON path, through one shared comparer. Both workstations call the same route.
3. **Profile coverage is visible before close.**
   - A read model lists, per ledger book, the day ranges on which a legal agreement is active but no single approved
     profile revision pinned to the version in force applies. These are exactly the days an accrual would refuse.
   - The reasons are `repin-required`, `no-approved-profile` and `ambiguous-profile`.
   - Coverage is owed only after a profile's first approval. A retired profile ends it on purpose.
   - The monitor reports each gap within the horizon as an `intercompany.profile.coverage-gap` finding, which the work
     queue turns into a case.
4. **Re-pinning after legal approval drafts, never approves.**
   - One action drafts, for every accounting profile of the agreement, a successor revision pinned to the chosen
     approved version and its payload hash.
   - The successor starts on the later of the profile's own start and the version's start. It ends at the version's
     legal cutoff, or at the profile's own end if that comes first.
   - Each profile is drafted or skipped on its own, with a reason. A submitted or open draft revision is never
     overwritten, and a retired profile is skipped.
   - Every dependent profile must be within the operator's organization and party grants before anything is drafted.
   - A retried request returns the same drafts.
   - Each draft still needs its own accounting review. Legal and accounting approval stay separate.
5. **Reviewed per-tenant horizon.**
   - A tenant may set a default expiry horizon (0–3660 days) through maker-checker: one operator proposes it and someone
     else approves it. Approval supersedes the previous default.
   - Monitor and work-queue reads use it when the request names no horizon. A request that names one still wins.
     Without an active setting the default stays 30 days.
   - Settings are retained append-only in ledger migration 088 (`intercompany_obligation_horizon_settings`), with a
     file store for local hosts.

## Consequences

- The days accruals would refuse are visible within the monitoring horizon, and re-pinning is one reviewed action
  instead of one hand-built revision per profile.
- No review, posting or authorization control is weakened. No path approves legal terms or accounting configuration,
  and nothing here posts.
- Findings stay advisory and never change close readiness or posting eligibility.
- The re-pin batch is not atomic across profiles by design. Each profile is drafted or skipped with its reason, so one
  open draft does not block the others.

## Implementation

| Area | Location |
|---|---|
| Contracts and field comparer | `src/Meridian.Contracts/Ledger/IntercompanyAmendmentDtos.cs` |
| Coverage, re-pin drafting, proposal changes | `src/Meridian.FinancialOperations/Intercompany/IntercompanyAmendmentService.cs` |
| Horizon maker-checker | `src/Meridian.FinancialOperations/Intercompany/IntercompanyObligationHorizonService.cs` |
| Monitor findings | `src/Meridian.FinancialOperations/Intercompany/IntercompanyObligationMonitorService.cs` |
| Stores and migration | `src/Meridian.Storage/Ledger/*IntercompanyObligationHorizonStore.cs`, `V_ledger_088__intercompany_obligation_horizon_settings.sql` |
| Routes | `src/Meridian.Ui.Shared/Endpoints/IntercompanyAmendmentEndpoints.cs` |
| Browser | `accounting-screen.entity-obligations.tsx`, `accounting-screen.intercompany-agreements.tsx`, `components/accounting/intercompany-amendment-tools.tsx` |
| Desktop | `IntercompanyAgreementWorkspace.Amendments.cs`, `IntercompanyAgreementsControl.xaml` |

Routes:

- `GET /api/ledger/intercompany/profile-coverage`
- `GET /api/fund-structure/intercompany-agreements/{id}/proposals/{proposalId}/changes`
- `POST /api/fund-structure/intercompany-agreements/{id}/profile-repins`
- `GET|POST /api/ledger/intercompany/obligation-horizon`
- `POST /api/ledger/intercompany/obligation-horizon/{settingId}/decisions`

## Not in this slice

- A WPF accounting-profile create and revise editor. Desktop drafts re-pins; reviewing a profile revision stays in the
  browser profile editor.
- Automatic re-pinning on legal approval. Re-pinning stays an operator action.
- Renewal terms that change parties. A renewal of the same parties is an amendment; new parties need a new agreement.
