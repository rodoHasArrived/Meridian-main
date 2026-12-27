# Investigating a retained strategy result

A portfolio analyst can start in **Strategy**, search by run ID, strategy, dataset or status, filter by mode and choose **Investigate result**. Start from **Compare runs and review promotions** to work on an ordered pair. Select the baseline first, then the candidate. Comparison and differences stay visible together. The comparison return link reloads both from the services.

**Portfolio → Attribution** owns the investigation. Select a contribution to see matching positions and fills. The length of the bar encodes the magnitude of retained total P&L relative to the largest absolute contribution. Losses extend left and gains right. The signed numeric columns carry the same information. Inspect a fill to see its order and account references. A closed instrument can have fills without a current position. Matching a symbol within the run does not establish a unique security across venues or accounts.

Use **Equity & drawdown** to examine dated snapshots, **Cash flows** to inspect the projection, and **Review evidence** for checklist and reconciliation exceptions. The run ledger is a simulation artifact. Its journal rows do not establish a fill-level match or prove a posting in the fund's books. Use **Return to investigation** to recover the symbol, fill and section.

## Workflow findings

The baseline is revision `86a1689f20`. Counts below describe the necessary interactions in the source paths with the starting result visible. They exclude scrolling and authentication.

| Operator task | Baseline | Implemented behavior or remaining boundary |
| --- | --- | --- |
| Find an older experiment | Strategy bootstrap exposed six runs | Search the latest 500 permitted history rows. Direct links read the requested run independently of list membership. |
| Investigate a visible Strategy run | Navigate to Portfolio, choose Attribution, locate/select the run, load drill-ins | One result action. One aggregate read replaces four independent evidence requests. Review is loaded on demand. |
| Explain a loss | The summary singled out one contributor and five recent fills | Order losses first, select a symbol, inspect any matching fill. All supported values come from retained results. |
| Compare variants | Each of Compare and Diff discarded the other result | Both views survive. The ordered pair travels through result and ledger navigation. |
| Investigate an accounting exception | Manual return and reselection | The ledger carries the run and a return context. A new run clears the old symbol and fill. |
| Prepare a paper deployment | The approval linked to a closed Trading panel | The linked decision opens read-only, matched against authorized promotion history. An absent or ambiguous decision remains unresolved. |
| Evaluate a proposed allocation | Trading's `buildOrderPreview` estimates position impact from symbol, size and a reference price | A strategy-wide feasibility decision still needs account, marked holdings, financing, limits and a server-owned scenario. No trade proposal is inferred from historical fills. |
| Monitor execution | Trading exposes paper sessions, strategy lifecycle controls and broker recovery | A retained promotion is distinct from an active session. A future monitoring link needs an authoritative run-to-session mapping. No lifecycle command runs on navigation. |

The existing Strategy and Portfolio destinations already own experiment selection and financial evidence. An additional opportunity workspace would duplicate their selectors before a stable opportunity identity exists. Links alone could not expose the complete attribution and fill sets. The first release extends those destinations, keeps the existing approval controls and retains the current strategy service's measured Sharpe methodology.

## WPF consistency audit

Static source review only. WPF files are unchanged.

| WPF workflow | Shared behavior and remaining gap |
| --- | --- |
| `StrategyRunBrowserViewModel.ApplyNavigationContextAsync` | Restores primary and comparison IDs and supports automatic comparison. Search and mode persist through the workspace service. Web restores the same order with URL parameters and also loads position and parameter differences. WPF's comparison uses `GetRunComparisonDtosAsync`. Check compatibility warnings when adopting the web comparison service. |
| `StrategyRunDetailViewModel.LoadRunDataForRunIdAsync` | Handles absent, loading, unavailable and failed results and links to portfolio, ledger, cash flow and risk. Returning to the browser uses the page name alone. Pass the ordered pair on return to preserve research context. |
| `StrategyRunPortfolioViewModel.LoadFromParameterAsync` | Uses a run ID and `StrategyRunWorkspaceService.GetPortfolioAsync` to read the detail snapshot. It already highlights missing security mappings and unverified marks. The next desktop extension should consume the scoped aggregate for symbol attribution and fills and keep the selected fill in navigation state. |
| `StrategyRunLedgerViewModel` | Links to detail, portfolio, cash flow and Security Master using retained identifiers. Prefer a security ID when available. Preserve run and fill context separately from the trial-balance selection. |
| Financial presentation | WPF uses local-time and culture-based currency formatting on several summary fields. The web investigation labels UTC and leaves run currency unverified. The cash projection defaults to USD. A common reporting currency needs retained evidence before either client can assert a denomination. |

## Validation setup

Use the .NET 10 SDK and dashboard dependencies. The endpoint test writes synthetic runs to temporary operational history and opens a fresh repository. Ordinary test execution uses ASP.NET TestServer. To drive Chromium, set `MERIDIAN_INVESTIGATION_TEST_SIGNAL` to an unused temporary file path and run `dotnet test tests/Meridian.Tests --filter FullyQualifiedName~RunInvestigation_ReloadsScopedEvidence`. The test publishes a loopback-only URL in the file. Remove the file after validation to release the host.

In the dashboard directory, set `MERIDIAN_API_BASE_URL` to that URL and `MERIDIAN_DEV_MODE=backend-connected`. Run `npm run dev -- --port 5182 --strictPort` and then `python scripts/check-run-investigation.py` with Python Playwright and Chromium available. Set `CHROMIUM` to override the executable. The script supplies shell identity, first-run and demo-mode flags. Kestrel forwards API requests to the test server, which enforces the test operator’s read permissions and company scope. It records screenshots and HTTP status evidence in `MERIDIAN_BROWSER_EVIDENCE`, defaulting to `/tmp/meridian-run-evidence`. Never aim this test at a live deployment.

## Browser verification

Chromium exercised the production dashboard after integration with main at 00877ab171. A loopback Kestrel bridge forwarded requests to the workstation endpoint graph with seeded history. The analyst opened the ninth result by keyboard, selected SPY and a fill, tried an unmatched order search, opened the simulated ledger and recovered the selection and filter. The trial balance and journal each returned HTTP 200. The equity curve survived reload. The review packet loaded on request. The comparison table displayed the retained Sharpe ratio of 1.20, and returning to the ordered pair reloaded comparison and differences.

The same session checked an unknown fill, a run without metrics, missing and foreign run IDs, browser back and forward, an approved paper decision and a mismatched promotion link. Both missing and foreign run reads returned HTTP 404. The host supplies only the relevant services, so unrelated shell requests such as feature capabilities may report unavailable. This exercise does not certify production market data, order routing, live permissions or desktop runtime behavior.
