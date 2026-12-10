# Meridian Design System architecture

The package is a portable source tree, a declared public API, and a reproducible
browser distribution. Its reference screens demonstrate design contracts with
synthetic state. Meridian's browser and WPF workstations have separate production
implementations and share backend contracts and services.

Use [Contributing](../CONTRIBUTING.md) for the edit/build sequence and
[Getting started](GETTING_STARTED.md) for consumption. This guide describes the
ownership boundaries that those workflows preserve.

[Overview](#architecture-at-a-glance) ·
[Source ownership](#sources-of-truth-and-generated-views) ·
[Build and runtime](#compilation-and-consumption) ·
[Component responsibilities](#component-responsibilities) ·
[Application integration](#meridian-application-integration) ·
[Verification](#validation-and-evidence-boundaries)

## Architecture at a glance

| Design choice | Purpose | Owning surface |
| --- | --- | --- |
| Explicit public membership | Keep a reviewed API even when retained source contains additional exports | `_ds_manifest.json` and `api/` |
| Reproducible browser distribution | Bind bundle bytes and build evidence to their source and tool inputs | `scripts/build_package.mjs` and `release-build.json` |
| Shared presentation contracts | Keep money, source conditions, context and interaction semantics consistent across compositions | `components/`, `tokens/` and `guidelines/` |
| Native application implementations | Give browser and desktop operators application-owned controls, routing and behavior | `src/Meridian.Ui/dashboard/` and `src/Meridian.Wpf/` |
| Shared service authority | Keep financial state, persistence and permissions in their owning services | Meridian API, shared read models and backend services |

The diagrams below show selected build and runtime relationships. Their arrows
describe an owning operation or a required asset; the tables and source links
provide the detail needed to check each relationship.

## Sources of truth and generated views

| Concern | Owning input | Derived output or consumer |
| --- | --- | --- |
| Declared package version/channel | `release.json`; `package.json` must agree | Marked identity blocks in `README.md`, `docs/METRICS.md`, and `index.html` |
| Public component, card, and template membership | Reviewed `_ds_manifest.json` from the design source/export process | Bundle entry imports, published gallery and census |
| Component behavior and contract | `components/` implementation, `.d.ts`, and `.prompt.md` | Browser bundle, type checks, source regressions and specimens |
| Public family assignment and maturity | `api/<family>.js` and the maturity register in `scripts/generate_families.py` | `api/families.json` and marked `api/README.md` tables |
| Component lifecycle and native projections | [Component contracts](../api/component-contracts.json), reviewed platform source and retired identities | [Component registry](../api/README.md#find-a-canonical-component) and [governance guide](COMPONENT_GOVERNANCE.md) |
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

### From source to distribution

The build joins reviewed public membership, implementation source and locked
tool inputs. Generated documentation has its own renderers; producing the bundle
does not replace those documentation steps.

```mermaid
flowchart TB
    accTitle: Package sources, build outputs and generated documentation
    accDescr: Reviewed public membership, source modules and locked tool inputs feed the package builder. The builder emits the component bundle, standalone preview assets and a build receipt. Manifest and release inputs also feed separate renderers for generated documentation.
    MANIFEST["Reviewed public manifest"]
    SOURCE["Component source modules"]
    TOOLS["Release and locked tool inputs"]
    BUILD["build_package.mjs"]
    BUNDLE["Component bundle"]
    PREVIEW["Preview runtime and JSX compiler"]
    RECEIPT["Build hashes and requirements"]
    RENDER["Documentation renderers"]
    VIEWS["Identity and inventory views"]
    MANIFEST -->|declares imports| BUILD
    SOURCE -->|compiles| BUILD
    TOOLS -->|pins build inputs| BUILD
    BUILD -->|emits| BUNDLE
    BUILD -->|emits| PREVIEW
    BUILD -->|records| RECEIPT
    MANIFEST -->|supplies membership| RENDER
    TOOLS -->|supplies release identity| RENDER
    RENDER -->|refresh| VIEWS
```

The component bundle is `_ds_bundle.js`; the preview assets are
`_preview_runtime.js` and `_preview_jsx.js`; the receipt is `release-build.json`.
The [builder](../scripts/build_package.mjs), [identity renderer](../scripts/release_identity.py),
and [inventory renderer](../scripts/generate_inventory.py) define these operations.
The ownership table above identifies other generated views and their inputs.

[`scripts/build_package.mjs`](../scripts/build_package.mjs) imports each declared
public name from its source and compiles it into
`window.MeridianDesignSystem_205d17`. It checks duplicate public names, retains
the declared API, records source hashes, and verifies pinned template-host
runtime bytes. `npm run build:check` reproduces the generated output and rejects
byte drift rather than updating it.

### Preview and template runtime paths

These two included entry points illustrate the runtime boundary. Arrows show
required assets, not script execution order. The [setup guide](GETTING_STARTED.md)
and each entry's script tags specify the loading order.

```mermaid
flowchart TB
    accTitle: Runtime dependencies of the smoke page and a Design Component template
    accDescr: The smoke page and Blank Workstation template share the component bundle and stylesheet closure. The smoke page loads the standalone preview React and JSX assets. The template uses the Design Component host with its pinned React runtime and the shared template scaffold.
    PREVIEW["Preview React and JSX assets"]
    BUNDLE["Component bundle"]
    STYLES["Stylesheet and font closure"]
    HOST["Design Component host and React"]
    SCAFFOLD["Template scaffold and fixtures"]
    SMOKE["Smoke page"]
    TEMPLATE["Blank Workstation template"]
    PREVIEW -->|supplies runtime| SMOKE
    BUNDLE -->|supplies components| SMOKE
    STYLES -->|styles| SMOKE
    BUNDLE -->|supplies components| TEMPLATE
    STYLES -->|styles| TEMPLATE
    HOST -->|interprets template| TEMPLATE
    SCAFFOLD -->|bootstraps| TEMPLATE
```

The [smoke page](../tests/smoke.html) loads the preview files directly.
[Blank Workstation](../templates/blank-workstation/BlankWorkstation.dc.html)
loads the pinned host React/ReactDOM files, bundle and `support.js`; its
[shared scaffold](../templates/_scaffold/ds-base.js) loads the stylesheet and
fixture helpers. Other consumers supply the dependencies their entry point
declares. These paths demonstrate synthetic package behavior.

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
