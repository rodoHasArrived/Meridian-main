# Roadmap Source Map

Choose evidence by the claim being made. Record the inspected revision and checked date; generated
views, historical reports, and earlier PR reviews may describe a different snapshot.

## Evidence by Claim

| Claim | Primary evidence | Limit |
| --- | --- | --- |
| Recorded roadmap status or rank | `docs/roadmap/data/*.yml` | Status is planning/acceptance metadata, not proof of every current runtime path. |
| Rendered roadmap summary | `docs/roadmap/generated/ROADMAP_SUMMARY.md` and `roadmap-register.md` | Derived views; update registry inputs and regenerate rather than editing the view. |
| Product purpose, invariants, and scope | `docs/product/meridian-design-document.md` and current scope/decision records | Direction and normative requirements do not prove implementation. |
| Current implementation and reachable workflow | Source contracts, registrations, callers, persistence/read-model consumers at the inspected commit | A type or endpoint existing does not prove complete financial behavior. |
| Tested behavior | Relevant tests plus exact run results and configuration | Static test inspection, passing runs, skipped tests, and hosted checks are different evidence. |
| PR/issue state or overlap | Current GitHub metadata, head/base, changed paths, and review/check state | A remembered status or merged PR is insufficient evidence of current readiness. |
| Release/operational support | Identified release and scoped acceptance evidence | Synthetic verification does not establish live-provider or production certification. |

Use `docs/status/README.md` for migration routing and status/evidence boundaries. Read only the
relevant source, tests, and owner docs after routing; do not bulk-load historical status reports.

## Typical Tasks

### Refresh the active roadmap

- Preserve completed work history and existing registry schemas.
- Reconcile conflicts between recorded status and current evidence explicitly; name the evidence
  needed to resolve a discrepancy rather than silently rewriting acceptance.
- Check relevant open PRs for duplication and distinguish proposed, in-flight, merged, and verified
  work. When access is unavailable, report the snapshot and leave current status unverified.
- Update target-state wording only when the charter or explicit user direction supports it.

### Create a time-boxed roadmap

- Start from the registry and current user goal; select a coherent outcome within the horizon.
- Put prerequisites ahead of dependent features and name the completion condition of each slice.
- Separate development verification from live activation/release gates and preserve existing controls.
- Give each slice a synthetic acceptance scenario, independent expected outcome, and relevant proof
  command. Report effort ranges and dependencies as estimates, not delivery commitments.

### Suggest opportunities

- Explain the user problem, frequency, financial/operational severity, alternatives, and architecture fit.
- Include data/provider dependencies, switching and maintenance costs, and the smallest useful experiment.
- Label scoring judgments and demand assumptions. Avoid recommendations that duplicate current work
  or have no credible implementation path.

### State the end product

- Describe Meridian's current charter in terms of connected investment and financial-operations
  workflows rather than treating an older trading-only or fund-only framing as the whole product.
- Explain how research, strategy, orders, portfolio records, ledger, reconciliation, and reporting
  connect while preserving their distinct evidence and authority boundaries.
- Distinguish supported workflows, targeted expansion, and optional capabilities.

## Completion Language

Use complete, partial, planned, optional, blocked, and unverified carefully in human summaries while
preserving registry schema values. Tie each material claim to its evidence and scope. A useful next
wave has user value, a dependency order, and an observable completion condition.
