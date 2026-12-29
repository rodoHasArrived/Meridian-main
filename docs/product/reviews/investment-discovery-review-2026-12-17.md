# Investment discovery and research origination review

**Reviewed baseline:** `origin/main` at `28e14a3400c52ff35dc8870642a7baa4f5b978d6`.
**Mode:** domain-focused exploration. The opportunities below are hypotheses, not evidence of
customer demand or a recommendation to invest. Effort is S (days), M (1–2 weeks), or L (longer).
The primary audience is investment researchers and portfolio managers; these proposals are
prioritized for research continuity rather than a direct financial-operations benefit.

## Evidence and boundaries

| Pass | Baseline evidence and consequence |
| --- | --- |
| Universe | [Security Master query contract](../../../src/Meridian.Contracts/SecurityMaster/ISecurityMasterQueryService.cs) owns identity and dated identifier resolution. [UniverseDiscovery](../../../src/Meridian.Backtesting/Engine/UniverseDiscovery.cs) enumerates locally stored symbols; this is not a historical investable universe. |
| Fundamentals | [EDGAR research datasets](../../reference/edgar-reference-data.md) retain issuer facts and filing evidence; `EdgarFundamentalSelection.Select` requires exact concept, unit and period and excludes filings on or after the research date. Filing date does not prove dissemination time. The mainline screen does not consume these facts. Open [#4414](https://github.com/rodoHasArrived/Meridian-main/pull/4414) proposes issuer-linked reported-fact screening; it is not part of this baseline. Do not equate issuer facts with share-class-adjusted ratios. |
| Quantitative | [Discovery metrics and policies](../../engineering/strategy-builder-discovery.md#metrics) declare full windows, 252-day volatility annualization, source, price basis, currency and missing-value handling. Retained bars do not prove historical knowledge time and later revisions can be read. |
| Fixed income and other assets | [Bond screening and comparisons](../../operators/bond-workflows.md#compare-quotes-and-supply-market-inputs) use contractual terms, dated ratings, selected prices and settlement conventions. Loan and option workflows have separate contracts; their cash flows, premiums and returns must not be ranked as interchangeable yields. |
| Rules, comparison and ranking | [Discovery service](../../../src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryService.cs) implements typed criteria, source-aware comparison and explicit weighted percentile contributions. Unavailable ranked values remain unranked; rankings are analytical, not advice. |
| Collections and monitoring | Saved screens retain criteria and explained membership changes; daily monitoring reports incomplete runs. Frozen populations retain selection inputs and members, independently of subscription-oriented watchlists. See [monitoring and populations](../../engineering/strategy-builder-discovery.md#monitoring-a-saved-screen). |
| Portfolio | [Portfolio context](../../engineering/strategy-builder-discovery.md#relating-candidates-to-current-holdings) uses authorized current holdings and canonical identity where resolved. Cost-basis exposures require compatible recorded currencies; historical holdings and trade authority are not inferred. |
| Quality and provider evidence | Source stability compares rather than chooses providers. One-source and missing candidates are not called stable. Actual coverage, freshness, entitlements and permitted usage depend on retained data and caller authorization, not declared adapter support. |
| Research handoff | Browser Strategy Builder discovery freezes a content-hashed population and runs readiness and backtests against it. Bond research instead retains an account-scoped comparison with its assumptions and selection context. Neither workflow authorizes orders. See [research populations](../../engineering/strategy-builder-discovery.md#research-populations) and [bond workflows](../../operators/bond-workflows.md). |
| Surfaces | Browser and shared API expose the discovery journey. WPF has other research and bond views but no equivalent discovery panel; MCP supplies security and strategy-run reads, not a discovery screen. CLI tools and strategy scans are not proof of an equivalent interactive discovery journey. |

Security Master timestamp cutoffs are eligibility predicates, not commit-consistent historical
snapshots; see [Security](../../domain/security.md). A screen at a historical date is therefore not
proof that all its current stored inputs were then knowable. Synthetic fixtures demonstrate
contracts, not live-provider coverage or redistribution rights.

## Opportunity portfolio

Each proposed first increment preserves missing information and existing authorization. “Owner”
identifies where the calculation or admission belongs; no new model should silently replace it.

| ID | User and financial question | Existing evidence; proposed first increment and owner | Data, limitations and effort |
| --- | --- | --- | --- |
| O01 | Credit analyst: which selected bonds need evidence before comparison? | Bond screen and workflow calculation blockers; present per-security evidence coverage before comparison, with explicit unresolved states. Bond workflow owns admissibility. | Canonical ID, dated terms and quote inputs; coverage alone cannot certify priceability. M. |
| O02 | Credit analyst: what quote evidence supports each peer? | Bond comparison accepts per-peer quotes; expose eligible evidence without choosing a quote. Bond market observation service owns observations. | Source, basis, settlement, observation and knowledge cutoffs; absence is not zero or an executable quote. M. |
| O03 | Credit PM: can I reopen the same candidate study? | Account-scoped retained bond comparison; retain exact inputs, membership and screen context, not a claim that the screen can be regenerated. Existing comparison store owns persistence. | Authorized account/book, selected IDs and assumptions; reference transaction visibility remains limited. S. |
| O04 | Equity analyst: which issuers reported a specified fact before a cutoff? | Retained EDGAR datasets and selection kernel; #4414 proposes a typed reported-fact term through issuer identity. EDGAR selection owns admission. | Verified retained filing coverage, CIK, taxonomy, unit, period and accession; incomplete and conflicting facts remain unknown. M; overlap, do not duplicate. |
| O05 | Value researcher: is an earnings yield comparable? | Reported EPS and as-traded close are distinct inputs; first validate issuer/share-class and split compatibility. Shared financial calculation should own the eventual ratio. | Admissible filing, share class, split history and price basis; no ratio without guards. L. |
| O06 | Growth researcher: did the same issuer metric grow? | EDGAR facts have periods and accession evidence; compare two explicitly selected annual periods. EDGAR selection owns fact admission. | Comparable unit, fiscal periods and restatement policy; zero/negative base and missing periods need explicit treatment. M. |
| O07 | Analyst: can reported margin be compared across periods? | Two reported concepts can share a period; calculate an explicitly named ratio only after same-period and unit checks. Financial calculation owner, not UI. | Concept semantics differ across filers; ambiguous or zero denominator remains unavailable. M. |
| O08 | Researcher: which candidates have common-window momentum? | Daily bars and `StrategyBuilderDiscoveryMetrics`; retain the existing full-window typed screen as the smallest useful baseline. | Named source and raw/adjusted basis; revised stored bars do not prove knowledge-time availability. S to reuse. |
| O09 | Researcher: do results depend on a vendor? | Source-stability check; bind an optional cross-check to a frozen population. Existing discovery service owns each source run. | At least two sources; one-source and incomplete observations cannot prove agreement. S to reuse. |
| O10 | Quant: is a shortlisted history suitable for replay? | Population readiness checks basis, source, gaps and window edges; use its gated backtest. Readiness service owns verdicts. | Full raw-bar window and identity; union-of-member sessions is a calendar proxy. S to reuse. |
| O11 | PM: is an issuer already concentrated? | Authorized current portfolio context joins Security Master identity; show cost-basis exposure alongside candidates. Portfolio context owns aggregation. | Scope and recorded cost-basis currency; no historical holdings, FX, capital or execution authorization. S to reuse. |
| O12 | Desktop researcher: can I follow the same discovery journey? | Shared discovery routes and WPF shell; add a desktop consumer of the same contracts, not a second store. Shared services own screening and persistence. | Windows runtime and scoped access; parity needs dedicated desktop validation. M. |
| O13 | Rates researcher: does a bond remain attractive after funding? | Bond economics and financing evidence are separate; first compare same-currency, dated funding and bond assumptions with both sources visible. Existing economics services own each input. | Historical funding terms and comparable settlement are prerequisites; no inferred financing. L. |
| O14 | Credit analyst: does an agency rating conflict affect inclusion? | Bond screen already records rating gaps; show each eligible same-agency observation and cutoff. Bond screening owns eligibility. | Publication, recording and economic timestamps; no invented cross-agency ordinal. M. |
| O15 | Researcher: which candidates newly qualify? | Saved-screen monitor and membership explanations; review changes in the inbox rather than create orders. Discovery monitor owns diff. | Same criteria and complete runs; unresolved candidates do not prove exits. S to reuse. |
| O16 | Quant: which members form a relative-value pair? | Existing pair-statistics and frozen-population seams; explicitly select members for a same-window study. Strategy scan owns statistics. | Common observations, price basis, currency and sampling; association is not a causal or trading claim. M. |
| O17 | Data steward: why is a population's coverage incomplete? | Source and readiness findings already identify gaps; aggregate them by reason with drill-down. Existing discovery/readiness services own findings. | Preserve source, basis and missingness; aggregated counts cannot imply market-wide coverage. S. |
| O18 | Multi-asset PM: which instruments have comparable contractual cash flows? | Bond, loan and fund workflows use different economics; start with separate same-currency maturity/cash-flow views and explicit assumptions. Each asset engine owns its projection. | Notional, dates, currency, optionality and valuation basis; do not rank heterogeneous yields together. L. |
| O19 | Researcher: can a screen be authored as arbitrary code? | Typed criteria already express bounded screens; keep declarative rules rather than execute user expressions. Discovery service owns validation. | Arbitrary execution and unrestricted queries are rejected; extend typed terms only with an owned calculation. S. |
| O20 | Analyst: can missing facts be treated as zero for ranking? | Existing missing-data policy and unranked state; retain unknown outcomes and show reasons. Discovery service owns evaluation. | Zero and unavailable are economically different; substitution is rejected. S. |

## Priorities and alternatives

1. **Bond evidence coverage (O01–O02).** A bare comparison failure is simpler but arrives only
   after users supply inputs. Show actual evidence and blockers, without presenting partial checks
   as a complete pricing verdict.
2. **Reported-fact criteria and filing evidence (O04).** Ticker-to-CIK guessing is simpler but
   risks selecting the wrong issuer. The already-open #4414 is the appropriate overlapping work.
3. **Research continuity (O03, O10).** Copying tickers into a scan is simpler but loses retained
   identity, assumptions and readiness; reuse the existing retained workflows.
4. **Provider stability (O09).** Picking the most favorable source is simpler and biased; compare
   explicitly and preserve unresolved coverage.
5. **Current holdings context (O11).** Excluding typed tickers is simpler but can confuse a
   reassigned ticker; identity-aware current context remains informational.
6. **WPF parity (O12).** An API-only capability is simpler but leaves the desktop journey incomplete;
   share state and verify on Windows rather than duplicate screening logic.
7. **Guarded growth and valuation (O05–O07).** Arithmetic on the latest numbers is simpler but
   unsafe across fiscal periods, restatements, share classes and splits. Defer until those inputs
   are proven.

These are engineering judgments, not validated demand. A synthetic experiment that could change
their order is a two-bond review where one peer lacks an admissible quote: the missing peer must
remain visibly unresolved while the other retains its source and settlement, and no order is made.

## Selected batch

The bond comparison journey now shows quote-input coverage for each selected security and lets
the researcher inspect and explicitly select retained peer observations. Each newly selected primary
or peer observation requires a nominal/real basis choice; changing the pricing account, book, or
economic or knowledge cutoff clears scoped selections. Missing inputs remain visible. These are input-coverage indicators, not a complete
valuation-readiness verdict: the existing server calculation remains responsible for terms,
cutoff, scope, settlement and quotation admission.

The browser regression uses two synthetic securities. A peer has an indicative EUR observation
of 97.25 per 100, dated January 5, with original settlement January 9; the comparison settlement
is January 7. The test verifies explicit selection, unchanged screening cutoffs and original
settlement, an incomplete result for a mocked rejected quote, and retained request identity. The
test mocks the financial API and does not prove that the backend priced that observation or that
the observation was historically knowable.

## Existing acceptance evidence

The [first discovery review](investment-discovery-review-2026-12-07.md#acceptance-scenarios-and-where-they-are-tested)
names tests for independent screening expectations, missing metrics, duplicate tickers, historical
date, price basis, restart, changed observations, frozen populations, restrictions, cancellation,
and screen → compare → freeze → backtest. The
[readiness review](investment-discovery-review-2026-12-13.md#acceptance-scenarios-and-where-they-are-tested)
names additional readiness-gated backtest tests. Those are source-level test references, not a claim
that they ran in this review. A filed date alone does not prove that retained historical bars were
known at the screening time.
