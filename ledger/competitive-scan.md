# Competitive scan ledger

Maintained by the scheduled "market anal" competitive-scan task. This file is the task's memory: product profiles by segment, recorded market moves, roadmap implications (competitive-scan-NNN), and a run log. Keep under ~400 lines. Evidence status vocabulary: GA (vendor) / beta / preview / announced / independent report / search-only (unverified) / release (public repo).

## Segment rotation

| Segment | Last successful scan | Notes |
|---|---|---|
| Fund operations & portfolio/investment accounting (small funds, family offices) | 2026-12-07 | First run |
| Quantitative research & backtesting | never | candidate next |
| Order/execution management (OMS/EMS) | never | |
| Market-data infrastructure & reconciliation | never | |
| Portfolio analytics, risk & performance attribution | never | |
| Self-hosted / open-source investor tooling | never | partially covered 2026-12-07 (Ghostfolio, Beancount/Fava, Portfolio Performance) |

## Product profiles

### Fund operations & portfolio accounting (checked 2026-12-07)

| Product | Positioning / target users | Deployment | Pricing | Relevant capabilities | Source |
|---|---|---|---|---|---|
| FundCount (site brands "FundCount by Multifonds"; relationship unexplained publicly) | One-GL accounting+investments+reporting; family offices, admins, hedge/PE/VC | undisclosed | per-firm, undisclosed | partnership accounting, waterfalls, side pockets, NAV by class/series, custodian-feed recon, Plaid cash recon, AI Document Intelligence | https://fundcount.com |
| Allvue Systems | PE/VC/private credit/CLO managers, admins; claims 500+ clients | undisclosed | undisclosed | fund/investment/corporate accounting, investor portal, Andi Insights, Document IQ, agentic workflows w/ human approval | https://www.allvuesystems.com |
| Addepar | wealth managers, RIAs, family offices (~1,400 firms, press) | SaaS | undisclosed | aggregation, performance reporting, private-markets look-through, ADX data exchange; not a fund book of record | https://www.addepar.com |
| LemonEdge | GPs, admins, family offices; event-driven multi-ledger engine | undisclosed | undisclosed | waterfalls, allocation paths, white-label portal, API ingestion | https://www.lemonedge.com |
| Arch (arch.co → arch.com) | LP-side allocators, family offices, CPAs; claims $600B+, 700+ customers | SaaS | undisclosed | GP-portal/inbox document collection, extraction w/ layered checks, capital-call controls, K-1s | https://arch.com |
| Masttro | family-office wealth platform | SaaS | undisclosed | aggregation, entity/ownership, performance; read-only MCP server (2026-11-16) | https://pulse2.com/masttro-launches-mcp-server-and-developer-portal-for-family-office-ai-connectivity/ |
| Juniper Square | GP fund operating system + fund-admin service (2,300+ GPs) | SaaS | undisclosed | Headless GPX via MCP (beta), Admin Oversight Agent: 150+ checks citing source documents | https://www.junipersquare.com/news/ai-powered-fund-admin-oversight-agent |
| Carta Fund Administration | VC/PE fund admin | SaaS | undisclosed | agentic cash recon + SOI tagging (Jan 2026, search-only), FoF agentic extraction (Mar 2026, search-only) | carta.com (403 to automated fetch) |
| Ghostfolio | individual investors; OSS AGPL-3.0 | self-host Docker or hosted Premium | Premium price unverified | REST import/export JSON, ROAI performance, experimental MCP server w/ OAuth 2.1 | https://github.com/ghostfolio/ghostfolio/releases |
| Beancount + Fava | plain-text double-entry ledger + web UI | self-host | free OSS | Python importers, booking methods; Fava 1.31 import dialog, fiscal intervals, localhost-only default | https://github.com/beancount/fava/blob/main/CHANGES |
| Portfolio Performance | individual investors; Java desktop OSS | local desktop | free OSS | TTWROR vs IRR documented, many broker PDF/CSV importers, experimental MCP (0.89.0) | https://github.com/portfolio-performance/portfolio/releases |

Standard: ILPA updated Reporting Template + new Performance Template (released 2025): go-forward for funds starting on/after 2026-01-01; Performance Template data capture from Q1 2026, first delivery Q1 2027; Portfolio Company Template due Jan 2027. https://ilpa.org/industry-guidance/templates-standards-model-documents/updated-ilpa-templates-hub

## Recorded moves

| Date | Product | Move | Evidence | Source |
|---|---|---|---|---|
| 2026-01 | Carta | agentic cash reconciliation + SOI tagging | search-only | carta.com |
| 2026-03-03 | Addepar | Addison native AI launched | vendor GA via press (search-only) | ThinkAdvisor |
| 2026-03 | Carta | Fund-of-Funds agentic capital-call/PCAP extraction | search-only | Business Wire 20260324 |
| 2026-05-05/11 | Allvue + RSM | agentic capital-call operating model (validate commitments → draft notices → GP approval → post JEs); distributions on roadmap | announced; source dates inconsistent | https://www.rsmus.com/newsroom/2026/rsm-and-allvue-launch-industry-first-agentic-ai-operating-model |
| 2026-05-22 | Addepar | data operations agent (preview), capital activity dashboards, pacing | preview / added | https://www.wealthmanagement.com/advisor-support-platforms/addepar-unveils-ai-agents-data-tools-at-addeconf26 |
| 2026-06-02 | Juniper Square | Headless GPX over MCP | limited beta | https://www.junipersquare.com/news/headless-gpx |
| 2026-07-28 | Juniper Square | Admin Oversight Agent, 150+ checks w/ cited source docs (footing, cross-report mismatch, quarter carry-forward) | vendor GA | https://www.junipersquare.com/news/ai-powered-fund-admin-oversight-agent |
| 2026-07-29 | LemonEdge | $21M Series A (Blackstone Innovations, BNY) | independent report | https://irei.com/news/lemonedge-announces-21m-series-a-funding-round-led-by-blackstone-innovations-investments-and-joined-by-bny-to-modernize-private-markets-infrastructure/ |
| 2026-07-29 | Arch | Series B backers disclosed, $539B on platform | independent report | FinTech Global |
| 2026-10 | Portfolio Performance | experimental MCP endpoint (0.89.0) | release | GitHub releases |
| 2026-11-10 | Fava | 1.31 (import dialog, fiscal intervals, localhost-only default) | release | Fava CHANGES |
| 2026-11-16 | Masttro | read-only MCP server + developer portal, opt-in, revocable | vendor GA | Pulse2 |
| 2026-11/12 | Ghostfolio | MCP OAuth 2.1 (3.99–3.103), plural API rename | experimental release | GitHub releases |

## Roadmap implications

| ID | Recommendation | Evidence | Roadmap item | First raised | Last reviewed | Status | PR / commit | Demonstrated effect | Remaining |
|---|---|---|---|---|---|---|---|---|---|
| competitive-scan-001 | Ship investor + fund-LP since-inception performance (paid-in, DPI, RVPI, TVPI, net IRR) from Meridian's own capital-account subledger and certified closing capital, missing residual ≠ zero | ILPA Performance Template (capture Q1 2026, delivery Q1 2027); Addepar capital activity dashboards; FundCount/LemonEdge partnership accounting | W10-PERF-001 (Slice 2 partnership increment + partial Slice 4 browser) | 2026-12-07 | 2026-12-07 | implemented on main (verified merged 2026-12-07) | PR #3979, merge d2e28fdd | workbench endpoint + browser column/section; 8 calculator tests | WPF parity, gross vs net, period (QTD/YTD) figures, pack section (Slice 3), ILPA template export |
| competitive-scan-002 | Read-only, opt-in MCP access to fund/capital-account read models (performance, capital accounts, break queue) | Masttro MCP (GA), Juniper Headless GPX (beta), Ghostfolio/PP experimental MCP | existing src/Meridian.Mcp; no specific row identified | 2026-12-07 | 2026-12-07 | proposed (Next) | — | — | confirm entitlement model; read-only first |
| competitive-scan-003 | Pre-release fund-statement oversight checks with cited evidence (footing, cross-report agreement, quarter-over-quarter carry-forward of closing→opening capital) | Juniper Square Admin Oversight Agent (GA 2026-07-28) | W12-FINRPT-001 / reconciliation casework | 2026-12-07 | 2026-12-07 | proposed (Next) | — | — | reuse rollforward verdict + Number Passports; deterministic rules, no AI dependency |
| competitive-scan-004 | ILPA Performance Template / Capital Call & Distribution Template export from certified packs | ILPA templates hub | W12-FINRPT-001, W10-PERF-001 | 2026-12-07 | 2026-12-07 | proposed (Later; after 001 gross/net + period figures) | — | — | needs gross figures, fee/expense breakdown, subscription-line effects; no conformance claim without review |
| competitive-scan-005 | Capital-call / statement document extraction into governed journal drafts | Allvue Document IQ, FundCount AI DI, Carta FoF, Arch | document capture lanes (W9-INGEST-*) | 2026-12-07 | 2026-12-07 | experiment | — | — | human approval stays mandatory; not autonomous posting |
| competitive-scan-006 | Deliberately avoid: autonomous agentic posting, LP portal self-service breadth, enterprise CRM/fundraising | all vendors keep human approval; Meridian PlannedCapabilities already excludes broad LP portal | — | 2026-12-07 | 2026-12-07 | exclude | — | — | — |

## Run log

- 2026-12-07 (ISO 2026-W50) | main 7dad0993 | Segment: fund operations & portfolio accounting | Window: 2026-01..2026-12 | Products: FundCount, Allvue, Addepar, LemonEdge, Arch, Masttro, Juniper Square, Carta FA, Ghostfolio, Beancount/Fava, Portfolio Performance | Developments: MCP as 2026 integration surface (Masttro GA read-only, Juniper beta, OSS experimental); agentic capital calls with human approval (Allvue+RSM announced); cited-evidence oversight checks (Juniper GA); ILPA Performance Template capture from Q1 2026 | Selected: 001 | Implemented: PrivateCapitalPerformanceCalculator + DTOs, workbench endpoint wiring, certified cutoff on resolver, browser column + fund section, blueprint update | Validation: 14 targeted .NET tests pass (8 new calculator), 371 related pass/23 skipped, 26 vitest pass, format+regen clean; full CI not run locally | PR: https://github.com/rodoHasArrived/Meridian-main/pull/3979 (merged 2026-12-07T17:21Z as d2e28fdd; CI follow-up: file-size ratchet fix 607a7f6b; unrelated main failures noted: /data/assurance screenshot copy check, Sha256Digest allocation test) | Deferred: 002–005 | Blockers: Carta/Business Wire pages 403; vendor help centers gated; OSS release years inferred.
