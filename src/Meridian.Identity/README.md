---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-IDENTITY
path: src/Meridian.Identity
status: active
owner_lane: Identity and Access
last_reviewed: 2026-11-12
---

# src/Meridian.Identity

Private-capital source records and broker option assessments have separate read and management
permissions. Admin can manage both, accounting roles can manage private-capital observations,
and Trade Desk can import broker assessments. Analysis, reporting, compliance, executive and
Developer roles receive observation reads without import authority; ReadOnly acquires neither
write permission. These grants do not authorize orders, elections or accounting postings, and
every record endpoint still enforces its tenant/company and entity/account scope.

### Effective account deployment scope

`UserProfileRegistry.GetConfiguredCompanyIds` exposes only company identifiers from the same
effective account source used for authentication. Governed accounts take precedence; environment
and development demo accounts are counted only when selected by that existing precedence.
The deployment guard includes disabled accounts and exposes no credential material.

### Single-principal preparer-assertion permissions

`UserPermission` separates `ManageSinglePrincipalDeclarations`, `RecordPreparerAttestations`
and `ViewPreparerAttestations`. No built-in role receives these flags automatically. An explicit
grant to administer a declaration supplies neither the grant to attest nor an existing domain
approval or posting permission. The shared Evidence Vault adapter also requires authenticated
human origin and the existing target-modification permission for a mutation; a client-supplied
actor or origin cannot confer that authority. See the
[policy development disposition](../../docs/product/history/single-principal-attestation-policy-proposal-2026-11-02.md#12-development-disposition--2026-11-12).

## Purpose

Physical bounded-context module project for identity, scoped access, fund-structure scope lineage,
role/profile, and session ownership conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `src/Meridian.Identity` - registered source module root.
- `Contracts/Auth/` - role, permission, scoped-access assignment, and auth catalog DTOs published under `Meridian.Identity.Auth`.
- `Application/LoginSessionService.cs` - session-token lifecycle and authenticated profile lookup.
- `Application/UserProfileRegistry.cs` - environment-backed user profile loading, credential checks, and role-profile permission resolution.
- `Application/AuthenticationMode.cs` - optional/required authentication-mode resolution.
- `Application/ScopedAccessServices.cs` - scoped access assignment and authorization services.
- `Application/FundStructureAccessScopeLineageProvider.cs` - fund-structure hierarchy lineage
  provider used by scoped authorization to honor organization/fund/account ancestry.
- `FundStructure/FundAccountTraversalQueryService.cs` - cached Fund -> Owns ->
  Account traversal query used by scoped-access and fund-account endpoint consumers.
- `Infrastructure/RolePermissionProfileStore.cs` - file-backed custom role-profile catalog and audit-event persistence.
- `Infrastructure/UserAccountStore.cs` - file-backed user account persistence, audit-event persistence, hash policy, and company-scoped account metadata.
- `Infrastructure/ScopedAccessAssignmentStore.cs` - file and PostgreSQL scoped-access assignment stores.

## Important workflows

Use this README to understand the module before editing source files. Update the registry when validation, roadmap links, diagrams, or ownership changes.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-IDENTITY -->
| Roadmap item | Title |
| --- | --- |
| `W5-ACCT-001` | Accounting records and operational evidence |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-IDENTITY -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Identity/Meridian.Identity.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ScopedAccessServiceTests|FullyQualifiedName~FundAccountTraversalQueryServiceTests" --logger "console;verbosity=normal" /nr:false /p:EnableWindowsTargeting=true /p:UseSharedCompilation=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~RoleAuthorizationTests --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj --filter FullyQualifiedName~SensitiveActionPolicyTests --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
```

### API and contract notes

`AuthenticationConfiguration` allows a host to own authentication settings through an explicit
`IConfiguration` instance. Missing instance settings remain absent instead of inheriting process
credentials. Sessions, bootstrap accounts, API keys, and anonymous principals use this same source;
hosts without the wrapper preserve live environment reads and credential rotation.

`AuthenticationModeResolver` is the shared strict parser used by host startup and sessions.
Invalid modes refuse construction, including Development/Test and configured-account hosts.
Login-failure windows are keyed by username and client address and capped at 1,024. A full table
evicts its oldest window to admit a new one, preferring windows that are not locked out, so
throwaway-username churn neither locks out untracked accounts nor cheaply lifts an active lockout.

Durable sessions reload authoritative state under an exclusive cross-process file lease for
every operation; the lease is taken through `Core.IO.ExclusiveFileLock`, which retries only
contention. Session hashes and bounded login-failure windows commit atomically together;
logout, user/global revocation, lockout, and expiry are observed by every instance using the same
store. The previous hashed-session array upgrades on its next mutation. Corrupt or inaccessible
state refuses access without falling back to cached permissions. All cooperating instances must
use the same store on a filesystem that honors exclusive file sharing and atomic replacement;
this does not expand ADR-019's supported single-node production envelope.

Selected role profiles must resolve successfully; missing or invalid profiles never restore the
account's base role. Multiple configured companies require strict tenant enforcement both at
startup and whenever a login or existing session resolves its current profile. The migration
deployment-boundary posture is restricted to one company per isolated deployment.

Identity contracts publish role/profile, permission, and scoped-access DTOs through
`Meridian.Identity.Auth`. `LoginSessionService`, `UserProfileRegistry`, and
`FileRolePermissionProfileStore`, and `FileUserAccountStore` own session state, hash-backed user
profiles, governed account administration, account/session audit evidence, company ids for
company-scoped access policies, and custom role-profile permission persistence. `UserAccountDto`,
`UserAccountUpsertRequestDto`, and `UserAccountAuditEventDto` carry `CompanyId`, while
`UserProfileRegistry` preserves the same company id on authenticated profiles.
Scoped-access assignment DTOs carry role, permission, scope, effective-date, approval-limit,
segregation-of-duties rule, version, revocation, and audit-event metadata so authority governance
stays explicit across browser, desktop, endpoint, and policy consumers. Grant and revoke request
DTOs also carry explicit action-origin metadata; `ScopedAccessService` rejects assistant or
automation-origin grants and revocations before assignment persistence or version mutation so
reviewed automation can draft authority changes but cannot alter production authority.
`FundStructureAccessScopeLineageProvider` is Identity-owned
and consumes the shared `Meridian.Contracts.Services.IFundStructureService` contract supplied by
Application composition, so scoped authorization can resolve ancestry without depending on
Application-only identity adapters. `FundAccountTraversalQueryService` also lives here under the
`Meridian.Identity` namespace; it consumes only shared `IFundStructureService` and cache
abstractions so endpoints can reuse the authoritative Fund -> Owns -> Account traversal without
keeping the implementation in Application. Cross-module endpoint, F#, browser, and WPF consumers
should reference Identity rather than reintroducing auth DTOs or identity state under
`Meridian.Contracts` or `Meridian.Ui.Shared`. The WPF desktop startup flow now consumes
`UserProfileRegistry` and `LoginSessionService` through `DesktopAuthenticationSession`, so desktop
operator login uses the same governed account store, `MDC_USERS` password hashes, and legacy
`MDC_USERNAME` / `MDC_PASSWORD_HASH` bootstrap source as the browser workstation without moving
credential storage into WPF.

### Migration and archive notes

`ScopedAccessService`, `IScopedAccessAssignmentService`, `IScopedAuthorizationService`,
`IScopedAccessAssignmentStore`, `FileScopedAccessAssignmentStore`, and
`PostgresScopedAccessAssignmentStore` moved from `src/Meridian.Application/Auth` into this module.
`RolePermissions`, `UserPermission`, `UserRole`, scoped-access assignment DTOs, and role-profile
request/result DTOs moved from `src/Meridian.Contracts/Auth` into this module. `LoginSessionService`,
`UserProfileRegistry`, `AuthenticationModeResolver`, `IRolePermissionProfileStore`, and
`FileRolePermissionProfileStore` moved from `src/Meridian.Ui.Shared` into this module.
`FundAccountTraversalQueryService` moved from `src/Meridian.Application/FundStructure` into this
module. Remaining Identity migration work is endpoint/middleware adapters and browser identity
presentation refinements.

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`
