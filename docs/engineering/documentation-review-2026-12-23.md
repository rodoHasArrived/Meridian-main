---
title: Repository-wide documentation review
status: active
owner: core-team
reviewed: 2026-12-23
audience: maintainers and contributors
---

# Repository-Wide Documentation Review — 2026-12-23

**Baseline:** origin/main commit `a17875b6b` (merge of #4625).

This review follows the [2026-12-21 review](documentation-review-2026-12-21.md). Roughly 80 pull
requests merged in between. It asked two questions: did those changes leave guides behind, and can
an operator configure the host from the documentation alone?

## Assessment

Navigation, paths, routes and command-line flags are in good order, and automated checks keep them
that way. New features mostly arrived with their own guides. The weak area was **configuration**, which
no check compared with source, and **architecture prose** that names types.

## Material Corrections

| Finding | Evidence | Correction |
| --- | --- | --- |
| About 60 environment variables that `src/` reads were missing from the reference. They include ledger chart enforcement, period row locking, the lending posting book and tenant-required writes | String literals in `src/`, chiefly `StorageFeatureRegistration.cs` | All are documented with source-checked defaults |
| `Ledger:DailyReconciliation` was documented as working. The shipped host never loads it, so configured accounts are not compared | Runtime probe, below | Marked as not loaded, with an alternative |
| The ledger architecture described a direct projection-to-ledger bridge as the production path. It was removed | `PostingCalculationConnectionTests.RetiredDirectPostingPaths_AreAbsentFromProduction` | Describes the scratch-ledger draft path and names the retired one |
| Regulation T margin was documented under the key `RegTMargin`, which nothing reads | `RegTMarginOptions.SectionKey` | `Execution:Margin:RegT` |
| Economic studies were said to be enabled by a configuration key. The shipped host reads the environment only | `CompositionConfiguration`, `UiServer.cs` | States the environment variable |
| The settings page said the JSON schema validates configuration. The host does not load it, and it flags valid sections | No runtime reference to the file | Explains what an editor warning means |
| The MCP description listed tools that run backfills and change subscriptions. None exist | `src/Meridian.Mcp/Tools/` | Lists the real groups and what is not available |
| The runbook said provider comparisons do not supply input times. They have since #4518 | `SourceAgreementInputs` | Documents **Inspect** |
| The provider template told contributors to call registration methods that do not exist | `ProviderCapabilityDescriptorCatalog` | Points to the descriptor catalog |
| Two "latest review" pointers in the documentation front door disagreed | `docs/README.md` | One pointer |

### Runtime probe

A temporary console project, not committed, composed the services in the way `UiServer` does and set
four host sections through the environment. ASP.NET configuration saw every value. The options did not:

| Option | Set to | Value in use | Loaded |
| --- | --- | --- | --- |
| `Ledger:DailyReconciliation:UtcHour` | 5 | 23 (default) | No |
| `Workstation:QuoteStream:CoalesceIntervalMs` | 999 | 250 (default) | No |
| `Reconciliation:ThreeWay:FillFeeTolerance` | 0.77 | 0.77 | Yes |
| `DataQuery:MaxRows` | 77 | 77 | Yes |

The probe used an in-memory development profile. It shows what composition binds; it did not run a
reconciliation.

## New Material

- [Where a setting is read from](../reference/environment-variables.md#where-a-setting-is-read-from),
  with a diagram, and [host-bound sections](../reference/appsettings-schema.md#host-bound-sections).
- [Settings the shipped host ignores](../reference/appsettings-schema.md#settings-the-shipped-host-ignores).
- Three workflows in [Common Workflows](../start/common-workflows.md): provider disagreements,
  candidate discovery and possible losses on current holdings.
- `build/scripts/docs/check-config-reference-coverage.py`, which fails when a variable or section in
  source is missing from the references. It runs in every documentation automation profile, and its
  tests run in the script-test lane. It compares names, not meanings.

## Product Gaps Found

These need a code decision. This review changed documentation only.

**Follow-up change:** the host now loads both sections in item 1, and the unused option in item 2
is removed. The cash-dividend gate in item 1 is unchanged and needs owner review. Items 3 and 4 remain.

1. `Ledger:DailyReconciliation` and `Workstation:QuoteStream` are not bound by the shipped host, and
   `SinglePrincipalAttestation:EnableCashDividends` cannot be set from its config file.
2. `MERIDIAN_SECURITY_MASTER_RESOLVE_INACTIVE` sets an option that nothing reads.
3. `config/appsettings.schema.json` rejects sections the host supports.
4. A comment in `src/Meridian/HostConfigurationLayering.cs` still names `RegTMargin`.

## Remaining Documentation Work

1. Redraw the MCP, configuration and symbol-search diagrams. Their descriptions are corrected, but the
   images still show earlier designs.
2. Split the bank statement sections out of the statement reconciliation guide once the open
   reconciliation pull requests land.
3. Add source-checked examples for the ledger and trading F# kernels to the F# integration guide.
4. Recheck `docs/development/refactor-map.md` and `docs/architecture/deterministic-canonicalization.md`,
   which still name types that have since been removed or renamed.
5. Resolve lifecycle metadata warnings in the specialist lanes.

## Independent Review Items

- **Level 2, financial operations:** the accounting controls table, the ledger bridge description and
  the statement that daily account comparison does not run.
- **Level 2, trading:** the defaults listed for order limits, the instrument identity check, paper
  pricing and margin rates.
