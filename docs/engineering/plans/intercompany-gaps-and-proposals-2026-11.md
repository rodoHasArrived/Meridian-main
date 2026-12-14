# Intercompany contracts and entity management: gaps and proposals (2026-11)

**Status:** draft
**Owner:** Accounting and Ledger
**Reviewed:** 2026-11-30

This is a read-only gap review of intercompany contracts and entity management, taken at commit
`079f1bd0`. It is a working input, not a status source. Live status stays in the
[roadmap registry](../../roadmap/README.md). The delivered stages are recorded in
[Intercompany Contracts and Entity Controls](intercompany-entity-controls.md), and the entity-master
work in [Entity Master Adoption](entity-master-adoption-plan.md).

## What already exists

Meridian already has versioned intercompany agreements with structured terms and external review,
accounting profiles, counterpart proposals and aged breaks, loan interest (fixed, floating and
compounding), fixed management fees, accrual schedules, balance confirmation, the entity lifecycle,
and elimination policies `w10-v1` to `w10-v4`. Both the browser and WPF workstations show these
screens. Most gaps are therefore about finishing, joining up and accepting this work.

## Gaps

1. **Acceptance backlog.** W12-ICACCRUAL, ICCONFIRM, ICFLOAT, ICFEE, ICCOMPOUND and ICSCHEDULE are
   `ready_for_acceptance`. The close-blocking code from `DEC-IC-CONFIRM-002` merged in PR 3674, but
   the decision is still `proposed`. [ADR-033](../../adr/033-entity-master-bounded-context.md) is
   still **Proposed** and blocks the entity-master adoption plan.
2. **Entity master only partly used.** OTC master agreements store the counterparty as free text
   (`Counterparty`, `CounterpartyLei` in `src/Meridian.Contracts/SecurityMaster/OtcContracts.cs`).
   Fund-structure legal entities have no link to the shared entity master.
3. **Information for one agreement is scattered.** About 35 `accounting-screen.entity-*` and
   `intercompany-*` browser files and 8 WPF Fund Ledger tabs; no single view shows revisions,
   profiles, accruals, proposals, confirmations, breaks and upcoming expiry for one agreement.
4. **No settlement or netting.** Due-to/due-from balances are accrued, confirmed and eliminated,
   but never paid down or netted.
5. **Consolidation limits.** Indirect or partial ownership, investment/equity elimination and
   guarantee posting are out of scope. Groups larger than two entities are tested only for
   `w10-v2` in memory, not with FX translation or PostgreSQL. W10-CONSOL-001 is `in_progress`.
6. **Smaller term gaps.** Percentage fees, commitment and utilisation fees, management-fee
   schedules, daily compounding, and floors, caps or averaged rates.

## Proposals

### P1. Clear the acceptance backlog in one batch

- One acceptance pack under `docs/roadmap/snapshots/`, following
  `2026-11-19-w12-ic-acceptance-pack.md`: per item, the PR 3674 evidence, the Windows run, what is
  out of scope, and an accept/amend/reject recommendation.
- Include `DEC-IC-CONFIRM-002`, ADR-033 and the adoption plan's open questions (agreements with no
  LEI, independent reviewer for merger proposals).
- After decisions, update `roadmap-items.yml` and `decision-log.yml` and run
  `python build/python/cli/buildctl.py regen --fix`.
- Risk: the evidence is synthetic; the pack must say so.

### P2. Agreement 360 view

- One shared read model (for example `IntercompanyAgreementOverviewDto` in
  `Meridian.Contracts/Ledger`) served by
  `GET /api/fund-structure/intercompany-agreements/{id}/overview`, composed from existing read
  services with no new state.
- Browser: detail panel from `accounting-screen.intercompany-agreements.tsx` linking to existing
  action screens. WPF: matching overview in the Agreements tab (`W8-WPF-PARITY-001`).
- Risks: page-load cost (load sections independently, bound history) and scope leaks (each section
  applies the same tenant and company checks as its source screen).

### P3. Entity master adoption, stages 1 and 2

- Stage 1: `CounterpartyEntityId` on `OtcMasterAgreementDto`, resolved by LEI only (never by name);
  exposure by ultimate parent with an explicit "unlinked" group; links filled on next write.
- Stage 2: nullable `MasterEntityId` on fund-structure legal entities through an audited
  `LegalEntityLifecycleEventDto`; mergers produce confirmed proposals, never automatic changes; a
  report of ownership-tree versus legal-parent-tree disagreements.
- Stage 3: entity view under **Data** in both workstations.
- Depends on ADR-033 acceptance. No posting transaction may read the entity master; enforce with a
  test. Cover both in-memory and PostgreSQL stores.

### P4. Settlement and netting

- A settlement instruction on the existing maker-checker path (agreement, both books, amount,
  cleared balance, optional cash leg) that creates **draft** journals on both sides through the
  proposal pipeline. Nothing posts automatically.
- Multi-entity netting runs that pin each pair's confirmed balance (confirmation version and
  balance digest) and fail if any pair is unconfirmed or has moved.
- Posted settlements re-pin confirmations; close advisories gain a "settled-but-unconfirmed"
  finding.
- Track as a new `W12-ICSETTLE-001` with a decision-log entry. Depends on P1. Cross-currency
  settlement (FX realisation) and bank/treasury integration stay out of scope initially; netting
  requires explicit netting terms on the agreement.

### P5. Consolidation depth

- Test 3- and 10-entity groups for `w10-v3` and `w10-v4` on PostgreSQL.
- Use effective ownership from `FundStructureDtos` for group membership and partial elimination as
  a new rule version (for example `w10-v5`), after a decision-log entry.
- Investment/equity elimination and minority interest last, under their own decision.
- Rerun existing rule-version tests to catch regressions.

## Priority

| Rank | Proposal | Impact | Feasibility | Rationale |
|---|---|---|---|---|
| 1 | P1 Acceptance backlog | High | Very high (docs and decisions) | Unblocks P3 and P4; aligns roadmap with code |
| 2 | P2 Agreement 360 | High for daily use | High (read-only) | Largest usability gain for least risk; helps WPF parity |
| 3 | P3 Entity master stages 1–2 | Medium–high | Medium (needs ADR-033) | Plan already written; links identity across funds |
| 4 | P4 Settlement and netting | High | Medium–low (new posting path) | Largest workflow gap; better after P1 |
| 5 | P5 Consolidation depth | Medium | Medium | Scale tests are quick; partial ownership needs a decision |

Not ranked: percentage and commitment fees, management-fee schedules, and floors, caps or averaged
rates. Each fits the existing rule-versioning pattern and can be added on demand.

## Next step

P2 is designed in [P2: Intercompany Agreement Overview](../blueprints/intercompany-agreement-overview.md).
P4 follows once the P1 decisions are made.
