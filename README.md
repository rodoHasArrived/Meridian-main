# Meridian

<p align="center">
  <img src="Meridian%20Design%20System/assets/brand/meridian-lockup.svg" alt="Meridian lockup: the Datum and Field mark with the Meridian wordmark" width="560">
  <br>
  <strong>Develop strategies, govern orders and execution, and deliver financial results with evidence.</strong>
</p>

<p align="center">
  <a href="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/meridian-ci.yml"><img src="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/meridian-ci.yml/badge.svg?branch=main" alt="Meridian CI"></a>
  <a href="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/codeql.yml"><img src="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/codeql.yml/badge.svg?branch=main" alt="CodeQL"></a>
  <img src="https://img.shields.io/badge/.NET-10-29323A?logo=dotnet&amp;logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/F%23-domain%20libraries-29323A?logo=fsharp&amp;logoColor=white" alt="F#">
  <img src="https://img.shields.io/badge/React-TypeScript-29323A?logo=typescript&amp;logoColor=white" alt="React and TypeScript">
  <a href="Meridian%20Design%20System/README.md"><img src="https://img.shields.io/badge/design%20system-Programmed%20Institutionalism-C56343" alt="Design system"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011%20x64-29323A?logo=windows&amp;logoColor=white" alt="Windows 11 x64">
  <img src="https://img.shields.io/badge/status-active%20delivery%2C%20not%20production--certified-986717" alt="Status">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2E7655" alt="MIT license"></a>
</p>

Meridian is a .NET 10 operational-finance and trading platform in active delivery. Its objectives
include financial operations, strategy formulation and validation, order management, and governed
strategy execution. Shared records and evidence connect investment decisions, broker outcomes,
portfolio activity, reconciliation, accounting, approvals, and reporting. Fund management is a
first-class specialization within the common model.

Start with the [seeded demo](#see-it-working-in-one-command), the [source setup guide](docs/start/README.md), or the [documentation index](docs/README.md).

The core product promise is simple:

> Develop strategies, govern orders and execution, and deliver financial results with evidence.

For an end user, Meridian is intended to connect strategy research, trading, and financial
operations while reducing disconnected spreadsheets, inbox handoffs, opaque reconciliations, and
hard-to-audit report preparation. The product design connects source evidence, strategy versions,
order intent, broker observations, workflow state, approvals, ledger impact, report provenance,
and audit trails so an operator can answer:

- What happened?
- Which strategy or operator instruction produced the order, what authorized it, and what did the broker confirm?
- Can it be trusted?
- What still needs review, approval, reconciliation, evidence, or reporting?
- Which report, ledger entry, close blocker, or operational decision depends on it?

<p align="center">
  <img src="docs/screenshots/web/web-daily-control-tower.png" alt="Meridian browser workstation: the Today queue in the seeded demo, ranking a blocked cash variance, promotion checklist, stale brokerage sync and open reconciliation breaks with their evidence drawer" width="900">
  <br>
  <sub><em>The browser workstation's <strong>Today</strong> queue on the seeded demo (<code>--seed-demo</code>): every item carries its source, freshness, reconciliation and approval context.</em></sub>
</p>

## Meridian at a Glance

| | |
| --- | --- |
| **What it is** | A trading and operational-finance platform: strategy research → governed orders and execution → ledger, reconciliation, close, and reporting, all on one evidence trail |
| **Who it is for** | Financial operators, fund accountants, reconciliation analysts, portfolio managers, researchers, and traders |
| **Stack** | .NET 10 (C# and F#), ASP.NET Core host, React/TypeScript browser workstation, WPF desktop workstation, PostgreSQL governance persistence, MCP server for AI tooling |
| **Size** | 47 `src/` projects, 20+ test projects, 24 ADRs, and a structured [roadmap registry](docs/roadmap/README.md) |
| **Supported today** | Single-operator, single-company, single-node local workstation on Windows 11 x64 ([ADR-019](docs/adr/019-production-support-matrix-and-deployment-posture.md)); not yet production-certified |
| **Try it** | `dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo` ([details](#see-it-working-in-one-command)) |

## Capabilities

<p align="center">
  <img src="docs/diagrams/readme/meridian-capabilities.svg" alt="Capability map: data confidence, strategy, orders and execution, and financial operations on a shared evidence and governance foundation, served by browser, WPF, and MCP clients" width="100%">
</p>

| | Highlights |
| --- | --- |
| **Evidence-first** | Every record carries source provenance; the evidence vault and hash-chained accounting audit let any figure be traced and challenged |
| **Fail-closed** | Simulated data, in-memory persistence, stale marks, and unsupported topologies are surfaced loudly or refused rather than silently trusted |
| **Research to production path** | One strategy definition moves from backtest to paper to governed promotion with its evidence attached |
| **Real accounting** | Double-entry ledger, open lots, unitized NAV, fee and waterfall economics, intercompany, close and year-end roll-forward |
| **Execution safety** | Pre-trade fat-finger, notional, and collar rules, a kill switch with cancel-all, and route-level authorization |
| **Two thin clients** | Browser and WPF workstations share contracts and read models, so business rules live once in .NET services |
| **AI-ready repository** | An MCP server, agent skills, and generated navigation docs support assisted development |

### One number, fully traceable

<p align="center">
  <img src="docs/diagrams/readme/meridian-evidence-trail.svg" alt="Illustrative evidence trail from a reported P&amp;L figure back through the ledger entry, broker fill, order, strategy run, and source market data" width="100%">
</p>

<sub><em>Illustrative values. The seeded demo shows the same linkage on real workstation screens.</em></sub>

## Integrations

Capability claims are owned by the [Provider Capability Matrix](docs/reference/provider-capability-matrix.md);
validation and sign-off scope by the [Provider Validation Matrix](docs/reference/provider-validation-matrix.md).
A ✓ means the adapter declares the shared contract, not that a use is certified.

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

Statement and file connectors cover custodian and broker statements, camt.053, BAI2, and CSV;
OpenFIGI resolves identifiers; QuickBooks Online is an in-progress governed external-GL target.

## How It Fits Together

Meridian's model is one chain of linked records. Each step keeps a reference to the evidence
behind it, so a reported figure can be traced back to the order, the broker confirmation, the
source file, and the approval that produced it.

```mermaid
%%{init: {"theme":"base","themeVariables":{"fontFamily":"IBM Plex Sans, Segoe UI, sans-serif","primaryColor":"#F8F7F3","primaryBorderColor":"#D2CDC3","primaryTextColor":"#20252B","lineColor":"#AAA49A","clusterBkg":"#F2F0EB","clusterBorder":"#D2CDC3"}}}%%
flowchart LR
    subgraph Inputs["Evidence in"]
        P["Market data providers<br/>streaming + backfill"]
        B["Brokers & custodians<br/>fills, statements"]
        F["Files<br/>camt.053, BAI2, CSV"]
    end

    subgraph Decide["Strategy"]
        S["Versioned strategies"] --> BT["Backtest &<br/>paper validation"]
        BT --> PR["Promotion<br/>with evidence"]
    end

    subgraph Act["Orders & execution"]
        O["Order intent"] --> R["Pre-trade risk<br/>kill switch, collars"]
        R --> X["Broker routing"]
    end

    subgraph Record["Financial operations"]
        L["Double-entry ledger<br/>lots, NAV, capital"]
        RC["Reconciliation<br/>& break casework"]
        C["Close & approvals"]
    end

    RP["Governed reports<br/>PDF / XLSX packs"]

    P --> S
    PR --> O
    X -->|fills| L
    B --> RC
    F --> RC
    L --> RC --> C --> RP

    EV[("Evidence vault<br/>+ hash-chained audit")]
    S -.-> EV
    X -.-> EV
    RC -.-> EV
    C -.-> EV
    RP -.-> EV

    classDef plate fill:#F8F7F3,stroke:#D2CDC3,color:#20252B
    classDef chrome fill:#29323A,stroke:#29323A,color:#F1EFEA
    classDef signal fill:#FCFBF8,stroke:#C56343,stroke-width:2px,color:#20252B
    class P,B,F,S,BT,PR,O,R,X,L,RC,C plate
    class RP chrome
    class EV signal
```

## Architecture

Both operator clients stay thin. Business rules live in shared .NET services and are exposed
through one API and shared read models, so the browser and WPF workstations never fork product
state.

```mermaid
%%{init: {"theme":"base","themeVariables":{"fontFamily":"IBM Plex Sans, Segoe UI, sans-serif","primaryColor":"#F8F7F3","primaryBorderColor":"#D2CDC3","primaryTextColor":"#20252B","lineColor":"#AAA49A","clusterBkg":"#F2F0EB","clusterBorder":"#D2CDC3"}}}%%
flowchart TB
    subgraph Clients["Operator clients (co-equal)"]
        WEB["Browser workstation<br/>src/Meridian.Ui/dashboard<br/>React + TypeScript"]
        WPF["WPF desktop workstation<br/>src/Meridian.Wpf"]
        MCP["MCP server<br/>src/Meridian.Mcp"]
    end

    subgraph Seam["Shared contract seam"]
        API["Host & HTTP API<br/>src/Meridian"]
        RM["Read models & UI services<br/>Meridian.Ui.Services / Ui.Shared<br/>Reporting.ReadModels"]
    end

    subgraph Core["Domain and application services"]
        APP["Application orchestration<br/>& workflow"]
        STR["Strategies · Backtesting<br/>QuantScript"]
        EXE["Execution · Risk"]
        FIN["Ledger · FinancialOperations<br/>PortfolioRecords · Reporting"]
        GOV["Identity · Audit · Documents"]
        DOM["Domain · Contracts · Instruments<br/>F# domain libraries"]
    end

    subgraph Infra["Infrastructure"]
        PROV["Provider adapters<br/>ProviderSdk"]
        STO["Storage<br/>WAL, archives, atomic writes"]
        PG[("PostgreSQL<br/>governance persistence")]
    end

    WEB --> API
    WPF --> API
    WPF --> RM
    API --> RM --> APP
    MCP --> APP
    APP --> STR & EXE & FIN & GOV
    STR & EXE & FIN & GOV --> DOM
    APP --> PROV & STO
    FIN --> PG
    GOV --> PG

    classDef plate fill:#F8F7F3,stroke:#D2CDC3,color:#20252B
    classDef chrome fill:#29323A,stroke:#29323A,color:#F1EFEA
    classDef signal fill:#FCFBF8,stroke:#C56343,stroke-width:2px,color:#20252B
    class WEB,WPF,MCP chrome
    class APP,STR,EXE,FIN,GOV,DOM,PROV,STO,PG plate
    class API,RM signal
```

Generated, more detailed views are maintained under [docs/diagrams](docs/diagrams/README.md):
the C4 [context](docs/diagrams/architecture/c4/c4-level1-context.svg),
[container](docs/diagrams/architecture/c4/c4-level2-containers.svg), and
[component](docs/diagrams/architecture/c4/c4-level3-components.svg) diagrams, the
[project dependency graph](docs/diagrams/architecture/platform/project-dependencies.svg),
[provider architecture](docs/diagrams/architecture/platform/provider-architecture.svg), and the
[UI navigation map](docs/diagrams/ui-navigation-map.svg).

## Design System

Both workstations share one visual language, **Programmed Institutionalism**, shipped as the
[Meridian Design System](Meridian%20Design%20System/README.md) package and mirrored in the WPF
styles (`src/Meridian.Wpf/Styles/*.xaml`). It is built for long, dense operator sessions where
trust in each number matters more than decoration.

<p align="center">
  <img src="docs/diagrams/readme/meridian-design-language.svg" alt="Meridian design language: paper, rail, plate, and well surfaces, graphite chrome, a single terracotta signal, blue focus, desaturated status trios, environment modes, and IBM Plex Sans and Mono type" width="100%">
</p>

| Choice | Why it matters to an operator |
| --- | --- |
| **Paper canvas, plate panels, hairline rules, flat surfaces** | Structure comes from rules, not shadows or rounding, so dense tables stay calm and scannable |
| **Graphite chrome and one primary action per screen** | The next safe step is always obvious |
| **One terracotta signal per composition** | Identity and emphasis never compete with status; terracotta is never an error, loss, or button color |
| **Blue for focus and selection only** | The system's feedback is consistent across every brand skin |
| **Desaturated status trios** (dim text, 1px border, 10% fill) | Blocked, action, review, and success read clearly without alarm-colored fills |
| **Always-visible Live / Paper / Fixture modes** | Real money is never confused with simulated or replayed data |
| **IBM Plex Sans for interface, IBM Plex Mono (tabular, slashed zero) for every number** | Figures align in columns and `0` is never mistaken for `O` |
| **Material dark mode** | Low-glare night use with the same hierarchy, no glow or gradients |

Start with [Visual Foundations](Meridian%20Design%20System/VISUAL_FOUNDATIONS.md), the
[brand guidelines](Meridian%20Design%20System/BRAND_GUIDELINES.md),
[content fundamentals](Meridian%20Design%20System/CONTENT_FUNDAMENTALS.md),
[iconography](Meridian%20Design%20System/ICONOGRAPHY.md), and [patterns](Meridian%20Design%20System/PATTERNS.md).
New UI work uses the tokens in `Meridian Design System/tokens/` rather than raw values.

## Screenshot Tour

All captures come from the seeded demo; the [screenshot catalog](docs/screenshots/README.md)
holds the full browser and WPF sets with capture provenance.

| Strategy | Trading |
| --- | --- |
| [![Strategy overview with a run leaderboard and retained strategy runs](docs/screenshots/web/web-strategy-workspace.png)](docs/screenshots/web/web-strategy-workspace.png) | [![Trading workspace](docs/screenshots/web/web-trading-workspace.png)](docs/screenshots/web/web-trading-workspace.png) |
| Versioned runs, leaderboard, and promotion review | Paper trading cockpit, orders, positions, and risk |
| **Accounting** | **Desktop (WPF)** |
| [![Accounting reconciliation workspace](docs/screenshots/web/web-accounting-reconciliation.png)](docs/screenshots/web/web-accounting-reconciliation.png) | [![WPF accounting shell](docs/screenshots/desktop/wpf-accounting-shell.png)](docs/screenshots/desktop/wpf-accounting-shell.png) |
| Reconciliation breaks with evidence and approvals | The Windows workstation, converging on browser parity |

## Get Meridian Running

Run source commands from the repository root. Choose prerequisites for your task:

| Task | Prerequisites |
| --- | --- |
| Run the tracked browser workstation or seeded demo | Git and the .NET SDK pinned by [global.json](global.json) |
| Develop the browser workstation | Node.js 24 and npm, plus .NET for the connected backend |
| Use Windows development helpers | PowerShell 7 |
| Run build and documentation automation | Python 3.11 or newer; GNU Make is optional |

See [Start Here](docs/start/README.md#prerequisites) for the complete setup path.

Choose the [source setup path](docs/start/README.md) below, or use the
[Windows installer guide](docs/operators/browser-workstation-installer.md) to check release
artifacts and installation requirements. The [release list](https://github.com/rodoHasArrived/Meridian-main/releases)
is the authority for downloadable builds.

### See it working in one command

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo
```

This provisions a durable, clearly-labelled **Seeded** demo workspace and opens the browser
workstation on it, so the first screen is populated — reconciliation casework in the control tower
and a completed paper strategy run on the Strategy desk — rather than an empty shell. Demo data
lives in its own root (`{dataRoot}/demo-workspace`), never mixes with real data, carries `Seeded`
provenance on every record, and is removed by `--reset-demo`. Re-open it later with `--demo`.

You need the .NET SDK pinned by [global.json](global.json) and Git. The browser bundle is not in the
repository, so before the first source launch either build it with Node.js
(`npm --prefix src/Meridian.Ui/dashboard ci --include=optional`, then
`npm --prefix src/Meridian.Ui/dashboard run build`) or restore that revision's CI browser artifact.
Published and installed layouts already include it. See
[the workstation bundle](docs/start/README.md#the-workstation-bundle-the-demo-serves).

### Running against your own data

`--seed-demo` and `--demo` select a database-less local profile. Normal workstation launches
require configured governance persistence and an operator credential path. Follow
[operator preflight](docs/operators/preflight-checklist.md) for prerequisites, separate host and
request terminals, authenticated checks, and recovery steps.

Use the [environment reference](docs/reference/environment-variables.md) for PostgreSQL connection
precedence and the explicitly non-production, file-backed governance opt-in. That opt-in does not
make every money-path store durable. The environment defaults to Production when none is named.

### What is supported today

The v1 envelope in [ADR-019](docs/adr/019-production-support-matrix-and-deployment-posture.md) is a
**single-operator, single-company, single-node local workstation** on Windows 11 x64. Container
(`deploy/docker/`, `deploy/k8s/`), systemd, remote-hosted `ProductionApi`, and multi-node
topologies are **experimental and fail closed** — they are not a supported way to run Meridian, and
the installer offers Docker only on that basis. Meridian is not production-certified: the release
gate in the
[Implementation and Readiness Tracker](docs/product/implementation-todo-list.md) requires every
`P0` row to be complete on one release commit, and that has not happened yet.

## Current Product Status

Use the owning records for status instead of a second capability checklist here:

| Question | Authoritative record |
| --- | --- |
| What does the product intend to do? | [Design charter](docs/product/meridian-design-document.md) |
| What is implemented, and what blocks release? | [Implementation and Readiness Tracker](docs/product/implementation-todo-list.md) |
| Which milestones have accepted evidence? | [Generated roadmap summary](docs/roadmap/generated/ROADMAP_SUMMARY.md), rendered from the [roadmap registry](docs/roadmap/README.md) |
| What should be worked on next? | [Product Plans](docs/product/plans/README.md) |
| What follows from the expanded strategy and OMS objectives? | [Strategy and order-management follow-up](docs/product/implementation-todo-list.md#expanded-strategy-and-order-management-objectives) |

### Delivery snapshot

Rendered from the [roadmap registry](docs/roadmap/README.md) by `buildctl.py regen`, so it
follows the registry rather than hand-copied figures. The
[generated summary](docs/roadmap/generated/ROADMAP_SUMMARY.md) lists every item.

<!-- BEGIN AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->
<!-- Rendered by build/scripts/docs/render-roadmap-docs.py from docs/roadmap/data/*.yml; edit the registry, not this block. -->

Registry snapshot 2026-11-25: 75 roadmap items.

```mermaid
%%{init: {"theme":"base","themeVariables":{"fontFamily":"IBM Plex Sans, Segoe UI, sans-serif","pie1":"#2E7655","pie2":"#2F648A","pie3":"#7A6B52","pie4":"#986717","pie5":"#AAA49A","pieStrokeColor":"#F2F0EB","pieOuterStrokeColor":"#D2CDC3","pieTitleTextColor":"#20252B","pieSectionTextColor":"#FFFFFF"}}}%%
pie showData title Roadmap items by status
    "Done" : 17
    "Accepted" : 15
    "Ready for acceptance" : 5
    "In progress" : 23
    "Planned" : 15
```

| Wave | Items | Done or accepted | Ready or in progress | Planned | Lead items |
| --- | --- | --- | --- | --- | --- |
| W1 | 4 | 1 | 2 | 1 | `W1-DATA-001`, `W1-DATA-ALIGN-001`, `W1-DATA-DEDUP-001`, … |
| W2 | 2 | 2 | 0 | 0 | `W2-PROMO-001`, `W2-TRD-001` |
| W3 | 1 | 1 | 0 | 0 | `W3-CONT-001` |
| W4 | 2 | 2 | 0 | 0 | `W4-RECON-001`, `W4-RPT-001` |
| W5 | 2 | 2 | 0 | 0 | `W5-ACCT-001`, `W5-MASSET-001` |
| W5X | 6 | 5 | 0 | 1 | `W5X-CONNECT-001`, `W5X-EVIDENCE-001`, `W5X-FINOPS-001`, … |
| W6 | 1 | 1 | 0 | 0 | `W6-BTSTUDIO-001` |
| W7 | 1 | 1 | 0 | 0 | `W7-LIVE-001` |
| W8 | 3 | 0 | 3 | 0 | `W8-UX-CONSOL-001`, `W8-UX-TRUST-001`, `W8-WPF-PARITY-001` |
| W9 | 12 | 11 | 1 | 0 | `W9-TRUTH-001`, `W9-DEMO-002`, `W9-PAPER-003`, … |
| W10 | 14 | 0 | 9 | 5 | `W10-BOND-001`, `W10-DEBT-001`, `W10-MARK-001`, … |
| W11 | 7 | 1 | 1 | 5 | `W11-PASSPORT-001`, `W11-COVER-001`, `W11-STAKE-001`, … |
| W12 | 17 | 5 | 9 | 3 | `W12-BOOK-001`, `W12-CAPITAL-001`, `W12-CREDIT-001`, … |
| W13 | 2 | 0 | 2 | 0 | `W13-OMS-001`, `W13-STRAT-001` |
| W14 | 1 | 0 | 1 | 0 | `W14-ATTEST-001` |

<!-- END AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->

A completed roadmap row applies to its named scope and linked evidence. Release decisions still
require current preflight, packaging, deployment, and required GitHub Actions evidence for the
release commit.

Active operator UI work spans both:

- Windows desktop workstation: `src/Meridian.Wpf/`
- Browser workstation: `src/Meridian.Ui/dashboard/`, built into `src/Meridian.Ui/wwwroot/workstation/`

Both clients should stay thin over shared contracts, shared API endpoints, and shared read models in `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/`.

Visible root operator navigation remains limited to:

```text
Trading, Portfolio, Accounting, Reporting, Strategy, Data, Settings
```

## End-User Value

Meridian's intended value spans financial operators, researchers, portfolio managers, and traders
who need to connect decisions, execution, and financial records with reviewable evidence.

The target workflows help users:

- formulate versioned strategies, inspect their data and parameter assumptions, and compare retained validation and run evidence;
- manage authorized orders and strategy execution through supported account, broker, risk, promotion, and recovery controls;
- import provider, broker, custodian, statement, or file evidence while retaining the original source;
- validate mappings, freshness, provider confidence, and data quality before downstream use;
- reconcile positions, transactions, balances, capital activity, and accounting records;
- investigate exceptions with owner, SLA, materiality, blocked-output, evidence, and approval context;
- keep ledger, capital-account, close, and report impacts tied to the same proof trail;
- approve, reopen, restate, publish, or block workflows based on explicit policy and retained evidence;
- produce report packs and exports that can be traced back to source records, approvals, and audit history;
- use browser or WPF workstations without duplicating business rules in each client.

The Close, Data, and Evidence Control Tower remains a bounded financial-operations package.
Strategy formulation, order management, and governed execution are peer objectives under the
[design charter](docs/product/meridian-design-document.md#227-strategy-and-order-management-direction).
Their expanded scope does not establish complete OMS coverage, live-trading authority, or release
certification. The [strategy, order, and execution domain guide](docs/domain/strategy-order-execution.md)
defines the shared concepts and authority boundaries.

## Future Plans

[Product Plans](docs/product/plans/README.md) identifies the current priority determination and
links supporting engineering plans. The [roadmap registry](docs/roadmap/README.md) owns milestone
state; the [design charter](docs/product/meridian-design-document.md) owns product scope and
deferred boundaries. Consult these records before treating a proposal or dated review as an
active commitment.

## Start Here

| Task | Start with |
| --- | --- |
| Run a demo or set up a checkout | [Start Here](docs/start/README.md) |
| Understand scope, readiness, and priorities | [Product](docs/product/README.md) |
| Build, test, or contribute | [Engineering](docs/engineering/README.md) |
| Install, configure, or recover a workstation | [Operators](docs/operators/README.md) |
| Look up APIs, configuration, or providers | [Reference](docs/reference/README.md) |
| Find documentation or its owner | [Documentation index](docs/README.md) and [ownership contract](docs/documentation-ownership.md) |

## Repository Map

Use [Project Structure](docs/architecture/project-structure.md) and [Module Map](docs/architecture/module-map.md) for maintained ownership and dependency boundaries.

| Area | Entry point |
| --- | --- |
| Host and application orchestration | `src/Meridian/`, `src/Meridian.Application/` |
| Domain, contracts, providers, and storage | [Source Documentation Mesh](docs/source/README.md) |
| Accounting, financial operations, and audit | `src/Meridian.Ledger/`, `src/Meridian.FinancialOperations/`, `src/Meridian.Audit/` |
| Trading, execution, risk, and backtesting | `src/Meridian.Execution/`, `src/Meridian.Risk/`, `src/Meridian.Strategies/`, `src/Meridian.Backtesting/` |
| Browser workstation and shared services | `src/Meridian.Ui/dashboard/`, `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/` |
| Windows workstation and installed lifecycle | `src/Meridian.Wpf/`, `src/Meridian.Launcher/`, `src/Meridian.LifecycleSupervisor/`, `src/Meridian.Setup/` |
| Tests and benchmarks | `tests/`, `benchmarks/` |

## Quick Commands

Use [Start Here](docs/start/README.md) for setup and launch profiles,
[Engineering](docs/engineering/README.md) for build and test commands, and
[Operator preflight](docs/operators/preflight-checklist.md) before using your own data.
The [command help](docs/HELP.md) and [reference index](docs/reference/README.md) own detailed lookup material.

### Main CLI host - `src/Meridian`

Discover host commands directly:

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --help
python build/python/cli/buildctl.py --help
```

For a configured local browser host, use `--mode workstation --http-port 8080`;
it serves `http://localhost:8080/workstation/`. Complete
[operator preflight](docs/operators/preflight-checklist.md) first.
Config path resolution is `--config <path>` → `MDC_CONFIG_PATH` → `config/appsettings.json`.

### Browser workstation - `src/Meridian.Ui/dashboard`

Install root and dashboard dependencies, then launch the coordinated development environment:

```bash
npm ci
npm --prefix src/Meridian.Ui/dashboard ci
npm run dev
```

The root launcher seeds the demo backend, starts the host in watch mode, and starts Vite at
`http://localhost:5173/workstation/`. Use `npm run dev:fixtures` for fixture-only UI work
without a backend. See [browser development](docs/engineering/web-development.md) for
prerequisites, modes, readiness checks, and shutdown behavior.

For Vite alone, use `npm --prefix src/Meridian.Ui/dashboard run dev` and start a configured
API host separately. Vite proxies `/api` to `MERIDIAN_API_BASE_URL`, or
`http://localhost:8080` by default.

When dashboard source changes, rebuild the bundle:

```bash
npm --prefix src/Meridian.Ui/dashboard run build
```

`src/Meridian.Ui/wwwroot/workstation/` is gitignored. CI builds it from the dashboard source in the
browser lane and passes it to later jobs as an artifact.
See [Start Here](docs/start/README.md#the-workstation-bundle-the-demo-serves) for the bundle contract.

### MCP server

Meridian includes a lightweight Model Context Protocol host for repo-navigation and code-review AI tooling. Diagnostic output goes to stderr; stdout is reserved for the MCP protocol.

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj
```

### Windows WPF desktop app - `src/Meridian.Wpf`

The WPF desktop shell is an active, co-equal product/UI lane. Its immediate focus is closing
browser-first parity gaps under `W8-WPF-PARITY-001`. It shares contracts, read models, and API seams
with the browser workstation. WPF runs on Windows; non-Windows builds compile a stub for CI
compatibility and do not validate desktop behavior.

```bash
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development -Fixture
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Production -BuildOnly
```

## Validation Lanes

Use the smallest lane that covers your change during development:

| Change | Focused command |
| --- | --- |
| Documentation and generated-doc contracts | `bash scripts/ci.sh --lane verify-docs` |
| Browser source and built bundle | `bash scripts/ci.sh --lane verify-browser` |
| .NET source and tests | `bash scripts/ci.sh --lane verify-dotnet` |
| Workflow and lane contracts | `bash scripts/ci.sh --lane verify-workflows` |

Scale local validation to the risk tier in the
[solo-developer workflow](docs/ai/solo-developer-workflow.md#verification-tiers): Level 1 needs only the focused
lane, Level 2 should add targeted invariant tests (the full aggregate `bash scripts/ci.sh` is
recommended), and Level 3 or build/CI-tooling changes should run it when practical. State which
checks ran and which did not.

Contribute through a `codex/<short-task-name>` or `claude/<short-task-name>` branch and a pull
request targeting `main`.
The hosted `Meridian CI / quality-gate` remains the authoritative merge result.
See [Engineering](docs/engineering/README.md#buildtestrun) for desktop and release validation,
build isolation, and hosted validation when local tooling is unavailable.

## Planning Source Of Truth

Use these documents together when planning or implementing new work:

- [Roadmap Registry](docs/roadmap/README.md) and `docs/roadmap/data/*.yml` for active wave and gate records.
- [Generated Roadmap Summary](docs/roadmap/generated/ROADMAP_SUMMARY.md) for rendered roadmap state.
- [Design Charter](docs/product/meridian-design-document.md) for the canonical product framing and evidence-backed operations model.
- [Implementation and Readiness Tracker](docs/product/implementation-todo-list.md) for current implementation, evidence, and readiness follow-up.
- [Provider Capability Matrix](docs/reference/provider-capability-matrix.md) and [Provider Validation Matrix](docs/reference/provider-validation-matrix.md) for provider-confidence scope.
- [Engineering Guide](docs/engineering/README.md) for execution architecture and shared-model guidance.
- [Operator Guide](docs/operators/README.md) for governance and support posture.
- [Source Documentation Mesh](docs/source/README.md) and `docs/source/data/source-modules.yml` for source README ownership and module traceability.

<!-- readme-tree start -->

The full repository tree is generated into `docs/generated/repository-structure.md` by CI and by `python build/python/cli/buildctl.py regen --fix --docs-only`; it is not committed. For maintained ownership and dependency boundaries, use [docs/architecture/project-structure.md](docs/architecture/project-structure.md) and [docs/architecture/module-map.md](docs/architecture/module-map.md).

<!-- readme-tree end -->
