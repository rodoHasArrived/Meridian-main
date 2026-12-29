# UFL Supported Asset Profiles

**Owner:** Core Team
**Audience:** Product, architecture, domain, storage, and application contributors
**Last Updated:** 2026-11-14

**Status:** active
**Scope:** reference framework and historical asset-profile index
**Reviewed:** 2026-11-14

## Summary

This index groups UFL capability profiles and target-state reference detail. Asset-profile links
pinned to commits of the former `archive/docs/` folder retain historical designs; they are not maintained delivery plans.
Use the [roadmap registry](../roadmap/README.md) for current commitments and the
[source module registry](../source/README.md) for implementation ownership and validation commands.
The implementation uses Security Master types in `src/Meridian.FSharp/Domain/` and mapping in
`src/Meridian.Application/SecurityMaster/`; confirm each proposed capability against its current owner.

The 2026-05-29 assessment described direct lending as the deepest vertical slice. The profiles below
record baseline and proposed support across Security Master, ledger, Accounting, Reporting, Data,
and workstation workflows. They do not establish current milestone closure or release readiness.

UFL should be read as a shared capability and conformance framework first. Individual asset profiles are thin delta documents over the canonical [UFL Capability Model](ufl-capability-model.md), maturity levels, projection/evidence kernel, and milestone contracts.

## Evidence Boundary Recorded In The 2026-05-29 Assessment

- Direct lending is the deepest UFL vertical slice and still owns the dedicated implementation roadmap.
- Reference-data endpoint support currently exists for bonds, options, equities, futures, FX spot, swaps, commodities, crypto, deposits, money-market funds, and certificates of deposit.
- Commercial paper, treasury bill, repo, cash sweep, other-security, CFD, and warrant packages remain active target-state designs unless their individual checklist marks a narrower baseline as delivered.
- Do not treat a target-state package as complete just because a `SecurityKind` case, CSV parser mapping, or basic projection exists.

## `SecurityKind` Cases Without An Asset Profile

As of the 2026-11-14 review, the `SecurityKind` union in
`src/Meridian.FSharp/Domain/SecurityMaster.fs` carries cases that postdate the 2026-05-29 assessment
and have no asset profile in this index or a row in the [UFL Conformance Matrix](ufl-conformance-matrix.md):

| Group | `SecurityKind` cases |
| --- | --- |
| Private markets and credit | `StructuredCredit`, `PrivateFundInterest`, `PrivateCompanyEquity`, `RealEstateHolding`, `CommitmentGuarantee` (`DirectLoan` is covered by the direct-lending slice) |
| FX and rates derivatives | `FxForward`, `NonDeliverableForward`, `CreditDefaultSwap`, `Swaption`, `CapFloor` |
| Funds and notes | `InvestmentFund`, `StructuredNote` |
| Custom coverage | `CustomAsset` (the governed profile-backed case that implements the custom-asset lane below) |

A union case alone establishes at most L1 (Canonical Terms). Do not assign these cases a higher
maturity level until a conformance-matrix entry cites implementation and test evidence. The
reference-data endpoint families listed above were rechecked on 2026-11-14 and are unchanged.

## UFL Maturity Model

| Level | Name | Meaning |
| ---: | --- | --- |
| L0 | Cataloged | Asset appears in roadmap or docs only. |
| L1 | Canonical Terms | `SecurityKind`, terms, mapping, and validation exist. |
| L2 | Reference Read | Stable DTOs or endpoints expose canonical reference data. |
| L3 | Projection Safe | Rebuildable projections, checkpoints, lineage, and replay tests exist. |
| L4 | Operational Workflow | operator actions, approval/review, correction, and audit trail exist |
| L5 | Accounting/Reconciliation Integrated | journals, period controls, reconciliation, and reporting evidence exist |

The [UFL Conformance Matrix](ufl-conformance-matrix.md) retains the dated maturity assessment and
proposed next levels. A new assessment must cite current implementation and test evidence; use
`partial` instead of rounding up when that evidence is mixed.

## Architectural Lanes

| Lane | Owner | Includes |
| --- | --- | --- |
| Lane A - UFL Reference Kernel | Security Master | canonical identity, terms, aliases, issuer/counterparty, underlying links, validation, read APIs |
| Lane B - UFL Projection and Evidence Kernel | Shared application/storage infrastructure | rebuild orchestration, checkpoints, event lineage, provenance, replay-safe read models |
| Lane C - Asset-Specific Operations | Vertical modules when needed | servicing, corporate-action accounting, repo exposure, swap references, option chain lifecycle, fixed-income extensions |

## Provider Payload Boundary

Provider payloads may be retained as evidence, import source, and troubleshooting context. Downstream UFL workflows must consume canonical Security Master identities, canonical terms, canonical aliases, and canonical projections, not raw provider payloads.

## Foundation Documents

| Document | Role |
| --- | --- |
| [UFL Capability Model](ufl-capability-model.md) | Capability set, maturity levels, lanes, and required asset-profile sections. |
| [UFL Conformance Matrix](ufl-conformance-matrix.md) | Dated maturity assessment, proposed next levels, gaps, and evidence requirements. |
| [UFL Projection and Evidence Kernel](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-projection-and-evidence-kernel.md) | Shared projection metadata, rebuild, checkpoint, lineage, and provider-isolation target. |
| [UFL Accounting Impact Model](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-accounting-impact-model.md) | Shared accounting/reconciliation capability boundary and L5 milestone pattern. |
| [UFL Asset Profile Template](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-asset-profile-template.md) | Required structure for converted asset profile documents. |

## Naming Standard

All new F# types and C# DTOs proposed in these profiles must follow the
[Meridian Domain Naming Standard](../ai/claude/CLAUDE.domain-naming.md).

**Key rules for type names proposed in UFL packages:**

| Concept | Required pattern | Examples |
|---|---|---|
| New identifier types | `XxxId` single-case DU | `CorpActId`, `OptChainId` |
| Instrument definition records | `XxxDef` | `BondDef`, `EquityDef`, `OptDef`, `FutDef`, `FxDef` |
| Trait records (cross-cutting) | `XxxTr` | `OwnTr`, `IncTr`, `ConvTr`, `RedTr`, `SenTr` |
| Link / join records | `LeftRightLnk` | `SecIssLnk`, `SecExchLnk`, `CorpActSecLnk` |
| Status discriminated unions | `XxxStat` | `CorpActStat`, `SecurityStat` |
| Boolean fields | `Is`/`Has` prefix | `IsCallable`, `HasVoting`, `IsBullet` |
| Date fields (new F# code) | `Dt` suffix | `MaturityDt`, `IssueDt`, `ExpiryDt` |

## Custom Asset Composability

UFL should include a user-configurable custom-asset lane for repeatable instruments that do not yet justify a compiled asset package. The custom lane must be composable, governed, versioned, and promotion-ready: users configure approved capability profiles and typed fields, while Meridian preserves canonical Security Master identity, lineage, validation, projection rebuild safety, and review controls. See [UFL Custom Asset Composability](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-custom-asset-composability.md).

Custom assets are not a bypass around modeling discipline. One-off generic instruments can still use `OtherSecurity`, but repeated profile-backed instruments should be reviewed for promotion into dedicated packages when their usage becomes operationally important.

## Asset Profiles

| Group | Profiles |
| --- | --- |
| Foundation | [Capability Model](ufl-capability-model.md), [Conformance Matrix](ufl-conformance-matrix.md), [Projection and Evidence Kernel](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-projection-and-evidence-kernel.md), [Accounting Impact Model](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-accounting-impact-model.md), [Asset Profile Template](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-asset-profile-template.md) |
| Deep vertical slice | [Direct Lending Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-direct-lending-target-state-v2.md), [Direct Lending Implementation Roadmap](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-direct-lending-implementation-roadmap.md) |
| Listed and derivative instruments | [Equity Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-equity-target-state-v2.md), [Option Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-option-target-state-v2.md), [Future Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-future-target-state-v2.md), [Warrant Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-warrant-target-state-v2.md), [CFD Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-cfd-target-state-v2.md), [Swap Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-swap-target-state-v2.md) |
| Rates, cash, and credit | [Bond Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-bond-target-state-v2.md), [Treasury Bill Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-treasury-bill-target-state-v2.md), [Commercial Paper Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-commercial-paper-target-state-v2.md), [Certificate of Deposit Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-certificate-of-deposit-target-state-v2.md), [Deposit Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-deposit-target-state-v2.md), [Cash Sweep Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-cash-sweep-target-state-v2.md), [Money Market Fund Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-money-market-fund-target-state-v2.md), [Repo Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-repo-target-state-v2.md) |
| Other asset coverage | [FX Spot Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-fx-spot-target-state-v2.md), [Commodity Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-commodity-target-state-v2.md), [Crypto Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-crypto-target-state-v2.md) |
| Custom and generic coverage | [Other Security Capability Profile](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-other-security-target-state-v2.md), [UFL Custom Asset Composability](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/ufl-custom-asset-composability.md) |

## Notes

- These packages are intentionally grounded in Meridian's current `SecurityKind` union and validation rules.
- Where a package proposes new projections, services, or endpoints, those are target-state additions unless current code evidence is named in the package.
- The direct-lending document stays authoritative for the deepest fund-ops specialization; the others are thinner implementation-ready companion blueprints.
- Keep UI references aligned with the current browser workstation workspaces: `Trading`, `Portfolio`, `Accounting`, `Reporting`, `Strategy`, `Data`, and `Settings`.
