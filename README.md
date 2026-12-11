# Meridian

<p align="center">
  <img src="Meridian%20Design%20System/assets/brand/meridian-lockup.svg" alt="Meridian lockup: the Datum and Field mark with the Meridian wordmark" width="520">
</p>

<p align="center">
  <strong>Decide with consequences, execute under control, prove the result.</strong><br>
  A self-hosted .NET 10 platform that connects market data, research, governed trading, and
  investment accounting on one evidence trail.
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

<p align="center">
  <img src="docs/screenshots/web/web-daily-control-tower.png" alt="Meridian browser workstation Today queue on the seeded demo: nine ranked items including a blocked cash variance, an incomplete promotion checklist, a stale brokerage sync and open reconciliation breaks, with an evidence drawer showing source, freshness, reconciliation and approval state for the selected item" width="900">
</p>
<p align="center"><em>The browser workstation's <strong>Today</strong> queue on the seeded demo. Every item carries its source, freshness, reconciliation and approval state, and links to the workspace that resolves it. Synthetic data; captured 2026-11-21.</em></p>

## What is Meridian?

Investment work is spread across systems that do not check each other. Prices come from data
vendors, positions from brokers and custodians, cash from banks, terms from documents, and entries
from a general ledger. Proving that a reported number is right usually means rebuilding its
history by hand.

Meridian keeps that history as linked records. Market data, strategy runs, orders, broker fills,
ledger entries, reconciliations, approvals and report lines reference the evidence they came from.
An operator can ask of any figure:

- **What happened?** Which strategy or instruction produced the order, and what did the broker confirm?
- **Can it be trusted?** Is the source fresh, reconciled, and approved?
- **What still needs work?** Which breaks, approvals, or missing evidence block it?
- **What depends on it?** Which ledger entry, close, or report uses it?

Meridian runs locally on your own machine and data. It is built for small investment teams that
run research, trading and the books together: fund managers and administrators, family offices,
registered investment advisors, and their researchers, portfolio managers, traders and financial
operators. Fund operations are a first-class specialization within a customer-neutral model of
entities, portfolios, accounts, books and periods.

**What Meridian is not.** It is not a retail investing app, a research-data vendor, an investment
adviser, an algorithmic execution venue, or an autonomous accounting agent. AI features can draft,
match and summarize, but they never bypass approvals, period locks or ledger controls. See
[What Meridian Is — and Is Not](docs/product/meridian-design-document.md#13-what-meridian-is--and-is-not).
An individual running their own capital is supported only as a labeled self-directed principal
(`W14-ATTEST-001`, in progress).

### Why Meridian?

| Principle | What it means in practice |
| --- | --- |
| **Every number has evidence** | Report lines, ledger entries and positions link to source files, broker observations, approvals and audit history; the [evidence vault](docs/product/meridian-design-document.md) retains the originals. |
| **Honest about what it cannot prove** | Synthetic data is labeled on every screen; unsupported persistence fails closed; stale marks or missing evidence show as `review-required` or `blocked`, never as success. |
| **One chain from research to the books** | A strategy run, the order it authorized, the broker fill and the posted journal share identifiers, so the front office and the ledger can be checked against each other. |
| **Data from more than one provider** | 20+ provider adapters share common contracts; historical backfill can validate one provider's bars against another's before they are trusted. |
| **Controls follow consequence** | Research and simulation need no credentials or approvals; execution, posting, close and release keep pre-trade risk rules, a kill switch, period locks and approval gates. |
| **Self-hosted and reproducible** | Data stays on your machine in WAL-backed files and PostgreSQL; accounting audit is hash-chained, and sealed research working sets let a backtest be replayed against the same inputs. |

<p align="center">
  <img src="docs/diagrams/readme/meridian-evidence-trail.svg" alt="Illustrative evidence trail: a realized P&amp;L figure in an approved report pack links to a ledger journal entry, which links to a reconciled broker fill, the governed order, the promoted paper strategy run, and the retained source market data" width="100%">
</p>
<p align="center"><em>Illustration with example values. The seeded demo shows the same linkage on real screens.</em></p>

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

Meridian ships two co-equal operator clients over the same API: a **browser workstation** (React)
and a **Windows desktop workstation** (WPF). Both use the same seven workspaces: Trading,
Portfolio, Accounting, Reporting, Strategy, Data and Settings.

All captures below use synthetic fixture data. They come from the maintained
[screenshot catalog](docs/screenshots/README.md) (browser set captured 2026-11-21 from commit
`50bef8a`; capture provenance in [capture-manifest.json](docs/screenshots/capture-manifest.json)).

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
| Report-pack approval, publication and restatement lifecycle | The Windows client in labeled demo mode; it is closing parity gaps with the browser |

## What works today

The table follows the design charter's
[capability posture](docs/product/meridian-design-document.md#55-capability-posture-by-domain).
"Implemented" means accepted evidence for a bounded baseline, not complete coverage of the domain.

| Area | Status | What is there | Main code |
| --- | --- | --- | --- |
| **Market data** | Implemented | Streaming and historical adapters behind shared contracts, provider trust gates, quota-aware backfill, WAL-backed JSONL and Parquet storage | `Meridian.Infrastructure`, `Meridian.Storage` |
| **Cross-provider validation** | Limited | Backfill can validate bars across providers through a composite provider; there is no standalone comparison workspace yet | `Adapters/Core/CrossProviderValidator.cs` |
| **Security Master** | Implemented | Identifiers, provider mappings, asset profiles, bond terms, corporate actions; PostgreSQL-backed when configured | `Meridian.Instruments`, `Meridian.ReferenceData` |
| **Research and backtesting** | Implemented | QuantScript scripting, a backtest engine with costs, sealed research working sets, strategy builder | `Meridian.QuantScript`, `Meridian.Backtesting` |
| **Strategy promotion** | Limited | Research to paper promotion with evidence is proven for a bounded loop; expanded formulation is in progress (`W13-STRAT-001`) | `Meridian.Strategies` |
| **Orders and execution** | Limited | Paper trading with limit and stop matching and costs; pre-trade fat-finger, notional and collar rules; kill switch with cancel-all; Alpaca fill streaming. IBKR and expanded OMS are not complete (`W13-OMS-001`) | `Meridian.Execution`, `Meridian.Risk` |
| **Portfolio** | Implemented | Positions, brokerage sync, ledger-backed NAV, return measurement and attribution | `Meridian.PortfolioRecords` |
| **Accounting** | Implemented | Double-entry ledger, open lots, unitized NAV, fee and waterfall economics, intercompany, period close | `Meridian.Ledger`, `Meridian.FSharp.Ledger` |
| **Reconciliation** | Implemented | camt.053, BAI2 and CSV statement import, sided matching, break casework; QuickBooks Online posting is in progress | `Meridian.FinancialOperations` |
| **Reporting** | Implemented | Governed report packs with line provenance and PDF/XLSX export | `Meridian.Reporting`, `Meridian.Documents` |
| **Lending and margin** | Foundation | Direct-lending F# kernels and margin models with tests; operator workflows are partial | `Meridian.FSharp.DirectLending.Aggregates`, `Execution/Margin` |
| **Treasury and payments** | Foundation | Cash-flow views and account seams; no live payment execution | — |
| **Governance** | Implemented | Route-level authorization, fail-closed tenancy, hash-chained accounting audit, approvals | `Meridian.Identity`, `Meridian.Audit`, `Meridian.Workflow` |
| **Automation and AI** | Implemented | CLI host, HTTP API, and an MCP server with read-only ledger, operations (reconciliation, close, Security Master, audit) and strategy-run tools plus repository navigation, guidance and preview-first edit tools | `src/Meridian`, `Meridian.Mcp` |

<details>
<summary><strong>Provider integrations</strong> (summary; the matrix is authoritative)</summary>

A ✓ means the adapter declares the shared contract, not that a use is validated. Validation and
sign-off scope lives in the [Provider Validation Matrix](docs/reference/provider-validation-matrix.md);
full declarations are in the [Provider Capability Matrix](docs/reference/provider-capability-matrix.md).

| Provider | Streaming | Historical | Search | Options | Corp. actions | Brokerage |
| --- | :---: | :---: | :---: | :---: | :---: | :---: |
| Alpaca | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Interactive Brokers | ✓ | ✓ | | | | ✓ |
| Polygon | ✓ | ✓ | ✓ | ✓ | | |
| Robinhood (unofficial) | ✓ | ✓ | ✓ | ✓ | | ✓ |
| NYSE | ✓ | | | | | |
| Tiingo, Finnhub, Twelve Data, Alpha Vantage, Nasdaq Data Link | | ✓ | ✓ | | ✓ | |
| FRED | | ✓ | ✓ | | | |
| Yahoo Finance, Stooq | | ✓ | | | | |
| SEC EDGAR | | | ✓ | | | |
| Synthetic (deterministic simulation) | ✓ | ✓ | ✓ | ✓ | | |

Statement connectors cover custodian and broker statements, camt.053, BAI2 and CSV. OpenFIGI
resolves identifiers and Plaid provides bank connectivity behind its own contracts.

</details>

## Architecture

Business rules live once, in .NET services. The browser and desktop clients stay thin and read the
same API and read models, so they cannot disagree about product state.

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
| Bounded channels and a write-ahead log before archives | Bursty feeds cannot exhaust memory, and a crash does not lose acknowledged data |
| Event-based ledger with approval, period locks and reversal/rebook | Corrections are new entries with history, never silent edits |
| F# kernels for ledger, trading and direct-lending rules | Financial rules are expressed as small, testable pure functions |
| Fail-closed startup and labeled synthetic data | A misconfiguration cannot quietly produce numbers that look real |

More detail: [Architecture overview](docs/architecture/README.md),
[module map](docs/architecture/module-map.md), [ADRs](docs/adr/README.md), and the generated
[C4 container](docs/diagrams/architecture/c4/c4-level2-containers.svg) and
[project dependency](docs/diagrams/architecture/platform/project-dependencies.svg) diagrams.

### Technology stack

| Layer | Technology |
| --- | --- |
| Runtime and services | .NET 10 (SDK pinned in [`global.json`](global.json)), C#, F# for domain kernels |
| Browser workstation | React 19, TypeScript 5.9, Vite 8, Tailwind CSS 4, Vitest |
| Desktop workstation | WPF on Windows 10/11 (`net10.0-windows`) |
| Storage | Write-ahead log, JSONL and Parquet market-data archives; PostgreSQL for governance, Security Master and books |
| Integration | Provider SDK adapters, HTTP API, Model Context Protocol server |
| Reports | PDF (QuestPDF) and XLSX (ClosedXML) report packs |
| Build and CI | GitHub Actions, central NuGet package management, Python build tooling (`buildctl.py`) |

## Getting started

### Try it in one command

You need **Git** and the **.NET SDK** pinned by [`global.json`](global.json). The browser bundle is
not committed, so build it once with **Node.js 24** first (or restore the CI artifact for your
revision; installed builds already include it):

```bash
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
npm --prefix src/Meridian.Ui/dashboard run build
dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo
```

`--seed-demo` creates a separate workspace labeled **Seeded** and opens the browser workstation on
it, with reconciliation casework and a completed paper strategy run already in place. It needs no
database, credentials or provider keys. Demo data lives in its own root and never mixes with real
data. Use `--demo` to reopen it and `--reset-demo` to remove it.

### Other ways to start

| Goal | Path |
| --- | --- |
| Install on Windows | [Windows installer guide](docs/operators/browser-workstation-installer.md) and the [releases page](https://github.com/rodoHasArrived/Meridian-main/releases) |
| Run against your own data | [Operator preflight](docs/operators/preflight-checklist.md): PostgreSQL governance persistence and an operator credential are required |
| Develop the browser workstation | `npm ci`, `npm --prefix src/Meridian.Ui/dashboard ci`, then `npm run dev` ([browser development](docs/engineering/web-development.md)) |
| Develop the desktop workstation | `pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development` on Windows |
| Configure providers | [Provider credentials](docs/operators/provider-credentials.md) and `--detect-providers` |
| Full setup reference | [Start Here](docs/start/README.md) and [environment variables](docs/reference/environment-variables.md) |

**Supported today:** a single-operator, single-company, single-node workstation on Windows 11 x64
([ADR-019](docs/adr/019-production-support-matrix-and-deployment-posture.md)). Linux is used for
development and CI (the WPF project compiles to a stub there); non-Windows hosts are not supported
for operation. Docker, Kubernetes, systemd and
multi-node deployments are experimental and fail closed.

### Example workflows

Download daily bars with no credentials (Stooq is the default historical provider):

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --backfill --backfill-symbols AAPL,MSFT --backfill-from 2024-01-01 --backfill-to 2024-12-31
```

Validate configuration offline, then see which providers are available and configured:

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --check-config
dotnet run --project src/Meridian/Meridian.csproj -- --detect-providers
```

Walk an evidence chain in the seeded demo (synthetic data):

1. Open **Today** and select *Cash variance needs review*. The drawer shows source, freshness and the blocked approval.
2. Follow *Open break queue* into **Accounting → Reconciliation** to see expected versus actual, tolerance and history.
3. Open **Strategy** to inspect the completed paper run, then **Accounting → Ledger** for the journal entries it produced.

Ask an AI assistant about your books through the MCP server, which exposes read-only tools such as
`get_ledger_trial_balance`, `list_reconciliation_breaks` and `search_security_master`:

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj
```

Run `dotnet run --project src/Meridian/Meridian.csproj -- --help` for every command, or see the
[command reference](docs/HELP.md).

## Project status and roadmap

Meridian is in **active development** and is **not production-certified**. The release gate in the
[Implementation and Readiness Tracker](docs/product/implementation-todo-list.md) requires every `P0`
row to be complete on one release commit, which has not happened yet. Roadmap work is organized
in waves:

| Wave | Focus |
| --- | --- |
| W1–W7 | Provider trust, paper trading, research-to-paper continuity, reconciliation, report packs, evidence vault, live-readiness governance |
| W8 | Browser screen consolidation and WPF parity with the browser |
| W9 | Truthful demo and data labeling, paper realism, kill switch, route authorization, hash-chained audit, NAV economics, statement ingestion |
| W10–W12 | Stale-mark policy, break lineage, close readiness, returns, intercompany accounting, investor capital, year-end, external GL |
| W13–W14 | Governed order management, strategy lifecycle, self-directed principal attestation |

The counts below are generated from the [roadmap registry](docs/roadmap/README.md) whenever
`buildctl.py regen` runs, so they match the registry. The
[generated summary](docs/roadmap/generated/ROADMAP_SUMMARY.md) lists every item, and
[Product Plans](docs/product/plans/README.md) says what comes next.

<!-- BEGIN AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->
<!-- Rendered by build/scripts/docs/render-roadmap-docs.py from docs/roadmap/data/*.yml; edit the registry, not this block. -->

Registry snapshot 2026-11-25: 86 roadmap items.

```mermaid
%%{init: {"theme":"base","themeVariables":{"fontFamily":"IBM Plex Sans, Segoe UI, sans-serif","pie1":"#2E7655","pie2":"#2F648A","pie3":"#7A6B52","pie4":"#986717","pie5":"#AAA49A","pieStrokeColor":"#F2F0EB","pieOuterStrokeColor":"#D2CDC3","pieTitleTextColor":"#20252B","pieSectionTextColor":"#FFFFFF"}}}%%
pie showData title Roadmap items by status
    "Done" : 17
    "Accepted" : 15
    "Ready for acceptance" : 5
    "In progress" : 37
    "Planned" : 12
```

| Wave | Items | Done or accepted | Ready or in progress | Planned | Lead items |
| --- | --- | --- | --- | --- | --- |
| W1 | 7 | 1 | 5 | 1 | `W1-DATA-001`, `W1-DATA-ALIGN-001`, `W1-DATA-DEDUP-001`, … |
| W2 | 2 | 2 | 0 | 0 | `W2-PROMO-001`, `W2-TRD-001` |
| W3 | 1 | 1 | 0 | 0 | `W3-CONT-001` |
| W4 | 2 | 2 | 0 | 0 | `W4-RECON-001`, `W4-RPT-001` |
| W5 | 2 | 2 | 0 | 0 | `W5-ACCT-001`, `W5-MASSET-001` |
| W5X | 6 | 5 | 0 | 1 | `W5X-CONNECT-001`, `W5X-EVIDENCE-001`, `W5X-FINOPS-001`, … |
| W6 | 1 | 1 | 0 | 0 | `W6-BTSTUDIO-001` |
| W7 | 1 | 1 | 0 | 0 | `W7-LIVE-001` |
| W8 | 3 | 0 | 3 | 0 | `W8-UX-CONSOL-001`, `W8-UX-TRUST-001`, `W8-WPF-PARITY-001` |
| W9 | 12 | 11 | 1 | 0 | `W9-TRUTH-001`, `W9-DEMO-002`, `W9-PAPER-003`, … |
| W10 | 18 | 0 | 14 | 4 | `W10-ALM-001`, `W10-ARRANGE-001`, `W10-BOND-001`, … |
| W11 | 7 | 1 | 1 | 5 | `W11-PASSPORT-001`, `W11-COVER-001`, `W11-STAKE-001`, … |
| W12 | 19 | 5 | 13 | 1 | `W12-BOOK-001`, `W12-CAPITAL-001`, `W12-CREDIT-001`, … |
| W13 | 4 | 0 | 4 | 0 | `W13-CONNECT-001`, `W13-INTEROP-001`, `W13-OMS-001`, … |
| W14 | 1 | 0 | 1 | 0 | `W14-ATTEST-001` |

<!-- END AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->

## Engineering quality and governance

- **Tests:** xUnit and F# test projects under [`tests/`](tests/), Vitest suites for the browser workstation, and Python tests for build and documentation tooling. Financial domains are tested with synthetic fixtures and deterministic synthetic market worlds rather than live accounts.
- **CI gate:** every pull request runs the four-lane `Meridian CI / quality-gate` (.NET, browser, docs, workflows) plus a PostgreSQL-backed `integration-gate`; CodeQL and secret-scan workflows run alongside. See [CI/CD ownership](docs/engineering/ci-cd-optimization.md).
- **Decisions on record:** architecture choices are captured in [ADRs](docs/adr/README.md); product scope lives in the [design charter](docs/product/meridian-design-document.md).
- **Generated, checked documentation:** roadmap views, API references and diagrams are generated from source data, and CI fails when they drift ([generated output delivery](docs/engineering/generated-output-delivery.md)).
- **Financial controls in code:** double-entry invariants, idempotent posting, period locks, approval gates and hash-chained audit are enforced by services, not by UI conventions.

## Design system

Both workstations share one visual language, **Programmed Institutionalism**: a paper canvas, flat
panels with hairline rules, graphite chrome, blue for focus and selection only, one terracotta
signal per screen, and desaturated status colors. Every number uses IBM Plex Mono with tabular
figures so columns align, and Live, Paper and Fixture modes stay visible at all times. The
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
| Host and orchestration | `src/Meridian/`, `src/Meridian.Application/` |
| Domain, contracts, providers, storage | [Source documentation mesh](docs/source/README.md) |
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
