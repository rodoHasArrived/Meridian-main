# Meridian Design System documentation

[Meridian](../../README.md) / [Design system](../README.md) / Documentation

Start with the [package README](../README.md) for the design-system overview and
source-of-truth map. These guides describe the portable browser package. The
[native browser workstation](../../src/Meridian.Ui/dashboard/README.md),
[WPF workstation](../../src/Meridian.Wpf/README.md), and
[product design charter](../../docs/product/meridian-design-document.md) retain
their own implementation, workflow, and validation boundaries.

[Getting started](#getting-started) · [Diagrams](#architecture-and-workflows) ·
[Documentation](#documentation) · [Composition](#composition-and-behavior) ·
[Status and evidence](#project-status-and-roadmap)

## Getting started

| I want to… | Start with | Then use |
| --- | --- | --- |
| Understand the system | [Package overview](../README.md#what-is-the-meridian-design-system) | [Current surfaces](../README.md#what-works-today) and the diagrams below |
| Preview or consume components | [Getting started](GETTING_STARTED.md) | [Patterns](../guidelines/PATTERNS.md) and the component's declarations |
| Implement a native application screen | [Browser workstation](../../src/Meridian.Ui/dashboard/README.md) or [WPF](../../src/Meridian.Wpf/README.md) | The owning application's setup, service contracts, and checks |
| Make a package change | [Contributing](../CONTRIBUTING.md) | [Architecture](ARCHITECTURE.md), [scripts](../scripts/README.md), and [tests](../tests/README.md) |
| Upgrade or deliver a package | [Upgrading](UPGRADING.md) | [Build, verify, and export](EXPORT_4_3_0.md) and the retained [local patches](LOCAL_PATCHES.md) |

## Architecture and workflows

The diagrams live beside the prose and source links they explain. GitHub renders
their Mermaid source directly; the accompanying text and tables provide a reading
path when a viewer does not render diagrams. They describe ownership and flow;
current declarations and source remain authoritative for API behavior.

| Diagram | Question it answers |
| --- | --- |
| [Package composition](../README.md#how-the-workflow-connects) | How do guidelines, contracts, components, previews, and template hosts fit together? |
| [Workstation integration](../README.md#architecture) | Which assets are shared, and where do native browser, WPF, and application-service ownership begin? |
| [Source and generated artifacts](ARCHITECTURE.md#from-source-to-distribution) | Which source or tool owns each generated output? |
| [Build and runtime dependencies](ARCHITECTURE.md#preview-and-template-runtime-paths) | What does a standalone preview or hosted template need to load? |
| [Contribution workflow](../CONTRIBUTING.md) | Where should a change be made, and how does it reach validation and review? |
| [Export workflow](EXPORT_4_3_0.md#how-the-workflow-connects) | When are build outputs, validation evidence, and the final archive produced? |

## Documentation

### Use and maintain the package

| Guide | Use it for |
| --- | --- |
| [Getting started](GETTING_STARTED.md) | Choose between the standalone preview, Design Component templates, and native workstation; use current component, token, theme, and density contracts. |
| [Architecture](ARCHITECTURE.md) | Understand the source, peer/runtime, dependency, and generated-artifact boundaries. |
| [Contributing](../CONTRIBUTING.md) | Change a component, token, or template and select the relevant checks. |
| [Script reference](../scripts/README.md) | Find the maintained build, metadata, catalogue, and validation commands and their limits. |
| [Upgrading](UPGRADING.md) | Apply consumer-facing changes and distinguish current migration guidance from earlier release notes. |
| [Build, verify, and export](EXPORT_4_3_0.md) | Reproduce the distribution, validate its inventory, and record source-bound handoff evidence. The filename follows the declared release; it does not certify the current checkout. |
| [Local patches](LOCAL_PATCHES.md) | Keep monorepo fixes and their regressions when accepting a new upstream export. |
| [Test guide](../tests/README.md) | Distinguish source/governance checks, public types, synthetic browser journeys, and deferred native/assistive-technology coverage. |
| [Metrics](METRICS.md) | Read the generated release identity and current manifest census. Counts are not coverage claims. |
| [API registry](../api/README.md) | Resolve export families, maturity, template eligibility, and compatibility evidence. |
| [Component reference card](COMPONENT_API_REFERENCE.card.html) | Discover APIs in a rendered specimen; use each component's source and `.d.ts` for the current contract. |
| [Cookbook](COOKBOOK.md) | Find assembly recipes; check copied snippets against current component declarations. |
| [Performance](PERFORMANCE.md) | Understand the package's loading and style-injection model; keep recorded measurements tied to their stated scope. |

## Composition and behavior

The [guideline index](../guidelines/README.md) owns the visual and interaction
contracts, including numeric authority, time, data condition, commands, tables,
and accessibility. These supporting guides connect those rules to larger flows:

| Guide | Status and scope |
| --- | --- |
| [Workstation blueprint](WORKSTATION_BLUEPRINT.md) | Composition guidance for a work plane, context, evidence, and action regions. |
| [Coordinated components](COORDINATED_COMPONENTS.md) | State ownership and compositions introduced in 3.1; confirm current props in the component contracts. |
| [Semantic safety and accounting loop](SEMANTIC_SAFETY_4_4.md) | Package increments A/B are implemented in the referenced components and synthetic books-loop fixture; C remains proposed. The record does not claim a backend service or a 4.4 release. |
| [Suite cohesion](SUITE_COHESION_4_4.md) | Records template navigation, shared fixture identity, and preference work, with remaining items identified separately. Historical template counts and navigation labels describe that suite, not current product navigation. |
| [UX depth](UX_DEPTH_4_1.md) | Design proposal with later adoption notes; not a replacement for normative guidelines or current implementation evidence. |
| [Accounting interface 4.3](ACCOUNTING_INTERFACE_4_3.md) | Proposal/rationale for carried assurance, with 4.3 implementation notes. Current eligibility and history behavior live in the components and semantic-safety guide. |
| [Accounting interface 4.2](ACCOUNTING_INTERFACE_4_2.md) | Proposal/rationale for book scope, account destinations, and evidence/consequence composition; adoption varies by surface. |

The `4_4` filenames are increment labels. [release.json](../release.json) remains
the release authority. A browser fixture can demonstrate an interaction while
server authorization, posting, persistence, and production readiness remain
separate product concerns.

## Project status and roadmap

Use the [package status and source map](../README.md#project-status-and-roadmap)
for the declared release, current census, and evidence owners.
[release.json](../release.json) owns release identity; the
[project roadmap](../../docs/roadmap/README.md) owns product delivery status.
The composition notes above identify implemented increments and proposals within
their stated scope.

### Historical release and review evidence

Retain these records with their original dates, revisions, results, and deferrals.
A later documentation refresh does not rerun their checks or promote their scope.

| Record | What it establishes |
| --- | --- |
| [4.4.0 release notes](RELEASE_NOTES_4.4.0.md) and [QA report](QA_REPORT_4.4.0.md); previous: [4.3.0 notes](RELEASE_NOTES_4.3.0.md) and [QA report](QA_REPORT_4.3.0.md) | The declared upstream release narrative and its recorded test scope. `release.json` names the applicable QA report. |
| [4.3.0 integration/export audit](AUDIT_4_3_0.md) | The PR #3501 baseline and dated follow-up findings, source census, repairs, and integration boundaries. |
| [Contract audit](CONTRACT_AUDIT.md) | The recorded public-prop review; it does not replace current declarations or executed regressions. |
| [4.2.0 release notes](RELEASE_NOTES_4.2.0.md) and [QA report](QA_REPORT_4.2.0.md) | Earlier release behavior, repairs, and explicitly limited validation. |
| [3.5.0 release notes](RELEASE_NOTES_3.5.0.md) and [QA report](QA_REPORT_3.5.md) | Earlier strategy-formation/template and tooling work. |
| [3.3.1 release notes](RELEASE_NOTES_3.3.1.md), [3.2.0 release notes](RELEASE_NOTES_3.2.0.md), and [3.1.0 release notes](RELEASE_NOTES_3.1.0.md) | Earlier composition, operating-language, and coordinated-component changes. |
| [Changelog](../CHANGELOG.md) and [earlier history index](changelog/README.md) | Version history and explicitly unreleased work, with original release-time counts. |
| [Browser test plan](../tests/BROWSER_TEST_PLAN.md) and [4.4.0 accessibility run](../tests/A11Y_RUN_4.4.0.md) | Planned journeys versus the scope actually recorded. Current assistive-technology and browser claims require current evidence. |

For a new contribution or handoff, report the source revision, exact commands,
outcomes, and meaningful gaps. Use [the test guide](../tests/README.md) to select
the relevant proof; historical totals are not a substitute for it.
