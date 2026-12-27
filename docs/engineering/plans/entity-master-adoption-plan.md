# Entity Master Adoption: Counterparties and Fund Structure

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-24

This plan covers the remaining consumers of the entity master that
[ADR-033](../../adr/033-entity-master-bounded-context.md) names: counterparties and fund-structure legal
entities. The owner accepted ADR-033 and answered this plan's open questions on 2026-12-24
(`DEC-ENTITY-MASTER-001`). The plan is a
working input, not a status source. Live status stays in the [roadmap registry](../../roadmap/README.md).

## Where adoption stands

| Consumer | State | Evidence |
|---|---|---|
| Security Master issuers | EDGAR ingest finds or registers the issuer by CIK and records a valid-dated issuer link. CIK no longer chooses between share classes. | `EdgarIngestOrchestrator.LinkIssuerAsync`, `EdgarIngestOrchestratorTests` |
| Issuer concentration | The portfolio exposure report groups gross exposure by linked issuer and reports unlinked exposure separately. | `IssuerConcentrationService`, `GET /api/portfolio/exposure` (`issuerConcentration`) |
| Counterparties (stage 1) | Implemented 2026-12-24, synthetic evidence only. Each OTC master agreement write records `CounterpartyEntityId`, found or registered by LEI; no LEI means no link, and a name never selects an entity. Existing agreements link on their next write. Counterparty concentration groups OTC credit exposure by ultimate parent as of the date, with an unlinked bucket and lists of netting sets that are not valued or not fully marked. Netting sets without collateral are counted. | `OtcCounterpartyEntityLinker`, `CounterpartyConcentrationService`, security-master migration 080, `GET /api/security-master/otc/counterparty-concentration`, `OtcCounterpartyEntityLinkTests`, `OtcContractsPostgresTests.CounterpartyEntityLink_RoundTrips_AndFollowsTheLei` |
| Fund-structure legal entities (stage 2) | Implemented 2026-12-24, synthetic evidence only. A legal entity's `MasterEntityId` is the latest version of an append-only, audited link, also recorded as a lifecycle event. A retained merger proposes a parent link that a second operator confirms. An administrator-only divergence report compares fund ownership groups with legal groups. | `EntityMasterLinkService`, `IEntityMasterLinkStore` (in-memory, file and PostgreSQL), fund-structure migration 010, `/api/fund-structure/entities/{entityId}/entity-master-link`, `/api/fund-structure/entity-master-link-proposals`, `/api/fund-structure/entity-master-divergence`, `EntityMasterLinkServiceTests`, `EntityMasterLinkStoreTests` |

## Principle: identity is shared, lifecycle is not

The entity master owns **identity**: one `EntityId` per legal entity, its LEI and CIK, and the
valid-dated parent hierarchy. It does not own operating state.

Fund structure already keeps an immutable, hash-chained lifecycle per tenant
(`EntityLifecycleRevisionDto`). That timeline has half-open status windows (`Draft` … `Dissolved`,
`Merged` with a successor), revision pinning, and read leases that accounting transactions hold until
they commit. Those are accounting controls for one tenant's books. Moving them into a shared master
would couple every tenant's postings to a cross-context store, and ADR-033 rejects that for the same
reason it keeps issuers out of the Security Master.

So adoption **links** the contexts and never merges them:

- A fund-structure legal entity gains an optional `MasterEntityId` that references the entity master.
- The fund-structure lifecycle stays the authority for whether that tenant may post against the
  entity. The entity master stays the authority for who the entity is and who its parent was on a date.

## Stage 1: Counterparty identity (OTC master agreements)

1. Add an optional `CounterpartyEntityId` to `OtcMasterAgreementDto` and its request. Keep
   `Counterparty` and `CounterpartyLei` as display and evidence fields, as ADR-033 does for
   `IssuerName`.
2. On create or amend, when an LEI is present, find the entity by LEI or register it, then record the id.
   Without an LEI, record no link and never match by name.
3. Counterparty exposure, by netting set or by agreement, groups by the counterparty's **ultimate parent
   as of the valuation date**. This is the counterparty counterpart of the issuer concentration consumer.
4. Backfill links lazily on the next write. There is no bulk migration, which matches ADR-033 decision 4.

**Done when:** each agreement written after the change carries an entity link when it has an LEI,
counterparty exposure groups by ultimate parent with an unlinked bucket, and both stores have tests.

## Stage 2: Fund-structure legal entities

1. Add `MasterEntityId` (nullable) to the fund-structure legal entity record and its migration. Linking
   is an explicit, audited operator action, recorded as a `LegalEntityLifecycleEventDto` with evidence.
   It is never inferred from the name.
2. **Reconciling the two timelines.** This is the part ADR-033 decision 5 asks each change to state.

   | Fund-structure event | Entity-master effect |
   |---|---|
   | `Draft` / `Forming` | None. A forming vehicle may not be a legal entity yet, so it is linked once it is registered. |
   | `Active`, `AmendmentPending`, `Restructuring`, `WindingDown` | None. These are operating states of the tenant's books. |
   | `Dissolved` | None in the entity master. Dissolution is tenant-local. The legal entity may still exist, and other tenants may still reference it. |
   | `Merged` with `SuccessorEntityId` | Proposes, and does not apply, a parent or successor link in the entity master. An operator confirms it, because a merger in one tenant's books is evidence about the shared entity but not proof of it. |
   | Parent change in the fund structure tree | No automatic write. The fund structure tree is an *ownership and reporting* hierarchy, and the entity master hierarchy is a *legal parent* hierarchy. They can legitimately differ. A divergence report lists the entities where they disagree. |

3. Read leases stay in fund structure. An accounting transaction never holds a lock in the entity
   master.
4. Consolidation and intercompany controls keep keying on fund-structure entity ids. Cross-tenant
   reporting, for example "every fund's exposure to issuer X's group", joins through `MasterEntityId`.

**Done when:** the link and its audit event exist, the merger proposal and divergence report have
tests, and no accounting path reads the entity master inside a posting transaction.

**As implemented (2026-12-24):**

- `MasterEntityId` lives in its own append-only table, `legal_entity_master_link` (one version per change,
  keyed by tenant and entity), not as a column on `legal_entity`. That keeps every change with its actor,
  reason and evidence. The latest version is the current value, and a null version records an explicit unlink.
  Each version is also appended to the entity's lifecycle events under a deterministic event id, so a retry
  repairs the event rather than duplicating it.
- One master entity is linked to at most one legal entity per tenant.
- A merger proposal pins the lifecycle revision and content hash it came from. Confirmation is refused if
  that history, or either entity's link, has since moved. The proposer can never confirm. When the
  Security Master independent-reviewer requirement is in force (its setting, or the Institutional profile),
  whoever recorded the merger or either link cannot confirm either.
- The fund-structure tree has no entity-to-entity ownership: policy allows `Fund Owns Entity`, and an
  `Entity Owns Vehicle` link only names the vehicle's legal entity. The divergence report therefore compares
  groups, not direct parents. It reports each linked entity whose owning fund's linked entities resolve to
  more than one entity-master ultimate parent, and each linked entity owned by more than one fund.
- `EntityMasterPostingIsolationTests` fails if ledger, posting, consolidation or intercompany sources
  reference the entity master or its links.

## Stage 3: Workstation surfaces

Both workstations need an entity view: identity, LEI and CIK, the parent hierarchy as of a date, linked
securities, and linked fund-structure entities. It goes under **Accounting**, beside Security Master (owner
decision of 2026-12-25; this first said Data). It must not add a top-level navigation item. Build it from a shared read model, so the browser and WPF lanes use the same
seam (see the [WPF alignment plan](wpf-web-ui-alignment-plan.md)).

The design is in [P3: Entity Overview and Entity Readiness Checklist](../blueprints/entity-overview-and-onboarding-readiness.md).

## Owner decisions (2026-12-24, `DEC-ENTITY-MASTER-001`)

1. ADR-033 is accepted, which opens all three stages.
2. Stage 1: an agreement with no LEI is reported in an explicit **unlinked** bucket, matching issuer
   concentration. It is not blocked from counterparty-exposure reporting.
3. Stage 2: a merger proposal is always confirmed by someone other than its proposer, and under the
   Institutional governance profile it needs an independent reviewer, as governed Security Master
   revisions do. *Implemented: the independent reviewer is required whenever the Security Master
   independent-reviewer requirement is in force.*

Recorded on the owner's instruction of 2026-12-25, for stage 3:

4. Entity views go under **Accounting** in both workstations, following the browser's move of Security Master.
   WPF Security Master itself stays under Data until a separate parity change.
5. Entities may be searched by name for browsing only. A name still never selects an entity for a link,
   merger confirmation or any other write.
6. Security Master view permission is enough to see an entity's identity, hierarchy and issued securities.
   Tenant links and the divergence report keep their own gates.
7. A missing confirmation close policy is advisory in the entity readiness checklist under every governance
   profile, including Institutional.

## Validation

- Store parity: each new link has in-memory and PostgreSQL tests, following `EntityMasterPostgresTests`.
- Consumers: exposure grouping tests with synthetic hierarchies, including a parent change mid-period.
- Docs: update the ADR-033 Implementation Links table as each stage lands.
