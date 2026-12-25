# P3: Entity Overview and Entity Readiness Checklist

**Status:** draft
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-25 (owner decisions recorded)
**Audience:** implementers of the shared UI host, the browser workstation and the WPF Accounting and Fund Ledger pages

This blueprint designs two read-only views. Neither one changes any state.

- **Entity overview** under **Accounting**, beside Security Master. For one entity-master legal entity it shows
  identity, the legal-parent hierarchy on a date, the securities it issues, and the caller's fund-structure
  entities linked to it. Operators find an entity by id, LEI, CIK or a name prefix. This is stage 3 of the
  [Entity Master Adoption](../plans/entity-master-adoption-plan.md) plan, and it meets the last open exit
  criterion of roadmap item `W12-ENTMASTER-001`. The owner moved that criterion from Data to Accounting on
  2026-12-25 (§9).
- **Entity readiness checklist** inside the existing Accounting entity operations. For one fund-structure legal
  entity it lists the setup steps that are missing or need attention: lifecycle history, the entity-master link,
  ledger books, intercompany account bindings, accounting-profile coverage and a confirmation close policy.
  Each item links to the screen that fixes it.

"P3" is the label of the third proposal in the 2026-12-24 intercompany and entity management review: an entity
view plus guided onboarding. It is not a roadmap item ID. Live status stays in the
[roadmap registry](../../roadmap/README.md). The design is grounded in source at commit `10fc555c1`.

## 1. Scope

**In scope**

- Three read-only bounded reads on `IEntityMasterStore`: direct children on a date, issued securities on a
  date, and a case-insensitive legal-name prefix search. The first two use existing indexes. The search adds
  one index in entity-master migration `002_legal_entity_name_index.sql`.
- Shared read model `EntityMasterEntityViewDto`, served by
  `GET /api/entity-master/entities/{entityId}/view`.
- Shared read model `EntityReadinessDto`, served by
  `GET /api/fund-structure/entities/{entityId}/readiness`.
- Browser: an **Accounting → Entities** route (`/accounting/entities`, `/accounting/entities/{entityId}`) next
  to `/accounting/security-master`, and a readiness panel beside the existing entity timeline.
- WPF: an `EntityMaster` page in the Accounting workspace (`ShellNavigationCatalog.Accounting.cs`), and a
  readiness expander in the Fund Ledger entity operations. Both use the same endpoints.
- Moving the account-binding and close-policy book gates into `IntercompanyReadGates`. This is a pure move.

**Out of scope**

- Any command. Linking, unlinking, confirming merger proposals, setting parents and every setup action stay
  on their current screens and routes.
- Using a name to select an entity for any write. Name search is for browsing only: it returns candidates to
  open, and the link, merger and parent routes still take an explicit entity id, reason and evidence. This
  keeps the stage 1 rule that no name ever selects an entity.
- Changing any authorization rule, including the administrator-only divergence report.
- Moving Security Master in WPF. It stays in the WPF Data workspace for now; aligning it with the browser is a
  separate parity item (§9).
- A new top-level navigation item. The browser's top level stays `Trading`, `Portfolio`, `Accounting`,
  `Reporting`, `Strategy`, `Data` and `Settings`.
- Automatic setup. Nothing is created or drafted when the checklist finds a missing step.

**Assumptions**

- An entity-master entity is shared across tenants. Its identity, hierarchy and issuer links are reference
  data. A tenant's links to it (`IEntityMasterLinkStore`) are tenant-local and gated by fund-structure access.
- `EntityTimelineService` already proves the read pattern for one fund-structure entity: entity access →
  organization graph → lifecycle history → profiles → agreements → books. The readiness composer reuses those
  sources instead of adding new ones.
- An entity has a few ledger books at most. Both composers bound their work.

**Depth mode:** full

## 2. Architectural overview

```mermaid
flowchart LR
  subgraph Ent[Accounting → Entities]
    BD[Browser accounting-screen.entities] -->|GET view| EV[EntityMasterViewEndpoints]
    WD[WPF EntityMasterPage] -->|IWorkstationEntityMasterApiClient| EV
  end
  subgraph Acct[Accounting → entity operations]
    BR[Browser EntityReadinessPanel] -->|GET readiness| ER[EntityReadinessEndpoints]
    WR[WPF EntityReadinessWorkspace] -->|IWorkstationEntityMasterApiClient| ER
  end
  EV --> VC[EntityMasterViewComposer<br/>pure: bound, order, summarize]
  EV --> EMS[IEntityMasterStore<br/>+ ListChildrenAsync, ListIssuedSecuritiesAsync, SearchByNameAsync]
  EV --> SQ[ISecurityMasterQueryService.GetByIdAsync]
  EV --> LS[EntityMasterLinkService.ListCurrentLinks / ListProposals]
  ER --> G[IntercompanyReadGates<br/>shared, extended]
  ER --> RC[EntityReadinessComposer<br/>pure: checks → items]
  ER --> LC[IEntityLifecycleStore]
  ER --> LS
  ER --> J[ILedgerJournalStore.ListLedgerBooksAsync]
  ER --> AB[IIntercompanyAccountBindingStore]
  ER --> PC[IntercompanyAmendmentService profile coverage]
  ER --> CP[IntercompanyConfirmationClosePolicyService]
  ER --> AG[IIntercompanyAgreementService.ListAsync]
```

Both composers live in `src/Meridian.Ui.Shared/Services/`. That project is outside the roots scanned by
`EntityMasterPostingIsolationTests` (`Meridian.Ledger`, `Meridian.FSharp.Ledger`, `Meridian.FinancialOperations`,
`Meridian.Storage/Ledger`, `Meridian.Application/Ledger`). So the readiness composer may read entity-master links
and ledger stores side by side, while no posting path does.

### Design decisions

- **Decision:** Two read models, not one.
  **Alternatives considered:** one entity view that also carries the setup checklist.
  **Rationale:** the two answer different questions for different callers. The entity overview is keyed by an
  entity-master id, shared across tenants, and gated by Security Master view permissions. The checklist is keyed
  by a fund-structure entity id, tenant-local, and gated by ledger and fund-structure permissions. Every fix it
  points to is an Accounting screen. One payload would mix two scopes and two permission models.
  **Consequences:** the entity overview links each of the caller's fund-structure entities to its checklist,
  and the checklist links back to the linked entity. Operators move between them in one click.

- **Decision:** Both views go in Accounting: the entity overview beside Security Master, and the checklist
  beside the entity timeline. (Owner decision, 2026-12-25.)
  **Alternatives considered:** the entity overview under Data, as the adoption plan first said.
  **Rationale:** the browser already moved Security Master, the other reference-data surface for legal
  entities, from Data to Accounting (`/data/security-master` redirects to `/accounting/security-master`).
  Issuers, counterparties and fund-structure links are read next to it. The checklist's fixes are
  `accounting-screen.entity-*` screens and the Fund Ledger tabs.
  **Consequences:** no new top-level item. The `W12-ENTMASTER-001` criterion and the adoption plan's stage 3
  text now say Accounting. WPF Security Master stays under Data until a separate parity change moves it.

- **Decision:** Every checklist item and every tenant-scoped section runs the same gate as its source
  endpoint. The two gates not yet shared move into `IntercompanyReadGates` verbatim:
  `CanAccessAccountBindingBookAsync` from `LedgerEndpoints.IntercompanyAccountBindings.cs`, and the book check
  in `IntercompanyConfirmationClosePolicyEndpoints.ExecuteAsync`. A parity test proves that the readiness
  payload and each source endpoint agree for every principal fixture.
  **Rationale:** the P2 overview showed that the source endpoints do not share one rule
  (`BookAllowedAsync` versus `AuthorizedBookAsync` and entity-scoped permissions). New checks would drift.
  **Consequences:** a caller may see some items for a book and not others. Those items say `NotPermitted`.

- **Decision:** Items fail independently. The endpoint returns `200` with a state for each item. Only the
  entity itself fails closed: if the entity access check or the organization graph refuses, the response is
  `403` or `404`, before any book lookup.
  **Rationale:** the PostgreSQL-only authorities (proposals, confirmations, coverage) may be unconfigured on a
  local host. The rest of the checklist is still useful.

- **Decision:** Load sequentially within a total budget (`ReadinessTimeout`, default 10 s, linked to
  `RequestAborted`). An item that does not finish in time becomes `Unavailable` with the reason
  `time-limit`.
  **Rationale:** the profile-coverage gate enters `IntercompanyLedgerReadPermissionScope`, which holds
  request-scoped state in `HttpContext.Items`. That is not safe across concurrent tasks. The same finding is
  recorded in the P2 blueprint.

- **Decision:** Checklist items name a fix target as an enum (`EntityReadinessFixTargetDto`), not a URL.
  **Rationale:** the browser and WPF route to different places, so each client maps the enum to its own
  screen or tab. That keeps client routes out of the shared contract.

- **Decision:** Name search is a case-insensitive prefix match on `legal_name`, at least 2 characters,
  returning at most `ItemLimit` + 1 rows in legal-name then id order. It never feeds a write.
  **Alternatives considered:** a substring or fuzzy search (needs `pg_trgm`, which no Meridian schema uses).
  **Rationale:** a prefix match is served by a plain `lower(legal_name) text_pattern_ops` index on PostgreSQL
  and by an ordinal comparison in memory, with identical results. Results are candidates to open, so a
  similar name cannot cause a wrong link.
  **Consequences:** "Bank of" finds "Bank of Example plc", but "Example" does not. The screen says it matches
  the start of the legal name.

- **Decision:** An unlinked entity-master link is `Advisory`, never `Missing`.
  **Rationale:** `DEC-ENTITY-MASTER-001` allows unlinked entities and reports them in an explicit unlinked
  bucket. They are not blocked. The checklist must not suggest that linking is required to post. Linking never
  affects posting.

- **Decision:** The divergence section in the entity overview needs `AdminMaintenance`, as the divergence
  route does. Other callers see `NotPermitted`.
  **Rationale:** a divergence row names owner funds and the ultimate parents of other entities in the fund's
  group. The existing route is administrator-only for that reason. The overview filters the report to rows
  whose `MasterEntityId` is the viewed entity, but that filter does not make it safe for non-administrators.

- **Decision:** Hierarchy and children are read on the request's `asOf` (default: today, UTC), using the
  existing valid-time links. Ancestors stop at the same 32-level bound as `GetUltimateParentAsync`. A cycle or
  a hierarchy deeper than 32 levels makes the hierarchy section `Unavailable`, and the rest still renders.

## 3. Interface and API contracts

### Store additions (`src/Meridian.Contracts/EntityMaster/EntityMasterDtos.cs`)

```csharp
public interface IEntityMasterStore
{
    // ...existing members unchanged...

    /// <summary>Entities whose direct parent on <paramref name="asOf"/> is <paramref name="parentEntityId"/>, in legal-name then id order, at most <paramref name="limit"/> + 1 rows so callers can detect truncation.</summary>
    Task<IReadOnlyList<EntityParentLinkDto>> ListChildrenAsync(Guid parentEntityId, DateOnly asOf, int limit, CancellationToken ct = default);

    /// <summary>Issuer links naming <paramref name="issuerEntityId"/> valid on <paramref name="asOf"/>, in security-id order, at most <paramref name="limit"/> + 1 rows.</summary>
    Task<IReadOnlyList<SecurityIssuerLinkDto>> ListIssuedSecuritiesAsync(Guid issuerEntityId, DateOnly asOf, int limit, CancellationToken ct = default);

    /// <summary>Browsing only: entities whose legal name starts with <paramref name="namePrefix"/> (trimmed, case-insensitive, at least 2 characters), in legal-name then id order, at most <paramref name="limit"/> + 1 rows. Never used to select an entity for a write.</summary>
    Task<IReadOnlyList<LegalEntityDto>> SearchByNameAsync(string namePrefix, int limit, CancellationToken ct = default);
}
```

- PostgreSQL: one query each against `entity_parent_links` (`ix_entity_parent_links_parent`) and
  `security_issuer_links` (`ix_security_issuer_links_issuer`), with the same `[valid_from, valid_to)` predicate
  as `GetParentAsync` and `GetIssuerAsync`. The name search runs
  `lower(legal_name) like lower(@prefix) || '%'`, with `%`, `_` and `\` in the prefix escaped, against a new index
  `ix_legal_entities_lower_name on legal_entities (lower(legal_name) text_pattern_ops)` from migration
  `002_legal_entity_name_index.sql`. The migration is additive: `001_entity_master.sql` is not edited, because
  edited migrations are now refused.
- In memory: the same filter and ordering over the existing dictionaries. The name match uses
  `ToLowerInvariant` and an ordinal `StartsWith`, so it agrees with PostgreSQL's `lower` on the test fixtures.
- Every implementation of `IEntityMasterStore` must add them. That is `InMemoryEntityMasterStore`,
  `PostgresEntityMasterStore` and any test fakes. A default interface method is not used, because a silent
  empty list would read as "no children".

### Entity overview contracts (`src/Meridian.Contracts/EntityMaster/EntityMasterViewDtos.cs`)

```csharp
namespace Meridian.Contracts.EntityMaster;

[JsonConverter(typeof(JsonStringEnumConverter<EntityViewSectionStateDto>))]
public enum EntityViewSectionStateDto { Available, Empty, NotPermitted, Unavailable }

/// <summary>Shared section envelope. Reason is operator-readable and never names another tenant's data.</summary>
public sealed record EntityViewSectionStatusDto(EntityViewSectionStateDto State, int TotalCount, bool IsTruncated, string? Reason);

/// <summary>One ancestor on the date, nearest first; the last row is the ultimate parent.</summary>
public sealed record EntityViewAncestorDto(Guid EntityId, string LegalName, string? Lei, DateOnly ValidFrom, DateOnly? ValidTo);

public sealed record EntityViewChildDto(Guid EntityId, string LegalName, string? Lei, string? Jurisdiction, DateOnly ValidFrom);

/// <summary>An issued security; display fields come from Security Master and are null when it cannot resolve the id.</summary>
public sealed record EntityViewIssuedSecurityDto(Guid SecurityId, string? DisplayName, string? AssetClass, DateOnly ValidFrom);

/// <summary>A caller-visible fund-structure entity in this tenant whose current link names the viewed entity.</summary>
public sealed record EntityViewTenantLinkDto(Guid FundStructureEntityId, string Name, long LinkVersion,
    string RecordedBy, DateTimeOffset RecordedAtUtc, int OpenMergerProposalCount);

public sealed record EntityMasterEntityViewDto(
    LegalEntityDto Entity,
    DateOnly AsOf,
    EntityViewSectionStatusDto HierarchyStatus, IReadOnlyList<EntityViewAncestorDto> Ancestors,
    EntityViewSectionStatusDto ChildrenStatus, IReadOnlyList<EntityViewChildDto> Children,
    EntityViewSectionStatusDto SecuritiesStatus, IReadOnlyList<EntityViewIssuedSecurityDto> IssuedSecurities,
    EntityViewSectionStatusDto TenantLinksStatus, IReadOnlyList<EntityViewTenantLinkDto> TenantLinks,
    EntityViewSectionStatusDto DivergenceStatus, IReadOnlyList<Meridian.Contracts.FundStructure.EntityMasterDivergenceRowDto> Divergences);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EntityMasterEntityViewDto))]
public sealed partial class EntityMasterViewJsonContext : JsonSerializerContext;
```

### Readiness contracts (`src/Meridian.Contracts/FundStructure/EntityReadinessDtos.cs`)

```csharp
namespace Meridian.Contracts.FundStructure;

[JsonConverter(typeof(JsonStringEnumConverter<EntityReadinessItemStateDto>))]
public enum EntityReadinessItemStateDto { Complete, Missing, Advisory, NotApplicable, NotPermitted, Unavailable }

[JsonConverter(typeof(JsonStringEnumConverter<EntityReadinessFixTargetDto>))]
public enum EntityReadinessFixTargetDto
{
    EntityLifecycle, EntityMasterLink, LedgerBooks, AccountBindings, AccountingProfiles, ConfirmationClosePolicy
}

/// <summary>
/// One readiness check. <see cref="Code"/> is stable: lifecycle-history, entity-master-link, ledger-book,
/// account-bindings, profile-coverage, confirmation-close-policy. <see cref="LedgerBookId"/> is set for book-level checks.
/// </summary>
public sealed record EntityReadinessItemDto(string Code, EntityReadinessItemStateDto State, string ReasonCode,
    string Message, Guid? LedgerBookId, EntityReadinessFixTargetDto FixTarget, string SourceRoute);

public sealed record EntityReadinessDto(Guid OrganizationId, Guid EntityId, string EntityName, DateOnly AsOf,
    int ActiveAgreementCount, IReadOnlyList<EntityReadinessItemDto> Items, bool BooksTruncated)
{
    /// <summary>Count of Missing items. Advisory items never count.</summary>
    public int MissingCount => Items.Count(static x => x.State == EntityReadinessItemStateDto.Missing);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EntityReadinessDto))]
public sealed partial class EntityReadinessJsonContext : JsonSerializerContext;
```

### Routes (`UiApiRoutes`)

| Constant | Route | Permissions | Entity gate |
|---|---|---|---|
| `EntityMasterEntityView` | `GET /api/entity-master/entities/{entityId:guid}/view?asOf=` | `ViewSecurityMaster` or `ModifySecurityMaster` (as `EntityMasterGetLegalEntity`) | None for identity, hierarchy, children, securities. Tenant links need `ManageFundStructure`, `ManageCompliance` or `AdminMaintenance`, and each row passes `HasLifecycleEntityAccessAsync`. Divergence needs `AdminMaintenance`. |
| `FundStructureEntityReadiness` | `GET /api/fund-structure/entities/{entityId:guid}/readiness?organizationId=&asOf=` | `ViewLedgerReports`, `ManageLedgerReports`, `ManageFundStructure` or `AdminMaintenance` (as the timeline route) | `IEntityTimelineAccessAuthority.CanAccessEntitiesAsync`, then the organization graph. `403` or `404` otherwise. |

Lookup by LEI and CIK reuses the store's `FindByLeiAsync` and `FindByCikAsync` through a query on the view
route: `GET /api/entity-master/entities/view?lei=` or `?cik=`, exactly one of them. It returns `404` when
nothing matches and `400` when both or neither are given.

Name search is a separate route, `EntityMasterEntitySearch`:
`GET /api/entity-master/entities/search?name=&limit=`. It has the same permissions as the view's identity
sections (`ViewSecurityMaster` or `ModifySecurityMaster`) and returns
`EntityMasterSearchResultDto(IReadOnlyList<LegalEntityDto> Items, bool IsTruncated)`. A prefix shorter than 2
characters after trimming returns `400`. `limit` defaults to 25 and is capped at 50. The route is read-only.

## 4. Component design

### `EntityMasterViewComposer` (pure)

Input: the entity, its ancestors (from walking `GetParentAsync`), the children and issuer links (with the extra
row), resolved security details, the caller-visible current links and proposals, and the optional divergence
report. Output: `EntityMasterEntityViewDto`.

- `ItemLimit` is 25 per section by default. The composer asks the store for `ItemLimit` rows and sets
  `IsTruncated` when the extra row comes back. `TotalCount` is the returned count, or `ItemLimit` + 1 when
  truncated. The store does not run a second count query. The UI shows "25+".
- Securities: `ISecurityMasterQueryService.GetByIdAsync` is called once per returned link, at most
  `ItemLimit` times. A missing security keeps its row with null display fields, because the issuer link
  itself is real.
- Tenant links: `EntityMasterLinkService` gains a read, `ListCurrentLinksAsync(ct)`, that wraps the store for
  the caller's tenant. Rows whose `MasterEntityId` is the viewed entity are kept, then filtered by
  `HasLifecycleEntityAccessAsync`. Explicit unlinks (null `MasterEntityId`) never match.
  `OpenMergerProposalCount` counts `Proposed` proposals naming the row's entity as subject or successor, after
  the same access filter as `FundStructureEntityMasterLinkProposals`.

### `EntityReadinessComposer` (pure) and its loader

The loader runs these checks in order, each behind its source gate:

| Code | Source | State rules |
|---|---|---|
| `lifecycle-history` | `IEntityLifecycleStore.GetHistoryAsync` | `Missing` (`no-history`) when there are no revisions. `Advisory` (`legacy-snapshot`) when the first revision is a legacy snapshot. These mirror the timeline warnings. Otherwise `Complete`. |
| `entity-master-link` | `EntityMasterLinkService.GetLinkAsync` | `Complete` when linked. `Advisory` (`unlinked` or `explicitly-unlinked`) otherwise. `NotPermitted` without the link route's permissions. `Unavailable` when the service is not registered. |
| `ledger-book` | `ILedgerJournalStore.ListLedgerBooksAsync(entityId, Entity)` | `Missing` (`no-book`) when there are none. Otherwise one `Complete` item per book, up to `MaxBooks` (default 8), with `BooksTruncated` set beyond that. |
| `account-bindings` (per book) | `IIntercompanyAccountBindingStore.ListAsync(book, asOf)` behind the moved binding gate | `NotApplicable` when `ActiveAgreementCount` is 0. `Missing` (`no-bindings`) when empty. Otherwise `Complete`. |
| `profile-coverage` (per book) | `IntercompanyAmendmentService.GetAsync(context, book, asOf, asOf + horizon − 1)` behind `BookAllowedAsync` and `IntercompanyLedgerReadPermissionScope` | `NotApplicable` with no active agreements. `Missing` with the first gap's reason (`no-approved-profile`, `ambiguous-profile` or `repin-required`) and the date range in `Message`. Otherwise `Complete`. The horizon is the tenant's effective obligation horizon from `IntercompanyObligationHorizonService` (`Meridian.FinancialOperations`), 30 days by default. |
| `confirmation-close-policy` (per book) | `IntercompanyConfirmationClosePolicyService.ListAsync(tenant, book)` behind the moved close-policy gate | `NotApplicable` with no active agreements. `Advisory` (`no-policy`: close will not block on unconfirmed balances) when there is no approved policy. Otherwise `Complete`. |

`ActiveAgreementCount` comes from `IIntercompanyAgreementService.ListAsync(EntityId, AsOf)`, paged as in
`EntityTimelineService`, and counts agreements whose effective status on `asOf` is active. Agreements the
service hides from the caller are not counted. The `SourceRoute` of each item is the API route of the source
read, so an operator can reproduce it.

The composer orders items entity-level first, then by book display name, then by the order in the table. It
never changes a state the loader reported, so `NotPermitted` and `Unavailable` pass through unchanged.

## 5. Client surfaces

### Browser

- `WORKSTATION_ROUTE_CATALOG.accountingEntities` (`/accounting/entities`) and `accountingEntity`
  (`/accounting/entities/:entityId`), mounted by the Accounting screen next to `accountingSecurityMaster`.
  Copy: "Entities — Find a legal entity by name, LEI, CIK or id and review its hierarchy and links."
- `src/screens/accounting-screen.entities.tsx` with `accounting-screen.entities.view-model.ts`. The view model
  is pure: it maps each section state to the design-system status, and a truncated count to "25+". The screen
  has a search box (a name prefix of 2 or more characters, or an exact id, LEI or CIK) that lists candidates;
  choosing one opens `/accounting/entities/:id`. Sections come in a fixed order: identity, hierarchy, children,
  issued securities, tenant links, divergence. Children and ancestors open their own entity route. Each tenant
  link opens the entity operations for that entity, with the readiness panel expanded.
- Security Master's issuer field links to `/accounting/entities/:issuerEntityId` when an issuer link exists.
- `src/screens/accounting-screen.entity-readiness.tsx`, rendered beside `accounting-screen.entity-timeline.tsx`
  and taking its organization and as-of inputs. Each item shows its state, message and a link. The fix-target
  map lives in one place, `accounting-navigation.ts`, with one entry per enum value.
- Types are generated from the contracts, as the other intercompany types are
  (`src/types/entity-operations.ts`). API calls go in `src/lib/api/entity-master.api.ts`.
- The Accounting navigation gains one entry, "Entities", with no count. Counting master entities would need
  an unbounded query.

### WPF

- `IWorkstationEntityMasterApiClient` in `src/Meridian.Ui.Services/Services/Accounting/`, with `GetViewAsync`,
  `FindViewAsync(lei, cik)`, `SearchAsync(namePrefix)` and `GetReadinessAsync`.
- `EntityMasterViewWorkspace` and `EntityReadinessWorkspace` (ObservableObject). They follow
  `IntercompanyAgreementOverviewWorkspace`: they offer no commands except load, keep only the latest
  selection's result (generation counter plus `CancellationTokenSource`), and give display text per section.
- `EntityMasterPage` registered in `ShellNavigationCatalog.Accounting.cs` as
  `Page<EntityMasterPage>("EntityMaster", "Entities", "Find legal entities and review hierarchy and links.", "accounting", ...)`,
  next to `SecurityInstrumentExplorer`, plus a `WorkspaceRegistry` entry in the Accounting workspace. It has the
  same search box as the browser.
- A readiness expander in the Fund Ledger entity operations, next to the existing entity controls. Its fix
  targets map to the existing Fund Ledger tabs.
- Rows go into the [WPF alignment plan](../plans/wpf-web-ui-alignment-plan.md) parity table for both
  surfaces (`W8-WPF-PARITY-001`).

## 6. Data flow: readiness request

1. The endpoint resolves the tenant and actor and returns `403` without them.
2. `IEntityTimelineAccessAuthority.CanAccessEntitiesAsync(entityId)` returns `403` if it refuses.
3. The organization graph is read with `ActiveOnly: false` on `asOf`. If it lacks the entity or the
   organization, the result is `404`.
4. The agreements are paged to count active ones.
5. The entity-level checks run, then the books are listed, then each book's checks run in order, each behind
   its gate. A gate refusal becomes `NotPermitted`. A missing service becomes `Unavailable`. A timeout
   becomes `Unavailable` with `time-limit`.
6. The composer orders the items. The endpoint serializes the result with `EntityReadinessJsonContext`.

No store is written. No lease is taken. The binding store's `AcquireAuthorityLeaseAsync` is not called.

## 7. Test plan

| Area | Test | Project |
|---|---|---|
| Store parity | `ListChildrenAsync`, `ListIssuedSecuritiesAsync` and `SearchByNameAsync` on in-memory and PostgreSQL. Cases: a parent change mid-period (child appears or disappears on the right day), a closed issuer link, ordering, the extra-row truncation, case-insensitive prefix matches, and `%` or `_` in the prefix matching literally. Migration 002 applies after 001 on an existing schema. | `tests/Meridian.Tests` (in-memory), the PostgreSQL integration suite (pattern `EntityMasterPostgresTests`) |
| View composer | Ancestors to the ultimate parent, the 32-level bound and a cycle (`Unavailable` while other sections still render), a missing security keeps its row, the tenant-link filter drops explicit unlinks and inaccessible entities, proposal counts. | `tests/Meridian.Tests/Ui` (pattern `IntercompanyAgreementOverviewComposerTests`) |
| View endpoint | Permissions per section: no fund-structure permission gives `TenantLinksStatus = NotPermitted`; non-administrators get `DivergenceStatus = NotPermitted`. Lookup returns 400 for both or neither of lei and cik, and 404 when nothing matches. Search returns 400 under 2 characters, caps `limit` at 50, and needs Security Master view permission. | `tests/Meridian.Tests/Ui` (pattern `IntercompanyAgreementOverviewEndpointTests`) |
| Readiness composer | Each row of the table in §4, including `NotApplicable` without active agreements, `Advisory` for unlinked, and the coverage gap message. | `tests/Meridian.Tests/Ui` |
| Gate parity | For every principal fixture (no grant, tenant-only, entity-scoped, admin), each item's `NotPermitted` matches the source endpoint's `403`. These are the same fixtures as the P2 overview endpoint tests. | `tests/Meridian.Tests/Ui` |
| Gate move | The existing account-binding and close-policy endpoint tests pass unedited after the move. | Existing tests |
| Isolation | `EntityMasterPostingIsolationTests` passes unchanged. | `tests/Meridian.Tests` |
| Browser | View-model tests for the state mapping and "25+"; screen tests for the search validation, the candidate list, the section order and the fix-target links; a route test proving `/accounting/entities/:id` is owned by Accounting and not route-not-found. | `npm --prefix src/Meridian.Ui/dashboard run test` |
| Desktop workspaces | Only the latest load wins, a cancelled load sets no stale state, display text per state; client tests for each route. | `tests/Meridian.Ui.Tests/Services` (pattern `IntercompanyAgreementOverviewWorkspaceTests`, `IntercompanyAgreementOverviewClientTests`) |
| WPF page | Page registration in the Accounting workspace and the readiness expander binding. | `tests/Meridian.Wpf.Tests` (Windows lane) |

All fixtures are synthetic. No live entity data is needed.

## 8. Implementation checklist (stacked PRs)

1. **Store reads.** Add `ListChildrenAsync`, `ListIssuedSecuritiesAsync` and `SearchByNameAsync` to the
   interface, the in-memory and PostgreSQL stores, migration `002_legal_entity_name_index.sql`, and the store
   parity tests.
2. **Gate move.** Move the binding and close-policy book gates into `IntercompanyReadGates` verbatim. Existing
   tests stay unedited.
3. **Entity overview API.** Contracts, `EntityMasterViewComposer`, the `EntityMasterLinkService.ListCurrentLinksAsync`
   read, the view, lookup and search endpoints, the composer and endpoint tests, and the routes in `UiApiRoutes`.
4. **Readiness API.** Contracts, loader and `EntityReadinessComposer`, the endpoint, composer tests and gate
   parity tests.
5. **Browser.** The Accounting → Entities route and screen, the readiness panel, generated types and tests.
6. **WPF.** The API client, both workspaces, the `EntityMaster` page and readiness expander, Windows-lane tests,
   and parity-plan rows.
7. **Docs.** The adoption plan's stage 3 "as implemented" note, the ADR-033 Implementation Links, the roadmap
   evidence for `W12-ENTMASTER-001`, and `buildctl.py regen --fix`.

PRs 1–4 touch `src/Meridian.Contracts`, `src/Meridian.Storage`, `src/Meridian.Application` and
`src/Meridian.Ui.Shared`. Run `buildctl.py pr-overlap` before each one, because
`IntercompanyOperationsEndpoints` and `LedgerEndpoints` change often. Each PR stays well under 80 hand-authored
files.

## 9. Open questions and risks

### Owner decisions (2026-12-25)

| # | Question | Decision | Where it shows |
|---|---|---|---|
| 1 | Allow searching master entities by name? | Yes, for browsing only. A name never selects an entity for a write. | §1, the name-search decision in §2, `SearchByNameAsync`, `EntityMasterEntitySearch` |
| 2 | Is Security Master view permission enough to see the entity overview? | Yes. Identity, hierarchy, children, securities and search need `ViewSecurityMaster` or `ModifySecurityMaster`, as `EntityMasterGetLegalEntity` does. Tenant links and divergence keep their own gates. | §3 routes table |
| 3 | Should entities follow the browser's move of Security Master from Data to Accounting? | Yes, in both clients. WPF Security Master itself stays under Data until a separate parity change. | §2 placement decision, §5 |
| 4 | Should a missing confirmation close policy be `Missing` under the Institutional profile? | No. It stays `Advisory` for every profile. | §4 readiness table |

### Risks

| Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|
| The checklist reveals data a source endpoint would refuse | Medium | High | Shared gates, a parity test for every item and principal, and entity `403` or `404` before any book lookup |
| Operators read the checklist as permission to post | Low | Medium | Footer text says it is read-only. Unlinked is `Advisory`. No posting path reads it. The isolation test stays in place. |
| The gate move changes behaviour | Low | High | A separate verbatim-move PR, with existing tests unedited |
| Large hierarchies or issuers load slowly | Medium | Low | `ItemLimit` with the extra-row truncation, indexed queries, and the 32-level ancestor bound |
| A name search is mistaken for a match and leads to a wrong link | Low | Medium | Results are candidates to open, never inputs to a write; link routes still need an explicit id, reason and evidence |
| Browser and WPF drift apart | Medium | Low | One DTO per view, generated TypeScript types, and parity-plan rows |
| Another tenant's links leak through the shared entity overview | Low | High | Tenant links come only from the caller's tenant store, each row passes the entity access check, and the divergence section stays administrator-only |
