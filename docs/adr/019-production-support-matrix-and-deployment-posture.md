# ADR-019: Production Support Matrix and Typed Deployment Posture

**Status:** Accepted (core-team sign-off 2026-10-20; SFTP scope amended 2026-12-18 by decision owner Andrew, recorded as `DEC-PRD104-SFTP-001`)
**Date:** 2026-07-12
**Owner:** core-team
**Reviewed:** 2026-12-18
**First-release scope amendment:** 2026-11-14 (`DEC-PRD014-FIRST-ENVELOPE-001`; Windows x64 only for v0.1.0 and its release candidates)
**Deciders:** core-team
**Supersedes:** —
**Superseded by:** —

The context below records the problem at proposal time. Typed posture and final-graph validation
have source implementations listed below. Core-team signed this record on 2026-10-20; the release
evidence half of [PRD-000](../product/implementation-todo-list.md) (signed-tag installed
publish/start/update/rollback receipts) remains tracked there.

## Context

`PRD-000` in the [production-readiness tracker](../product/implementation-todo-list.md) blocks
every supported production release until Meridian declares exactly one supported production
envelope and makes the final dependency graph valid for it. Today no single declaration exists,
and the enforcement policy is split three ways:

- `ProductionServiceRegistrationPolicy` decides "production" from environment variables
  (`ASPNETCORE_ENVIRONMENT`, `MERIDIAN_MODE`, …) and validates the service collection **once**,
  mid-composition, inside `AddMarketDataServices` — every registration made after that call
  (workstation services, execution wiring, host-local stores) bypasses validation entirely.
- `ApiHostOptions.DeploymentMode` decides "production" from configuration
  (`ApiHost:DeploymentMode` / `MERIDIAN_API_DEPLOYMENT_MODE`), silently falls back to
  `LocalWorkstation` on unrecognized values, and is never consulted by the registration policy.
- `StorageFeatureRegistration.EnsureGovernancePersistenceProfile` enforces a third,
  governance-only rule from its own environment-variable read.

A host can therefore run as `ProductionApi` while the registration policy believes it is in
development, and in-memory/null/no-op bindings registered after the composition root — or through
factory delegates the descriptor scan cannot see — reach a nominally production process silently.

Deployment surfaces meanwhile multiply without a support claim: a desktop installer lane,
`deploy/docker/`, `deploy/k8s/`, and `deploy/systemd/` all exist, while `PRD-001` (sessions,
tenancy), `PRD-013` (container startup), and `PRD-014` (artifact certification) document that no
remote multi-node topology is close to certifiable.

## Decision

### 1. Support matrix (v1 production envelope)

| Dimension | Supported in the v1 production envelope | Explicitly experimental (fail closed / not production) |
|-----------|------------------------------------------|--------------------------------------------------------|
| Topology | Single-operator, single-company, single-node **local workstation**: one unelevated per-user lifecycle supervisor owns one Meridian host process and, when configured, one dedicated local PostgreSQL instance per operator machine | Remote/browser-hosted `ProductionApi`, multi-node, shared multi-tenant hosting, machine-wide lifecycle services |
| OS / runtime | Windows 11 **x64** for v0.1.0 and its release candidates, .NET 10, installed via the desktop-installer lane; later envelopes retain the x64 and ARM64 certification requirement | ARM64 for v0.1.0; Linux container (`deploy/docker/`, `deploy/k8s/`), `deploy/systemd/` service, any non-Windows host |
| UI | Browser workstation served over loopback by the local host, plus the WPF desktop shell (co-equal lanes over shared contracts) | Any remotely served workstation origin |
| Auth / tenancy | `AuthenticationMode.Required` (packaged/customer builds already default to it); one company per isolated deployment | `Optional` auth outside dev/test; cross-tenant shared deployments (until `PRD-001` tenant partitioning completes) |
| Storage | Local WAL / atomic-file stores under the resolved `DataRoot`; supervisor-managed dedicated **local** PostgreSQL for the domains that require it (fund accounts, fund structure, security master, direct lending). An explicitly configured `external` local PostgreSQL mode is supported as a non-owning compatibility posture. | Remote/managed database topologies; any in-memory, null, or no-op store in a production posture |
| Providers | Approved HTTPS provider connections through the existing connection registry; SFTP ETL through the real, certified adapter (`PRD-104`) | QuantLab in-process script execution (`PRD-012`) |

Everything in the right-hand column stays in the repository as labeled experimental material and
must be rejected — not silently degraded — when a production posture selects it. `PRD-013`
chooses the installer-based publish smoke as its certification path; container/systemd work is
deferred until the envelope reopens (recorded scope reduction per the tracker's completion rules).

Under this decision the `PRD-000` completion evidence item "a `ProductionApi` integration test
that starts successfully" is re-scoped to: the **supported local-workstation posture composes and
starts**, and every experimental posture **fails closed with a diagnostic naming the prohibited
bindings**. Sign-off on this ADR ratifies that amendment.

#### SFTP production-envelope amendment (2026-12-18)

Decision owner Andrew approved including SFTP in the v1 production envelope, recorded as
`DEC-PRD104-SFTP-001`. This supersedes the earlier SFTP exclusion in the provider row above:
SFTP is now in scope, not an experimental topology. Inclusion is not a claim that the real adapter
is already packaged or certified. `PRD-104` remains open for shared vault credential resolution,
host-key validation, cancellation, timeout/retry, real-adapter packaging, integration evidence,
and release-commit verification. Until those gates pass, builds must retain the existing
fail-closed behavior and no release may claim certified SFTP support.

#### First-release architecture scope (2026-11-14)

The v0.1.0 release train, including `v0.1.0-rc.2`, certifies and distributes **Windows x64 only**.
The owner requested either a secured native ARM64 runner or a formal first-envelope scope-out;
this change selects the scope-out (`DEC-PRD014-FIRST-ENVELOPE-001`). Historical native ARM64
rehearsal successes remain valid within their original scope, but do not certify a new commit.
An ARM64 payload, emulated lifecycle, or x64 packaging run cannot be advertised as a supported
v0.1.0 ARM64 installation.

The release policy derives this bounded exception from the numeric version `0.1.0`; it is not a
dispatch switch that can remove an architecture from arbitrary later releases. Later versions
retain native x64 and ARM64 lifecycle requirements. Supporting ARM64 requires a declared later
envelope, an available native Windows ARM64 runner, protected signing, and fresh same-commit
installed lifecycle receipts. This amendment changes no authentication, credential, recovery,
documentation, or signed-installation gate, and records no release or operator acceptance.

### 1.1. Supported process and database ownership

The lifecycle supervisor and Meridian host remain one supported single-node deployment, not a
multi-node topology. Their responsibilities are deliberately separate:

- `Meridian.LifecycleSupervisor.exe` is a persistent, unelevated process in the current user's
  session. It owns single-instance enforcement, preflight, child-process identity, host start and
  stop, dedicated PostgreSQL start/readiness/stop, timeout escalation, and the combined session
  receipt. It is not installed as a machine-wide Windows Service.
- The Meridian host owns in-process startup phases, readiness, accepting-work state, deterministic
  drain and flush sequencing, the host lifecycle receipt, and the final termination signal.
- In `dedicated` database mode, the supervisor owns exactly the PostgreSQL process identified by
  the installation manifest. It verifies executable path, process start time, data directory, and
  port before adopting, signalling, or terminating that process.
- In `external` database mode, the supervisor may check reachability but never starts, adopts,
  stops, or terminates PostgreSQL.
- A forced host or database termination is permitted only after the configured graceful deadline,
  after process identity has been revalidated, and must be recorded in the lifecycle receipt.

The detailed state machines, control channels, readiness contract, shutdown sequence, and receipt
format are governed by [ADR-020](020-lifecycle-control-plane.md).

### 2. One typed deployment posture, one policy, validated on the final graph

- `MeridianDeploymentPosture` (in `Meridian.Application.Composition`) is the single typed posture:
  `Unspecified`, `LocalWorkstation`, `ProductionApi`, `Worker`, `Migration`. Hosts declare it on
  the service collection **before** composing features; `ApiHostOptions` maps its deployment mode
  onto it and **throws on unrecognized `DeploymentMode` values** instead of falling back.
- `ProductionServiceRegistrationPolicy` becomes the only production decision: a posture of
  `ProductionApi`, or a production/live environment variable, or
  `MERIDIAN_API_DEPLOYMENT_MODE=ProductionApi`, all resolve to the same answer everywhere.
- A **final-graph guard** (`ProductionRegistrationGuardService`) is inserted as the first
  `IHostedService` by the composition root. At host start — after every registration has landed —
  it re-validates the complete collection in production postures: a static pass over descriptor
  implementation types and instances, plus eager resolution of closed factory descriptors of all
  lifetimes and explicit service keys so factory-hidden implementations are checked by their **actual runtime type**. Any violation
  aborts startup with the prohibited bindings. Scoped and transient validation resources are disposed
  asynchronously. Wildcard keyed factories and null factory results refuse startup; explicit keys are
  required because .NET 10 does not enumerate wildcard registrations through `GetKeyedServices`.
  Unlabeled local-workstation graphs apply the runtime check to durable-store contracts, while a pinned
  non-real provenance declaration preserves the documented simulation lane.
- **Platform fail-closed.** A production composition, or the shipped topology itself (a
  `LocalWorkstation` composition flagged `MDC_PACKAGED_BUILD` or `MERIDIAN_CUSTOMER_BUILD`, which is
  how the lifecycle supervisor starts the installed host), on any non-Windows host is refused by the
  same policy, from the service collection alone, so the descriptor-only preflight guard rejects it
  before any shell. An unflagged `LocalWorkstation` composition is development and is not gated. The diagnostic names the posture (declared, or the environment variable that
  selected production), the detected OS and architecture, this ADR, and the platform-bound bindings
  that would otherwise silently degrade: provider credential vault protection falling from
  `dpapi-current-user` to the adjacent-AES-key `local-aes-gcm`, and the lifecycle protected secret
  store. Architecture is reported but not refused by this OS-family guard; the release policy and
  distributed artifacts enforce the architecture envelope above. The Windows version is likewise
  reported, not refused: the code gate is the
  operating-system family, which is the boundary that changes the credential-protection path; the
  Windows 11 row of the matrix is enforced by the installer lane and certification receipts, not by
  this guard. Unflagged `LocalWorkstation` and unspecified postures are never platform-gated, so
  development on Linux keeps composing. Tests pin the platform through an internal
  `DeclareMeridianHostPlatform` declaration rather than a process-global probe.
- Prohibited-by-default implementation names in production postures: `InMemory*`, `Null*`,
  `NoOp*`, `Fake*`, `Stub*`, `Sample*`, plus anything carrying
  `[NonProductionOnlyImplementation]` or `INonProductionOnlyService`. A type that is genuinely
  safe for a production role opts out explicitly with `[ProductionSafeImplementation("reason")]`
  (matched by attribute name so lower layers can declare their own copy without an upward
  reference). Marker-based prohibitions cannot be overridden.

## Implementation Links

| Component | Location | Purpose |
|-----------|----------|---------|
| Posture | `src/Meridian.Application/Composition/MeridianDeploymentPosture.cs` | Typed deployment posture + declaration extension |
| Policy | `src/Meridian.Application/Composition/ProductionServiceRegistrationPolicy.cs` | Unified production resolution + prohibited-implementation matcher |
| Guard | `src/Meridian.Application/Composition/ProductionRegistrationGuardService.cs` | Final-graph startup validation |
| Host mapping | `src/Meridian/ApiHostOptions.cs`, `src/Meridian/UiServer.cs` | Strict mode parsing, posture declaration before composition |
| Lifecycle supervisor | `src/Meridian.LifecycleSupervisor/` | Per-user process and dedicated-database ownership boundary |
| Lifecycle contracts | `src/Meridian.Contracts/Lifecycle/` | Shared readiness, operation, progress, and receipt contracts |
| Tests | `tests/Meridian.Tests/Application/Composition/` | Startup-rejection and posture-unification tests |

## Rationale

The local workstation is the only topology whose prerequisites largely exist today: the desktop
installer and WPF lane are active, desktop persistence is externalized under `%LocalAppData%`,
auth already defaults to `Required` for packaged builds, and single-company isolation sidesteps
the unfinished tenancy partitioning. Certifying it first yields a real, supportable release while
`PRD-001`/`PRD-013` mature the hosted envelope. Enforcing the envelope in the dependency graph —
rather than in documentation — is what makes the declaration binding: an experimental binding
cannot reach a production posture without failing startup loudly.

## Alternatives Considered

### Alternative 1: Certify the hosted `ProductionApi` container topology first

**Pros:** one shared deployment to operate; matches the browser-first onboarding wedge.
**Cons:** blocked behind durable/revocable multi-node sessions, tenant partitioning, container
startup alignment, and supply-chain certification (`PRD-001`, `PRD-013`, `PRD-014`) — the longest
possible path to any supported release.
**Why rejected:** sequencing; it becomes the v2 envelope once its blockers close.

### Alternative 2: Keep environment-variable-only production detection

**Pros:** no host changes.
**Cons:** perpetuates the split-policy defect named in `PRD-000`; a `ProductionApi` host in a
default environment stays unvalidated.
**Why rejected:** it is the defect, not a design option.

## Consequences

### Positive

- One binding answer to "is this production?" and one enforcement seam for the whole graph,
  including late and factory-hidden registrations.
- Deterministic ownership of the Meridian host and dedicated PostgreSQL lifecycle without requiring
  an elevated or machine-wide service.
- Production postures fail closed **today**, with a diagnostic enumerating exactly which real
  bindings remain to be built — turning the remaining `PRD-*` work into a machine-generated list.
- Unrecognized deployment-mode strings can no longer silently demote a production host to
  a development posture.
- The `PRD-002` clause "protect non-Windows vault keys with an OS keyring or KMS" is a scope-out
  under this matrix rather than v1 implementation work: the adjacent-AES-key path is reachable only
  off Windows, and a production posture no longer composes there.

### Negative

- No production posture can start until real bindings replace the prohibited ones (intended:
  production certification is blocked anyway; the guard makes that state explicit).
- Eager singleton resolution at production startup surfaces construction failures at boot
  (intended fail-fast, but it changes startup timing for production postures).
- The supported workstation now has two cooperating Meridian processes, so packaging,
  diagnostics, and process-identity validation must cover both.

### Neutral

- Outside production postures, unlabeled `LocalWorkstation` composition still validates durable
  stores. A pinned non-real provenance declaration retains the documented simulation lane;
  other non-production postures do not run the production factory check.
- `deploy/docker/`, `deploy/k8s/`, and `deploy/systemd/` remain in-tree as experimental material
  pending `PRD-013` disposition.
- The 2026-10-20 decision accepted the historical dual-architecture consumer package's ~1 GB
  download size. The amended v0.1.0 envelope ships an x64 consumer `Meridian-Setup.exe` with
  its PostgreSQL payload; the historical size acceptance does not claim an ARM64 payload or
  installation is supported by that first envelope.

## Compliance

### Code Contracts

```csharp
// Hosts declare posture before composing features:
services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);

// Non-production implementations are marked, or match a prohibited name prefix:
[NonProductionOnlyImplementation]            // never valid in a production posture
[ProductionSafeImplementation("reason")]     // explicit, auditable opt-out for name matches
```

### Runtime Verification

- `ProductionRegistrationGuardService` runs first at host start and throws on violations in
  production postures.
- `ProductionServiceRegistrationPolicy.Validate` still runs inline at the composition root for
  non-hosted composition paths.

## References

- [Production-readiness tracker — PRD-000](../product/implementation-todo-list.md)
- [Program state registry](../roadmap/data/program-state.yml)
- [Layer boundaries](../architecture/layer-boundaries.md)
- [ADR-017: Modular operational monolith](017-modular-operational-monolith.md)
- [ADR-020: Local Lifecycle Control Plane](020-lifecycle-control-plane.md)

---

*Last Updated: 2026-10-20*
