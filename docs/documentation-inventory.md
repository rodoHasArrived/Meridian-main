# Documentation Inventory

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

This inventory describes the current `docs/` tree. It is deliberately compact: use it to decide
which folder owns a document, whether the folder is canonical or supporting, and which remaining
lanes are transitional. Detailed rebuild history is preserved in the
[2026-07-19 inventory snapshot](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/summaries/documentation-inventory-2026-07-19.md).

The 2026-12-17 repository-wide review confirmed that the primary audience lanes are coherent and
canonical. The largest remaining risk is lifecycle drift across hundreds of specialist, dated and
historical documents; lifecycle warnings do not by themselves indicate inaccurate behavior. The
[dated review](engineering/documentation-review-2026-12-17.md) records the selected corrections and
next high-priority work. The [2026-12-21 review](engineering/documentation-review-2026-12-21.md)
found drift in hand-maintained maps and guides after new source projects and workflows were added. It
added a module-map coverage check so that a new `src/` project cannot go unmapped. The
[2026-12-23 review](engineering/documentation-review-2026-12-23.md) found that the configuration
references omitted settings that source reads, and added a coverage check for them.

Earlier dated reviews are records of their own baselines:
[December 8](engineering/documentation-review-2026-12-08.md),
[December 10](engineering/documentation-review-2026-12-10.md),
[December 13](engineering/documentation-review-2026-12-13.md)
([API authorization](engineering/documentation-review-2026-12-13-api-authorization.md),
[recovery and validation](engineering/documentation-review-2026-12-13-recovery-validation.md)) and
[December 14](engineering/documentation-review-2026-12-14.md)
([providers and retention](engineering/documentation-review-2026-12-14-providers-retention.md)).

## Classification Key

- `canonical`: an active source-of-truth or primary audience lane.
- `supporting`: an active specialist or automation-owned lane reached through a canonical index.
- `transitional`: a compatibility or migration lane retained because active tools, tests, or links
  still depend on it.
- `generated`: content owned by registry data or automation; edit the input or generator.
- `archived`: no in-tree archive exists since 2026-11-25. Removed material is retained by git
  history and commit-pinned links; historical ADRs still cited by source live in `docs/adr/historical/`.

## Current Folder Map

| Folder | Class | Owner / entrypoint | Current role |
| --- | --- | --- | --- |
| `docs/start/` | canonical | [Start](start/README.md) | Fast setup, launch, and first validation path. |
| `docs/product/` | canonical | [Product](product/README.md) | Product framing, supported posture, and bounded roadmap interpretation. |
| `docs/engineering/` | canonical | [Engineering](engineering/README.md) | Build, test, contribution, and source-change workflow. |
| `docs/operators/` | canonical | [Operators](operators/README.md) | Active setup, deployment, recovery, reconciliation, and support procedures. |
| `docs/reference/` | canonical | [Reference](reference/README.md) | APIs, configuration, schemas, matrices, and stable lookup material. |
| `docs/architecture/` | canonical | [Architecture](architecture/README.md) | MDIF, architecture boundaries, current system design, and design rationale. |
| `docs/domain/` | canonical | [Domain Dictionary](domain/README.md) | Durable business nouns, relationships, rules, and examples. |
| `docs/ai/` | canonical | [AI](ai/README.md) | Assistant contracts, navigation, context packs, prompts, and skills. |
| `docs/roadmap/` | canonical / generated | [Roadmap](roadmap/README.md) | Durable roadmap data in `data/*.yml` and generated views. |
| `docs/source/` | canonical / generated | [Source](source/README.md) | Module registry, source README ownership, hashes, and generated views. |
| `docs/generated/` | generated | [Generated docs](generated/README.md) | Repository-, database-, and automation-generated documentation. |
| `docs/adr/` | supporting | [ADRs](adr/README.md) | Current architecture decisions; older decisions live in the archive. |
| `docs/development/` | supporting | [Development guides](development/README.md) | Detailed implementation guides linked from Engineering. |
| `docs/diagrams/` | supporting / generated | [Diagrams](diagrams/README.md) | Maintained visual assets and generated diagram outputs. |
| `docs/docfx/` | supporting / generated | [DocFX](docfx/README.md) | API-documentation configuration and generated-site guidance. |
| `docs/examples/` | supporting | [Examples](examples/README.md) | Current templates and scaffolds. |
| `docs/integrations/` | supporting | [Integrations](integrations/README.md) | Verified interoperability and third-party integration guidance. |
| `docs/prompts/` | supporting | [Prompts](prompts/README.md) | Maintained prompt catalogs routed through the AI lane. |
| `docs/screenshots/` | supporting / generated | [Screenshots](screenshots/README.md) | Maintained visual evidence and capture manifests. |
| `docs/security/` | supporting | [Security](security/README.md) | Threat model, vulnerability posture, and compliance material. |
| `docs/status/` | supporting / generated | [Status](status/README.md) | Automation-owned reports plus compatibility artifacts still consumed by tooling. |
| `docs/testing/` | supporting | [Testing](testing/README.md) | Scenario-specific acceptance and release-gate references. |

## Current Project-State Sources

Do not infer current delivery status from folder names or dated plans. Use this order:

1. `docs/roadmap/data/program-state.yml` and `docs/roadmap/data/roadmap-items.yml`.
2. Generated roadmap views under `docs/roadmap/generated/`.
3. `docs/product/meridian-design-document.md` for the product charter.
4. `docs/product/implementation-todo-list.md` for production-readiness execution.
5. Source READMEs and `docs/source/data/source-modules.yml` for implemented module behavior.

See [Documentation](README.md#current-project-snapshot) for the current program-state snapshot.
Production readiness remains blocked until the canonical tracker and release evidence close on the
same release commit.

## Placement Rules

- Add new audience-facing material to `start`, `product`, `engineering`, `operators`, or
  `reference`.
- Add system design to `architecture`, business vocabulary to `domain`, and assistant guidance to
  `ai`.
- Do not add new durable guidance to `operations` or `plans`; first identify the canonical owner.
- File every plan or blueprint in its home folder and add a row to the
  [Plans and Blueprints Register](engineering/blueprints/README.md).
- Do not hand-edit generated roadmap, source, status, screenshot, or repository-structure outputs.
- Retire superseded material by keeping it in place with a status note and replacement link, or by
  deleting it with explicit approval and linking a commit-pinned permalink. Do not recreate `archive/`.
- Use repository-relative paths in committed documentation; machine-specific checkout paths belong
  in local instructions, not portable docs.

## Remaining Organization Work

1. Add lifecycle metadata as hand-authored documents are updated.
2. Run the structure validator and link checker after every folder move.

`docs/operations/` was retired on 2026-12-14: its maintenance guide moved to
[`development/cleanup-and-maintenance.md`](development/cleanup-and-maintenance.md), its three
redirect stubs were removed, and the [Operators](operators/README.md) legacy-path table keeps
routing old paths. No transitional lane remains.

## Historical Rebuild Evidence

- [Detailed inventory snapshot — 2026-07-19](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/summaries/documentation-inventory-2026-07-19.md)
- [Documentation consolidation inventory — 2026-05-17](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/summaries/documentation-consolidation-inventory-2026-05-17.md)
- [Documentation archive](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/README.md)
