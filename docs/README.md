# Meridian Documentation

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

This is the canonical front door for Meridian documentation. Start from an audience or task below,
then follow the named source of truth. Folder names alone do not establish current status: roadmap,
source, and generated content remain registry-owned.

## Read Capability Claims in Two Layers

Meridian distinguishes current source evidence from broader delivery status:

1. **Implemented and bounded** means source, tests or a retained workflow establish a specific
   behavior. It does not prove every provider, installation, operator, or financial environment.
2. **Roadmap, acceptance and production-readiness** are separate records. A roadmap row may be
   implemented but not accepted, and an accepted capability may still be outside the supported
   release envelope.

Use the [latest documentation review](engineering/documentation-review-2026-12-23.md) for the
evidence-based assessment of this documentation batch. Provider claims use
`synthetic-verified`, `live-untested`, `live-verified`, and `unsupported` as defined in
[Provider evidence labels](ai/solo-developer-workflow.md#provider-evidence-labels).

## Current Project Snapshot

For current delivery and acceptance status, use the
[generated roadmap summary](roadmap/generated/ROADMAP_SUMMARY.md) and
[roadmap register](roadmap/generated/roadmap-register.md). The
[program-state registry](roadmap/data/program-state.yml) owns the program snapshot.

Development status (what is built and verified on synthetic data) and release posture are separate
questions. For production-release blockers and required evidence, use the
[Implementation and Readiness Tracker](product/implementation-todo-list.md); it is a production
checklist, not a gate for ordinary development. Capability acceptance and release certification have
separate evidence requirements; this front door does not duplicate their changing status.

## Start By Audience

| Audience | Start here | Use when |
| --- | --- | --- |
| Developers and agents | [Engineering](engineering/README.md) and [Solo-developer workflow](ai/solo-developer-workflow.md) | Build, test, architecture, module ownership, source docs, WPF/browser workstation rules, validation lanes, and risk-based verification tiers. |
| Stakeholders | [Product](product/README.md) | Product narrative, capability status, roadmap interpretation, and evidence-backed investment-operations framing. |
| Operators | [Operators](operators/README.md) | Provider setup, workstation launch, runbooks, deployment, troubleshooting, and support artifacts. |
| First-time contributors | [Start](start/README.md) | Fast local orientation, setup, launch, and first safe validation commands. |
| API and configuration readers | [Reference](reference/README.md) | API contracts, configuration, schemas, provider matrices, and stable lookup tables. |
| AI assistants | [AI](ai/README.md) | Agent workflow contracts, repo navigation, Codex/Claude/Copilot guidance, prompts, skills, and inventory checks. |
| Domain modelers | [Domain Dictionary](domain/README.md) | Business nouns, relationships, rules, examples, and expansion notes for AI-assisted development. |
| Architects and reviewers | [Architecture](architecture/README.md) | MDIF, system boundaries, architectural decisions, runtime design, and rationale. |

## Canonical Sources

| Topic | Canonical source |
| --- | --- |
| Repository entrypoint | [../README.md](../README.md) |
| Documentation ownership and migration rules | [Documentation Ownership Contract](documentation-ownership.md) |
| Current documentation folder inventory | [Documentation Inventory](documentation-inventory.md) |
| Dated documentation findings and next review targets | [December 23 configuration review](engineering/documentation-review-2026-12-23.md); earlier reviews are listed in the [Documentation Inventory](documentation-inventory.md) |
| Current development status | [Program State](roadmap/data/program-state.yml) and [Roadmap Summary](roadmap/generated/ROADMAP_SUMMARY.md) |
| Release posture and production-readiness checklist | [Implementation and Readiness Tracker](product/implementation-todo-list.md) |
| Development verification tiers and completion vocabulary | [Solo-developer workflow](ai/solo-developer-workflow.md) |
| What each check, review and acceptance step establishes | [Validation and Evidence Map](testing/validation-evidence-map.md) |
| Trace a strategy result to its evidence | [Run investigation](operators/strategy-run-evidence.md) and [ledger source selection](architecture/ledger-architecture.md#which-journal-answers-the-question) |
| Task-oriented entry points (demo, providers, prices, backtests, account sync, execution evidence, marks, reconciliation, recovery) | [Common Workflows](start/common-workflows.md) |
| Handler-enforced permissions and refusal outcomes for reconciliation, posting and provider acquisition | [High-Consequence API Contracts](reference/high-consequence-api-contracts.md) |
| Current product direction | [Product](product/README.md) and [Roadmap Registry](roadmap/README.md) |
| Stakeholder design charter (active) | [Meridian Design Document](product/meridian-design-document.md) |
| Roadmap registry | [Roadmap Registry](roadmap/README.md) and `docs/roadmap/data/*.yml` |
| Source module registry | [Source Documentation Mesh](source/README.md) and `docs/source/data/*.yml` |
| Architecture and module boundaries | [Engineering](engineering/README.md), [Project Structure](architecture/project-structure.md), and [Module Map](architecture/module-map.md) |
| Domain dictionary | [Domain](domain/README.md) and [Meridian Domain Model](architecture/meridian-domain-model.md) |
| Build, test, and run commands | [Engineering](engineering/README.md), [Start](start/README.md), and [HELP](HELP.md) |
| Where each setting is read from, and which ones the config file cannot set | [Environment Variables](reference/environment-variables.md#where-a-setting-is-read-from) and [host-bound sections](reference/appsettings-schema.md#host-bound-sections); `check-config-reference-coverage.py` fails when source reads a variable or section these pages do not name |
| Host command-line flags | [CLI Reference](reference/cli-reference.md); `check-cli-flag-docs.py` keeps documented flags declared in source |
| HTTP API routes | [API Reference](reference/api-reference.md); `check-api-reference-routes.py` stops a merge from silently dropping documented routes; `check-doc-route-citations.py` fails when a canonical guide cites a route that is no longer mapped, or names a method that path does not map |
| Ledger schema, migrations and database-enforced journal integrity | [Ledger Journal Store](reference/ledger-journal-store.md) and the generated [PostgreSQL schema catalog](generated/database/schema-catalog.md) |
| Reconciliation break severity, case SLA and tolerance profiles | [Reconciliation Break Taxonomy](reference/reconciliation-break-taxonomy.md) |
| Route permissions, roles, scope filters and rate limits for reconciliation, ledger posting and close, and provider acquisition | [Reconciliation](reference/reconciliation-api-authorization.md), [ledger posting and close](reference/ledger-posting-close-api-authorization.md) and [provider acquisition](reference/provider-acquisition-api-authorization.md) route tables, generated from source; `render-route-authorization-reference.py --check` fails when one drifts |
| Data-source capabilities, evidence and connection setup | [Provider lookup](reference/README.md#provider-lookup-rule) and [Provider Credential Operations](operators/provider-credentials.md) |
| Generated documentation policy | [Generated Documentation](generated/README.md) |
| Backup, restore, recovery drills and which of them have actually been exercised | [Failover and Recovery](operators/failover-and-recovery.md); findings in the [December 13 recovery and validation review](engineering/documentation-review-2026-12-13-recovery-validation.md) |
| Current and proposed architectural decisions | [ADR index](adr/README.md); `check-adr-index-status.py` fails when a row disagrees with its record's status |
| AI workflow policy | [Provider-Agnostic AI Development Contract](ai/assistant-workflow-contract.md) |

## Documentation Model

| Class | Folders | Rule |
| --- | --- | --- |
| Primary audience lanes | `start/`, `product/`, `engineering/`, `operators/`, `reference/` | Begin here for portable, current guidance. |
| Canonical knowledge systems | `architecture/`, `domain/`, `ai/`, `roadmap/`, `source/`, `generated/` | Follow their registry, generation, and ownership rules. |
| Supporting lanes | `adr/`, `development/`, `diagrams/`, `docfx/`, `examples/`, `integrations/`, `prompts/`, `screenshots/`, `security/`, `status/`, `testing/` | Keep discoverable from a canonical index; do not duplicate higher-level truth. |
| Transitional compatibility lanes | `plans/` | Retain only while active tools, tests, or links require the paths; do not add new durable guidance here. The former `operations/` lane was retired on 2026-12-14. |
| Historical material | Git history ([pinned `archive/` snapshot](https://github.com/rodoHasArrived/Meridian-main/tree/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive)) | The repository no longer carries an `archive/` folder; recover superseded material with `git show 9c0c9de4:archive/<path>`. Historical ADRs still cited by source live in `adr/historical/`. |

See the [Documentation Inventory](documentation-inventory.md) for the folder-by-folder map. Removed lanes such as `developer/`, `providers/`, `api/`, `design/`, `ui/`, `evaluations/`,
`audits/`, and `operations/` must not be recreated; use their canonical owner or a commit-pinned
history link.

## Generated And Registry-Owned Content

Do not hand-edit generated docs or registry views. Update the source registry or generator, then rerun the narrow generation lane:

```bash
python build/scripts/docs/validate-roadmap-registry.py --summary
python build/scripts/docs/render-roadmap-docs.py --summary
python build/scripts/docs/validate-source-readmes.py --summary
python build/scripts/docs/validate-doc-hashes.py --summary
```

## Retired Material Policy

The repository no longer keeps an `archive/` folder. Delete superseded material only with explicit approval (git history retains it; recover with `git show <commit>:<path>`), or keep it in place with a status note and a replacement link. Do not create a new `archive/` folder. Historical ADRs still cited by source live in `adr/historical/`.

## Migration Status

- The 2026-09-11 archive cleanup (`982eea2d`) removed every `archive/docs/` bucket except
  `summaries/`, and removed `archive/code/`. Active docs that linked into the removed buckets now
  point at GitHub permalinks pinned to the last commit that still carried them (`8a420730`). Use
  that material for context and extraction work only, not as canonical guidance; recover a file
  locally with `git show 8a420730:<path>`.
- The 2026-11-25 cleanup removed the remaining `archive/` folder. The eleven historical ADRs still
  named by `ImplementsAdr` attributes moved to `docs/adr/historical/`; every other former archive
  link now points at a GitHub permalink pinned to `9c0c9de4`, the last commit that carried it.
- The former operations compatibility lane (docs/operations) was retired on 2026-12-14; the legacy-path
  table in [Operators](operators/README.md) maps its old paths. The [Plans and Blueprints Register](engineering/blueprints/README.md) locates active
  plans and preserves links to historical plans.
- `docs/status/` is a supporting automation-owned lane, not a hand-authored roadmap source. Use
  `docs/product/` for stakeholder interpretation and `docs/roadmap/data/*.yml` for durable status.
- The [last archive index](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/README.md) is a pinned
  snapshot of the former `archive/docs/` buckets. Only the still-cited ADRs remain in the tree, under
  [adr/historical](adr/historical/README.md).
- High-traffic retired material should keep a short redirect stub at the old path until all active links move to the replacement.

## Documentation Acceptance Criteria

- Committed docs use repository-relative paths and commands that work from the repository root.
- Active docs do not claim source-of-truth ownership when a registry or generator owns the truth.
- Every active folder has a clear `README.md`.
- High-traffic retired paths link to their canonical replacement or to a commit-pinned historical
  reference; do not create an in-repository archive index.
- Root `README.md`, `AGENTS.md`, `CLAUDE.md`, and AI indexes route to this documentation model.
