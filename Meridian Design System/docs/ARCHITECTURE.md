# Meridian Design System architecture

The package is a portable source tree, a declared public API, and a reproducible
browser distribution. Its reference screens demonstrate design contracts with
synthetic state. Meridian's browser and WPF workstations have separate production
implementations and share backend contracts and services.

Use [Contributing](../CONTRIBUTING.md) for the edit/build sequence and
[Getting started](GETTING_STARTED.md) for consumption. This guide describes the
ownership boundaries that those workflows preserve.

## Sources of truth and generated views

| Concern | Owning input | Derived output or consumer |
| --- | --- | --- |
| Declared package version/channel | `release.json`; `package.json` must agree | Marked identity blocks in `README.md`, `docs/METRICS.md`, and `index.html` |
| Public component, card, and template membership | Reviewed `_ds_manifest.json` from the design source/export process | Bundle entry imports, published gallery and census |
| Component behavior and contract | `components/` implementation, `.d.ts`, and `.prompt.md` | Browser bundle, type checks, source regressions and specimens |
| Public family assignment and maturity | `api/<family>.js` and the maturity register in `scripts/generate_families.py` | `api/families.json` and marked `api/README.md` tables |
| Token values and registered card metadata | Supported token stylesheets, existing card markers, and manifest theme scopes | `scripts/sync_manifest_metadata.py` updates those fields in the manifest |
| Source-marker card catalog | `@dsCard` markers | `guidelines/CARD_INDEX.md` |
| Retained template entry points and adoption eligibility | `api/template-eligibility.json` | Eligibility checks and the marked adoption view in Metrics |
| Shared template bootstrap | `templates/_scaffold/ds-base.js` and `support.js` | Byte-identical copies in individual template folders |
| Compiled distribution | Manifest imports, source, lockfile, release identity and pinned host assets | `_ds_bundle.js`, `_preview_runtime.js`, `_preview_jsx.js`, and `release-build.json` |
| Compatibility evidence | Reviewed source decisions and executed reports bound to their source | `api/project-compatibility.json`, source/browser validation records |

Public membership is deliberately distinct from source discovery. Retained
legacy modules do not become public exports simply because they are on disk.
`api/retired-exports.json` identifies retired exports and their supported
replacements. The package build preserves the manifest's public contract;
the metadata synchronizer refreshes existing card records and token declarations,
but does not register new component, card-path, or template entries.

Counts are generated from the manifest and family records. Release identity is
generated from `release.json`. Do not hand-edit the marked blocks or copy their
counts into another maintained table. A declared channel describes its release;
it does not certify subsequent source changes or application integration.

## Compilation and consumption

[`scripts/build_package.mjs`](../scripts/build_package.mjs) imports each declared
public name from its source and compiles it into
`window.MeridianDesignSystem_205d17`. It checks duplicate public names, retains
the declared API, records source hashes, and verifies pinned template-host
runtime bytes. `npm run build:check` reproduces the generated output and rejects
byte drift rather than updating it.

The component bundle requires the consumer's React global. It does not embed a
second React runtime. The separate `_preview_runtime.js` supplies React/ReactDOM
for standalone examples, while `_preview_jsx.js` is the pinned in-browser JSX
compiler used by readable specimen source. `.dc.html` templates additionally
depend on the Design Component host; plain HTML, a specimen, and a host-backed
template are different execution paths.

`styles.css` imports the complete token/font/reset/theme/print closure. Components
use inline styles and injected scoped CSS based on those tokens. Preserve the
stylesheet import order and the local font assets. Package theming and density
are documented in [Token reference](../guidelines/TOKEN_REFERENCE.md).

The family barrels expose lazy views through `MeridianAPI`; they are not separate
bundles, independently versioned packages, or backend authorities. `legacy`
views the current flat namespace and does not restore removed exports. See
[API families](../api/README.md) for membership and stability.

The old `compile_bundle_extensions.py` checks a historical extension plan. It
does not rebuild the current distribution. The actual refresh sequence and the
distinct responsibilities of each synchronizer are in
[Contributing](../CONTRIBUTING.md#build-and-refresh-generated-views).

## Component responsibilities

| Layer | Files | Responsibility |
| --- | --- | --- |
| L0 | `tokens/`, reached through `styles.css` | Visual roles, typography, spacing, theme, density, print and font loading |
| L1 | `components/core/` | Controls, layout, formatting, identity and context carriers |
| L2 | `components/data/`, `components/charts/` | Tabular and analytical presentation |
| L3 | `components/accounting/`, `trading/`, `operations/`, `decision/` | Domain presentation, evidence, state and proposed-action composition |
| L4 | `components/shell/` | Workstation chrome and screen composition |
| L5 | `templates/` | Archetypes and domain examples using the published namespace and shared fixture helpers |

This is a responsibility map, not proof that the current imports form a strict
downward-only graph. For example, `data/MetricCard.jsx` consumes
`operations/ValueEnvelope`, `data/SelectionCompare.jsx` consumes
`charts/ComparisonPlate`, and accounting components reuse operations data
conditions. Inspect those actual dependencies before moving or extracting a
component; preserve shared semantics rather than duplicating them to match a
folder label.

Shared logic lives beside its owning components. Public carrier objects such as
`Money`, `TableHooks`, and `FormHooks` expose supported operations, while a helper's
presence in source does not make it part of the published namespace.

## Component anatomy and contracts

A component has an implementation, a public declaration, a usage guide, and a
specimen. Compound modules may export multiple names. Exact-extension helper
companions such as `localDate.js.d.ts` coexist with `LocalDate.d.ts` on
case-insensitive filesystems.

Use the declaration and implementation together when checking props, callback
shapes, state transitions, and accessibility behavior. Specimens demonstrate
those contracts; tests verify a stated set of cases. Neither filename conventions
nor an example screenshot establish full correctness.

The package governance checks enforce component companions, public/retired
export declarations, token usage, ARIA references, template structure, and
generated-file presence. Keep visual roles semantic, use redundant state labels,
and retain explicit missing, partial, stale, unavailable, and failed conditions.
Follow the [conformance rules](../guidelines/CONFORMANCE.md) and
[extension guidance](../guidelines/EXTENDING.md) for the detailed laws.

## Meridian application integration

The production browser is under `src/Meridian.Ui/dashboard/` in the repository.
Its `src/design-system/` contains native TypeScript components and mappings;
`scripts/sync-design-system-assets.mjs` projects canonical brand/icon assets,
font licenses, and font CSS. It converts package TTF fonts to WOFF2 and validates
their provenance. It does not copy the package runtime or load a second React.

The dashboard's `design-system:check`, `check:design-system`, component tests,
and browser smoke commands cover different integration concerns. Use its
[README](../../src/Meridian.Ui/dashboard/README.md) and
[engineering guide](../../docs/engineering/README.md) for current application
commands. A package test passing does not establish a dashboard interaction pass.

The active WPF workstation uses its native resource dictionaries and controls
under `src/Meridian.Wpf/`. Shared visual names or tokens do not prove behavioral
parity. Windows tests and operator journeys remain separate evidence.

In both applications, financial state, permissions, persistence, and command
authority belong to the owning shared/backend services. Package action guards,
books fixtures, local stores, and instruction examples illustrate interface
contracts; they do not authorize or certify orders, journal postings, approvals,
or real provider operations.

## Validation and evidence boundaries

| Check | What it establishes |
| --- | --- |
| Metadata, inventory, families and identity checks | Generated views agree with their owning inputs |
| `npm run build:check` | Current source/tool inputs reproduce the checked-in runtime assets |
| `python3 scripts/validate_release.py` | Governance, inventory, family, identity, catalog, scaffold and historical compile-plan checks pass |
| Contrast and token parity scripts | Checked role pairs and the declared package/workstation token comparison satisfy their assertions |
| Public type and source regression suites | Declared API types and the executed source cases satisfy their contracts |
| Full-library/browser journeys | Named specimens/templates and the recorded interactions, layouts and accessibility assertions pass in the executed environment |
| `python3 scripts/project_compatibility.py` | Reviewed inventory and supplied executed evidence are complete and current under that validator's rules |
| Export verification | Curated files, dependency closure and recorded build hashes form a valid package artifact |

The release validator does not run the build, contrast/parity scripts, Python
unit tests, or browser journeys. Compatibility validation does not invent review
records or rerun missing evidence. Report stale or unavailable evidence as such;
do not rewrite reviewed hashes merely to clear a check.

Use [tests](../tests/README.md) and [the export handoff](EXPORT_4_3_0.md) for
reproduction. Preserve historical QA dates and deferred browser/assistive-technology
journeys. New verification belongs to the revision actually exercised.
