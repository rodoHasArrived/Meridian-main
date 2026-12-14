# Contributing to the Meridian Design System

Use this guide for changes to the portable design-system package. Start with
[Getting started](docs/GETTING_STARTED.md) for consumption, [Architecture](docs/ARCHITECTURE.md)
for ownership and build boundaries, and [Extending](guidelines/EXTENDING.md) for
component patterns. In the Meridian repository, the
[solo-developer workflow](../docs/ai/solo-developer-workflow.md) determines the
change's verification tier and the normal pull-request process.

[Workflow](#how-the-workflow-connects) · [Ownership](#choose-the-owning-surface) ·
[Components](#add-or-change-a-component) · [Build](#build-and-refresh-generated-views) ·
[Verification](#validate-the-change-and-report-its-scope) · [Handoff](#release-and-consumer-handoff)

## How the workflow connects

Start by locating the behavior's owner. Package edits follow the source,
generated-output, and scoped-check sequence below; application edits use the
client's own contribution and validation workflow. Both paths finish with a
reviewable diff and an explicit account of what was checked.

```mermaid
flowchart TB
    accTitle: Design-system contribution workflow
    accDescr: Choose package or application ownership. Package edits refresh affected outputs and run scoped checks; failed checks return to editing. Application changes follow the client workflow. Both paths record evidence before a pull request.
    CHANGE["Define change"] --> OWNER{"Owning surface?"}
    OWNER -->|Portable package| EDIT["Edit source or guidance"]
    OWNER -->|Browser or WPF| CLIENT["Use client workflow"]
    EDIT --> DERIVED["Refresh generated outputs"]
    DERIVED --> CHECK{"Scoped checks pass?"}
    CHECK -->|No| EDIT
    CHECK -->|Yes| EVIDENCE["Record checks and limits"]
    CLIENT --> EVIDENCE
    EVIDENCE --> PR["Review diff and open PR"]
```

The diagram describes the contribution path, not a new verification tier.
Documentation-only edits use the documentation checks in the
[verification table](#validate-the-change-and-report-its-scope); runtime and
consumer changes use their applicable build and interaction checks. Release
assembly is a separate [handoff workflow](docs/EXPORT_4_3_0.md#how-the-workflow-connects).

## Choose the owning surface

Start with the [canonical component registry](api/README.md#find-a-canonical-component) and the [ownership and lifecycle rules](docs/COMPONENT_GOVERNANCE.md). Native mappings are reviewed in `api/component-contracts.json`. Record capability differences and migration steps there, then run `python3 scripts/generate_families.py --write`.

| Change | Edit here |
| --- | --- |
| Package components and contracts | `components/`, including `.jsx`/`.js`, `.d.ts`, `.prompt.md`, and specimens |
| Shared visual roles and package assets | `tokens/`, `styles.css`, and `assets/` |
| Public family assignment | `api/<family>.js`; generated membership is in `api/families.json` |
| Synthetic reference screens | `templates/`; shared helpers live under `templates/_scaffold/` and `templates/_strategy-executor/` |
| Design rules and contributor guidance | `guidelines/` and `docs/`; update their nearest index |
| Production browser behavior | `../src/Meridian.Ui/dashboard/`; follow its source README and native TypeScript adapters |
| Native desktop behavior | `../src/Meridian.Wpf/`; its resources and Windows validation are separate |

The component folders are `core`, `data`, `charts`, `accounting`, `trading`,
`operations`, `decision`, and `shell`. Public API families organize those files
by consumer responsibility and are a different grouping; use [the API index](api/README.md).
Current counts belong in the generated [README inventory](README.md) and
[Metrics](docs/METRICS.md), not in copied contributor tables.

## Add or change a component

1. Check the [API families](api/README.md), [patterns](guidelines/PATTERNS.md),
   and existing domain source before adding an abstraction. Prefer composing a
   supported component when it already owns the behavior.
2. Keep implementation, public declaration, and usage guide together:
   `components/<domain>/Name.jsx`, `Name.d.ts`, and `Name.prompt.md`. Compound
   exports may share an implementation; exact-extension helper companions such
   as `localDate.js.d.ts` avoid case collisions on Windows.
3. Document actual states, controlled values, callbacks, keyboard behavior,
   accessibility names, and missing-data handling. Match the implementation and
   declaration; do not assume every input emits the same callback shape.
4. Use semantic tokens and the established component anatomy. Preserve
   graphite actions, terracotta brand/scenario signal, blue focus/selection,
   and labeled data conditions. Follow [Visual foundations](guidelines/VISUAL_FOUNDATIONS.md),
   [Accessibility](guidelines/ACCESSIBILITY.md), and [Numeric authority](guidelines/NUMERIC_AUTHORITY.md).
5. Add or update a specimen with an `@dsCard` marker and meaningful behavioral
   coverage. A render-only example does not prove an interaction or a financial
   outcome.
6. For a new public export, obtain the reviewed public manifest from the design
   source/export process and assign the name to one `api/<family>.js` barrel.
   Review maturity in `scripts/generate_families.py`. The local package build
   consumes the manifest's declared API; it does not discover new exports.
   Adding a file or adding it to `bundle_extensions.json` alone does not publish it.
7. Rebuild and validate using the sequence below. Record consumer-visible
   behavior in [CHANGELOG](CHANGELOG.md); add [migration guidance](docs/UPGRADING.md)
   when a consumer needs to act.

Do not hand-edit generated runtime files, manifest records, or reviewed evidence
hashes to make a gate pass. The historical extension compile plan is a compatibility
check, not the current compiler. If a new public declaration cannot be produced
by the available design source/export tooling, report that limitation before
describing the addition as published.

## Add or change a token

Author the role in its owning stylesheet and its applicable light, dark, and
brand scopes. [Tokens](tokens/README.md) and [Token reference](guidelines/TOKEN_REFERENCE.md)
describe the closure and tiers. Keep existing token meanings stable; a visual
role change needs an explicit migration decision.

Run the metadata synchronizer before the build. It derives default and registered
theme values from the supported token stylesheets; it preserves public component,
card-path, and template membership. Inspect its diff rather than assuming every
arbitrary selector becomes public metadata. Run contrast and token-parity checks
for affected roles, then exercise affected specimens with their actual theme,
density, and state combinations.

## Add or change a template

Both archetypes and domain examples live under `templates/`. They are synthetic
design references; they do not create production routes, persistence, permission,
posting, or execution authority.

1. Use a folder per template and a PascalCase `.dc.html` entry, with the
   `@template` metadata and host/runtime dependencies described in
   [the template index](templates/README.md).
2. Keep shared helpers in their owning scaffold. Update canonical
   `templates/_scaffold/ds-base.js` or `support.js` only when the shared behavior
   changes, then run `python3 scripts/sync_template_scaffold.py --write`.
   Do not patch generated copies in individual template folders.
3. Declare the required preview, theme, density, environment, and data-state
   controls. Preserve the viewport, main landmark, heading, visible environment,
   and meaningful loading/empty/error paths required by
   [the template contract](guidelines/TEMPLATE_CONTRACT.md).
4. Classify all retained entry points in `api/template-eligibility.json`,
   including eligibility and justified exemptions. The published manifest and
   this retained-entry registry serve different purposes. Adding a folder does
   not automatically add it to the published manifest.
5. Update the template index and changelog. Use the maintained design
   source/export process for new published entries, then verify scaffold,
   eligibility, navigation/cohesion, and relevant browser journeys.

For new cards, `sync_catalog.py` generates the source-marker index;
`sync_manifest_metadata.py` refreshes metadata for **already registered** card
paths. Neither command automatically registers a new card in the public manifest.

## Build and refresh generated views

Run these commands from `Meridian Design System/`. Use the Node version required
by `package.json` and install its pinned dependencies with `npm ci`. Python
commands below use the standard library.

After the reviewed source and public declarations are ready, refresh their
derived outputs in this order:

```bash
npm ci
python3 scripts/sync_template_scaffold.py --write
python3 scripts/sync_manifest_metadata.py --write
python3 scripts/sync_catalog.py --write
python3 scripts/generate_inventory.py --write
python3 scripts/generate_families.py --write
python3 scripts/release_identity.py --write
npm run build
npm run build:check
```

The build compiles the manifest's imports, creates the offline preview runtimes,
and writes `release-build.json`. The synchronizers update only their documented
outputs. Review generated diffs alongside the source; a documentation-only change
normally needs no component or runtime regeneration.

## Validate the change and report its scope

Use the smallest check set that covers the change. These are separate checks,
not aliases for a full release certification:

| Change or claim | Relevant commands |
| --- | --- |
| Documentation only | Check changed links and examples; `git diff --check`; run affected package freshness/governance checks |
| Metadata and generated views | `python3 scripts/sync_manifest_metadata.py --check`; `python3 scripts/validate_release.py` |
| Runtime or public contracts | `npm run build:check`; `npm run test:types`; targeted regression suites in [tests](tests/README.md) |
| Token roles or visual assets | `python3 scripts/check_contrast.py`; `python3 scripts/check_token_parity.py`; affected browser specimens |
| Template structure and navigation | `python3 scripts/check_template_eligibility.py`; `python3 scripts/check_suite_cohesion.py --strict`; affected journeys |
| Python tooling | `python3 -m unittest discover -s tests -p 'test_*.py'` |
| Export integrity | `npm run test:release`; `python3 scripts/export_release.py --check` |

`validate_release.py` runs the governance, inventory, family, release-identity,
catalog, scaffold, and compatibility-plan checks. It does **not** run the Node
build, contrast/parity checks, Python test suite, or browser/assistive-technology
journeys. Suite-cohesion checking is advisory without `--strict`; an advisory
exit code alone is not evidence that its findings are resolved.

For browser work, use representative desktop and smaller-laptop viewports and
record the actual browser/OS, interaction, focus, density, theme, and data-state
coverage. The package's retained responsive matrices are evidence for their
stated scope; they do not establish a mobile product lane or native Windows
acceptance.

## Release and consumer handoff

Keep `release.json` as the declared identity and `package.json` consistent with
it. Unreleased source work remains explicitly unreleased in the changelog;
updating documentation does not declare a new stable release. Historical QA
reports keep their original date and scope.

Follow [Build, verify, and export](docs/EXPORT_4_3_0.md) for archive creation,
checksums, dependency closure, and evidence. Compatibility assembly needs real
review records and executed reports; never refresh their hashes solely to hide
staleness. Check [Local patches](docs/LOCAL_PATCHES.md) before accepting a new
design-source export.

When canonical brand/icon/font assets change, project them through the
dashboard's maintained `design-system:sync` command and review its output.
The browser uses native components and its own React runtime. Validate the
affected dashboard behavior separately, and keep native WPF verification
separate as well. Package examples and synthetic test receipts cannot establish
that either application performed a real financial action.
