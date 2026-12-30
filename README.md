# Meridian

<p align="center">
  <img src="Meridian%20Design%20System/assets/brand/meridian-lockup.svg" alt="Meridian lockup: the Datum and Field mark with the Meridian wordmark" width="520">
</p>

<p align="center">
  <strong>Decide with consequences, execute under control, prove the result.</strong><br>
  The self-hosted operating system for a principal-run investment office: holdings, books,
  decisions and trading on one evidence trail.
</p>

<p align="center">
  <a href="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/meridian-ci.yml"><img src="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/meridian-ci.yml/badge.svg?branch=main" alt="Meridian CI status on main"></a>
  <a href="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/codeql.yml"><img src="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/codeql.yml/badge.svg?branch=main" alt="CodeQL status on main"></a>
  <img src="https://img.shields.io/badge/.NET-10-29323A" alt=".NET 10">
  <img src="https://img.shields.io/badge/status-active%20development%2C%20not%20production--certified-986717" alt="Status: active development, not production-certified">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2E7655" alt="MIT license"></a>
</p>

<p align="center">
  <a href="#try-it-in-one-command">Try the demo</a> ·
  <a href="#what-works-today">What works today</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="docs/README.md">Documentation</a> ·
  <a href="#project-status-and-roadmap">Roadmap</a>
</p>

**Documentation snapshot:** 2026-12-28. Current status is registry-owned; the generated roadmap
snapshot below remains authoritative at its rendered date.

<p align="center">
  <img src="docs/screenshots/web/web-daily-control-tower.png" alt="Meridian browser workstation Today queue on the seeded demo: nine ranked items including a blocked cash variance, an incomplete promotion checklist, a stale brokerage sync and open reconciliation breaks, with an evidence drawer showing source, freshness, reconciliation and approval state for the selected item" width="900">
</p>
<p align="center"><em>The browser workstation's <strong>Today</strong> queue shows seeded investigation items and the evidence for the selected item. <a href="docs/screenshots/README.md">Synthetic screenshot catalog and capture history</a>.</em></p>

## What is Meridian?

Investment work is spread across systems that do not check each other. Prices come from data
vendors, positions from brokers and custodians, cash from banks, terms from documents, and entries
from a general ledger. Proving that a reported number is right usually means rebuilding its
history by hand.

Meridian brings research, trading and accounting into one self-hosted workspace. Follow a
retained strategy run into Portfolio, inspect its fills and compare the result with posted
activity in Accounting. Evidence varies by source and workflow. For example, a run may retain
a fill count after the individual rows are gone. Start with four questions.

- **What happened?** Which strategy or instruction produced the order, and what did the broker confirm?
- **Can it be trusted?** Is the source fresh, reconciled, and approved?
- **What still needs work?** Which breaks, approvals, or missing evidence block it?
- **What depends on it?** Which ledger entry, close, or report uses it?

### Who it is for

Meridian is built for a **principal-run investment office**: one person who owns the decisions, the
records and the result. It runs on your own machine and data. Work is ranked by four outcomes, in
this order:

1. **See.** Every account and entity in one view that matches its statements, with true returns.
2. **Books.** A monthly close for each entity, and lots, gains and income ready for an accountant.
3. **Decide.** A thesis, size, risk limit and later review for every meaningful position.
4. **Trade.** One strategy taken from backtest to paper to small live orders, reconciled to the books.

These outcomes are planned; much of the machinery beneath them exists, as
[What works today](#what-works-today) shows. The same records are designed to support a family office or outside investors
later. Work that serves only those stages is paused until they open. The
[operating direction](docs/product/meridian-design-document.md#012-operating-direction-a-principal-run-investment-office)
explains the stages and what opens each one.

**What Meridian is not.** It is not a mass-market retail investing app, an algorithmic execution venue, or an
autonomous accounting agent. AI features can draft, match and summarize, but they never bypass approvals, period locks or ledger controls. See
[What Meridian Is — and Is Not](docs/product/meridian-design-document.md#13-what-meridian-is--and-is-not).
When one person both prepares and approves, the result is always labeled as not independently
reviewed (`W14-ATTEST-001`, in progress).

### Why Meridian?

| Principle | What it means in practice |
| --- | --- |
| **Traceable financial records** | Supported report lines, journals and positions expose their evidence links and gaps. The [Evidence Vault architecture](docs/architecture/evidence-workflow-fabric.md) describes what Meridian retains. |
| **Honest about what it cannot prove** | Portfolio checks each run response against the selected ID. A missing equity curve can coexist with a retained headline. [Investigate a run](docs/operators/strategy-run-evidence.md) before interpreting a gap as zero. |
| **One chain from research to the books** | Trusted run identifiers can link posted activity to a strategy. [Ledger source selection](docs/architecture/ledger-architecture.md#which-journal-answers-the-question) explains why a simulation or an attributed subset cannot establish account NAV. |
| **Data from more than one provider** | The provider matrix currently inventories 26 direct adapter folders sharing common contracts; validation, runtime enablement and operator acceptance remain separate gates. |
| **Controls follow the workflow** | The seeded demo needs no provider keys. Governed workflows apply their own account, risk, approval or period controls. |
| **Self-hosted and reproducible** | Local archives and PostgreSQL support retained evidence. Sealed research inputs support replay. Configured provider and broker connections can send requests outside the host. |

<p align="center">
  <img src="docs/diagrams/readme/meridian-evidence-trail.svg" alt="Illustrative evidence trail: a realized P&amp;L figure in an approved report pack links to a ledger journal entry, which links to a reconciled broker fill, the governed order, the promoted paper strategy run, and the retained source market data" width="100%">
</p>
<p align="center"><em>Conceptual evidence chain with example values. The seeded demo shows casework, a paper run and draft accounting records.</em></p>

## How the workflow connects

Meridian's capabilities form one investment lifecycle. The colors show how far each stage has been
proven today. A stage can be implemented without every connection to its neighbors being complete;
[What works today](#what-works-today) gives the detail.

```mermaid
%%{init: {"theme":"base","themeVariables":{"primaryColor":"#F8F7F3","primaryBorderColor":"#D2CDC3","primaryTextColor":"#20252B","lineColor":"#AAA49A","clusterBkg":"#F2F0EB","clusterBorder":"#D2CDC3"}}}%%
flowchart TB
    EXT["Providers · brokers · custodians · banks · files"]
    subgraph D["1 · Data"]
        direction LR
        ACQ["Acquire & normalize<br/>streaming · backfill · imports"] --> SM["Security Master<br/>& instrument terms"]
        ACQ --> DQ["Data confidence<br/>cross-provider checks"]
    end
    subgraph A["2 · Decide and act"]
        direction LR
        RES["Research<br/>QuantScript · backtests"] --> PROMO["Strategy promotion<br/>with evidence"] --> OMS["Governed orders<br/>risk · kill switch"] --> BRK["Paper & broker<br/>execution"]
    end
    subgraph P["3 · Record and prove"]
        direction LR
        PORT["Portfolio<br/>positions · NAV · returns"]
        LED["Ledger<br/>double-entry · lots"] --> REC["Reconciliation<br/>statements · breaks"] --> CLOSE["Close & approvals"] --> RPT["Governed reports<br/>PDF · XLSX"]
        FIN["Financing · treasury · payments"]
    end
    EXT --> ACQ
    EXT --> REC
    SM --> RES
    DQ --> RES
    BRK --> PORT
    BRK --> LED
    PORT --> RPT
    LED -.-> FIN

    classDef proven fill:#F8F7F3,stroke:#2E7655,stroke-width:2px,color:#20252B
    classDef bounded fill:#F8F7F3,stroke:#986717,stroke-width:2px,color:#20252B
    classDef foundation fill:#EBE8E1,stroke:#AAA49A,stroke-dasharray:4 3,color:#535C65
    classDef external fill:#29323A,stroke:#29323A,color:#F1EFEA
    class ACQ,SM,RES,LED,REC,CLOSE,RPT,PORT proven
    class DQ,PROMO,OMS,BRK bounded
    class FIN foundation
    class EXT external
```

**Legend.** **Green outline:** implemented with accepted evidence for a bounded scope. **Amber outline:** implemented but limited (for example live brokers or expanded order management). **Dashed:** foundation only; productization is planned. Source: [design charter §5.5](docs/product/meridian-design-document.md#55-capability-posture-by-domain).

## Application experience

New work is delivered in the **browser workstation** (React). The **Windows desktop workstation**
(WPF) is paused: it still builds and is tested, but receives no new screens for now. Both organize work under Trading, Portfolio, Accounting, Reporting,
Strategy, Data and Settings. Consult the [workstation parity plan](docs/engineering/plans/wpf-web-ui-alignment-plan.md)
for differences in workflow coverage.

The [screenshot catalog](docs/screenshots/README.md) records capture provenance. The images below
show synthetic fixture data.

| Portfolio NAV and exposure | Instrument dossier |
| --- | --- |
| [![Portfolio NAV page showing the ledger NAV series and the security exposure series for the last twelve month-ends](docs/screenshots/web/web-portfolio-nav.png)](docs/screenshots/web/web-portfolio-nav.png) | [![Instrument dossier for Apple Inc. showing identifiers, account positions sourced from an Alpaca snapshot, and mark condition](docs/screenshots/web/web-instrument-dossier.png)](docs/screenshots/web/web-instrument-dossier.png) |
| Ledger-derived NAV and exposure by month-end, from posted books | Security Master record with identifiers, positions by account and mark evidence |
| **Reconciliation casework** | **Strategy runs** |
| [![Reconciliation workspace with a cash variance break open in the case inspector, showing expected versus actual amounts and tolerance](docs/screenshots/web/web-accounting-reconciliation.png)](docs/screenshots/web/web-accounting-reconciliation.png) | [![Strategy overview with a run leaderboard ranked by Sharpe ratio and a list of retained strategy runs](docs/screenshots/web/web-strategy-workspace.png)](docs/screenshots/web/web-strategy-workspace.png) |
| A break with expected and actual values, tolerance, owner and resolution history | Retained paper and backtest runs, compared before promotion |
| **Backfill and data operations** | **Storage assurance** |
| [![Backfill queue with running and review-state jobs for US equities and options chains, with provider and progress](docs/screenshots/web/web-data-backfills.png)](docs/screenshots/web/web-data-backfills.png) | [![Storage assurance page with storage health, data-quality, and canonical-match percentages, assurance signals and quality alerts](docs/screenshots/web/web-data-storage-assurance.png)](docs/screenshots/web/web-data-storage-assurance.png) |
| Provider backfill jobs with status, progress and review state | Storage health, data-quality and canonical-match scores with alerts |
| **Governed report packs** | **Desktop workstation (WPF)** |
| [![Report packs awaiting approval, with distribution attempts, publication review and restatement status](docs/screenshots/web/web-reporting-report-packs.png)](docs/screenshots/web/web-reporting-report-packs.png) | [![WPF desktop reporting dashboard in labeled demo data mode, with seeded-data banner, quality exceptions and upcoming maturities](docs/screenshots/desktop/wpf-dashboard.png)](docs/screenshots/desktop/wpf-dashboard.png) |
| Report-pack approval, publication and restatement lifecycle | The Windows client in labeled demo mode; new desktop work is paused |

## What works today

The table follows the design charter's
[capability posture](docs/product/meridian-design-document.md#55-capability-posture-by-domain).
"Implemented" means accepted evidence for a bounded baseline, not complete coverage of the domain.

| Area | Status | What is there | Main code |
| --- | --- | --- | --- |
| **Market data** | Implemented | Streaming and historical adapters behind shared contracts, provider trust gates, quota-aware backfill, WAL-backed JSONL and Parquet storage | `Meridian.Infrastructure`, `Meridian.Storage` |
| **Cross-provider validation** | Limited | Backfill can validate bars across providers through a composite provider. For streamed trades and quotes, an instrument's **Source agreement** tab shows each provider's exact values and event times ([how to read a disagreement](docs/start/common-workflows.md#11-find-out-why-two-data-providers-disagree)). It ranks no provider, and only a per-minute summary of the differences survives a restart | `Adapters/Core/CrossProviderValidator.cs`, `Meridian.DataIntegration` |
| **Security Master** | Implemented | Identifiers, provider mappings, asset profiles, bond terms and corporate actions, with PostgreSQL-backed persistence when configured. [Bond screening](docs/operators/bond-workflows.md) uses terms, ratings and retained quotes | `Meridian.Instruments`, `Meridian.ReferenceData` |
| **Research and backtesting** | Implemented | QuantScript scripting, a backtest engine with costs, sealed research working sets, strategy builder, and [candidate discovery](docs/start/common-workflows.md#12-find-investments-to-research) on stored prices and reported fundamentals (browser only) | `Meridian.QuantScript`, `Meridian.Backtesting` |
| **Strategy promotion** | Limited | Research to paper promotion with evidence is proven for a bounded loop; expanded formulation is in progress (`W13-STRAT-001`) | `Meridian.Strategies` |
| **Orders and execution** | Limited | Paper trading with limit and stop matching and costs; pre-trade fat-finger, notional and collar rules; kill switch with cancel-all; Alpaca fill streaming. An [order timeline](docs/operators/execution-evidence-review.md#1a-read-the-order-timeline) follows each order from intent to fills and shows an unknown broker outcome as unknown. IBKR and expanded OMS are not complete (`W13-OMS-001`) | `Meridian.Execution`, `Meridian.Risk` |
| **Portfolio** | Implemented | Positions, brokerage sync and ledger-backed NAV. Read-only studies show [what current holdings could lose](docs/start/common-workflows.md#13-see-what-your-holdings-could-lose), and target weights can be turned into whole quantities. Portfolio and investor return measurement is in progress (`W10-PERF-001`) | `Meridian.PortfolioRecords` |
| **Accounting** | Implemented | Double-entry ledger, lots, unitized NAV, fee and waterfall economics, and close. Browser workflows cover [fund fee schedules](docs/operators/fund-fees.md), a [fixed-asset register](docs/operators/fixed-assets.md) and [journal file import](docs/operators/journal-file-import.md) from CSV or Excel. Intercompany agreements, pairing, income and balance confirmation are accepted; governed accruals, fees, compounding and schedules await operator acceptance; intercompany elimination (`W10-CONSOL-001`) and amendments (`W12-ICAMEND-001`) are in progress. See the bounded browser workflow to [explain posted balance changes](docs/operators/posted-balance-explanations.md). | `Meridian.Ledger`, `Meridian.FSharp.Ledger`, `Meridian.FinancialOperations` |
| **Reconciliation** | Implemented | camt.053, BAI2, OFX/QFX, IB Flex XML and CSV statement import, sided matching, break casework. Bank statements add reviewed CSV mappings, recoverable publication history, comparison with posted ledger activity, category suggestions, and suggested fee, interest and transfer journals that can be saved as linked drafts but never post on their own ([bank statement lifecycle](docs/operators/statement-reconciliation-report-operations.md#bank-statement-lifecycle-at-a-glance)). QuickBooks Online posting is in progress | `Meridian.FinancialOperations` |
| **Reporting** | Implemented | Governed report packs with line provenance and PDF/XLSX export | `Meridian.Reporting`, `Meridian.Documents` |
| **Lending and margin** | Foundation | Direct-lending F# kernels and margin models with tests. The [loan book](docs/operators/reconciliation-operations.md#loan-servicing-from-the-loan-book) records loan setup, drawdowns, accruals, payments and reconciliation, and sends no money. Durable servicing needs PostgreSQL; other operator workflows are partial | `Meridian.FSharp.DirectLending.Aggregates`, `Execution/Margin` |
| **Treasury and payments** | Foundation | Cash-flow views and account seams; no live payment execution | — |
| **Governance** | Implemented | Route-level authorization, fail-closed tenancy, hash-chained accounting audit, approvals. Workflow automation (shared workflow DTOs, operator queues, lifecycle transitions) is a supported foundation, not a complete workflow product | `Meridian.Identity`, `Meridian.Audit`, `Meridian.Workflow` |
| **Automation and AI** | Implemented | CLI host, HTTP API, and an MCP server with read-only ledger, operations (reconciliation, close, Security Master, audit) and strategy-run tools plus repository navigation, guidance and preview-first edit tools | `src/Meridian`, `Meridian.Mcp` |

For provider selection, consult the [Provider Capability Matrix](docs/reference/provider-capability-matrix.md),
the [generated Adapter Readiness Matrix](docs/source/generated/adapter-readiness-matrix.md) and the
[Provider Validation Matrix](docs/reference/provider-validation-matrix.md). They cover adapter
capabilities, implementation limits and scoped validation evidence. For a connection on your
installation, start with [Provider Credential Operations](docs/operators/provider-credentials.md).
Configuration-defined [declarative connectors](docs/development/declarative-connectors.md) add a REST
provider without code: daily historical bars from JSON or CSV responses and, optionally, cash
dividends and splits, which always stay review-only.

## Architecture

The browser calls the local host API. WPF uses shared .NET services and read models in process as
well as host-backed calls. The [layer boundary guide](docs/architecture/layer-boundaries.md)
describes the shared contracts and project dependencies.

```mermaid
%%{init: {"theme":"base","themeVariables":{"primaryColor":"#F8F7F3","primaryBorderColor":"#D2CDC3","primaryTextColor":"#20252B","lineColor":"#AAA49A","clusterBkg":"#F2F0EB","clusterBorder":"#D2CDC3"}}}%%
flowchart TB
    subgraph Clients["Clients"]
        WEB["Browser workstation<br/>React · TypeScript"]
        WPF["WPF desktop<br/>workstation"]
        CLI["CLI host<br/>backfill · demo · setup"]
        MCP["MCP server<br/>AI tooling"]
    end

    subgraph Seam["Shared contract seam"]
        API["Host & HTTP API<br/>src/Meridian"]
        RM["Shared read models<br/>Ui.Services · Ui.Shared"]
    end

    subgraph Domain["Application and domain services"]
        APP["Orchestration<br/>& workflow"]
        RESX["Research<br/>Strategies · Backtesting · QuantScript"]
        EXE["Execution · Risk"]
        FIN["Ledger · FinancialOperations<br/>PortfolioRecords · Reporting"]
        GOV["Identity · Audit · Documents"]
        DOM["Contracts · Instruments<br/>F# domain kernels"]
    end

    subgraph Infra["Infrastructure"]
        PROV["Provider adapters<br/>ProviderSdk"]
        PIPE["Event pipeline<br/>bounded channels"]
        STO[("WAL · JSONL · Parquet<br/>market-data store")]
        PG[("PostgreSQL<br/>governance & books")]
    end

    WEB --> API
    WPF --> API
    WPF --> RM
    CLI --> APP
    MCP --> API
    API --> RM --> APP
    APP --> RESX & EXE & FIN & GOV
    RESX & EXE & FIN & GOV --> DOM
    PROV --> PIPE --> STO
    APP --> PROV
    FIN --> PG
    GOV --> PG

    classDef chrome fill:#29323A,stroke:#29323A,color:#F1EFEA
    classDef seam fill:#FCFBF8,stroke:#C56343,stroke-width:2px,color:#20252B
    class WEB,WPF,CLI,MCP chrome
    class API,RM seam
```

| Design choice | Problem it solves |
| --- | --- |
| Shared contracts and read models for both clients | Two UIs without two copies of business rules |
| Provider SDK with streaming, historical, search and brokerage contracts | New data sources plug in without touching the pipeline or storage |
| Bounded channels and a write-ahead log (WAL) before archives | Queue admission and durability are separate. With WAL enabled, crash recovery starts at WAL flush and can replay duplicates. See [ingest replay](docs/operators/failover-and-recovery.md#ingest-wal-replay-semantics). |
| Event-based ledger with approval, period locks and reversal/rebook | Corrections are new entries with history, never silent edits |
| F# kernels for ledger, trading, pricing and direct-lending rules | Financial rules are expressed as small, testable pure functions ([F# project family](docs/integrations/fsharp-integration.md#f-project-family)) |
| Startup checks and labeled synthetic data | Durable-store requirements depend on deployment posture, and demo records carry seeded provenance. |

More detail: [Architecture overview](docs/architecture/README.md),
[module map](docs/architecture/module-map.md), [ADRs](docs/adr/README.md), and the generated
[C4 container](docs/diagrams/architecture/c4/c4-level2-containers.svg) and
[project dependency](docs/diagrams/architecture/platform/project-dependencies.svg) diagrams.

### Technology stack

| Layer | Technology |
| --- | --- |
| Runtime and services | .NET 10 (SDK pinned in [`global.json`](global.json)), C#, F# for domain kernels |
| Browser workstation | React 19, TypeScript 5.9, Vite 8, Tailwind CSS 4, Vitest |
| Desktop workstation | WPF (`net10.0-windows10.0.19041.0`); the supported release envelope is Windows 11 x64 |
| Storage | Write-ahead log, JSONL and Parquet market-data archives; PostgreSQL for governance, Security Master and books |
| Integration | Provider SDK adapters, HTTP API, Model Context Protocol server |
| Reports | PDF (QuestPDF) and XLSX (ClosedXML) report packs |
| Build and CI | GitHub Actions, central NuGet package management, Python build tooling (`buildctl.py`) |

## Getting started

### Try it in one command

From a source checkout, use **Git**, the [.NET SDK](global.json), **Node.js 24**, npm and
Python 3.11 or newer. Build the browser bundle once, then launch the demo. Installed builds
carry the bundle.

```bash
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
npm --prefix src/Meridian.Ui/dashboard run build
dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo
```

`--seed-demo` creates a separate workspace labeled **Seeded** and serves the browser workstation on
it, with reconciliation casework and a completed paper strategy run already in place. Open
`http://localhost:8080/workstation/` yourself (the host does not launch a browser; `--http-port`
changes the port). It needs no database, credentials or provider keys. Demo data lives in its own
root and never mixes with real data. Use `--demo` to reopen it and `--reset-demo` to remove it.

The demo runs with a relaxed local posture: unauthenticated callers act as **Admin**, the host binds
to loopback only, and without `MERIDIAN_DATABASE_URL` posted money-path records are held in memory
and do not survive a restart. Market data is synthetic. Never point this posture at real data;
[Start Here](docs/start/README.md) explains each setting. Clean-clone demo behavior is still an open
readiness item (`PRD-018`).

### Other ways to start

| Goal | Path |
| --- | --- |
| Check the host without a vendor or browser | [Preview two synthetic CSV sessions](docs/start/common-workflows.md#preview-a-synthetic-file-without-a-provider) after building the host. |
| Install on Windows | [Windows installer guide](docs/operators/browser-workstation-installer.md) and the [releases page](https://github.com/rodoHasArrived/Meridian-main/releases) |
| Prepare a local installation for your own data | [Operator preflight](docs/operators/preflight-checklist.md) covers authenticated startup and required PostgreSQL stores. |
| Develop the browser workstation | `npm ci`, `npm --prefix src/Meridian.Ui/dashboard ci`, then `npm run dev` ([browser development](docs/engineering/web-development.md)) |
| Develop the desktop workstation | `pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development` on Windows |
| Configure providers | [Provider credentials](docs/operators/provider-credentials.md) and `--detect-providers` |
| Full setup reference | [Start Here](docs/start/README.md) and [environment variables](docs/reference/environment-variables.md), including [which settings work in the config file](docs/reference/environment-variables.md#where-a-setting-is-read-from) |

The declared first-release envelope is a single-operator, single-company, single-node workstation
on Windows 11 x64. The [readiness tracker](docs/product/implementation-todo-list.md) records the
certification work still required. Linux is a development and CI path with a WPF stub.
[ADR-019](docs/adr/019-production-support-matrix-and-deployment-posture.md) lists the experimental
Docker, Kubernetes, systemd and multi-node deployment paths.

### Try a workflow

- [Connect a provider and retrieve daily bars](docs/start/common-workflows.md#3-retrieve-historical-prices).
- [Run a backtest and reproduce it against a sealed working set](docs/start/common-workflows.md#4-run-a-backtest).
- [Validate a statement and open governed reconciliation casework](docs/start/common-workflows.md#5-validate-a-statement-and-reconcile).
- [Sync a broker account and read its health](docs/operators/brokerage-account-sync.md).
- [Follow an order to its fill, audit trail and ledger status](docs/operators/execution-evidence-review.md).
- [See what current holdings could lose](docs/start/common-workflows.md#13-see-what-your-holdings-could-lose) and [how close each risk limit is](docs/operators/risk-limit-board.md).
- [Inspect a posted balance change or its journal proof](docs/operators/posted-balance-explanations.md).
- [Connect an MCP client to the host](src/Meridian.Mcp/README.md#accounting-reads).

The [Common Workflows guide](docs/start/common-workflows.md) also covers reporting, failure
diagnosis and recovery.

## Project status and roadmap

Meridian is in **active development** and is **not production-certified**. The release gate in the
[Implementation and Readiness Tracker](docs/product/implementation-todo-list.md) requires every `P0`
row to be complete on one release commit, which has not happened yet. Roadmap work is organized
in waves:

| Wave | Focus |
| --- | --- |
| W1–W7 | Provider trust, paper trading, research-to-paper continuity, reconciliation, report packs, evidence vault, live-readiness governance |
| W8 | Browser screen consolidation; WPF parity with the browser (paused) |
| W9 | Truthful demo and data labeling, paper realism, kill switch, route authorization, hash-chained audit, NAV economics, statement ingestion |
| W10–W12 | Stale-mark policy, break lineage, close readiness, returns, year-end; intercompany, investor capital and external GL work is paused |
| W13–W14 | Governed order management, strategy lifecycle, labeled self-approval |
| **W15** | **Current priority:** reconciled holdings, entity books and tax records, decision records, first bounded live strategy |

The counts below are generated from the [roadmap registry](docs/roadmap/README.md) whenever
`buildctl.py regen` runs, so they match the registry. The
[generated summary](docs/roadmap/generated/ROADMAP_SUMMARY.md) lists every item, and
the [operating direction](docs/product/meridian-design-document.md#012-operating-direction-a-principal-run-investment-office)
says what comes next.

<!-- BEGIN AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->
<!-- Rendered by build/scripts/docs/render-roadmap-docs.py from docs/roadmap/data/*.yml; edit the registry, not this block. -->

Registry snapshot 2026-12-28: 94 roadmap items.

```mermaid
%%{init: {"theme":"base","themeVariables":{"fontFamily":"IBM Plex Sans, Segoe UI, sans-serif","pie1":"#2E7655","pie2":"#2F648A","pie3":"#986717","pie4":"#AAA49A","pie5":"#606870","pieStrokeColor":"#F2F0EB","pieOuterStrokeColor":"#D2CDC3","pieTitleTextColor":"#20252B","pieSectionTextColor":"#FFFFFF"}}}%%
pie showData title Roadmap items by status
    "Done" : 17
    "Accepted" : 20
    "In progress" : 35
    "Planned" : 13
    "Paused" : 9
```

| Wave | Items | Done or accepted | Ready or in progress | Planned | Paused | Lead items |
| --- | --- | --- | --- | --- | --- | --- |
| W1 | 7 | 1 | 5 | 1 | 0 | `W1-DATA-001`, `W1-DATA-ALIGN-001`, `W1-DATA-DEDUP-001`, … |
| W2 | 2 | 2 | 0 | 0 | 0 | `W2-PROMO-001`, `W2-TRD-001` |
| W3 | 1 | 1 | 0 | 0 | 0 | `W3-CONT-001` |
| W4 | 2 | 2 | 0 | 0 | 0 | `W4-RECON-001`, `W4-RPT-001` |
| W5 | 2 | 2 | 0 | 0 | 0 | `W5-ACCT-001`, `W5-MASSET-001` |
| W5X | 6 | 5 | 0 | 1 | 0 | `W5X-CONNECT-001`, `W5X-EVIDENCE-001`, `W5X-FINOPS-001`, … |
| W6 | 1 | 1 | 0 | 0 | 0 | `W6-BTSTUDIO-001` |
| W7 | 1 | 1 | 0 | 0 | 0 | `W7-LIVE-001` |
| W8 | 3 | 0 | 2 | 0 | 1 | `W8-UX-CONSOL-001`, `W8-UX-TRUST-001`, `W8-WPF-PARITY-001` |
| W9 | 12 | 11 | 1 | 0 | 0 | `W9-TRUTH-001`, `W9-DEMO-002`, `W9-PAPER-003`, … |
| W10 | 19 | 0 | 14 | 4 | 1 | `W10-ALM-001`, `W10-ARRANGE-001`, `W10-BOND-001`, … |
| W11 | 7 | 1 | 1 | 4 | 1 | `W11-PASSPORT-001`, `W11-COVER-001`, `W11-STAKE-001`, … |
| W12 | 22 | 10 | 5 | 1 | 6 | `W12-BOOK-001`, `W12-CAPITAL-001`, `W12-CREDIT-001`, … |
| W13 | 4 | 0 | 4 | 0 | 0 | `W13-CONNECT-001`, `W13-INTEROP-001`, `W13-OMS-001`, … |
| W14 | 1 | 0 | 1 | 0 | 0 | `W14-ATTEST-001` |
| W15 | 4 | 0 | 2 | 2 | 0 | `W15-HOLDINGS-001`, `W15-BOOKS-001`, `W15-DECIDE-001`, … |

<!-- END AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->

## Engineering quality and governance

- **Tests:** xUnit and F# test projects under [`tests/`](tests/), Vitest suites for the browser workstation, and Python tests for build and documentation tooling. Financial domains are tested with synthetic fixtures and deterministic synthetic market worlds rather than live accounts.
- **CI evidence.** Inspect `Meridian CI / quality-gate` and `integration-gate` for the candidate commit. Documentation-only changes can skip .NET and PostgreSQL suites. Draft PRs skip CodeQL and Secret Scan. See [how to read the jobs](docs/testing/validation-evidence-map.md#reading-a-green-pull-request).
- **Decisions on record:** architecture choices are captured in [ADRs](docs/adr/README.md); product scope lives in the [design charter](docs/product/meridian-design-document.md).
- **Generated, checked documentation:** generated views and hand-maintained guides have different freshness checks. A matching route alone cannot verify a response or permission ([generated output delivery](docs/engineering/generated-output-delivery.md)).
- **Financial controls in code:** double-entry invariants, idempotent posting, period locks, approval gates and hash-chained audit are enforced by services, not by UI conventions.

## Design system

Both workstations share one visual language, **Programmed Institutionalism**: a paper canvas, flat
panels with hairline rules, graphite chrome, blue for focus and selection only, one terracotta
signal per screen, and desaturated status colors. The design calls for IBM Plex Mono with tabular
figures and visible Live, Paper and Fixture modes. The
[Meridian Design System](Meridian%20Design%20System/README.md) package holds the tokens, and the
WPF styles mirror them.

<p align="center">
  <img src="docs/diagrams/readme/meridian-design-language.svg" alt="Meridian design language: paper, rail, plate and well surfaces, graphite chrome, a single terracotta signal, focus blue, desaturated status badges, Live, Paper and Fixture environment modes, and IBM Plex Sans and Mono type samples" width="100%">
</p>

## Documentation

| I want to… | Start with |
| --- | --- |
| Run the demo or set up a checkout | [Start Here](docs/start/README.md) |
| Do a specific task (connect a provider, load prices, reconcile, recover) | [Common Workflows](docs/start/common-workflows.md) |
| Know what a green check or an acceptance actually proves | [Validation and Evidence Map](docs/testing/validation-evidence-map.md) |
| Understand scope, status and priorities | [Product](docs/product/README.md) and the [design charter](docs/product/meridian-design-document.md) |
| Build, test or contribute | [Engineering](docs/engineering/README.md) |
| Install, configure or recover a workstation | [Operators](docs/operators/README.md) |
| Look up APIs, configuration or providers | [Reference](docs/reference/README.md) |
| Learn the domain language | [Domain guides](docs/domain/README.md) |
| Find any document or its owner | [Documentation index](docs/README.md) |

## Contributing

1. Read [Engineering](docs/engineering/README.md) and the [solo-developer workflow](docs/ai/solo-developer-workflow.md).
2. Work on a `codex/<task>` or `claude/<task>` branch and open a pull request to `main` using the [PR template](.github/pull_request_template.md).
3. Before pushing, run `python build/python/cli/buildctl.py regen --fix` and the smallest relevant lane, for example `bash scripts/ci.sh --lane verify-dotnet`. `buildctl.py recommend-validation` suggests which tests your change needs.
4. `Meridian CI / quality-gate` decides whether a change can merge.

To add a market-data provider, start from the [provider templates](src/Meridian.Infrastructure/Adapters/Templates/) and the
[provider capability matrix](docs/reference/provider-capability-matrix.md). AI-assisted
contributors should read [`CLAUDE.md`](CLAUDE.md) or [`AGENTS.md`](AGENTS.md).

<details>
<summary><strong>Repository map</strong></summary>

| Area | Entry point |
| --- | --- |
| Host and orchestration | `src/Meridian/`, `src/Meridian.Application/`, `src/Meridian.Platform/` (run modes and startup) |
| Automation and AI | `src/Meridian.Mcp/` (MCP server) |
| Domain, contracts, providers, storage | `src/Meridian.Core/`, `src/Meridian.Domain/`, `src/Meridian.Contracts/`, `src/Meridian.ProviderSdk/`, `src/Meridian.Infrastructure/`, `src/Meridian.Storage/`; see the [source documentation mesh](docs/source/README.md) for every project |
| Accounting, financial operations, audit | `src/Meridian.Ledger/`, `src/Meridian.FinancialOperations/`, `src/Meridian.Audit/` |
| Trading, execution, risk, backtesting | `src/Meridian.Execution/`, `src/Meridian.Risk/`, `src/Meridian.Strategies/`, `src/Meridian.Backtesting/` |
| Browser workstation and shared services | `src/Meridian.Ui/dashboard/`, `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/` |
| Windows workstation and installer | `src/Meridian.Wpf/`, `src/Meridian.Launcher/`, `src/Meridian.LifecycleSupervisor/`, `src/Meridian.Setup/` |
| Tests and benchmarks | `tests/`, `benchmarks/` |

Maintained maps: [project structure](docs/architecture/project-structure.md) and
[module map](docs/architecture/module-map.md).

</details>

<!-- readme-tree start -->

The full repository tree is generated into `docs/generated/repository-structure.md` by CI and by `python build/python/cli/buildctl.py regen --fix --docs-only`; it is not committed. For maintained ownership and dependency boundaries, use [docs/architecture/project-structure.md](docs/architecture/project-structure.md) and [docs/architecture/module-map.md](docs/architecture/module-map.md).

<!-- readme-tree end -->

## License

Meridian is released under the [MIT License](LICENSE). IBM Plex fonts in the design system are
licensed under the SIL Open Font License.
