---
title: Repository-wide documentation review
status: active
owner: core-team
reviewed: 2026-12-17
audience: maintainers and contributors
---

# Repository-Wide Documentation Review — 2026-12-17

**Baseline:** origin/main commit `28e14a3400c52ff35dc8870642a7baa4f5b978d6`.

This review records the repository-wide documentation pass completed for the 2026-12-17 baseline.
It complements, rather than replaces, dated architecture reviews and immutable evidence packets.

## Assessment

Meridian's documentation has a strong canonical audience model and extensive evidence-labeled
coverage. The main entry points already route readers to current product, engineering, operator,
reference, architecture and source-owner documents. The 2026-12-17 implementation batch focused on
the remaining systemic risks:

- capability claims could be read as stronger than their verification evidence;
- first-time readers needed an explicit distinction among source presence, local verification,
  acceptance and production readiness;
- provider counts and runtime evidence needed to be kept as separate statements;
- the operator lane needed an explicit procedure-versus-evidence boundary;
- architecture navigation needed to state that implementation, an ADR and roadmap status are not
  interchangeable kinds of evidence;
- the documentation inventory needed to identify lifecycle drift as a maintenance concern rather
  than a source-accuracy finding.

## Priority Portfolio

| Priority | Finding | Impact | Selected action |
| --- | --- | --- | --- |
| 1 | A capability could be mistaken for live or production-certified behavior | Financial and operational misinterpretation | Added explicit status/evidence rules to the root and canonical entry pages |
| 2 | Provider counts could obscure runtime, entitlement and validation differences | Incorrect provider and integration expectations | Corrected the root summary to inventory 26 direct adapter folders and route to capability/validation matrices |
| 3 | First-time setup needed a short evidence vocabulary | Onboarding and release interpretation | Added source-present, locally verified, accepted and production-ready definitions |
| 4 | Operator procedures could appear to certify a workflow | Unsafe operational expectations | Added procedure-versus-evidence guidance to the operator lane |
| 5 | Architecture navigation mixed rationale, implementation and dated context | Ambiguous system interpretation | Updated the architecture index with authority and storage/accounting boundaries |
| 6 | Reference content could be treated as runtime proof | Misleading API, provider and configuration assumptions | Added reference interpretation rules |

## Authoritative Evidence Used

The changes were checked against:

- `README.md` and the canonical audience lanes under `docs/start/`, `docs/product/`,
  `docs/engineering/`, `docs/operators/`, `docs/reference/`, `docs/architecture/`, and
  `docs/roadmap/`;
- `docs/roadmap/data/*.yml` and generated roadmap views;
- `docs/source/data/source-modules.yml` and registered source READMEs;
- `docs/reference/provider-capability-matrix.md` and
  `docs/source/generated/adapter-readiness-matrix.md`;
- `docs/product/implementation-todo-list.md`;
- `build/scripts/docs/validate-docs-structure.py`;
- `build/scripts/docs/check-doc-path-references.py`;
- `build/scripts/docs/check-migration-doc-references.py`;
- `build/scripts/docs/validate-examples.py`;
- `build/scripts/docs/check-cli-flag-docs.py`;
- `build/scripts/docs/check-api-reference-routes.py`.

The provider count is derived from the capability matrix, which inventories 26 direct folders under
`src/Meridian.Infrastructure/Adapters/`. It is an implementation inventory, not a live-provider count.

## Documents Updated

- `README.md`: corrected the provider summary and preserved the current status distinction.
- `docs/README.md`: made the documentation front door more explicit about source, roadmap and
  evidence ownership.
- `docs/documentation-inventory.md`: refreshed the review date and recorded remaining lifecycle
  drift separately from implementation accuracy.
- `docs/start/README.md`: added a first-reading vocabulary for capability evidence.
- `docs/operators/README.md`: separated procedures from synthetic, live, acceptance and recovery evidence.
- `docs/architecture/README.md`: clarified authority boundaries across source, ADRs, storage and
  accounting.
- `docs/reference/README.md`: separated contract lookup from runtime, provider and validation proof.

## Remaining High-Priority Work

1. Resolve lifecycle metadata warnings in broad specialist lanes; classify active, historical,
   generated and immutable documents without changing dated evidence.
2. Continue command-snippet and route-citation validation across new operator and setup guides.
3. Maintain source README and provider registry hashes when source behavior changes.
4. Keep roadmap and production-readiness evidence synchronized by registry, not by hand-edited
   summaries.
5. Rehearse and record recovery, live-provider and production-certification evidence; synthetic
   passes must not be promoted without recorded scope.

## Independent Review Items

Financial and operational correctness changes require independent review for:

- accounting authority and journal integrity;
- provider and brokerage evidence labels;
- recovery claims and RTO/RPO statements;
- production-release readiness;
- any security, approval or period-lock interpretation.
