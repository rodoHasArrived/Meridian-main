# Documentation Review: Provider Coverage and Market-Data Retention (2026-12-14)

**Status:** active (dated review record)
**Owner:** core-team
**Reviewed:** 2026-12-14

This record continues the dated documentation reviews. It was made at `origin/main` `384f8f29`
(merge of #4296). Open PR #4290 carries the route-authorization review of the same day and owns the
route-authorization generator; this review edits none of its files. Use the
[Documentation Inventory](../documentation-inventory.md) for current folder ownership.

## Summary

The review started from merges made after the previous reviews: Alpha Vantage and Finnhub intraday
acquisition (#4261, #4269), CSV and corporate-action support for declarative connectors, and
guarded market-data retention with holds and receipts (#4222, #4225, #4257). Each had updated its
own detailed page. The entry points around them had not kept up:

- **Provider Capability Matrix.** It said it covered 24 adapter folders; there are 26. The
  `Declarative` folder had no row, so a reader could not tell from the matrix that
  configuration-defined providers exist or that their corporate actions are always review-only.
  The Alpha Vantage and Finnhub rows did not say that the new intraday acquisition paths return
  bars in memory only and are not routed into backfill storage, strategies or fills.
- **Retention defaults (material).** `config/appsettings.sample.json`, and through it the generated
  [configuration reference](../generated/configuration-schema.md), described
  `Storage:RetentionDays: null` as "keep forever". In source, `null` stops only the JSONL writer, and only under the default `Research` profile (`Archival` substitutes 3,650 days and 2 TiB).
  A `RetentionEnforcement` maintenance run (scheduled, or **Apply Retention Policies** in WPF, or
  `POST /api/admin/retention/apply`) falls back to 365 days
  (`ScheduledArchiveMaintenanceService.RunRetentionEnforcementAsync`). The
  [environment-variable reference](../reference/environment-variables.md) said "no limit".
  `MaxTotalMegabytes` claimed "oldest files are removed first" without saying held and
  depended-on files are kept and still count.
- **No operator guide for retention.** Holds, the disposition preview, the dry run, receipts and
  interrupted runs were described only in Storage Design, in architecture terms. The apply route's
  "empty body runs for real" behavior was documented only in a code comment.
- **README and declarative connectors** still described declarative connectors as REST/JSON daily
  bars only.

## Changes

| Area | Change |
| --- | --- |
| Operator guide | New [Market-Data Retention](../operators/market-data-retention.md): what can delete data and which period it uses, the disposition outcomes, preview, holds, dry run, apply responses, receipts and interrupted-run recovery. Linked from the [operator index](../operators/README.md). |
| Configuration | The `RetentionDays` and `MaxTotalMegabytes` comments in the sample configuration now state the writer/maintenance split, the 365-day fallback and the capacity limits. The generated configuration reference is regenerated from them. The environment-variable rows match. |
| Reference | [Provider Capability Matrix](../reference/provider-capability-matrix.md): `Declarative` row, folder count 26, intraday boundaries for Alpha Vantage and Finnhub, and declarative corporate actions in the release-status table. |
| Entry points | Root README and [Declarative Connectors](../development/declarative-connectors.md) describe JSON or CSV responses and review-only corporate actions. |
| Automation | New `build/scripts/docs/check-provider-capability-matrix.py` with 7 tests in `tests/scripts/test_check_provider_capability_matrix.py`. It fails when a folder has no row, a row names no folder, the stated folder count is stale, or a family `ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies` excludes shows **Yes**. Run by `make verify-provider-matrix` and the `verify-docs` lane of `scripts/ci.sh`. On the baseline it reported the missing `Declarative` row and the stale count. |

## Investigation passes

| Pass | Finding | Decision |
| --- | --- | --- |
| A · Introduction | README understated declarative connectors. | Corrected. |
| D · Configuration | The retention default was described as "keep forever". | Corrected at the authoritative input; regenerated output. |
| E · Providers | Matrix missing a folder; intraday boundaries absent. | Corrected; drift check added. |
| F · Financial integrity | Deleting market data a report, backtest or investigation relies on cannot be undone. | Guide leads with the backup warning and the hold workflow. |
| J · Workflows | No operator path for retention. | New guide. |
| O · Automation | The matrix had no coverage check. | Check added and wired into the docs lane. |
| P · Publication | Examples use route templates and placeholder paths only. | No credentials, hosts or account data. |

Passes B, C, G, H, I, K, L, M and N found nothing beyond the open priorities below.

## Source evidence

- Adapter folders: `src/Meridian.Infrastructure/Adapters/` (26 directories);
  `ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies` lists `Declarative`.
- Declarative: `ProviderFactory.CreateDeclarativeBackfillProviders`,
  `ProviderServiceExtensions.Declarative.AddDeclarativeCorporateActionProviders`,
  `DeclarativeCsv`.
- Intraday: no caller of `GetIntradayBarsAsync` or `AcquireIntradayAsync` outside the adapters.
- Retention: `JsonlStorageSink` (sweep only when `RetentionDays` or `MaxTotalBytes` is set),
  `ScheduledArchiveMaintenanceService.RunRetentionEnforcementAsync` (`?? 365`),
  `MarketDataRetentionSweep.ResolveRetentionPolicyBasis`, `StorageLifecycleEndpoints`,
  `AdminEndpoints` (`AdminRetentionApplyRequest(bool DryRun = false)`),
  `MarketDataPreservationHold.Covers`.

## Review requirements

The retention guide and the corrected configuration comments describe when Meridian deletes
stored market data. They change no behavior. Request Level 2 review of the guide, the sample
configuration comments and the `scripts/ci.sh` step (a CI change, which needs human review).

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Decide whether a `RetentionEnforcement` run with no configured period should keep the 365-day fallback or refuse. Documentation now states the behavior; it does not judge it. | Product decision, then source change with tests. |
| 2 | Storage profiles change retention: `Archival` substitutes 3,650 days and 2 TiB when unset. The guide and sample comment say so; the `Profile` entry in the configuration reference does not list per-profile effects. | Small. |
| 3 | From the earlier review (#4290): generate workstation ingestion routes; record handler-level permission checks. | After #4290 merges. |
| 4 | Remove `PositionLotSelector` from the dead-code inventory after #4276 settles. | Trivial. |
| 5 | A roadmap-ID status check for front-door documents (README "What works today" cites five in-progress items by hand). | Small; deterministic against `docs/roadmap/data/roadmap-items.yml`. |
| 6 | Carried over: `MapReconciliationEndpoints`, CLI help versus dispatch, Windows recovery drill evidence, browser screenshot provenance. | As in earlier reviews. |
