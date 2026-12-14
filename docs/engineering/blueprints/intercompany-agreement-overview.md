# P2: Intercompany Agreement Overview (Agreement 360)

**Status:** draft
**Owner:** Accounting and Ledger
**Reviewed:** 2026-11-30
**Audience:** implementers of the shared UI host, the browser workstation and the WPF Fund Ledger page

One read-only view per intercompany agreement. It answers "what is going on with this agreement?"
without changing any state. This blueprint implements proposal P2 from
[Intercompany Gaps and Proposals (2026-11)](../plans/intercompany-gaps-and-proposals-2026-11.md).
P2 is the proposal label, not a roadmap item ID. Live status stays in the
[roadmap registry](../../roadmap/README.md). The design is grounded in source at commit `be92935b`.

## 1. Scope

**In scope**

- A shared read model, `IntercompanyAgreementOverviewDto`, and one endpoint,
  `GET /api/fund-structure/intercompany-agreements/{id}/overview`.
- Agreement-level facts: header, applicable revision, pending proposal, upcoming expiry and
  termination dates, and guarantee disclosure.
- Per-book sections for each ledger book of either legal party: accounting profiles, accrual
  schedules, counterpart proposals, aged breaks, balance confirmations, work-queue cases and a
  journal-coverage count.
- A browser overview block inside the existing agreement detail section, and the matching WPF
  expander in `IntercompanyAgreementsControl`.
- Moving the existing book-read checks into one shared helper. This is a pure move, so the overview
  and the source endpoints run the same code.

**Out of scope**

- Any command. Every action stays on its existing screen, which the overview links to.
- New persistence, caching or a materialized view.
- Changing any existing authorization rule. The inconsistencies found while writing this design are
  listed as open questions, not fixed here.
- Settlement, netting and entity-master data (P3 and P4).

**Assumptions**

- Calling `IIntercompanyAgreementService.GetAsync` for the caller is enough to decide whether the
  agreement is visible. It already checks access to every disclosed party.
- Ledger books for a party can be found with
  `ILedgerJournalStore.ListLedgerBooksAsync(fundStructureNodeId: partyId, fundStructureNodeKind: Entity)`.
- Agreements have one or two books per party in practice. The design bounds work at eight books.

**Depth mode:** full

## 2. Architectural overview

```mermaid
flowchart LR
  B[Browser detail section] -->|GET overview| E[IntercompanyAgreementOverviewEndpoints]
  W[WPF IntercompanyAgreementOverviewWorkspace] -->|IWorkstationIntercompanyAgreementApiClient| E
  E --> G[IntercompanyReadGates<br/>extracted, shared]
  E --> L[Section loaders]
  L --> A[IIntercompanyAgreementService.GetAsync]
  L --> P[IIntercompanyStructuredTermsPreviewService]
  L --> R[IntercompanyAccountingArrangementService + store]
  L --> S[IIntercompanyAccrualScheduleStore]
  L --> Q[IIntercompanyProposalStore + IntercompanyProposalDeliveryService.BreaksAsync]
  L --> C[Balance confirmation read service]
  L --> K[IIntercompanyAgreementWorkQueueService]
  L --> J[ILedgerJournalStore]
  L --> M[IntercompanyAgreementOverviewComposer<br/>pure: filter, bound, summarize]
  M --> E
```

### Design decisions

- **Decision:** Compose on the server, behind one endpoint.
  **Alternatives considered:** each client fetches the existing endpoints and filters by agreement.
  **Rationale:** both clients would duplicate the join logic: agreement → accounting profiles →
  book-scoped rows. The browser would do it in TypeScript and WPF in C#, and the two would drift.
  The repository rule is that both workstations use one shared seam.
  **Consequences:** the endpoint must reproduce each source's authorization. The next decision
  handles that.

- **Decision:** Every book section uses the same gate method as its source endpoint, moved into
  `IntercompanyReadGates`. A parity test proves that the overview and the source endpoint agree for
  every principal fixture.
  **Alternatives considered:** apply one stricter check to the whole overview; or write new checks
  for the overview.
  **Rationale:** the source endpoints do not use one rule today. `BookAllowedAsync` (proposals,
  breaks, accrual schedules) checks only that the tenant holds the book. `AuthorizedBookAsync`
  (accounting profiles) and the journal-lines check also require a legal-entity-scoped permission.
  One stricter check would hide data an operator can already see. New checks would drift.
  **Consequences:** an operator may see some sections of a book and not others. The response says
  `NotPermitted` for those sections instead of leaving them out silently.

- **Decision:** Sections fail independently. The endpoint returns `200` with a state for each
  section.
  **Alternatives considered:** fail the whole response when any source fails.
  **Rationale:** confirmations or proposal delivery may be unavailable when PostgreSQL authority is
  not configured. The agreement itself should still be readable.
  **Consequences:** clients must render every section state. The header fails closed: if
  `GetAsync` returns `null`, the endpoint returns `404`.

- **Decision:** Each section returns at most `ItemLimit` rows (default 25), newest first, plus
  `TotalCount` and `IsTruncated`. History is not inlined.
  **Rationale:** this bounds payload size and load time. Full lists stay on the source screen,
  which the deep link opens.

- **Decision:** Leave books out when the tenant does not hold them. Show `NotPermitted` when the
  tenant holds the book but the caller lacks the section permission.
  **Rationale:** this reveals nothing beyond what the source endpoints already reveal to that
  caller. Source endpoints return `403` for both cases, but they are only called with book IDs the
  client already knows.

- **Decision:** Load sections one at a time, book by book, within a total budget of
  `OverviewTimeout` (default 10 s) linked to `RequestAborted`. A section that has not finished in
  time becomes `Unavailable` and says the time limit was reached.
  **Rationale (corrected during Phase 2):** the work-queue check sets request-scoped state in
  `HttpContext.Items` through `IntercompanyLedgerReadPermissionScope`, and `HttpContext` is not
  safe to share between concurrent tasks. The first draft of this design ran sections concurrently.

## 3. Interface and API contracts

### New contracts (`src/Meridian.Contracts/Ledger/IntercompanyAgreementOverviewDtos.cs`)

```csharp
namespace Meridian.Contracts.Ledger;

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyOverviewSectionStateDto>))]
public enum IntercompanyOverviewSectionStateDto { Available, Empty, NotPermitted, Unavailable, NotApplicable }

/// <summary>Shared envelope fields. Reason is operator-readable and never contains another tenant's identifiers.</summary>
public sealed record IntercompanyOverviewSectionStatusDto(
    IntercompanyOverviewSectionStateDto State, int TotalCount, bool IsTruncated, string? Reason,
    string SourceRoute);

/// <summary>Agreement-level facts. Derived only from the caller-visible agreement detail.</summary>
public sealed record IntercompanyAgreementOverviewHeaderDto(
    Guid AgreementId, long AggregateVersion, string Code, string Name,
    Guid PartyOneId, string PartyOneRole, Guid PartyTwoId, string PartyTwoRole,
    IntercompanyAgreementTypeDto AgreementType, string Currency, DateOnly AsOf,
    IntercompanyAgreementStatusDto EffectiveStatus, int? ApplicableVersion, int? LatestApprovedVersion,
    IntercompanyAgreementProposalStateDto? PendingProposalState, IntercompanyAgreementActionDto? PendingProposalAction,
    DateOnly? EffectiveTo, DateOnly? TerminationEffectiveDate, int? DaysToExpiry,
    IReadOnlyList<string> MigrationWarnings);

public sealed record IntercompanyOverviewUpcomingDateDto(DateOnly Date, string Kind, string Description);

public sealed record IntercompanyOverviewProfilesSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<ResolvedIntercompanyAccountingArrangementDto> Items);
public sealed record IntercompanyOverviewAccrualSchedulesSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyAccrualScheduleDto> Items);
public sealed record IntercompanyOverviewProposalsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyProposalDto> Items);
public sealed record IntercompanyOverviewBreaksSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyBreakDto> Items);
public sealed record IntercompanyOverviewConfirmationsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyBalanceConfirmationDto> Items,
    IReadOnlyList<IntercompanyBalanceConfirmationFindingDto> Findings);
public sealed record IntercompanyOverviewWorkItemsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyAgreementWorkItemDto> Items);
public sealed record IntercompanyOverviewJournalCoverageSectionDto(
    IntercompanyOverviewSectionStatusDto Status, int CitedLineCount);

/// <summary>One ledger book of one legal party. Sections are independent; one failure never hides another.</summary>
public sealed record IntercompanyAgreementOverviewBookDto(
    Guid LedgerBookId, string FundProfileId, Guid EntityId, string PartyRole, string? BookName,
    IntercompanyOverviewProfilesSectionDto Profiles,
    IntercompanyOverviewAccrualSchedulesSectionDto AccrualSchedules,
    IntercompanyOverviewProposalsSectionDto Proposals,
    IntercompanyOverviewBreaksSectionDto Breaks,
    IntercompanyOverviewConfirmationsSectionDto Confirmations,
    IntercompanyOverviewWorkItemsSectionDto WorkItems,
    IntercompanyOverviewJournalCoverageSectionDto JournalCoverage);

/// <summary>Read-only. Never approves, posts, settles or changes consolidation.</summary>
public sealed record IntercompanyAgreementOverviewDto(
    IntercompanyAgreementOverviewHeaderDto Header,
    IReadOnlyList<IntercompanyOverviewUpcomingDateDto> UpcomingDates,
    IReadOnlyList<IntercompanyAgreementOverviewBookDto> Books,
    bool BooksTruncated, DateTimeOffset EvaluatedAtUtc, IReadOnlyList<string> Diagnostics);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IntercompanyAgreementOverviewDto))]
public sealed partial class IntercompanyAgreementOverviewJsonContext : JsonSerializerContext;
```

Use typed section records rather than a generic envelope, so the source-generated JSON context
stays explicit and the TypeScript types are generated cleanly. Decimals inside reused DTOs keep
their existing converters.

### Composer (`src/Meridian.Ui.Shared/Services/IntercompanyAgreementOverviewComposer.cs`)

```csharp
namespace Meridian.Ui.Shared.Services;

/// <summary>Pure: filters already-authorized source rows to one agreement, orders, bounds and summarizes.</summary>
public static class IntercompanyAgreementOverviewComposer
{
    public static IntercompanyAgreementOverviewHeaderDto Header(IntercompanyAgreementDetailDto detail);
    public static IReadOnlyList<IntercompanyOverviewUpcomingDateDto> UpcomingDates(
        IntercompanyAgreementDetailDto detail, IntercompanyStructuredTermsPreviewDto? preview, int horizonDays);
    public static IReadOnlySet<Guid> ArrangementIds(Guid agreementId, IEnumerable<ResolvedIntercompanyAccountingArrangementDto> profiles);

    public static IntercompanyOverviewProfilesSectionDto Profiles(Guid agreementId, SectionInput<ResolvedIntercompanyAccountingArrangementDto> input, int limit);
    public static IntercompanyOverviewAccrualSchedulesSectionDto AccrualSchedules(IReadOnlySet<Guid> arrangementIds, SectionInput<IntercompanyAccrualScheduleDto> input, int limit);
    public static IntercompanyOverviewProposalsSectionDto Proposals(Guid agreementId, SectionInput<IntercompanyProposalDto> input, int limit);
    public static IntercompanyOverviewBreaksSectionDto Breaks(Guid agreementId, SectionInput<IntercompanyBreakDto> input, int limit);
    public static IntercompanyOverviewConfirmationsSectionDto Confirmations(Guid agreementId, IReadOnlySet<Guid> arrangementIds, SectionInput<IntercompanyBalanceConfirmationSummaryDto> input, int limit);
    public static IntercompanyOverviewWorkItemsSectionDto WorkItems(Guid agreementId, SectionInput<IntercompanyAgreementWorkItemDto> input, int limit);
}

/// <summary>Loader outcome. Exactly one of Rows/State is meaningful.</summary>
public readonly record struct SectionInput<T>(IntercompanyOverviewSectionStateDto? Denied, IReadOnlyList<T> Rows, string? Reason, string SourceRoute);
```

Filter keys, which all come from fields that exist today:

| Section | Agreement match |
|---|---|
| Profiles | `Arrangement.CanonicalAgreementId == agreementId` |
| Accrual schedules | `ProfileArrangementId ∈ arrangementIds` or `PrincipalArrangementId ∈ arrangementIds` |
| Proposals | `Source.IntercompanyAgreementId == agreementId` |
| Breaks | `IntercompanyAgreementId == agreementId` |
| Confirmations | `IntercompanyAgreementId == agreementId`; findings by `AccountingArrangementId ∈ arrangementIds` |
| Work items | `AgreementId == agreementId` |

If the Profiles section is `NotPermitted` or `Unavailable`, `arrangementIds` is empty. Accrual
schedules and confirmation findings then return `NotApplicable` with the reason "Requires
accounting-profile access", so the overview never fills gaps by guessing.

### Shared gates (`src/Meridian.Ui.Shared/Endpoints/IntercompanyReadGates.cs`)

```csharp
internal static class IntercompanyReadGates
{
    /// <summary>Moved verbatim from IntercompanyOperationsEndpoints.BookAllowedAsync.</summary>
    internal static Task<bool> TenantHeldBookAsync(HttpContext context, Guid bookId);
    /// <summary>Moved verbatim from IntercompanyAccountingArrangementEndpoints.AuthorizedBookAsync.</summary>
    internal static Task<LedgerBookRecord?> EntityScopedManageBookAsync(HttpContext context, Guid bookId);
    /// <summary>Extracted from the journal-lines handler in IntercompanyAgreementEndpoints.</summary>
    internal static Task<LedgerBookRecord?> AgreementJournalBookAsync(HttpContext context, IntercompanyAgreementDetailDto detail, Guid bookId);
    /// <summary>Endpoint-level permission sets, so the overview evaluates the same RequireAnyPermission list.</summary>
    internal static readonly UserPermission[] LedgerRead = [UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance];
}
```

The source endpoints call these methods instead of their private copies. The old method names
stay as one-line forwarders for one release, so diffs stay reviewable.

### REST surface

Add `IntercompanyAgreementOverview = IntercompanyAgreements + "/{id}/overview"` to
`UiApiRoutes`, then regenerate `ui-api-routes.generated.ts`.

```text
GET /api/fund-structure/intercompany-agreements/{id}/overview?asOf=2026-11-30&ledgerBookId=<guid>&itemLimit=25
Permissions: same RequireAnyPermission set as GET /{id} (agreement read).
Scope: RequireWorkstationTenantScope + the group's existing endpoint filter.

200 IntercompanyAgreementOverviewDto (sections may be NotPermitted/Unavailable)
400 { "error": "itemLimit must be between 1 and 100." }
404 agreement not visible to caller, or ledgerBookId is not a book of either party
503 agreement registry not configured (existing group filter)
```

- `asOf` defaults to today in UTC. `knownAtUtc` is not supported, because the book sections have
  no point-in-time history. Return `400` if it is supplied.
- `ledgerBookId` limits `Books` to that one book. Otherwise the endpoint uses every book of both
  parties that the tenant holds, up to 8, ordered by party and then book ID, and sets
  `BooksTruncated`.

### Configuration

```csharp
public sealed class IntercompanyAgreementOverviewOptions
{
    public const string SectionName = "IntercompanyAgreementOverview";
    public int DefaultItemLimit { get; init; } = 25;
    public int MaxBooks { get; init; } = 8;
    public int ExpiryHorizonDays { get; init; } = 60;
    public TimeSpan OverviewTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
```

```json
{ "IntercompanyAgreementOverview": { "DefaultItemLimit": 25, "MaxBooks": 8, "ExpiryHorizonDays": 60, "OverviewTimeout": "00:00:10" } }
```

### Shared client (`src/Meridian.Ui.Services`)

```csharp
// IWorkstationIntercompanyAgreementApiClient (additive)
Task<ApiResponse<IntercompanyAgreementOverviewDto>> GetAgreementOverviewAsync(
    Guid agreementId, DateOnly asOf, Guid? ledgerBookId = null, CancellationToken ct = default);
```

This change only adds a method. Test fakes that implement the interface must add it.

## 4. Component design

### IntercompanyAgreementOverviewEndpoints

**Namespace:** `Meridian.Ui.Shared.Endpoints`
**Type:** `internal static class`, mapped from `UiEndpoints` immediately after
`MapIntercompanyAgreementEndpoints`, inside the same route group, so it shares its filter.

**Responsibilities:**

- Resolve the call context and run `GetAsync(context, id, asOf)`. Return `404` on `null`.
- Find party books with `ListLedgerBooksAsync`, keep those that pass `TenantHeldBookAsync`, and
  apply `ledgerBookId` and `MaxBooks`.
- For each book, run each section's gate and then its loader, mapping outcomes as shown below.
- Pass the results to `IntercompanyAgreementOverviewComposer` and serialize with
  `IntercompanyAgreementOverviewJsonContext`.

| Section | Gate (same as source) | Loader | Source route |
|---|---|---|---|
| Profiles | `EntityScopedManageBookAsync` | same resolve loop as arrangements `GET ?bookId=` (extract to `IntercompanyArrangementBookReader.ResolveAsync`) | `/api/ledger/intercompany-accounting-arrangements?bookId=` |
| Accrual schedules | `LedgerRead` + `TenantHeldBookAsync` | `IIntercompanyAccrualScheduleStore.ListAsync(tenant, bookId)` | `/api/ledger/intercompany/accrual-schedules?ledgerBookId=` |
| Proposals | `LedgerRead` + `TenantHeldBookAsync` | `IIntercompanyProposalStore.ListAsync(tenant, bookId)` | `/api/ledger/intercompany/proposals?sourceBookId=` |
| Breaks | `LedgerRead` + `TenantHeldBookAsync` | `IntercompanyProposalDeliveryService.BreaksAsync` | `/api/ledger/intercompany/breaks?sourceBookId=` |
| Confirmations | `LedgerRead`; book access is enforced inside `IntercompanyBalanceConfirmationService` (map `UnauthorizedAccessException` and `TenantScopeRejectedException` to `NotPermitted`) | that service, as the list endpoint calls it | `/api/ledger/intercompany/confirmations?ledgerBookId=&asOf=` |
| Work items | `LedgerRead` + `IntercompanyReadGates.WorkQueueBookAsync` + `IntercompanyLedgerReadPermissionScope` | `IIntercompanyAgreementWorkQueueService.GetAsync` | `/api/ledger/intercompany/work-queue?ledgerBookId=` |
| Journal coverage | journal-lines check: `AgreementJournalBookAsync` plus that endpoint's two permission sets | `IntercompanyAgreementJournalProjection.Project`, count only | `/api/fund-structure/intercompany-agreements/{id}/journal-lines?ledgerBookId=` |

**Outcome mapping** (the same code path the parity test asserts):

- Gate denied → `NotPermitted`.
- A required service is not registered → `Unavailable`, with the source endpoint's 503 message.
- `NpgsqlException`, `*UnavailableException` or a timeout → `Unavailable`. Log it with structured
  fields `{Section}`, `{AgreementId}` and `{LedgerBookId}`, with no interpolation.
- `IntercompanyAgreementForbiddenException` → `NotPermitted`.
- Any other exception is not caught. A bug should fail loudly rather than appear as a section state.

**Dependencies:** resolved from `HttpContext.RequestServices` per section, as the source endpoints
do, so an unregistered optional authority produces `Unavailable` and not a startup failure.
`IOptionsMonitor<IntercompanyAgreementOverviewOptions>` is read once per request.

**Concurrency:** sections and books run one after another, because some checks set
request-scoped `HttpContext` state. Everything shares one `CancellationTokenSource` linked to
`RequestAborted` and `OverviewTimeout`. Each section keeps its source endpoint's order of checks
(for example, the profiles source checks service availability before the book), so a caller gets
the same outcome from the overview as from the source.

### IntercompanyAgreementOverviewWorkspace (shared, WPF)

**Namespace:** `Meridian.Ui.Services.Services.Accounting`
**Type:** `public sealed partial class IntercompanyAgreementOverviewWorkspace : ObservableObject, IDisposable`.
It matches the existing `IntercompanyAgreementWorkspace` pattern.

- Properties: `Overview` (`IntercompanyAgreementOverviewDto?`), `IsLoading`, `ErrorMessage`, and
  `Books` (`ObservableCollection<IntercompanyAgreementOverviewBookDto>`).
- Commands: `LoadCommand` (`IAsyncRelayCommand<Guid>`) cancels any earlier load and keeps only
  the latest result; `RefreshCommand`.
- Owned by `IntercompanyAgreementWorkspace` and loaded when the selected agreement changes and
  the expander is open.

## 5. Data flow

### Open an agreement (happy path)

1. The operator selects an agreement. The browser `open(id)` or WPF `SelectedRow` loads the detail
   as it does today.
2. The overview block mounts and calls `GET …/{id}/overview?asOf={detail.asOf}` (browser), or
   `GetAgreementOverviewAsync` (WPF), with an abort controller or cancellation token tied to the
   selection.
3. The group filter checks actor, tenant and registry. The handler calls `GetAsync`, which checks
   access to every disclosed party.
4. Books are listed, filtered by tenant ownership and bounded.
5. For each book, the seven gates and loaders run concurrently, and the composer filters each list
   to the agreement.
6. The response returns `200`. The client shows the header and upcoming dates, then one card per
   book with a count badge and state for each section, and a deep link to the source screen.

### A source is unavailable (error path)

1–4 as above.
5. Confirmation authority throws `NpgsqlException`.
6. The Confirmations section becomes `Unavailable` with the reason "Intercompany confirmation
   authority is unavailable." A structured warning is logged. The other sections are unaffected.
7. The client shows the section with a warning badge and a reload control. Other sections stay
   usable.

### The agreement is not visible

`GetAsync` returns `null`, so the endpoint returns `404`. No book lookup runs, so the response does
not reveal whether books exist.

## 6. UI design

### Browser (`src/Meridian.Ui/dashboard`)

- New `screens/accounting-screen.intercompany-agreement-overview.tsx` exporting
  `IntercompanyAgreementOverview({ agreementId, asOf, initialLedgerBookId, load })`.
- New `lib/api/intercompany-agreements.api.ts` function `getIntercompanyAgreementOverview`, with
  types generated from the contract.
- Mount it in the existing detail `<section>` of `IntercompanyAgreementsPanel`, directly after the
  status line and before `RevisionSummary`. It keeps the `key={detail.agreementId}` pattern used by
  `IntercompanyAgreementJournals`.
- Layout: an "Upcoming dates" list; then one `DenseDataTable` of books with these columns:
  party · book, profiles, schedules, proposals, breaks, confirmations, cases and journal lines.
  Each cell shows a count, or the state label for `NotPermitted`, `Unavailable` and
  `NotApplicable`, with its reason in `disabledReason` or a tooltip. A selected row expands to the
  top rows of each section.
- Deep links use the existing accounting-screen query keys (`agreementId`, `ledgerBookId`) plus the
  target tab. The tab key is open question 3.
- Footer text, reusing the existing advisory wording: "Overview is read-only and advisory. It does
  not post journals, settle cash or change consolidation matching."

### WPF (`src/Meridian.Wpf/Views/IntercompanyAgreementsControl.xaml`)

```text
Expander Header="Agreement overview" IsExpanded="{Binding IsOverviewExpanded}" (after the detail header, before Proposals)
  ├── TextBlock: status / days to expiry (bind Overview.Header)
  ├── ItemsControl UpcomingDates (Date, Kind, Description)
  └── DataGrid Books (AutomationProperties.Name="Agreement overview books")
        Columns: Party role, Book, Profiles.Status.TotalCount, AccrualSchedules…, Proposals…,
                 Breaks…, Confirmations…, WorkItems…, JournalCoverage.CitedLineCount
        Cell template: count, or State text with ToolTip = Status.Reason
```

The view has no logic in code-behind. All state lives in `IntercompanyAgreementOverviewWorkspace`.
Section-state colours use the existing workstation status brushes; do not add new hex values.

## 7. Test plan

Mock at the store and service interfaces. Authorization is checked with the same principal
fixtures as the source endpoint tests.

### Composer — `tests/Meridian.Tests/Ui/IntercompanyAgreementOverviewComposerTests.cs`

| Test | Verifies |
|---|---|
| `Proposals_FiltersToAgreement_OrdersNewestFirst_Bounds` | Other agreements' rows are excluded; `TotalCount` and `IsTruncated` are correct |
| `AccrualSchedules_MatchProfileOrPrincipalArrangement` | Both arrangement links match |
| `AccrualSchedules_NotApplicable_WhenProfilesDenied` | No inference without profile access |
| `Confirmations_FindingsFilteredByArrangement` | Findings for other arrangements are excluded |
| `Empty_WhenAuthorizedAndNoRows` | `Empty` is distinct from `NotPermitted` |
| `Header_UsesApplicableRevisionAndPendingProposal` | Header fields match the detail DTO |
| `UpcomingDates_IncludeExpiryAndTerminationWithinHorizon` | Dates outside the horizon are dropped |

### Endpoint — `tests/Meridian.Tests/Ui/IntercompanyAgreementOverviewEndpointTests.cs`

| Test | Verifies |
|---|---|
| `Overview_Returns404_WhenAgreementNotVisible` | No book enumeration happens before visibility is confirmed |
| `Overview_Returns404_ForLedgerBookOfOtherEntity` | `ledgerBookId` must belong to a party |
| `Overview_OmitsBooksNotHeldByTenant` | A cross-tenant book never appears |
| `Overview_SectionUnavailable_DoesNotFailOthers` | Partial failure is isolated |
| `Overview_Rejects_KnownAtUtc` and `Overview_Rejects_ItemLimitOutOfRange` | `400` paths |
| `Overview_BoundsBooks_SetsBooksTruncated` | `MaxBooks` is enforced |
| `Overview_Timeout_MarksPendingSectionsUnavailable` | The time budget is enforced (`FakeTimeProvider` plus a blocking fake) |

### Authorization parity — `tests/Meridian.Tests/Ui/IntercompanyAgreementOverviewParityTests.cs`

A `[Theory]` over principals (tenant admin, entity-scoped viewer, entity-scoped manager, viewer
without entity scope, wrong company) and sections. For each combination, call the source endpoint
and the overview through the same `WebApplicationFactory` host:

- source `200` with rows → overview `Available` with the same rows after the agreement filter;
- source `200` with none → `Empty`;
- source `403` → `NotPermitted`;
- source `503` → `Unavailable`.

This test is the guard against scope leaks, so it must cover every section.

### Gate extraction — existing tests

Run `IntercompanyAgreementEndpointTests`, `IntercompanyObligationEndpointTests`,
`IntercompanyAgreementReviewPermissionTests` and the operations, arrangement, accrual and
confirmation endpoint tests unchanged. They must pass with no edits, which shows the move did not
change behaviour.

### Shared client and workspace — `tests/Meridian.Ui.Tests/Services/`

| Test | Verifies |
|---|---|
| `GetAgreementOverviewAsync_BuildsRouteAndQuery` | Route, `asOf` and `ledgerBookId` encoding |
| `OverviewWorkspace_Load_CancelsPreviousSelection` | Only the latest selection's result is kept |
| `OverviewWorkspace_SurfacesSectionStates` | `NotPermitted` and `Unavailable` reach the bound collection |

### Browser — `accounting-screen.intercompany-agreement-overview.test.tsx`

Covers each section state rendering with an accessible name, the deep link carrying `agreementId`
and `ledgerBookId`, cancelling an earlier load when the agreement changes, and the read-only
footer. Add one case to `accounting-screen.intercompany-agreements.test.tsx` that checks the
overview mounts inside the detail section.

### WPF — `tests/Meridian.Wpf.Tests`

A binding smoke test that the expander and the books grid have the expected automation names.
This keeps parity tracking for `W8-WPF-PARITY-001` up to date.

### Test infrastructure

- `IntercompanyOverviewFixture`: one agreement, two parties, a book for each party plus one foreign
  book, and one row per section for this agreement and for another agreement.
- A fake confirmation authority that throws `NpgsqlException` on request.

## 8. Implementation checklist

**Estimated effort:** Medium (about 5–7 days for one developer)
**Suggested branch:** `claude/ic-agreement-overview`
**Suggested PR sequence:** (1) gate extraction only; (2) contracts, composer and endpoint;
(3) shared client and browser; (4) WPF.

### Phase 1: Gate extraction (PR 1, no behaviour change)

- [x] Create `IntercompanyReadGates`. Move `BookAllowedAsync`, `AuthorizedBookAsync`, the
      journal-lines book check and the work-queue book check into it verbatim. The confirmation
      list has no endpoint-level book check to move: `IntercompanyBalanceConfirmationService`
      enforces it, so the overview calls that service.
- [x] Point the source endpoints at the moved methods. Keep the old names as forwarders.
- [x] Extract the arrangement-by-book resolve loop into `IntercompanyArrangementBookReader`.
- [ ] Run the existing intercompany endpoint tests with no test edits.

### Phase 2: Contracts and server (PR 2)

- [x] Add `IntercompanyAgreementOverviewDtos.cs` and its JSON context.
- [x] Add `IntercompanyAgreementOverviewOptions` and bind it in `AddIntercompanyP1P2Services`.
- [x] Add `IntercompanyAgreementOverviewComposer`.
- [x] Add `IntercompanyAgreementOverviewEndpoints`, mapped from `MapIntercompanyAgreementEndpoints`
      inside the agreement route group so it shares the group filter.
- [x] Add the route constant as a string literal (the TypeScript route mirror reads literals only).
      Run `python build/python/cli/buildctl.py regen --fix` to refresh generated routes and the endpoint reference.
- [x] Write the composer, endpoint and parity tests. The parity theory covers seven sections and
      six principals; sections backed by sealed concrete services are compared for their refusal and
      unavailable outcomes only.

### Phase 3: Shared client and browser (PR 3)

- [x] Add `GetAgreementOverviewAsync` to the client interface and implementation. It is a default
      interface method, so existing fakes need no change.
- [x] Add the API function, types and the `IntercompanyAgreementOverview` component
      (`components/accounting/intercompany-agreement-overview.tsx`), and mount it.
      Deep links to source tabs wait on open question 3; each section names its source route.
- [x] Write the browser tests. Targeted vitest suites, `typecheck:strict` and eslint pass; the full
      `run test` and `run build` are left to CI `verify-browser`.

### Phase 4: WPF (PR 4)

- [x] Add `IntercompanyAgreementOverviewWorkspace`, owned by `IntercompanyAgreementWorkspace`
      (`AgreementOverview`). It follows the open agreement through the `Detail` setter and loads
      only while its expander is open.
- [x] Add the expander and grid to `IntercompanyAgreementsControl.xaml`.
- [x] Add the workspace tests (`Meridian.Ui.Tests`) and a native smoke test
      (`IntercompanyNativeControlSmokeTests.AgreementOverview.cs`, Windows only). Record the parity
      row in `docs/engineering/plans/wpf-web-ui-alignment-plan.md`.

### Phase 5: Wrap-up

- [x] Add the endpoint to the [domain guide](../../domain/intercompany-agreements.md).
- [ ] Update this blueprint's status and add an implementation record.
- [ ] Before each push: `dotnet format whitespace Meridian.sln --verify-no-changes`,
      `buildctl.py regen --fix`, then the touched lane of `make verify-fast`.

## 9. Open questions and risks

### Open questions

| # | Question | Owner | Impact if unresolved |
|---|---|---|---|
| 1 | `BookAllowedAsync` accepts a book whose fund profile has no company and compares companies ignoring case. `AuthorizedBookAsync` requires an exact company match and entity-scoped permission. Is the looser rule intended for proposals, breaks and accrual schedules? | Owner (accounting controls) | The overview copies the current behaviour. A later tightening must change the shared gate, which the parity test then covers. |
| 2 | Should accounting profiles stay manage-only? Today a viewer can see an agreement's proposals and breaks but not its profiles, so accrual schedules show `NotApplicable` for viewers. | Owner | Viewers get a partial overview. Loosening it is a policy change and should be a separate decision. |
| 3 | Which accounting-screen query key opens a specific tab for deep links (proposals, confirmations, schedules)? | Implementer | Without one, links open the Accounting screen without the tab selected. |
| 4 | Is 8 books enough? Should the limit be configurable for each tenant? | Owner | Large structures see `BooksTruncated` and must filter by `ledgerBookId`. |

### Risks

| Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|
| The overview shows data the source endpoint would refuse (scope leak) | Medium | High | Shared gates, a parity test for every section and principal, and `404` before any book lookup |
| The gate extraction changes behaviour | Low | High | A separate PR that moves code verbatim, with existing tests unedited |
| Slow loads on agreements with many books or rows | Medium | Medium | `MaxBooks`, `ItemLimit`, a time budget, and books processed one at a time |
| The overview is read as approval or close evidence | Low | Medium | Read-only footer text; no capability flags or command links on the payload |
| The WPF and browser views drift apart | Medium | Low | One DTO, generated TypeScript types, and a parity-plan row |
