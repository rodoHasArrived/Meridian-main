# Documentation review — 2026-12-08

**Status:** dated review; selected corrections verified against source within the stated scope
**Owner:** core-team
**Reviewed:** 2026-12-08

This record reviews documentation at `origin/main` `34a51890` (PR #4064). It is not a roadmap and
changes no delivery status; the [roadmap registry](../roadmap/README.md) stays authoritative. The
root README had just been rebuilt (#4061, #4064), so this pass concentrated on the documents behind
it.

## Assessment

The documentation system is extensive and well governed: audience lanes, registries, generated
views with freshness checks, and consistent "implemented is not accepted" language. Its weaknesses
were drift in hand-written reference and architecture pages and gaps where nothing checks prose
against source:

- Architecture diagrams had dependency arrows that contradicted the project files.
- One documented CLI command (`--recommend-providers`) has no implementation, and appeared in the
  root README.
- Some financial documentation described superseded or narrower behavior than the code enforces.
- About a dozen active pages still instructed contributors to move retired material into
  `archive/docs/`, which was removed on 2026-11-25.
- No document listed the host's full command-line surface, and no check tied documented flags to
  source.

Method: five read-only passes (setup and configuration, providers, architecture, accounting, testing
and CI), each run by an AI agent. They are not independent human review. Every finding acted on
below was re-checked against the named source file before editing.

## Corrections made

| Area | Correction | Source checked |
| --- | --- | --- |
| CLI | `--recommend-providers` removed from README, HELP and Common Workflows examples; documented as parsed but unhandled. Default market-data source corrected to `Synthetic` | `CliArguments.cs` (no consumer of `RecommendProviders`), `AppConfig.cs` |
| Demo security posture | Start guide now states that the demo sets `MDC_AUTH_MODE=optional` and `MDC_ANONYMOUS_ROLE=Admin` when unset, binds to loopback, and exits 3 when not seeded | `DemoWorkspaceCli.cs` |
| Environment | `MDC_SYNTHETIC_MODE` maps to `Synthetic:Enabled`; `MDC_AUTH_MODE` values and defaults; `MERIDIAN_DEMO` added | `ConfigEnvironmentOverride.cs`, `AuthenticationMode.cs`, `DemoWorkspaceLayout.cs` |
| Architecture | Layer graph re-derived from `ProjectReference` items (UI arrows reversed, `Meridian.Ui` is a folder, WPF and Application edges completed); module-map arrows from Application to Execution, Reporting and UI removed; nonexistent `BoundedChannelPolicy` replaced with `EventPipelinePolicy` presets; seventh export profile (`runmat`); ProviderSdk namespace count 29 | `src/*/*.csproj`, `EventPipelinePolicy.cs`, `ExportProfile.cs` |
| Providers | Capability matrix covers 24 adapter folders including `Ecb` and `NewYorkFed`; StockSharp hook described as resolving a type absent from this repository; Polygon streaming has no depth; adapter paths and NYSE client corrected; five search providers added; validation matrix no longer routes to an archived board or a missing table; order-terms refusal (#4032) added to Alpaca and IB runbooks | `ProviderCapabilityDescriptorCatalog.cs`, `HostedBrokerageGatewayServiceCollectionExtensions.cs`, `PolygonMarketDataClient.cs`, `BrokerOrderTerms.cs` |
| Accounting | Tax-lot relief rounds to 2 decimals regardless of currency (added as a known gap); `MultiCurrencyJournalProjector` marked superseded; the synthetic automated fill-posting grant documented as the one exception to human-origin posting; journal validation rules completed; period reopen documented; stale bond-exposure gap removed (fixed in #4022) | `LedgerTaxLotReliefProjector.cs`, `LedgerCurrencyRounding.cs`, `MultiCurrencyJournalProjector.cs`, `AccountingPostingCommandValidator.cs`, `JournalValidation.fs`, `LockedAccountingPeriodBook.cs` |
| CI and testing | Golden Path WPF job runs only on manual dispatch; `verify-workflows` prerequisites; CodeQL no longer runs on `main` pushes (#4051); gated-test skips, CodeQL `build-mode: none` and the Golden Path WPF trigger added to the [validation and evidence map](../testing/validation-evidence-map.md) from #4065; `buildctl gated-tests` surfaced in Engineering | `golden-path-validation.yml`, `prerequisites.py`, `codeql.yml` |
| Retired-material policy | Removed instructions to move files into `archive/docs/` from 12 active pages | `docs/README.md#retired-material-policy` |
| Links | Broken internal links in `docs/` reduced from 30 to 2 | `repair-links.py` |

## Tooling changes

- `build/scripts/docs/check-cli-flag-docs.py` (new, with tests) fails when a documented `Meridian`
  invocation uses a flag no C# source file declares. It runs in the `quick`, `core` and `full`
  docs-automation profiles. It checks flag names only, not behavior.
- `repair-links.py` now percent-decodes link targets, so links into `Meridian%20Design%20System/`
  resolve instead of being reported broken.

## Not changed — follow-up candidates

Ranked by financial and operational consequence:

1. **Tax-lot relief rounding (code).** Non-2-decimal currencies get 2-decimal proceeds and cost
   basis. Needs a methodology decision and Level 2 review; now listed in
   [financial numerical contracts](financial-numerical-contracts.md#known-gaps).
2. **`--recommend-providers` and `--help` text (code).** Either implement the command or remove it
   from `HelpCommand`; also add `workstation` to the `--mode` line and the missing help topics. See
   [CLI Reference known gaps](../reference/cli-reference.md#known-help-text-gaps). Open PR #4043
   regenerates `--help providers` and is the natural place to coordinate.
3. **Demo governance wording.** The demo console says governance stores are "in-memory" while the
   docs say `MERIDIAN_USE_INMEMORY_GOVERNANCE` selects file-backed stores. Confirm which stores each
   path uses before changing either.
4. **Ledger journal store reference.** `ledger-journal-store.md` lists only early migrations; it
   omits the idempotency indexes (`V_ledger_013`) and the immutability and database-level balance
   triggers (`V_ledger_030`).
5. **Report-pack artifact list** in `ledger-architecture.md` omits cash-flow, partners' capital,
   GL detail and P&L-by-strategy files and the conditional evidence files.
6. **Reconciliation break severity** rules are missing from the break taxonomy reference.
7. **Statement tolerance profiles (#4001)** are documented only in the API reference, not in the
   reconciliation operator procedures.
8. **`src/Meridian.ProviderSdk/README.md`** still says thirty files; it is under source-hash review
   and is being edited by open PRs #4050 and #4057, so it was left alone here.
9. **Lifecycle metadata.** `validate-docs-structure.py` reports 630 lifecycle warnings across 242
   documents; add metadata when a document is next touched rather than in one churn-heavy pass.

## Overlaps with other work

#4065 merged while this review was in progress. Its validation and evidence map became the single
home for "what a check establishes"; this review's draft table was folded into it rather than kept
as a second copy. Its `check-guide-references.py` (two guides, options from `--help` text) and the
new `check-cli-flag-docs.py` (all docs, flags declared in source) are complementary; neither
detects a flag that is declared but unhandled.

### Open pull requests

`docs/reference/provider-capability-matrix.md` is also edited by #4043 and #4044, and
`docs/HELP.md` by #4043. The edits here touch different lines, but adjacent table rows may need a
trivial merge.
