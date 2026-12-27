# ADR-037: Local-First Personal Workspace and Installation Identity

**Status:** Proposed; first increment implemented (installation identity, revisioned personal workspace exchange, browser saved-layout sync); second increment implemented (strategy drafts, host-outage behaviour)
**Date:** 2026-12-07
**Owner:** core-team
**Reviewed:** 2026-12-23
**Deciders:** Product owner (merge decision pending)
**Supersedes:** none
**Superseded by:** none

## Context

Meridian is self-hosted. Self-hosting gives operators data ownership, but before this decision it
did not give them local-first behaviour:

- **No installation identity.** A client could not tell one Meridian host from another. The
  session payload derived its `environment` label from the latest strategy run's mode, so a copied
  data root answered exactly like the original, and nothing declared whether a host was production,
  research or a rehearsal copy.
- **Personal workspace state lived only in one place.** Browser saved layouts lived only in
  `localStorage` (`meridian.workstation.layouts.v1`). The WPF workspace file had an in-memory revision
  counter that was never persisted. A layout made on the desktop was not available on a laptop.
- **No revision or conflict model for personal state.** Operator preferences sync to the host by
  whole-set replacement (last write wins). That is acceptable for display preferences but not for
  named items that two devices can both edit.
- **The WPF pending-operations queue** (`PendingOperationsQueueService`) can replay mutations on
  reconnect. Today it has no producers or handlers. Its only former consumers (reconciliation
  review and resolve) are already retired and quarantined because the authenticated session could
  not be preserved. This ADR keeps that position (see Decision 5). (Updated 2026-12-24: the unused
  queue, its persistence wrapper and the unused background task scheduler were removed from WPF.)

## Decision

1. **Installation identity is minted, persisted and bound to the data root.** The host keeps one
   random identity per data root in `{dataRoot}/installation/identity.json`
   (`FileInstallationIdentityStore`). It serves the identity at `GET /api/workstation/host-identity`
   (authenticated session) together with:
   - the declared environment classification,
   - the application version,
   - the workspace sync protocol version.

   The identity is bound to the data root's full path:
   - A copy at a different path is re-identified, and the identity it was copied from is recorded
     as `clonedFromInstallationId`.
   - A restore at the same path keeps the identity, because that is the same installation
     recovering.
   - A corrupt identity file fails closed with 503. The host never silently mints a new identity.

2. **Environment classification is declared, never inferred.** It is set by
   `Meridian:Installation:Environment` or `MERIDIAN_INSTALLATION_ENVIRONMENT`. Allowed values are
   `production`, `research`, `demonstration`, `development`, `rehearsal` and `disaster-recovery`.
   Anything else, or nothing, reports `unclassified`. The classification is configuration, so it is
   never carried with a copied data root.

3. **Personal workspace items are exchanged by host-assigned revision.** `FilePersonalWorkspaceStore`
   holds each operator's items. The store is keyed by tenant, company and user, the same key as
   operator preferences. Every accepted change gets the next per-operator revision, and clients
   order by that revision only, never by device clocks. Each change carries:
   - a client change id,
   - the base revision it edited,
   - the installation it expects.

   Each change has exactly one outcome:

   | Outcome | When | Effect |
   | --- | --- | --- |
   | `applied` | base revision matches (or creation with base 0) | new revision |
   | `already-applied` | change id already recorded, or stored content already identical | none; the recorded item is returned |
   | `conflict` | the item moved on and content differs | none; the current item is returned |
   | `wrong-installation` | the change names a different installation | none |
   | `wrong-operator` | the change names a different operator's workspace fingerprint | none |

   Two more rules apply:
   - A change id is bound to its content. A retry with the same id and the same content returns
     `already-applied`. The same id with different content is refused (400), because it indicates a
     client defect, not a retry.
   - Deletions leave tombstones. When old tombstones are pruned, a client whose watermark predates
     the pruned range gets a full snapshot (`since = 0`).
   - Conflicts and wrong-installation are expected sync outcomes, returned in a 200 body. Malformed
     requests return 400.

4. **The browser is local-first for saved layouts.** Layouts are written to `localStorage` first and
   synced opportunistically (`lib/workspace-sync-engine.ts`):
   - **Outbox.** An outbox entry is marked attempted, with its base revision fixed, and persisted
     *before* it is sent. A retry after a lost acknowledgment or a crash therefore resends the same
     change.
   - **Checkpoints.** Entries are removed only after the host accepts them. The pull watermark
     advances only together with the layouts it describes.
   - **Conflicts.** The host's version keeps the slot, and the local version is kept as a
     "(conflict copy)" layout with a notice. Nothing is overwritten and nothing is retried blindly.
   - **Host binding.** The browser binds to the first installation it syncs with, to that
     installation's declared classification, and to the signed-in operator's workspace fingerprint
     (`operatorWorkspaceFingerprint`, a non-reversible hash returned with the host identity). It does
     not read from or write to the host until the operator explicitly rebinds if any of these
     changes:
     - a different installation id answers;
     - the same id answers under a different classification;
     - a different operator signs in on the same browser.

     Rebinding deletes nothing on either host.
   - **Deliberate deletions only.** A layout reaches the host as a deletion only after a deliberate
     delete, or after being replaced by a same-named layout. A layout that falls off the browser's
     40-layout limit stays on the host and is counted as hidden.
   - **Concurrency.** Every host answer is settled against what is stored at that moment, so an item
     saved, edited or deleted while a pass awaits the host is never overwritten. An edit queued
     behind a change that is then refused is dropped from the outbox, because the conflict copy
     already holds it; sent alone, it would overwrite the version that caused the conflict. Passes
     are serialised across tabs with the Web Locks API where available. A conflict at the
     40-layout limit keeps this browser's version locally (as the copy) and leaves the host's
     version on the host.
   - **Credentials.** Credential-like query parameters (token, secret, password, api key, session,
     auth) are removed from saved routes, so they never enter a synced layout.

5. **Consequential operations are never queued for automatic replay.** Personal workspace items
   are presentation context. Restoring one navigates and arranges panes; it never submits, approves,
   posts or transfers anything. The item kinds the host accepts are an allow-list (`saved-layout`,
   `strategy-draft`).
   Financial records, approvals, orders, cash movements and governed configuration are not, and will
   not become, personal workspace items. Offline preparation of consequential drafts needs its own
   decision. Such drafts must be revalidated against current host state and separately authorised on
   reconnection. They are out of scope here.

6. **Unsaved Strategy Builder work is a personal workspace item (`strategy-draft`).** A strategy
   definition is research authoring, not a consequential operation, so Decision 5's restriction on
   consequential drafts does not apply to it.
   - **Proposal only.** A draft carries the content and the saved revision it started from. The host
     stores it and never runs it or writes it over a saved definition. Saving goes through the
     definition store's existing revision check with that starting revision, so a definition that
     changed meanwhile refuses the save.
   - **Edit tokens.** Each local write stamps the draft with a new token that never leaves the
     browser. An editor writes only over the version it last wrote or opened. If another tab or a
     sync pass replaced it, the editor's content goes into a new draft. A conflict copy keeps the
     token, so the editor carries on in its own copy.
   - **Not kept is stated.** A full draft list (20) or a refused browser write is shown to the
     operator. Nothing is evicted to make room.
   - **Never claim a version that is not stored.** The browser advances an item's known revision and
     the pull watermark only over versions it stored. If it cannot record the outbox, it sends
     nothing. Otherwise an older local version would look like an edit of the newer one.
   - **Operator guard.** Every change names the operator fingerprint the browser is bound to, and the
     host refuses it for anyone else. Before the first binding the browser confirms that the
     signed-in operator owns the drafts.
   - **Lost save answers.** When a save is refused and the stored definition is identical to the
     submitted one, the save is reported as already done. Identity of content is the evidence; no
     clock or retry count is used.

7. **An unreachable host hides the workspace but not the operator's own drafts.** Without the host
   nobody can confirm the operator or the currency of a figure, so figures and actions stay hidden,
   as before. The browser now tells a connection failure (or a gateway's 502, 503 or 504) from an
   error the host returned. For the former only, it asks again every 10 seconds and offers an editor
   limited to the last confirmed operator's drafts. That editor makes no request.

### State-authority matrix

| State | Authority | Local cache | Offline edit | Conflict policy |
| --- | --- | --- | --- | --- |
| Ledger, balances, positions, orders, approvals | Host services (unchanged) | No new caching | No | Unchanged; never personal workspace |
| Security Master, governed configuration | Host services (unchanged) | No | No | Unchanged; maker-checker where present |
| Installation identity | Host data root | Client remembers the bound id | No | A mismatch blocks sync; the operator rebinds explicitly |
| Operator display preferences | Host (`FileOperatorPreferenceStore`) | Browser and WPF apply locally | Yes | Whole-set replace (display-only; unchanged) |
| Saved layouts | Host revision order; browser holds the working copy | Yes (`localStorage`) | Yes | Revision check, then conflict copy |
| Saved strategy definitions | Host definition store (unchanged) | No | No | Revision check; refused, never merged |
| Unsaved strategy drafts | Host revision order; browser holds the working copy | Yes (`localStorage`, per operator and company) | Yes | Revision check, then conflict copy |
| WPF workspace templates and sessions | Desktop file (unchanged) | Yes | Yes | Not yet exchanged (see Remaining work) |

### Operating modes surfaced to the operator (saved layouts and drafts)

| Mode | Meaning | What still works |
| --- | --- | --- |
| `synced` | Bound host reachable, outbox empty; items the host refused are counted and stated | Everything |
| `pending` | Changes saved locally, not yet accepted | Everything; sync resumes |
| `offline` | Host unreachable or outcome unknown | Save, restore, delete locally; retries are idempotent |
| `host-changed` | A different installation answered | Local layouts only; the operator may rebind |
| `unsupported-host` | Different sync protocol version | Local layouts only |
| `other-operator` | The host reports a different signed-in operator | Local items only; nothing sent or received |
| `signed-out` | The session ended | Local items only until sign-in |
| `storage-full` | The browser could not record or store part of the exchange | Local items; the pass is tried again |
| `unavailable` | The host lacks the feature | Local items only |

Network reachability is not treated as authority. A reachable host with a different installation id
is `host-changed`, not `synced`.

## Implementation Links

| Component | Location | Purpose |
|-----------|----------|---------|
| Contracts | `src/Meridian.Contracts/Workstation/LocalFirstWorkspaceDtos.cs` | Host identity, item, snapshot, change and result DTOs; vocabularies |
| Routes | `src/Meridian.Contracts/Api/UiApiRoutes.cs` | `WorkstationHostIdentity`, `WorkstationOperatorWorkspace`, `WorkstationOperatorWorkspaceItem` |
| Identity store | `src/Meridian.Ui.Shared/Workflows/FileInstallationIdentityStore.cs` | Per-data-root identity, copy detection, declared classification |
| Workspace store | `src/Meridian.Ui.Shared/Workflows/FilePersonalWorkspaceStore.cs` | Revisioned, idempotent, conflict-refusing item store |
| Endpoints | `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.LocalFirstWorkspace.cs` | HTTP surface |
| Browser engine | `src/Meridian.Ui/dashboard/src/lib/workspace-sync-engine.ts` | Outbox, checkpoints, conflict copies, host binding for any item kind |
| Browser layouts | `src/Meridian.Ui/dashboard/src/lib/workspace-sync.ts` | How saved layouts are stored and described |
| Browser drafts | `src/Meridian.Ui/dashboard/src/screens/strategy-builder-drafts.store.ts`, `strategy-builder-drafts.state.ts` | Draft storage, edit tokens, restore and exchange |
| Outage gate | `src/Meridian.Ui/dashboard/src/components/meridian/host-unreachable-gate.tsx` | Hidden workspace, recheck, offline drafts |
| Browser consumer | `src/Meridian.Ui/dashboard/src/components/meridian/layout-switcher.tsx` | Sync status, conflict notices, rebind |
| Host tests | `tests/Meridian.Tests/Ui/WorkstationEndpointsTests.LocalFirstWorkspace.cs` | Identity, concurrency, lost acknowledgment, interrupted transfer, isolation |
| Browser tests | `src/Meridian.Ui/dashboard/src/lib/workspace-sync.test.ts` | Offline/reconnect, cross-device, conflict, resume, host change |

All of the components above are implemented. Validation evidence is recorded in the pull request
that introduced this ADR. Nothing here is production-certified.

## Rationale

Saved layouts are personal, low-consequence and edited on more than one device, so they make a
good first slice for a revision protocol. A single ordering authority (the host) with revision
checks and conflict copies is the simplest model that never loses an edit. It needs no
field-level merging, CRDTs or peer-to-peer exchange. Idempotent change ids handle the realistic
failure modes, lost responses and interrupted transfers, without pretending the network delivers
exactly once.

## Alternatives Considered

### Alternative 1: Last-write-wins replacement (like operator preferences)

Simple, but a laptop that edited offline would silently overwrite the desktop's newer edit.
Rejected for named items.

### Alternative 2: Field-level merge or CRDT documents

Merges concurrent edits automatically, but no user workflow needs simultaneous co-editing of
a layout. A conflict copy is understandable and lossless. Rejected as unjustified complexity.

### Alternative 3: Explicit file export and import only

Portable, but it needs a manual step on every device and offers no conflict detection. It can
still be added later over the same item contract.

### Alternative 4: Infer environment from data (run modes, provider configuration)

This is what the session payload effectively did. It cannot distinguish a production copy from
production, so it was rejected in favour of declared classification plus data-root-bound identity.

## Consequences

### Positive

- Saved layouts survive host outages and follow the operator between browsers and machines.
- Concurrent edits are detected and both versions are kept. Retries never apply twice.
- A copied installation is distinguishable and cannot receive a bound client's workspace silently.

### Negative

- Copy detection by data-root path only works one way:
  - **Moves re-identify.** A data root moved to a new path, re-mounted, or resolved through a
    relative path from another working directory is re-identified, and bound browsers ask the
    operator to rebind once.
  - **Same-path copies are not detected.** A volume, image or snapshot copied to the *same* path
    (common in containers), or a backup restored on another machine at the same path, keeps the
    original identity.

  The client's guard against a same-path copy is the declared classification: a copy that declares
  a different classification is treated as a different host. A copy that declares the same
  classification is not detected. An explicit administrator re-identification step, or a
  machine/volume marker, remains future work.
- The browser keeps at most 40 layouts. Layouts the host holds beyond that stay hidden until
  local space frees up.
- Host items this build cannot read are skipped and are not fetched again until they change.
- Browsers without the Web Locks API fall back to change-id idempotency for concurrent tabs:
  - a double send is answered `already-applied`;
  - a folded edit under a reused id is refused, then re-sent as a new change.
- Layouts themselves are still stored per browser, not per operator. Another operator signing in on
  a shared browser sees the earlier operator's local layouts, exactly as before this change. They are
  no longer sent to the other operator's host workspace.

### Neutral

- The WPF desktop does not consume these endpoints yet.

## Compliance

### Code Contracts

```csharp
public interface IInstallationIdentityProvider { Task<HostIdentityDto> GetAsync(CancellationToken ct = default); }
public interface IPersonalWorkspaceStore
{
    Task<PersonalWorkspaceSnapshotDto> ListAsync(string operatorKey, long since, CancellationToken ct = default);
    Task<PersonalWorkspaceChangeResultDto> ApplyAsync(string operatorKey, string itemId, PersonalWorkspaceChangeRequest request, CancellationToken ct = default);
}
```

### Runtime Verification

- `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~WorkstationEndpointsTests&(FullyQualifiedName~InstallationIdentity|FullyQualifiedName~PersonalWorkspace|FullyQualifiedName~LocalFirst)"`
- `npx vitest run src/lib/workspace-sync.test.ts src/screens/strategy-builder-drafts.test.tsx src/components/meridian/host-unreachable-gate.test.tsx src/components/meridian/layout-switcher.test.tsx` (from `src/Meridian.Ui/dashboard`)

## Remaining work

- The WPF desktop should exchange its workspace templates through the same item contract, as a new
  kind. It should also show host identity and classification in its connection banner.
- Offline research working sets now have dataset identity, completeness and a browser surface
  (**Data › Storage** and the Strategy Builder **Data basis**). See
  [storage design §2b](../architecture/storage-design.md#2b-research-working-sets-for-offline-research-implemented).
  Still open: desktop selection, and sealing corporate actions, dividends and Security Master
  records alongside the market data.
- Governed offline drafts of consequential operations need revalidation on reconnect (separate ADR;
  never automatic replay). Strategy drafts (Decision 6) are research authoring only.
- The browser workstation cannot be opened or reloaded while its host is down, because the host
  serves it. A cached application shell needs its own decision on version skew and sign-in.
- Backtest settings are not part of a strategy draft, and the desktop app does not exchange drafts.
- Execution, approval and other consequential surfaces should refuse to run against an
  `unclassified` installation, or one with a `clonedFromInstallationId`, without an explicit
  administrator acknowledgment (a Level 3 decision).

## References

- [ADR-019: Production Support Matrix and Typed Deployment Posture](019-production-support-matrix-and-deployment-posture.md)
- [ADR-020: Local Lifecycle Control Plane](020-lifecycle-control-plane.md)

---

*Last Updated: 2026-12-23*
