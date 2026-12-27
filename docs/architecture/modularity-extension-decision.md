# Extension packaging and generation decision

**Decision** T4 · **Owners** Application composition, Workstation Shell and Security · **Reviewed** 2026-12-26

Keep explicit registration of reviewed code and the [synthetic strategy scaffold](../development/modularity-extensions.md).
Defer a new external SDK and broad source generation. Runtime loading is outside this
decision. The [product scope](meridian-vision.md#what-meridian-is-not) excludes a
marketplace for executable strategies.

## Who needs an extension today?

| Consumer | Need demonstrated by the pilot | Current path |
| --- | --- | --- |
| Workstation strategy validation | Discover an exact covered-call revision and reject missing observations. | Compiled definition providers. The review-only sample is an opt-in conformance fixture. |
| Browser and desktop reconciliation | Add a bank check with a stable identity and explicit scope. | A compiled contributor supplies a normalized check. The run service retains the result. |
| Statement import | Detect six broker or bank file formats and preserve the executed mapping. | Compiled parsers and an explicit registry. A file producer supplies data. It gets no code execution privileges. |
| Security Master and pricing | Select a calculated instrument treatment and preserve calculation evidence. | An asset module works within the admitted source and scenario. Ledger posting remains separate. |

Infrastructure already references `Meridian.ProviderSdk` and
`Meridian.Execution.Sdk`. Strategies also consumes `Meridian.Backtesting.Sdk`.
Keep those contracts with their owners. None of the four pilots identified a
third-party publisher that needs to ship executable modules independently of a
Meridian release. No customer authorization or new production profile follows
from this review.

## What would justify a separate SDK?

Reopen with a named publisher, a sponsoring host owner, a supported version
range and an operator responsible for retirement. Explain why an existing
contract, reviewed contribution or declarative mapping cannot meet the need.
Budget ongoing compatibility testing per supported host and version, release
signing, vulnerability response, provenance retention and operator support.
Obtain a separate product and security decision before enabling execution.

| Review area | Minimum acceptance evidence |
| --- | --- |
| Provenance and compatibility | A signed, versioned manifest binds identity, artifact, publisher, required host API, input schema and declared capabilities. Reject tampering and incompatible versions before activation. |
| Tenant control | Deny by default. Test missing approval, cross-tenant access, changed scope and a requested privilege beyond the signed grant. Visibility in discovery cannot approve execution. |
| Isolation and failure | Review data access, credentials, process isolation, network and filesystem access, resource limits and timeouts. Prove a failing module cannot commit, approve, publish or post outside the owning service. |
| Rollback and revocation | Disable a version, revoke a grant during work and recover after restart. Prevent future execution, retain the original audit trail and demonstrate replay or a documented migration for old records. |

## Is a source generator warranted?

The strategy exercise repeats four reviewable files per new ID. The scaffold
writes a descriptor provider, an opt-in registration, a contract fixture and a
guide. It requires no compiler integration. The other examples register a
check contributor, an instrument treatment or a parser with different rules.
The six parsers share detection tests. Only CSV and OFX need the mapped-row
stage. Generating their policy or approval logic would hide domain decisions.

Revisit if repeated implementations show the same mechanical edits and actual
drift across multiple owners. Compare a small generator with the existing
template using reviewed file counts, clean and incremental build time, changes
to diagnostic quality and version-upgrade effort. Require deterministic output,
duplicate-ID errors at the source location, negative conformance cases and a
documented removal path. Keep the explicit registry as the validation boundary.
