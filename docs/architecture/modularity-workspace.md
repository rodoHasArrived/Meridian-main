# Scoped workstation reads

**Status** Active
**Owner** Workstation Shell and UX
**Reviewed** 2026-12-26

This guide covers W2, following the [domain pilots](modularity-domain.md) and the HTTP route baseline at `928a50b2ad`.

## Reading a security

`SecurityWorkspaceSelectionReader` captures the request identity, fund and UTC time before
the first asynchronous call. A configured tenancy registry must confirm the fund owner.
Unknown and foreign funds produce unscoped evidence. The strategy repository applies its
own visibility policy to the retained tenant and company. Both must match for a scoped run.
The repository retains access to supported unscoped history. The impact and open-lot
readers use the same materialized run list. An empty list for a verified fund and
an incomplete reconciliation for a visible run have different meanings.

| Evidence | Source | When evidence is missing or invalid |
|---|---|---|
| Price | `SecurityPricingEvidenceReader` uses the pricing service at the captured economic and knowledge time. | A different security, account, time or source cannot establish valuation readiness. Stale fallback remains visible for review. |
| Vendor contracts | `SecurityEntitlementEvidenceReader` limits disclosed licenses to the effective security, fund and account. | A cached active status cannot extend an expired agreement. Unavailable contracts block the licensing control. |
| Exposure | `SecurityMasterDownstreamImpactReader` reads visible runs and retained reconciliation results. | Incomplete summaries cannot qualify for bulk resolution. |
| Cash-flow source and quality | The passport uses one source read for the blocker and the display. | An unavailable optional source is reported without leaking exception details or dropping the security. |
| Fund casework | `FundReconciliationQueueReader` takes the tenant and company to the scoped repository and verifies each returned row. | A missing queue reports an unavailable reason. Missing identity or foreign rows fail the read. An empty queue has zero rows. |

A price preview has no receipt ID. The operator’s explicit selection can still create a
retained receipt, and existing receipt replay is unchanged. A provider with no read-only
preview cannot supply an indicative price. In the historical fixture, 97 and 98 precede
the cutoff and 105 follows it. Both paths choose 98 percent of par. The comparison at 99
differs by 1.0204 percent. The preview writes zero receipts and the selection writes one.

## Close and report scope

The passport lacks the book, account, entity and period needed for a close decision.
It points operators to the existing close command center. Only the command center can
evaluate the complete scope. A missing, stale, failed or mismatched mandatory contribution
continues to block close. Neither the presence of a ledger row nor the absence of open
casework substitutes for the command center.

Fund totals use the requested accounting instant. The casework queue presents current
retained cases and their own activity timestamps. A historical NAV request does not turn
that queue into historical close evidence. Fund, NAV and compatibility report readers
use the repository's visible run set. A selected ledger filter is captured before reads
start. Clients must discard late responses after switching funds, even if the security
ID has stayed the same.

## Verification and rollback

Exercise `SecurityMasterPricingServiceTests`, `SecurityMasterInstrumentPassportTests`,
`SecurityMasterWorkbenchGovernanceProjectionTests`, `FundOperationsWorkspaceReadServiceTests`,
`WorkstationEndpointsTests` and `FinancialOperationsCommandCenterReadServiceTests`. The
same-fund fixture gives two runs to different companies. Each reader sees the authorized
one. The casework fixture retains statement-42, one critical case and its original timestamp.

The change adds a nullable response property and a preview method. It introduces no
migration or second writer. If an evidence adapter fails, remove that registration while
retaining scope checks and unavailable status. For a client rollback, older readers may
ignore the new reason field. Never replace an unavailable preview with a receipt-writing
selection, or substitute an unscoped run query.
