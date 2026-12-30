<!--
generated: true
generator: build/scripts/docs/render-roadmap-docs.py
generator_version: 3.0.0
render_contract: meridian.generated-docs.v1
schema_versions:
  - meridian.program-state@2.0.0
  - meridian.roadmap-items@2.1.0
inputs:
  - docs/roadmap/data/decision-log.yml
  - docs/roadmap/data/document-index.yml
  - docs/roadmap/data/production-readiness.yml
  - docs/roadmap/data/program-state.yml
  - docs/roadmap/data/risk-register.yml
  - docs/roadmap/data/roadmap-items.yml
  - docs/roadmap/data/stage-gates.yml
do_not_edit: true
-->

# Roadmap Summary

Snapshot date: 2026-12-28

| ID | Title | Status | Health | Priority | Owner lane |
| --- | --- | --- | --- | --- | --- |
| W1-DATA-001 | Provider trust gate and data confidence baseline | done | green | critical | Data Confidence and Validation |
| W1-DATA-ALIGN-001 | Time-series alignment execution service | in_progress | on_track | low | Data Confidence and Validation |
| W1-DATA-DEDUP-001 | Archive deduplication maintenance task | planned | yellow | low | Data Confidence and Validation |
| W1-DATA-OBS-001 | Provider historical observation integrity and source agreement | in_progress | green | high | Data Confidence and Validation |
| W1-DATA-PROVCFG-001 | Provider configuration, connection templates and quota-aware backfill | in_progress | green | medium | Data Confidence and Validation |
| W1-DATA-RETAIN-001 | Dependency-aware market-data retention and sealed research working sets | in_progress | green | medium | Data Confidence and Validation |
| W1-DATA-SYNTH-001 | Synthetic financial worlds with an independent oracle and fault-detection coverage | in_progress | green | low | Data Confidence and Validation |
| W2-PROMO-001 | Paper promotion evidence and operator acceptance | done | green | high | Execution and Fund Accounts |
| W2-TRD-001 | Paper trading cockpit reliability | done | green | critical | Execution and Fund Accounts |
| W3-CONT-001 | Research to paper continuity | done | green | high | Strategy Analytics |
| W4-RECON-001 | Portfolio ledger reconciliation readiness | done | green | high | Accounting and Ledger |
| W4-RPT-001 | Governed report pack readiness | done | green | high | Accounting and Ledger |
| W5-ACCT-001 | Accounting records and operational evidence | done | green | high | Accounting and Ledger |
| W5-MASSET-001 | Multi-asset operational coverage proof lane | done | green | high | Accounting and Ledger |
| W5X-CONNECT-001 | Custodian and broker statement connector library | done | green | high | Accounting and Ledger |
| W5X-EVIDENCE-001 | Evidence Vault productization | done | green | high | Accounting and Ledger |
| W5X-FINOPS-001 | Financial operations control center | done | green | high | Accounting and Ledger |
| W5X-FREX-001 | Shared financial record explorers | done | green | high | Workstation Shell and UX |
| W5X-OEG-001 | Operational evidence graph product surface | planned | green | high | Workstation Shell and UX |
| W5X-STMT-ONBOARD-001 | Statement reconciliation onboarding wedge | done | green | high | Accounting and Ledger |
| W6-BTSTUDIO-001 | Backtesting studio evidence loop | done | green | medium | Strategy Analytics |
| W7-LIVE-001 | Live-readiness governance | done | green | medium | Accounting and Ledger |
| W8-UX-CONSOL-001 | Browser workstation screen consolidation | in_progress | on_track | medium | Workstation Shell and UX |
| W8-UX-TRUST-001 | Workstation trust-and-figures UX program | in_progress | green | medium | Workstation Shell and UX |
| W8-WPF-PARITY-001 | WPF desktop workstation reactivation and web-UI parity | paused | on_track | high | Desktop Workstation |
| W9-TRUTH-001 | Loud fail-closed handling of simulated data and in-memory persistence | accepted | green | critical | Data Confidence and Validation |
| W9-DEMO-002 | One-command seeded demo with durable storage | done | green | critical | Workstation Shell and UX |
| W9-PAPER-003 | Paper-trading realism with limit/stop matching and costs | accepted | green | critical | Execution and Fund Accounts |
| W9-ALPACA-004 | Alpaca fill streaming into order and ledger state | accepted | green | high | Execution and Fund Accounts |
| W9-REPORT-005 | Client-grade PDF/XLSX exports and partners-capital statement | accepted | green | high | Accounting and Ledger |
| W9-NAV-006 | Unitized NAV and real fee, waterfall, and capital-call economics | accepted | green | high | Accounting and Ledger |
| W9-SAFETY-007 | Kill-switch cancel-all and fat-finger, notional, and collar rules | accepted | green | high | Execution and Fund Accounts |
| W9-GOV-008 | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit | accepted | green | high | Platform Security and Governance |
| W9-INGEST-009 | Institutional file ingestion (camt.053/BAI2) and sided reconciliation matcher | accepted | green | high | Accounting and Ledger |
| W9-ASSET-010 | Asset Accounting Event Spine and atomic lot posting | done | green | critical | Accounting and Ledger |
| W9-CORPACT-011 | Durable corporate action case processing and accounting projection | accepted | green | high | Accounting and Ledger |
| W9-REHEARSAL-012 | Declarative acceptance rehearsal runner with retained evidence bundles | in_progress | green | high | Platform Security and Governance |
| W10-ALM-001 | Bounded asset-liability analysis over posted positions and declared terms | in_progress | yellow | medium | Accounting and Ledger |
| W10-ARRANGE-001 | Template-bounded financial arrangement builder with capability assessment and amendment preview | in_progress | yellow | medium | Accounting and Ledger |
| W10-BOND-001 | Bond analytics, declared-schedule migration and contractual cash-flow projection | in_progress | green | medium | Accounting and Ledger |
| W10-CFSCEN-001 | Bounded contractual cash-flow scenarios with retained, comparable runs | in_progress | yellow | medium | Accounting and Ledger |
| W10-DEBT-001 | God-file burn-down against the file-size ratchet | planned | green | medium | Workstation Shell and UX |
| W10-MARK-001 | Fail-closed stale-mark policy and mark-age surfacing | in_progress | green | high | Accounting and Ledger |
| W10-STRESS-001 | Bounded portfolio rate and credit stress with comparable retained evidence | in_progress | yellow | high | Accounting and Ledger |
| W10-VERIFY-001 | Independent numerical verification of analytics kernels (QLNet and HiGHS) | in_progress | green | medium | Accounting and Ledger |
| W10-RECON-001 | Durable break lineage identity and run-over-run break diff | in_progress | yellow | high | Accounting and Ledger |
| W10-PROV-001 | Ledger-amount evidence subject and shared proof drawer | in_progress | green | high | Workstation Shell and UX |
| W10-RECON-002 | Break clustering and bulk-resolution activation | planned | green | high | Accounting and Ledger |
| W10-JRNL-001 | Durable recurring journal schedules and draft runner | in_progress | green | high | Accounting and Ledger |
| W10-TAX-001 | Tax character, wash-sale, and lot-relief operator surface | planned | green | high | Accounting and Ledger |
| W10-SEAM-001 | Unified close-readiness projection behind one shared contract | in_progress | green | high | Workstation Shell and UX |
| W10-RECON-003 | Unified tolerance model and what-if replay workbench | in_progress | green | medium | Accounting and Ledger |
| W10-RECON-004 | Operator-taught match rules with promotion gate | planned | green | medium | Accounting and Ledger |
| W10-PERF-001 | Portfolio and investor return measurement | in_progress | green | high | Accounting and Ledger |
| W10-CONSOL-001 | Intercompany elimination on consolidated ledger views | paused | green | medium | Accounting and Ledger |
| W10-LOT-002 | Security-identified open-lot convergence | in_progress | green | critical | Accounting and Ledger |
| W11-PASSPORT-001 | Number Passport contract across amount surfaces | planned | green | high | Workstation Shell and UX |
| W11-COVER-001 | Verified Coverage measurement and operator surface | planned | green | high | Accounting and Ledger |
| W11-STAKE-001 | Governed stakeholder verification access on delivered packages | paused | green | medium | Platform Security and Governance |
| W11-SHADOW-001 | Shadow-mode onboarding with opening-balance reconciliation | in_progress | green | medium | Data Confidence and Validation |
| W11-PACK-001 | Runtime contract-pack governance for profile-backed Security Master classes | planned | green | medium | Accounting and Ledger |
| W11-EXEC-001 | Trading and Execution bounded-context ownership | planned | green | low | Execution and Fund Accounts |
| W11-PACK-002 | Generated Security Master class plumbing from one declaration | accepted | green | medium | Accounting and Ledger |
| W12-BOOK-001 | Accounting book, basis, and FX control workbench | in_progress | green | medium | Accounting and Ledger |
| W12-CAPITAL-001 | Governed investor capital and allocation lifecycle | paused | green | medium | Accounting and Ledger |
| W12-CREDIT-001 | DirectLoan operations and evidence reconciliation | paused | green | medium | Accounting and Ledger |
| W12-ENTITY-001 | Effective entity lifecycle and audited book-control migration | accepted | green | high | Accounting and Ledger |
| W12-ENTMASTER-001 | Entity master adoption for OTC counterparties and fund-structure legal entities | in_progress | green | medium | Accounting and Ledger |
| W12-EXTGL-001 | Governed external GL posting (QuickBooks Online) | paused | yellow | medium | Accounting and Ledger |
| W12-FINRPT-001 | Ledger-backed financial statement control pack | planned | green | medium | Accounting and Ledger |
| W12-ICACCRUAL-001 | Governed intercompany loan-interest accrual from structured terms | accepted | green | high | Accounting and Ledger |
| W12-ICAGREE-001 | Intercompany accounting profiles and legacy attribution | accepted | green | high | Accounting and Ledger |
| W12-ICAMEND-001 | Intercompany amendment and renewal workflow from obligation findings | paused | green | medium | Accounting and Ledger |
| W12-ICBOUND-001 | Index floors and caps on floating intercompany loan interest | paused | green | medium | Accounting and Ledger |
| W12-ICCOMPOUND-001 | Periodic compounding of governed intercompany interest on posted accruals | accepted | green | medium | Accounting and Ledger |
| W12-ICCONFIRM-001 | Reciprocal intercompany balance confirmation, advisory | accepted | green | high | Accounting and Ledger |
| W12-ICFEE-001 | Governed fixed intercompany management fees from declared terms | accepted | green | high | Accounting and Ledger |
| W12-ICFLOAT-001 | Floating-rate intercompany loan interest from reviewed fixings | accepted | green | high | Accounting and Ledger |
| W12-ICINCOME-001 | Policy-governed intercompany revenue and expense elimination | accepted | green | medium | Accounting and Ledger |
| W12-ICPAIR-001 | Durable reviewed counterpart proposals and aged intercompany breaks | accepted | green | high | Accounting and Ledger |
| W12-ICSCHEDULE-001 | Opt-in, reviewed intercompany accrual schedules | accepted | green | medium | Accounting and Ledger |
| W12-ICSETTLE-001 | Governed intercompany settlement and netting from confirmed balances | paused | green | high | Accounting and Ledger |
| W12-INTEROP-001 | File-based financial interoperability for ledgers, holdings, statements and reference data | in_progress | green | medium | Accounting and Ledger |
| W12-RULES-001 | Governed accounting rules with retained revisions and explainable policy selection | in_progress | green | medium | Accounting and Ledger |
| W12-YEND-001 | Fiscal year-end close and opening-balance roll-forward | in_progress | green | medium | Accounting and Ledger |
| W13-CONNECT-001 | Truthful broker, bank and reference-rate connectivity | in_progress | green | medium | Execution and Fund Accounts |
| W13-INTEROP-001 | External backtest engine interop and cross-engine reconciliation (LEAN and NautilusTrader) | in_progress | green | medium | Strategy Analytics |
| W13-OMS-001 | Governed order management and broker execution workbench | in_progress | green | medium | Execution and Fund Accounts |
| W13-STRAT-001 | Governed strategy formulation and execution lifecycle | in_progress | green | medium | Strategy Analytics |
| W14-ATTEST-001 | Single-principal attestation for governed approvals in the single-operator envelope | in_progress | yellow | medium | Platform Security and Governance |
| W15-HOLDINGS-001 | One reconciled view of every account and entity with true returns | in_progress | green | critical | Accounting and Ledger |
| W15-BOOKS-001 | Monthly entity close and accountant-ready tax package | in_progress | green | high | Accounting and Ledger |
| W15-DECIDE-001 | Decision record for every meaningful position | planned | green | high | Strategy Analytics |
| W15-LIVE-001 | First bounded live strategy that reconciles to the books | planned | green | medium | Execution and Fund Accounts |
