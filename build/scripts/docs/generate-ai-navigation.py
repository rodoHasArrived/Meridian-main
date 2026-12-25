#!/usr/bin/env python3
"""
Generate a compact AI navigation dataset for large-repository orientation.

This script produces two synchronized artifacts under docs/ai/generated/:
1. A machine-readable JSON dataset for task routing and integration consumers.
2. A human-readable markdown digest for assistants and contributors.

Usage:
    python3 build/scripts/docs/generate-ai-navigation.py \
        --json-output docs/ai/generated/repo-navigation.json \
        --markdown-output docs/ai/generated/repo-navigation.md \
        --recent-changes-output docs/ai/generated/recent-changes.md
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[3]
GENERATOR_VERSION = "1.3"
EXCLUDED_PARTS = {"bin", "obj", "node_modules", ".git", ".vs", "__pycache__", ".pytest_cache", "TestResults", "artifacts"}
DEFAULT_RECENT_CHANGES_DAYS = 14
DEFAULT_RECENT_CHANGES_LIMIT = 40

# Build output that lives under src/ but is not source. The recent-changes feed is a bounded
# routing signal, and one dashboard rebuild rewrites dozens of hash-named bundle files at once —
# enough to evict nearly every real source change from the list and leave agents routed at
# "Unmapped" assets. The authored code for this tree is src/Meridian.Ui/dashboard/, which is
# still tracked normally.
RECENT_CHANGE_EXCLUDED_PREFIXES = ("src/Meridian.Ui/wwwroot/workstation/",)


@dataclass(frozen=True)
class ProjectSeed:
    project: str
    subsystem: str
    kind: str
    summary: str
    common_tasks: tuple[str, ...]
    keywords: tuple[str, ...]
    key_contracts: tuple[str, ...]
    preferred_entrypoints: tuple[str, ...]


@dataclass(frozen=True)
class SubsystemSeed:
    subsystem: str
    title: str
    summary: str
    common_tasks: tuple[str, ...]
    keywords: tuple[str, ...]


PROJECT_SEEDS: dict[str, ProjectSeed] = {
    "Meridian": ProjectSeed(
        "Meridian",
        "host-shell",
        "host",
        "Application host, CLI surface, and top-level composition entrypoint.",
        ("host startup", "composition wiring", "config bootstrapping", "CLI entrypoints"),
        ("host", "startup", "composition", "cli", "appsettings"),
        ("src/Meridian/Program.cs", "src/Meridian.Application/Composition/ServiceCollectionExtensions.cs"),
        ("Program.cs",),
    ),
    "Meridian.Application": ProjectSeed(
        "Meridian.Application",
        "host-shell",
        "application",
        "Application services, orchestration, pipeline coordination, and runtime workflows.",
        ("service orchestration", "pipeline flow", "application services", "composition"),
        ("application", "services", "orchestration", "pipeline", "composition"),
        ("src/Meridian.Application/Pipeline/EventPipeline.cs",),
        ("Composition", "Pipeline"),
    ),
    "Meridian.ProcessIsolation": ProjectSeed(
        "Meridian.ProcessIsolation",
        "host-shell",
        "process-isolation",
        "Contained child-process launch used by hosts that run workers outside their own process.",
        ("worker process launch", "process containment"),
        ("process isolation", "worker process", "contained process"),
        ("src/Meridian.ProcessIsolation/ContainedProcess.cs",),
        ("WorkerProcessLauncher.cs", "ContainedProcess.cs"),
    ),
    "Meridian.Launcher": ProjectSeed(
        "Meridian.Launcher",
        "host-shell",
        "launcher",
        "Installed Windows entrypoint that validates consumer commands and verifies request-bound startup outcomes.",
        ("consumer launch", "startup receipt verification", "launcher command validation"),
        ("launcher", "installed", "lifecycle", "startup receipt", "consumer"),
        ("src/Meridian.Launcher/StartupOutcomeReceiptMonitor.cs", "src/Meridian.Contracts/Lifecycle"),
        ("Program.cs", "LauncherCommandPolicy.cs", "StartupOutcomeReceiptMonitor.cs"),
    ),
    "Meridian.LifecycleSupervisor": ProjectSeed(
        "Meridian.LifecycleSupervisor",
        "host-shell",
        "supervisor",
        "Persistent per-user ownership of installed host/database startup, readiness, browser opening, and shutdown.",
        ("installed startup debugging", "lifecycle control", "database process ownership"),
        ("supervisor", "installed", "lifecycle", "postgresql", "readiness"),
        ("src/Meridian.Contracts/Lifecycle", "src/Meridian.Contracts/Operations"),
        ("Program.cs", "LifecycleSupervisorRuntime.cs", "LifecycleStartupOutcome.cs"),
    ),
    "Meridian.Setup": ProjectSeed(
        "Meridian.Setup",
        "host-shell",
        "installer",
        "Consumer executable payload installation, repair, and uninstall.",
        ("consumer installation", "payload verification", "installed repair"),
        ("installer", "installed", "consumer", "payload", "repair"),
        ("src/Meridian.Setup/PayloadPackage.cs", "src/Meridian.Setup/InstallationTransaction.cs"),
        ("Program.cs", "PayloadPackage.cs", "InstallationTransaction.cs"),
    ),
    "Meridian.Contracts": ProjectSeed(
        "Meridian.Contracts",
        "host-shell",
        "contracts",
        "Cross-project DTOs and shared contracts consumed across layers.",
        ("DTO changes", "contract routing", "cross-layer payloads"),
        ("contracts", "dto", "shared", "api"),
        ("src/Meridian.Contracts",),
        ("",),
    ),
    "Meridian.Contracts.Workflows": ProjectSeed(
        "Meridian.Contracts.Workflows",
        "host-shell",
        "contracts",
        "Contract files that only accounting, reporting, application, and UI projects use, linked from src/Meridian.Contracts.",
        ("workflow DTO changes", "contract assembly ownership"),
        ("workflow contracts", "contracts"),
        ("src/Meridian.Contracts/WorkflowContractSources.props",),
        ("README.md",),
    ),
    "Meridian.Core": ProjectSeed(
        "Meridian.Core",
        "host-shell",
        "core",
        "Cross-cutting configuration, exceptions, logging, and serialization infrastructure.",
        ("config", "exceptions", "logging", "serialization"),
        ("core", "config", "logging", "serialization", "exceptions"),
        ("src/Meridian.Core/Serialization/MarketDataJsonContext.cs",),
        ("Serialization",),
    ),
    "Meridian.IbApi.SmokeStub": ProjectSeed(
        "Meridian.IbApi.SmokeStub",
        "providers-data",
        "test-stub",
        "Compile-time stand-in for the Interactive Brokers API used by smoke builds. It is not a provider and returns no market data.",
        ("IB API smoke build",),
        ("ibapi smoke stub", "smoke stub"),
        ("src/Meridian.IbApi.SmokeStub/IBApiSmokeStub.cs",),
        ("IBApiSmokeStub.cs",),
    ),
    "Meridian.ProviderSdk": ProjectSeed(
        "Meridian.ProviderSdk",
        "providers-data",
        "sdk",
        "Provider-facing contracts and abstractions for streaming and historical integrations.",
        ("new provider", "provider contract lookup", "adapter routing"),
        ("provider", "sdk", "market data", "streaming", "historical"),
        ("src/Meridian.ProviderSdk/IMarketDataClient.cs",),
        ("IMarketDataClient.cs",),
    ),
    "Meridian.Infrastructure": ProjectSeed(
        "Meridian.Infrastructure",
        "providers-data",
        "infrastructure",
        "Provider adapters, HTTP integration, resilience helpers, and adapter templates.",
        ("provider implementation", "HTTP integration", "adapter templates", "symbol search"),
        ("infrastructure", "providers", "adapters", "http", "reconnect"),
        ("src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs",),
        ("Adapters",),
    ),
    "Meridian.Storage": ProjectSeed(
        "Meridian.Storage",
        "providers-data",
        "storage",
        "Tiered persistence, WAL handling, archival packaging, and storage catalog services.",
        ("storage bug", "WAL integrity", "catalog queries", "archival"),
        ("storage", "wal", "archival", "catalog", "sink"),
        ("src/Meridian.Storage/Interfaces/IStorageSink.cs", "src/Meridian.Storage/Archival/WriteAheadLog.cs"),
        ("Archival", "Interfaces"),
    ),
    "Meridian.Wpf": ProjectSeed(
        "Meridian.Wpf",
        "workstation-ui",
        "desktop-ui",
        "WPF desktop shell and workstation-facing desktop workflows.",
        ("WPF bug", "shell navigation", "desktop MVVM", "workspace flow"),
        ("wpf", "desktop", "shell", "viewmodel", "workspace"),
        ("src/Meridian.Wpf/App.xaml.cs", "src/Meridian.Wpf/MainWindow.xaml"),
        ("App.xaml.cs", "MainWindow.xaml", "ViewModels"),
    ),
    "Meridian.Ui.Services": ProjectSeed(
        "Meridian.Ui.Services",
        "workstation-ui",
        "ui-services",
        "Shared services that support UI workflows and state transitions.",
        ("ui services", "shared view state", "workflow services"),
        ("ui services", "viewmodel services", "shared state"),
        ("src/Meridian.Ui.Services",),
        ("",),
    ),
    "Meridian.Workstation.Abstractions": ProjectSeed(
        "Meridian.Workstation.Abstractions",
        "workstation-ui",
        "contracts",
        "ASP.NET-free seams shared by the workstation web adapter, extracted domain services, and the WPF host.",
        ("shared workstation seam", "endpoint contract", "serialization seam"),
        ("workstation abstractions", "shared seam"),
        ("src/Meridian.Workstation.Abstractions/Contracts",),
        ("Endpoints", "Contracts"),
    ),
    "Meridian.Ui.Shared": ProjectSeed(
        "Meridian.Ui.Shared",
        "workstation-ui",
        "shared-ui",
        "Shared UI components and contracts reused across interfaces.",
        ("shared component", "ui contract", "cross-ui reuse"),
        ("shared ui", "components", "contracts"),
        ("src/Meridian.Ui.Shared",),
        ("",),
    ),
    "Meridian.Ui.Dashboard": ProjectSeed(
        "Meridian.Ui.Dashboard",
        "workstation-ui",
        "browser-ui",
        "Browser workstation dashboard implemented with TypeScript and React.",
        ("browser workstation issue", "react component flow", "dashboard routing"),
        ("browser", "dashboard", "typescript", "react", "workstation"),
        (
            "src/Meridian.Ui/dashboard/package.json",
            "src/Meridian.Ui/dashboard/src/main.tsx",
        ),
        # `src/app.tsx` is lowercase on disk and owns the workstation shell and route table.
        # The former "src/App.tsx" spelling resolved only on case-insensitive filesystems, so
        # Linux generation silently produced a map without the application entrypoint.
        ("package.json", "src/main.tsx", "src/app.tsx"),
    ),
    "Meridian.Backtesting": ProjectSeed(
        "Meridian.Backtesting",
        "backtesting-research",
        "backtesting",
        "Replay engine and backtesting runtime for historical simulations.",
        ("backtesting engine", "replay flow", "historical simulation"),
        ("backtesting", "replay", "simulation", "research"),
        ("src/Meridian.Backtesting",),
        ("Program.cs",),
    ),
    "Meridian.Backtesting.Sdk": ProjectSeed(
        "Meridian.Backtesting.Sdk",
        "backtesting-research",
        "sdk",
        "Strategy SDK surface for backtesting and simulation integrations.",
        ("sdk integration", "strategy hooks", "backtesting api"),
        ("backtesting sdk", "strategy sdk", "interfaces"),
        ("src/Meridian.Backtesting.Sdk",),
        ("",),
    ),
    "Meridian.QuantScript": ProjectSeed(
        "Meridian.QuantScript",
        "backtesting-research",
        "strategy-analytics",
        "Strategy analytics and scripting layer for strategy development workflows.",
        ("quantscript", "strategy analytics workflow", "scripting"),
        ("strategy analytics", "script", "quant", "analytics"),
        ("src/Meridian.QuantScript",),
        ("Program.cs",),
    ),
    "Meridian.QuantScript.Worker": ProjectSeed(
        "Meridian.QuantScript.Worker",
        "backtesting-research",
        "worker",
        "Out-of-process QuantScript worker host that runs research scripts under process isolation.",
        ("quantscript worker startup", "script isolation"),
        ("quantscript worker", "script worker"),
        ("src/Meridian.QuantScript.Worker/Program.cs",),
        ("Program.cs",),
    ),
    "Meridian.Connectivity.Fix": ProjectSeed(
        "Meridian.Connectivity.Fix",
        "execution-risk",
        "connectivity",
        "FIX drop-copy session, journal, and execution-report admission. Drop copies are broker-reported evidence, not reconciled state.",
        ("drop-copy session", "execution report admission", "FIX journal"),
        ("drop copy", "drop-copy", "fix session", "execution report"),
        ("src/Meridian.Connectivity.Fix/FixExecutionReportAdmission.cs",),
        ("FixDropCopyEngine.cs", "FixExecutionReportAdmission.cs"),
    ),
    "Meridian.Execution": ProjectSeed(
        "Meridian.Execution",
        "execution-risk",
        "execution",
        "Execution engine and order-routing implementation layer.",
        ("order routing", "gateway issue", "execution flow"),
        ("execution", "orders", "gateway", "routing"),
        ("src/Meridian.Execution/Interfaces/IOrderGateway.cs",),
        ("Interfaces",),
    ),
    "Meridian.Execution.Sdk": ProjectSeed(
        "Meridian.Execution.Sdk",
        "execution-risk",
        "sdk",
        "Execution-facing abstractions shared by gateways and brokers.",
        ("execution sdk", "gateway contracts"),
        ("execution sdk", "gateway", "contracts"),
        ("src/Meridian.Execution.Sdk",),
        ("",),
    ),
    "Meridian.Risk": ProjectSeed(
        "Meridian.Risk",
        "execution-risk",
        "risk",
        "Pre-trade validation rules and risk orchestration layer.",
        ("risk rule", "pre-trade validation", "limit enforcement"),
        ("risk", "pre-trade", "validation", "rules"),
        ("src/Meridian.Risk/IRiskRule.cs",),
        ("IRiskRule.cs",),
    ),
    "Meridian.Strategies": ProjectSeed(
        "Meridian.Strategies",
        "execution-risk",
        "strategies",
        "Strategy lifecycle, run orchestration, and strategy persistence.",
        ("strategy run", "lifecycle issue", "strategy storage"),
        ("strategies", "lifecycle", "runs"),
        ("src/Meridian.Strategies/Interfaces/IStrategyLifecycle.cs",),
        ("Interfaces",),
    ),
    "Meridian.Domain": ProjectSeed(
        "Meridian.Domain",
        "domain-ledger-fsharp",
        "domain",
        "Core trading domain logic, collectors, and event-level behavior.",
        ("domain rules", "event modeling", "collector behavior"),
        ("domain", "collectors", "events"),
        ("src/Meridian.Domain",),
        ("Collectors",),
    ),
    "Meridian.FSharp": ProjectSeed(
        "Meridian.FSharp",
        "domain-ledger-fsharp",
        "fsharp-domain",
        "F# domain library and shared functional model implementations.",
        ("fsharp interop", "domain calculations", "functional models"),
        ("fsharp", "interop", "domain"),
        ("src/Meridian.FSharp",),
        ("Domain",),
    ),
    "Meridian.FSharp.Pricing": ProjectSeed(
        "Meridian.FSharp.Pricing",
        "domain-ledger-fsharp",
        "fsharp-domain",
        "Option pricing, calibration and fixed-income calculations.",
        ("option pricing", "yield curves"),
        ("fsharp", "pricing", "domain"),
        ("src/Meridian.FSharp.Pricing",),
        ("",),
    ),
    "Meridian.FSharp.Trading": ProjectSeed(
        "Meridian.FSharp.Trading",
        "domain-ledger-fsharp",
        "fsharp-domain",
        "Trading-focused F# domain models and calculations.",
        ("trading models", "fsharp trading logic"),
        ("fsharp", "trading", "domain"),
        ("src/Meridian.FSharp.Trading",),
        ("",),
    ),
    "Meridian.FSharp.Ledger": ProjectSeed(
        "Meridian.FSharp.Ledger",
        "domain-ledger-fsharp",
        "fsharp-domain",
        "Ledger-focused F# models and interop helpers.",
        ("ledger models", "fsharp ledger logic"),
        ("fsharp", "ledger", "interop"),
        ("src/Meridian.FSharp.Ledger",),
        ("",),
    ),
    "Meridian.FSharp.DirectLending.Aggregates": ProjectSeed(
        "Meridian.FSharp.DirectLending.Aggregates",
        "domain-ledger-fsharp",
        "fsharp-domain",
        "Direct lending aggregates and specialized financial domain behavior.",
        ("direct lending", "aggregate rules", "financial calculations"),
        ("direct lending", "fsharp", "aggregates"),
        ("src/Meridian.FSharp.DirectLending.Aggregates",),
        ("",),
    ),
    "Meridian.Ledger": ProjectSeed(
        "Meridian.Ledger",
        "domain-ledger-fsharp",
        "ledger",
        "Double-entry ledger implementation and accounting workflow support.",
        ("ledger issue", "posting flow", "accounting state"),
        ("ledger", "accounting", "posting"),
        ("src/Meridian.Ledger",),
        ("",),
    ),
    "Meridian.Mcp": ProjectSeed(
        "Meridian.Mcp",
        "mcp-integration",
        "mcp-host",
        "Stdio MCP host exposing Meridian tools, prompts, and resources for AI tooling.",
        ("mcp host", "new tool", "resource surface", "prompt integration"),
        ("mcp", "stdio", "tools", "resources", "prompts"),
        ("src/Meridian.Mcp/Program.cs",),
        ("Program.cs", "Tools", "Resources", "Prompts"),
    ),
}

SUBSYSTEM_SEEDS: dict[str, SubsystemSeed] = {
    "host-shell": SubsystemSeed(
        "host-shell",
        "Host and Composition",
        "Runtime startup, application composition, shared contracts, and cross-cutting infrastructure.",
        ("startup debugging", "service composition", "configuration", "shared contracts"),
        ("startup", "composition", "host", "contracts", "core"),
    ),
    "providers-data": SubsystemSeed(
        "providers-data",
        "Providers and Storage",
        "Provider contracts, adapter implementations, storage catalog, WAL, and archival behavior.",
        ("add provider", "provider bug", "storage regression", "catalog query"),
        ("provider", "adapter", "storage", "wal", "backfill"),
    ),
    "workstation-ui": SubsystemSeed(
        "workstation-ui",
        "Desktop and UI Workflows",
        "WPF desktop shell, shared UI services, and browser-facing UI surfaces.",
        ("wpf issue", "viewmodel routing", "workspace flow", "ui polish"),
        ("wpf", "ui", "viewmodel", "workspace", "desktop"),
    ),
    "backtesting-research": SubsystemSeed(
        "backtesting-research",
        "Backtesting and Strategy Analytics",
        "Replay engine, backtesting SDK, and strategy analytics workflows.",
        ("backtesting bug", "simulation", "strategy analytics scripting"),
        ("backtesting", "simulation", "strategy analytics", "quantscript"),
    ),
    "execution-risk": SubsystemSeed(
        "execution-risk",
        "Execution, Risk, and Strategies",
        "Order routing, gateways, risk rules, and strategy lifecycle management.",
        ("execution issue", "risk validation", "strategy lifecycle"),
        ("execution", "risk", "strategies", "gateway", "orders"),
    ),
    "domain-ledger-fsharp": SubsystemSeed(
        "domain-ledger-fsharp",
        "Domain, Ledger, and F#",
        "Core domain rules, F# interop, ledger logic, and direct lending aggregates.",
        ("fsharp interop", "domain rule", "ledger behavior", "direct lending"),
        ("domain", "fsharp", "ledger", "interop", "direct lending"),
    ),
    "mcp-integration": SubsystemSeed(
        "mcp-integration",
        "MCP Integration",
        "MCP hosts, tools, prompts, and resources that expose Meridian capabilities to LLMs.",
        ("mcp work", "new mcp tool", "resource routing"),
        ("mcp", "tool", "resource", "prompt", "server"),
    ),
}

DOC_CATALOG: list[dict[str, Any]] = [
    {
        "path": "src/Meridian.Mcp/README.md",
        "title": "Meridian MCP host and ledger tool routing",
        "area": "mcp",
        "whenToConsult": "When choosing an MCP tool, especially which read-only ledger tool answers a run-ledger or posted-books question.",
        "keywords": ["mcp", "ledger", "trial balance", "journal", "running balance", "completeness"],
    },
    {
        "path": "docs/reference/lifecycle-control-plane.md",
        "title": "Installed lifecycle control plane",
        "area": "runtime",
        "whenToConsult": "When debugging installed launcher commands, supervisor ownership, database startup, readiness, or receipts.",
        "keywords": ["launcher", "supervisor", "installed", "lifecycle", "readiness"],
    },
    {
        "path": "docs/operators/browser-workstation-installer.md",
        "title": "Consumer workstation installation",
        "area": "runtime",
        "whenToConsult": "When packaging, installing, repairing, or validating the consumer workstation.",
        "keywords": ["installer", "installed", "consumer", "payload", "repair"],
    },
    {
        "path": "docs/reference/verified-operation-outcomes.md",
        "title": "Verified operation outcomes",
        "area": "runtime",
        "whenToConsult": "When changing request-bound launcher receipts, terminal outcome validation, or recovery evidence.",
        "keywords": ["launcher", "supervisor", "lifecycle", "startup receipt", "verified outcome"],
    },
    {
        "path": "CLAUDE.md",
        "title": "Root project context",
        "area": "root-context",
        "whenToConsult": "Before any substantial change for commands, architecture, and repo-wide conventions.",
        "keywords": ["overview", "commands", "architecture", "conventions"],
    },
    {
        "path": "docs/ai/README.md",
        "title": "AI resource index",
        "area": "ai-navigation",
        "whenToConsult": "When deciding which AI guide, agent, or prompt to read next.",
        "keywords": ["ai", "index", "navigation", "guidance"],
    },
    {
        "path": "docs/ai/ai-known-errors.md",
        "title": "Known AI errors",
        "area": "guardrails",
        "whenToConsult": "Before changes in areas where AI mistakes recur and after fixing a new AI-caused issue.",
        "keywords": ["errors", "guardrails", "pitfalls", "prevention"],
    },
    {
        "path": "docs/ai/navigation/README.md",
        "title": "AI navigation workflow",
        "area": "ai-navigation",
        "whenToConsult": "When orienting an assistant to a task or deciding how to route work across subsystems.",
        "keywords": ["navigation", "orientation", "routing", "repo map"],
    },
    {
        "path": "docs/ai/claude/CLAUDE.providers.md",
        "title": "Provider implementation guide",
        "area": "providers",
        "whenToConsult": "When working on market data providers, adapter contracts, or provider-facing tests.",
        "keywords": ["providers", "adapter", "backfill", "market data"],
    },
    {
        "path": "docs/ai/claude/CLAUDE.storage.md",
        "title": "Storage guide",
        "area": "storage",
        "whenToConsult": "When touching WAL, archival, cataloging, or persistent sink behavior.",
        "keywords": ["storage", "wal", "archival", "sink"],
    },
    {
        "path": "docs/ai/claude/CLAUDE.testing.md",
        "title": "Testing guide",
        "area": "testing",
        "whenToConsult": "When adding or repairing tests, especially across C#, F#, UI, or provider layers.",
        "keywords": ["tests", "xunit", "coverage", "qa"],
    },
    {
        "path": "docs/ai/claude/CLAUDE.fsharp.md",
        "title": "F# interop guide",
        "area": "fsharp",
        "whenToConsult": "When tracing domain behavior into F# projects or extending interop boundaries.",
        "keywords": ["fsharp", "interop", "domain"],
    },
    {
        "path": "docs/engineering/plans/wpf-web-ui-alignment-plan.md",
        "title": "WPF web-UI alignment plan",
        "area": "ui",
        "whenToConsult": "When a task affects workflow-centric desktop or workspace experiences.",
        "keywords": ["workstation", "wpf", "workspace", "migration"],
    },
    {
        "path": "docs/development/provider-implementation.md",
        "title": "Provider implementation developer guide",
        "area": "providers",
        "whenToConsult": "When scaffolding or reviewing provider work from outside the AI guides.",
        "keywords": ["provider", "implementation", "adapter"],
    },
]

SYMBOL_CATALOG: list[dict[str, Any]] = [
    {
        "name": "IMarketDataClient",
        "kind": "interface",
        "path": "src/Meridian.ProviderSdk/IMarketDataClient.cs",
        "project": "Meridian.ProviderSdk",
        "reason": "Primary entrypoint for streaming provider work.",
        "keywords": ["provider", "streaming", "market data"],
    },
    {
        "name": "IHistoricalDataProvider",
        "kind": "interface",
        "path": "src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs",
        "project": "Meridian.Infrastructure",
        "reason": "Primary contract for historical/backfill providers.",
        "keywords": ["provider", "historical", "backfill"],
    },
    {
        "name": "MarketDataJsonContext",
        "kind": "json-context",
        "path": "src/Meridian.Core/Serialization/MarketDataJsonContext.cs",
        "project": "Meridian.Core",
        "reason": "Source-generated JSON context used in hot-path and provider serialization.",
        "keywords": ["json", "serialization", "adr-014"],
    },
    {
        "name": "EventPipeline",
        "kind": "pipeline",
        "path": "src/Meridian.Application/Pipeline/EventPipeline.cs",
        "project": "Meridian.Application",
        "reason": "High-signal coordination point for runtime event flow.",
        "keywords": ["pipeline", "events", "runtime"],
    },
    {
        "name": "WriteAheadLog",
        "kind": "storage",
        "path": "src/Meridian.Storage/Archival/WriteAheadLog.cs",
        "project": "Meridian.Storage",
        "reason": "Authoritative WAL implementation for durability and storage integrity work.",
        "keywords": ["storage", "wal", "durability"],
    },
    {
        "name": "AtomicFileWriter",
        "kind": "storage",
        "path": "src/Meridian.Storage/Archival/AtomicFileWriter.cs",
        "project": "Meridian.Storage",
        "reason": "Crash-safe file write boundary used by storage-sensitive changes.",
        "keywords": ["storage", "file io", "durability"],
    },
    {
        "name": "IOrderGateway",
        "kind": "interface",
        "path": "src/Meridian.Execution/Interfaces/IOrderGateway.cs",
        "project": "Meridian.Execution",
        "reason": "Primary execution abstraction for routing order-flow investigations.",
        "keywords": ["execution", "orders", "gateway"],
    },
    {
        "name": "IRiskRule",
        "kind": "interface",
        "path": "src/Meridian.Risk/IRiskRule.cs",
        "project": "Meridian.Risk",
        "reason": "Key contract for pre-trade risk validation work.",
        "keywords": ["risk", "validation", "rules"],
    },
    {
        "name": "IStrategyLifecycle",
        "kind": "interface",
        "path": "src/Meridian.Strategies/Interfaces/IStrategyLifecycle.cs",
        "project": "Meridian.Strategies",
        "reason": "Primary lifecycle abstraction for strategy run work.",
        "keywords": ["strategy", "lifecycle", "runs"],
    },
    {
        "name": "MainWindow",
        "kind": "wpf-shell",
        "path": "src/Meridian.Wpf/MainWindow.xaml",
        "project": "Meridian.Wpf",
        "reason": "Desktop shell entrypoint for WPF workflow and navigation issues.",
        "keywords": ["wpf", "shell", "desktop"],
    },
    {
        "name": "LedgerTools",
        "kind": "mcp-tools",
        "path": "src/Meridian.Mcp/Tools/LedgerTools.cs",
        "project": "Meridian.Mcp",
        "reason": "Read-only MCP tools for run ledgers (runId) and posted books (periodId); they call the workstation API.",
        "keywords": ["ledger", "trial balance", "journal", "running balance", "completeness", "mcp"],
    },
    {
        "name": "Program",
        "kind": "mcp-entrypoint",
        "path": "src/Meridian.Mcp/Program.cs",
        "project": "Meridian.Mcp",
        "reason": "Registration point for MCP tools, resources, and prompts.",
        "keywords": ["mcp", "stdio", "registration"],
    },
]

TASK_ROUTE_SEEDS: list[dict[str, Any]] = [
    {
        "id": "installed-runtime",
        "title": "Consumer launcher, lifecycle supervisor, and installation",
        "description": "Use when auditing or debugging the installed entrypoint, request-bound startup receipts, host/database ownership, or consumer installation.",
        "keywords": ["launcher", "supervisor", "installed", "installer", "consumer", "lifecycle", "startup receipt"],
        "subsystems": ["host-shell"],
        "startProjects": ["Meridian.Launcher", "Meridian.LifecycleSupervisor", "Meridian.Setup"],
        "startSymbols": [],
        "docs": [
            "docs/reference/lifecycle-control-plane.md",
            "docs/reference/verified-operation-outcomes.md",
            "docs/operators/browser-workstation-installer.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "provider-work",
        "title": "Provider implementation and provider bugs",
        "description": "Use when adding, debugging, or reviewing streaming, historical, or symbol-search providers.",
        "keywords": ["provider", "adapter", "backfill", "market data", "symbol search"],
        "subsystems": ["providers-data"],
        "startProjects": ["Meridian.ProviderSdk", "Meridian.Infrastructure", "Meridian.Storage"],
        "startSymbols": ["IMarketDataClient", "IHistoricalDataProvider", "MarketDataJsonContext"],
        "docs": [
            "docs/ai/claude/CLAUDE.providers.md",
            "docs/development/provider-implementation.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-provider-builder",
        "recommendedAgent": "provider-builder-agent",
    },
    {
        "id": "browser-workstation",
        "title": "Browser workstation and dashboard UI issues",
        "description": "Use when the task touches TypeScript/React dashboard screens, browser routing, operator interactions, or workstation UI state in src/Meridian.Ui/dashboard.",
        "keywords": ["browser", "dashboard", "typescript", "react", "workstation", "ui"],
        "subsystems": ["workstation-ui"],
        "startProjects": ["Meridian.Ui.Dashboard", "Meridian.Ui.Services", "Meridian.Ui.Shared"],
        "startSymbols": [],
        "docs": [
            "docs/ai/navigation/README.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-browser-workstation",
        "recommendedAgent": "software-engineer-agent-v1",
    },
    {
        "id": "wpf-workflow",
        "title": "WPF and workstation workflow issues",
        "description": "Use when the task involves shell navigation, workspace composition, desktop view models, or desktop UX flows.",
        "keywords": ["wpf", "desktop", "workspace", "viewmodel", "shell"],
        "subsystems": ["workstation-ui"],
        "startProjects": ["Meridian.Wpf", "Meridian.Ui.Services", "Meridian.Ui.Shared", "Meridian"],
        "startSymbols": ["MainWindow"],
        "docs": [
            "docs/engineering/plans/wpf-web-ui-alignment-plan.md",
            "docs/development/desktop-testing-guide.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-wpf-workstation",
        "recommendedAgent": "software-engineer-agent-v1",
    },
    {
        "id": "storage-investigation",
        "title": "Storage and WAL investigations",
        "description": "Use when tracing archival bugs, sink registration, WAL sequencing, or storage catalog behavior.",
        "keywords": ["storage", "wal", "archival", "catalog", "sink"],
        "subsystems": ["providers-data"],
        "startProjects": ["Meridian.Storage", "Meridian.Application"],
        "startSymbols": ["WriteAheadLog", "AtomicFileWriter", "EventPipeline"],
        "docs": [
            "docs/ai/claude/CLAUDE.storage.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "mcp-surface",
        "title": "MCP tools, prompts, and resources",
        "description": "Use when adding or debugging MCP host behavior, prompt registration, or stdio tool/resource exposure.",
        "keywords": ["mcp", "tool", "resource", "prompt", "server"],
        "subsystems": ["mcp-integration"],
        "startProjects": ["Meridian.Mcp"],
        "startSymbols": ["Program"],
        "docs": [
            "docs/ai/navigation/README.md",
            "docs/ai/README.md",
        ],
        "recommendedSkill": "meridian-repo-navigation",
        "recommendedAgent": "repo-navigation-agent",
    },
    {
        "id": "ledger-mcp-reads",
        "title": "Accounting, posting controls, and ledger reads",
        "description": "Use for event-based accounting design, posting-control or projection/replay review, or answering a question from a strategy run's ledger or the posted books with the read-only ledger MCP tools.",
        "keywords": ["ledger", "accounting", "posting", "trial balance", "journal", "running balance", "completeness", "posted", "integrity", "reversal", "period lock", "projection", "replay"],
        "subsystems": ["mcp-integration", "domain-ledger-fsharp"],
        "startProjects": ["Meridian.Mcp", "Meridian.Ledger"],
        "startSymbols": ["LedgerTools"],
        "docs": [
            "src/Meridian.Mcp/README.md",
            "docs/ai/context/accounting-context.md",
        ],
        "recommendedSkill": "meridian-accounting",
        "recommendedAgent": "repo-navigation-agent",
    },
    {
        "id": "order-execution",
        "title": "Order management, gateways, and paper or live execution",
        "description": "Use for order intents, the order management system, brokerage or paper gateways, fills, amendments, cancellation, and the kill switch. An accepted request is not a confirmed external outcome, and a strategy signal is not an authorized order.",
        "keywords": ["order", "orders", "oms", "order management", "execution", "gateway", "paper trading", "kill switch", "amendment", "cancellation", "brokerage"],
        "subsystems": ["execution-risk"],
        "startProjects": ["Meridian.Execution", "Meridian.Execution.Sdk"],
        "startSymbols": ["IOrderGateway"],
        "docs": [
            "src/Meridian.Execution/README.md",
            "docs/domain/strategy-order-execution.md",
            "docs/reference/oms-ems-integration.md",
            "docs/reference/high-consequence-api-contracts.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "pre-trade-risk",
        "title": "Pre-trade risk rules, limits, and circuit breakers",
        "description": "Use for risk rule changes, exposure or position limits, margin and buying-power checks, and circuit-breaker behavior. Buying power is not available cash, and passing a risk rule does not authorize execution.",
        "keywords": ["risk", "pre-trade", "risk rule", "risk limit", "position limit", "exposure limit", "circuit breaker", "margin", "buying power"],
        "subsystems": ["execution-risk"],
        "startProjects": ["Meridian.Risk", "Meridian.Execution"],
        "startSymbols": ["IRiskRule"],
        "docs": [
            "src/Meridian.Risk/README.md",
            "docs/domain/strategy-order-execution.md",
            "docs/domain/brokerage-account-snapshot.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "backtesting-work",
        "title": "Backtesting engine, fill models, and research runs",
        "description": "Use for the replay engine, fill and slippage models, walk-forward and batch runs, preflight, and QuantScript research. Simulated results are not actual results; keep point-in-time inputs and corporate-action adjustment explicit.",
        "keywords": ["backtest", "backtests", "backtesting", "fill model", "slippage", "walk-forward", "simulation", "quantscript", "preflight", "decision study"],
        "subsystems": ["backtesting-research"],
        "startProjects": ["Meridian.Backtesting", "Meridian.Backtesting.Sdk", "Meridian.QuantScript"],
        "startSymbols": [],
        "docs": [
            "src/Meridian.Backtesting/README.md",
            "docs/reference/backtest-preflight-and-stage-telemetry.md",
            "docs/reference/decision-studies.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "strategy-lifecycle",
        "title": "Strategy runs, reviews, and promotion",
        "description": "Use for strategy run storage, run review and the review queue, revision assessment, paper sessions, and the promotion gate. Promotion eligibility is not execution authority.",
        "keywords": ["strategy", "strategies", "promotion", "strategy run", "run review", "review queue", "paper session", "revision"],
        "subsystems": ["execution-risk"],
        "startProjects": ["Meridian.Strategies", "Meridian.Mcp"],
        "startSymbols": ["IStrategyLifecycle"],
        "docs": [
            "src/Meridian.Strategies/README.md",
            "docs/reference/strategy-promotion-history.md",
            "docs/domain/strategy-order-execution.md",
            "src/Meridian.Mcp/README.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "security-master",
        "title": "Security Master, identifiers, and corporate actions",
        "description": "Use for security identity and revisions, identifier resolution, asset packs, and corporate-action cases. An identifier is not an identity, a raw price is not an adjusted price, and an announced corporate action is not a posted one.",
        "keywords": ["security master", "corporate action", "corporate actions", "stock split", "dividend", "identifier", "isin", "cusip", "figi", "asset pack", "symbol resolution"],
        "subsystems": ["instrument-economics"],
        "startProjects": ["Meridian.Application", "Meridian.Contracts", "Meridian.Storage"],
        "startPaths": [
            "src/Meridian.Application/SecurityMaster",
            "src/Meridian.Contracts/SecurityMaster",
            "src/Meridian.Storage/SecurityMaster",
        ],
        "startSymbols": [],
        "docs": [
            "docs/domain/security.md",
            "docs/domain/corporate-action-case.md",
            "docs/domain/security-asset-pack-admission.md",
            "docs/reference/security-master-exchange.md",
        ],
        "recommendedSkill": "meridian-code-review",
        "recommendedAgent": "code-review-agent",
    },
    {
        "id": "direct-lending",
        "title": "Direct lending servicing, accruals, and facilities",
        "description": "Use for loan and facility servicing, accruals, servicer statements, and the direct-lending aggregates. A financing liability is not economic exposure, a projected accrual is not a posted journal, and nothing here authorizes a drawdown or repayment.",
        "keywords": ["direct lending", "lending", "loan", "loans", "facility", "drawdown", "accrual", "accruals", "servicer statement", "servicing", "repayment", "borrowing", "covenant"],
        "subsystems": ["domain-ledger-fsharp"],
        "startProjects": ["Meridian.FSharp.DirectLending.Aggregates", "Meridian.Application", "Meridian.Contracts", "Meridian.Storage"],
        "startPaths": [
            "src/Meridian.Application/DirectLending",
            "src/Meridian.Contracts/DirectLending",
            "src/Meridian.Storage/DirectLending",
            "src/Meridian.FSharp.DirectLending.Aggregates",
        ],
        "startSymbols": [],
        "docs": [
            "src/Meridian.FSharp.DirectLending.Aggregates/README.md",
            "docs/operators/cash-and-collateral.md",
            "docs/ai/context/accounting-context.md",
        ],
        "recommendedSkill": "meridian-accounting",
        "recommendedAgent": "repo-navigation-agent",
    },
    {
        "id": "ci-workflows",
        "title": "GitHub Actions, the quality gate, and CI ratchets",
        "description": "Use for a red check, workflow or composite-action edits, ratchet failures, and CI governance. CI governance changes require human review.",
        "keywords": ["ci", "github actions", "quality-gate", "quality gate", "workflow hygiene", "red check", "ratchet", "dependabot"],
        "subsystems": [],
        "startProjects": [],
        "startSymbols": [],
        "docs": [
            "docs/engineering/ci-cd-optimization.md",
            "docs/ai/claude/CLAUDE.actions.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-ci-cd",
        "recommendedAgent": "bug-fix-agent",
    },
    {
        "id": "documentation",
        "title": "Documentation, generated docs, and AI guidance",
        "description": "Use when updating or reconciling docs, READMEs, generated documentation, or assistant guidance. Change the generator or source, not a generated output.",
        "keywords": ["docs", "documentation", "readme", "stale docs", "generated docs", "guidance"],
        "subsystems": [],
        "startProjects": [],
        "startSymbols": [],
        "docs": [
            "docs/README.md",
            "docs/documentation-ownership.md",
            "docs/engineering/generated-output-delivery.md",
        ],
        "recommendedSkill": "meridian-docs",
        "recommendedAgent": "documentation-agent",
    },
    {
        "id": "test-writing",
        "title": "Writing and repairing tests",
        "description": "Use when the task is test coverage itself: missing regression tests, a flaky test, fixtures, or proving how Meridian handles a scenario. A run that executed zero tests is not evidence.",
        "keywords": ["unit test", "unit tests", "regression test", "regression tests", "test coverage", "missing coverage", "flaky test", "flaky", "xunit", "test fixture"],
        "subsystems": [],
        "startProjects": [],
        "startSymbols": [],
        "docs": [
            "docs/ai/claude/CLAUDE.testing.md",
            "docs/ai/ai-known-errors.md",
        ],
        "recommendedSkill": "meridian-test-writer",
        "recommendedAgent": "test-writer-agent",
    },
]


# Curated workflows select canonical source-module IDs; path, purpose and README
# come from the existing registry. This is a routing selection, not a second project inventory.
FINANCIAL_ROUTES: tuple[dict[str, Any], ...] = (
    {
        "id": "accounting-operations",
        "title": "Accounting preparation, reconciliation, and close",
        "description": "Trace governed accounting preparation and reconciliation into the ledger without treating projections as posted journals.",
        "modules": ("SRC-DESIGN-FINANCIAL-OPERATIONS", "SRC-STORAGE-ACCOUNTING"),
        "keywords": ("financial operations", "accounting preparation", "reconciliation", "reconcile", "bank statement", "break queue", "close", "book context"),
        "docs": ("docs/ai/context/accounting-context.md", "docs/domain/account-and-book-scopes.md"),
        "relatedSubsystems": ("domain-ledger-fsharp",),
        "relatedProjects": ("Meridian.Ledger",),
        "skill": "meridian-accounting",
    },
    {
        "id": "instrument-economics",
        "title": "Instrument economics, reference data, and cash-flow projections",
        "description": "Find security-keyed economic projections and classification owners; projected cash flows do not authorize ledger posting or execution.",
        "modules": ("SRC-DESIGN-INSTRUMENTS", "SRC-DESIGN-REFERENCE-DATA"),
        "keywords": ("instrument economics", "cash flow", "cash-flow", "asset operations", "reference data", "security", "instrument"),
        "docs": ("docs/domain/security.md", "docs/domain/contractual-cash-flow-projection.md"),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "governed-reporting",
        "title": "Governed reporting, retained populations, and shared read models",
        "description": "Trace report generation, retained ledger evidence, and shared reporting reads while preserving release and restatement authority.",
        "modules": ("SRC-DESIGN-REPORTING", "SRC-REPORTING-READMODELS", "SRC-DESIGN-DOCUMENTS"),
        "keywords": ("reporting", "report writer", "report pack", "retained population", "restatement", "report generation"),
        "docs": ("docs/architecture/module-map.md", "docs/domain/operational-evidence-graph.md"),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "portfolio-records",
        "title": "Portfolio records, positions, and account snapshots",
        "description": "Find the owners of positions, holdings, account records, statement intake, and broker or margin snapshots. A broker-reported balance is not a reconciled balance, buying power is not available cash, and a missing value is not zero.",
        "modules": ("SRC-DESIGN-PORTFOLIO-RECORDS",),
        "keywords": ("portfolio records", "portfolio", "position", "positions", "holdings", "fund account", "statement intake", "margin snapshot", "account snapshot", "account readiness"),
        "docs": ("docs/domain/brokerage-account-snapshot.md", "docs/domain/account-and-book-scopes.md"),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "entities-identity",
        "title": "Fund structure, legal entities, and scoped access",
        "description": "Trace organizations, funds, entities, and the identity, role, and session contracts that scope access to them. A signed-in operator is not thereby authorized for an account, and a permitted role does not approve an individual action.",
        "modules": ("SRC-DESIGN-ENTITIES", "SRC-DESIGN-IDENTITY"),
        "keywords": ("fund structure", "legal entity", "entities", "organization", "identity", "scoped access", "user permission", "permissions", "role", "session", "authorization"),
        "docs": ("docs/domain/account-and-book-scopes.md", "docs/reference/high-consequence-api-contracts.md"),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "audit-evidence",
        "title": "Audit evidence, compliance checks, and retained lineage",
        "description": "Find evidence packets, immutable audit hashes, compliance policy checks, and access-review records. Evidence records what happened; reading or exporting it approves nothing.",
        "modules": ("SRC-DESIGN-AUDIT",),
        "keywords": ("audit", "audit trail", "evidence packet", "compliance", "access review", "lineage", "retained manifest"),
        "docs": ("docs/domain/operational-evidence-graph.md", "docs/domain/account-oversight-evidence.md"),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "data-integration",
        "title": "Ingestion, canonicalization, and data quality",
        "description": "Trace ETL jobs, event canonicalization, historical market-data queries, and data-quality and SLA monitoring. Keep the time data became available separate from the time it describes, and report a gap as a gap.",
        "modules": ("SRC-DESIGN-DATA-INTEGRATION",),
        "keywords": ("data integration", "etl", "ingestion", "canonicalization", "data quality", "data-quality", "clock skew", "data loss", "sla"),
        "docs": ("docs/architecture/module-map.md",),
        "relatedSubsystems": ("providers-data",),
        "relatedProjects": (),
    },
    {
        "id": "portfolio-optimization",
        "title": "Governed optimization, allocation, and lot relief",
        "description": "Use for the HiGHS-backed optimizer, portfolio construction, cash-flow matching, and tax-lot relief. An optimal solution is a proposal; it is not an order and carries no authority to trade.",
        "modules": ("SRC-OPTIMIZATION",),
        "keywords": ("optimization", "optimizer", "solver", "highs", "minimum variance", "expected shortfall", "lot relief", "tax lot", "allocation"),
        "docs": ("docs/architecture/module-map.md",),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "operator-workflows",
        "title": "Operator workflows, runbooks, and environment design",
        "description": "Find workflow definitions, operator actions, presets, and runbook execution. A runbook step being available does not mean the operator may take it.",
        "modules": ("SRC-DESIGN-WORKFLOW",),
        "keywords": ("runbook", "runbooks", "operator action", "workflow definition", "preset", "environment design", "continuity path"),
        "docs": ("docs/architecture/module-map.md",),
        "relatedSubsystems": (),
        "relatedProjects": (),
    },
    {
        "id": "platform-runtime",
        "title": "Platform runtime policy, scheduling, and coordination",
        "description": "Use for runtime mode resolution, operational scheduling and trading-calendar policy, cluster leases, and coordinator election.",
        "modules": ("SRC-DESIGN-PLATFORM",),
        "keywords": ("platform", "runtime policy", "runtime mode", "scheduling", "trading calendar", "cluster lease", "coordinator election", "split-brain"),
        "docs": ("docs/architecture/module-map.md", "docs/domain/business-day-calendar.md"),
        "relatedSubsystems": ("host-shell",),
        "relatedProjects": (),
    },
)


def discover_financial_modules(root: Path) -> list[tuple[dict[str, Any], dict[str, Any]]]:
    """Resolve curated workflows from current, existing registered source owners."""
    registry = root / "docs/source/data/source-modules.yml"
    if not registry.is_file():
        return []
    # PyYAML is already the required parser for the source registry and docs automation.
    import yaml

    payload = yaml.safe_load(registry.read_text(encoding="utf-8"))
    if not isinstance(payload, dict) or not isinstance(payload.get("modules"), list):
        raise ValueError(f"Invalid source-module registry: {registry}")
    modules = {module["id"]: module for module in payload["modules"] if isinstance(module, dict) and "id" in module}
    result = []
    for route in FINANCIAL_ROUTES:
        for identifier in route["modules"]:
            module = modules.get(identifier)
            if module is None:
                continue
            # Only actual source owners with a retained README can become navigation routes.
            path = module.get("path", "")
            readme = module.get("readme", "")
            if (not isinstance(path, str) or not path.startswith("src/")
                    or not isinstance(readme, str) or not readme
                    or not (root / path).resolve().is_relative_to(root.resolve())
                    or not (root / readme).resolve().is_relative_to(root.resolve())
                    or not (root / path).is_dir() or not (root / readme).is_file()):
                continue
            result.append((route, module))
    return result


def build_financial_routes(root: Path, projects: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Add useful domain routes without changing any existing curated route."""
    modules = discover_financial_modules(root)
    known = {project["name"] for project in projects}
    routes = []
    for route in FINANCIAL_ROUTES:
        selected = [module for owner, module in modules if owner["id"] == route["id"]]
        if not selected:
            continue
        starts = [project["name"] for module in selected for project in projects if project["path"] == module["path"]]
        if not starts:
            continue
        docs = [module["readme"] for module in selected]
        docs.extend(path for path in route["docs"] if (root / path).is_file())
        routes.append({
            "id": route["id"], "title": route["title"], "description": route["description"],
            "keywords": list(route["keywords"]),
            "subsystems": [route["id"], *route["relatedSubsystems"]],
            "subsystemTitles": [route["title"], *[SUBSYSTEM_SEEDS[key].title for key in route["relatedSubsystems"]]],
            "startProjects": list(dict.fromkeys(starts + [name for name in route["relatedProjects"] if name in known])),
            "startPaths": [],
            "startSymbols": [], "authoritativeDocs": list(dict.fromkeys(docs)),
            "recommendedSkill": route.get("skill", "meridian-code-review"), "recommendedAgent": "code-review-agent",
        })
    return routes


def now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Generate Meridian AI navigation artifacts.")
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root.")
    parser.add_argument("--json-output", type=Path, required=True, help="Path to JSON output.")
    parser.add_argument("--markdown-output", type=Path, required=True, help="Path to markdown output.")
    parser.add_argument("--recent-changes-output", type=Path, help="Optional path to recent changes markdown output.")
    parser.add_argument(
        "--recent-days",
        type=int,
        default=DEFAULT_RECENT_CHANGES_DAYS,
        help=f"Lookback window in days for recent source changes (default: {DEFAULT_RECENT_CHANGES_DAYS}).",
    )
    parser.add_argument(
        "--recent-limit",
        type=int,
        default=DEFAULT_RECENT_CHANGES_LIMIT,
        help=f"Maximum number of recent source files to track (default: {DEFAULT_RECENT_CHANGES_LIMIT}).",
    )
    parser.add_argument("--summary", action="store_true", help="Print a short summary to stdout.")
    return parser.parse_args()


def repo_relative(root: Path, path: Path) -> str:
    return path.resolve().relative_to(root.resolve()).as_posix()


def parse_project_references(project_file: Path) -> list[str]:
    try:
        tree = ET.parse(project_file)
    except ET.ParseError:
        return []

    refs: list[str] = []
    for item in tree.findall(".//ProjectReference"):
        include = item.attrib.get("Include")
        if not include:
            continue
        # .csproj ProjectReference Include paths use Windows-style backslash separators.
        # Normalize to forward slashes so path resolution (and .stem) works cross-platform;
        # otherwise on non-Windows hosts the backslashes are treated as literal filename
        # characters and .stem yields the raw "..\Name\Name" string instead of the project name.
        include = include.replace("\\", "/")
        target = (project_file.parent / include).resolve()
        refs.append(target.stem)
    return sorted(set(refs))


def find_entrypoints(root: Path, project_dir: Path, preferred_names: tuple[str, ...]) -> list[str]:
    found: list[str] = []
    for preferred in preferred_names:
        if not preferred:
            continue
        candidate = project_dir / preferred
        if candidate.exists():
            found.append(repo_relative(root, candidate))
            continue
        matches = sorted(project_dir.rglob(preferred))
        if matches:
            found.append(repo_relative(root, matches[0]))

    if found:
        return found

    fallbacks = [
        *sorted(project_dir.rglob("Program.cs")),
        *sorted(project_dir.rglob("App.xaml.cs")),
        *sorted(project_dir.rglob("MainWindow.xaml")),
    ]
    if fallbacks:
        return [repo_relative(root, path) for path in fallbacks[:3]]

    return [repo_relative(root, project_dir)]


NON_PROJECT_SEED_PATHS: dict[str, str] = {
    "Meridian.Ui.Dashboard": "src/Meridian.Ui/dashboard",
}


def _build_project_record(
    root: Path,
    project_name: str,
    project_dir: Path,
    seed: ProjectSeed,
    project_references: list[str],
) -> dict[str, Any]:
    entrypoints = find_entrypoints(root, project_dir, seed.preferred_entrypoints)
    existing_contracts = [path for path in seed.key_contracts if (root / path).exists()]
    related_docs = [
        doc["path"]
        for doc in DOC_CATALOG
        if any(keyword in " ".join(doc["keywords"]).lower() for keyword in seed.keywords[:3])
    ]

    return {
        "name": project_name,
        "path": repo_relative(root, project_dir),
        "kind": seed.kind,
        "subsystem": seed.subsystem,
        "summary": seed.summary,
        "commonTasks": list(seed.common_tasks),
        "keywords": sorted(set(seed.keywords)),
        "entrypoints": entrypoints,
        "keyContracts": existing_contracts,
        "projectReferences": project_references,
        "relatedDocs": related_docs,
    }


def discover_projects(root: Path) -> list[dict[str, Any]]:
    projects: list[dict[str, Any]] = []
    project_files = sorted(root.glob("src/*/*.csproj")) + sorted(root.glob("src/*/*.fsproj"))
    for project_file in project_files:
        project_name = project_file.stem
        seed = PROJECT_SEEDS.get(project_name)
        if seed is None:
            continue

        projects.append(
            _build_project_record(
                root=root,
                project_name=project_name,
                project_dir=project_file.parent,
                seed=seed,
                project_references=parse_project_references(project_file),
            )
        )

    for route, module in discover_financial_modules(root):
        project_dir = root / module["path"]
        for project_file in sorted([*project_dir.glob("*.csproj"), *project_dir.glob("*.fsproj")]):
            if any(project["name"] == project_file.stem for project in projects):
                continue
            projects.append({
                "name": project_file.stem, "path": module["path"], "kind": "source-module",
                "subsystem": route["id"], "summary": module.get("purpose", module.get("name", project_file.stem)),
                "commonTasks": [route["title"]], "keywords": list(route["keywords"]),
                "entrypoints": [module["readme"]], "keyContracts": [module["path"]],
                "projectReferences": parse_project_references(project_file), "relatedDocs": [module["readme"]],
            })

    for project_name, relative_path in NON_PROJECT_SEED_PATHS.items():
        if any(project["name"] == project_name for project in projects):
            continue
        seed = PROJECT_SEEDS.get(project_name)
        if seed is None:
            continue
        project_dir = root / relative_path
        if not project_dir.exists():
            continue
        projects.append(
            _build_project_record(
                root=root,
                project_name=project_name,
                project_dir=project_dir,
                seed=seed,
                project_references=[],
            )
        )

    return projects


def _project_files(root: Path, area: str) -> list[Path]:
    files = sorted(root.glob(f"{area}/*/*.csproj")) + sorted(root.glob(f"{area}/*/*.fsproj"))
    return sorted(
        (path for path in files if not EXCLUDED_PARTS.intersection(path.relative_to(root).parts)),
        key=lambda path: path.stem,
    )


def discover_project_index(root: Path) -> list[dict[str, Any]]:
    """List every src/ and tests/ project, catalogued or not.

    ``discover_projects`` keeps curated seeds and selected registry-backed financial owners.
    This index never drops a project: other unseeded ones carry ``catalogued: False``
    and ``subsystem: None`` so the gap stays visible.
    Selected financial routes also resolve their owners from the source registry.
    """
    financial = {module["path"]: route["id"] for route, module in discover_financial_modules(root)}
    source_files = _project_files(root, "src")
    source_names = {path.stem for path in source_files} | set(NON_PROJECT_SEED_PATHS)
    index: list[dict[str, Any]] = []

    for path in source_files:
        seed = PROJECT_SEEDS.get(path.stem)
        index.append(
            {
                "name": path.stem,
                "path": repo_relative(root, path.parent),
                "area": "source",
                "catalogued": seed is not None or repo_relative(root, path.parent) in financial,
                "subsystem": seed.subsystem if seed else financial.get(repo_relative(root, path.parent)),
                "projectReferences": parse_project_references(path),
            }
        )

    for name, relative_path in NON_PROJECT_SEED_PATHS.items():
        seed = PROJECT_SEEDS.get(name)
        if any(item["name"] == name for item in index) or not (root / relative_path).exists():
            continue
        index.append(
            {
                "name": name,
                "path": relative_path,
                "area": "source",
                "catalogued": seed is not None,
                "subsystem": seed.subsystem if seed else None,
                "projectReferences": [],
            }
        )

    for path in _project_files(root, "tests"):
        references = parse_project_references(path)
        index.append(
            {
                "name": path.stem,
                "path": repo_relative(root, path.parent),
                "area": "test",
                "projectReferences": references,
                "covers": [name for name in references if name in source_names],
            }
        )

    return index


def discover_documents(root: Path) -> list[dict[str, Any]]:
    docs: list[dict[str, Any]] = []
    for item in DOC_CATALOG:
        path = root / item["path"]
        if not path.exists():
            continue

        docs.append(
            {
                "path": item["path"],
                "title": item["title"],
                "area": item["area"],
                "whenToConsult": item["whenToConsult"],
                "keywords": item["keywords"],
            }
        )
    return docs


def discover_symbols(root: Path) -> list[dict[str, Any]]:
    symbols: list[dict[str, Any]] = []
    for item in SYMBOL_CATALOG:
        if not (root / item["path"]).exists():
            continue

        symbols.append(dict(item))
    return symbols


def build_subsystems(projects: list[dict[str, Any]], docs: list[dict[str, Any]]) -> list[dict[str, Any]]:
    docs_by_keyword = " ".join(doc["path"] + " " + " ".join(doc["keywords"]) for doc in docs).lower()
    result: list[dict[str, Any]] = []

    seeds = dict(SUBSYSTEM_SEEDS)
    for route in FINANCIAL_ROUTES:
        seeds[route["id"]] = SubsystemSeed(
            route["id"], route["title"], route["description"], (route["title"],), tuple(route["keywords"])
        )
    for subsystem_id, seed in seeds.items():
        subsystem_projects = [project for project in projects if project["subsystem"] == subsystem_id]
        if not subsystem_projects:
            continue

        contracts: list[str] = []
        entrypoints: list[str] = []
        keywords = set(seed.keywords)
        for project in subsystem_projects:
            contracts.extend(project["keyContracts"])
            entrypoints.extend(project["entrypoints"])
            keywords.update(project["keywords"])

        related_docs = []
        if subsystem_id not in SUBSYSTEM_SEEDS:
            related_docs.extend(path for project in subsystem_projects for path in project["relatedDocs"])
        related_docs += [
            doc["path"]
            for doc in docs
            if any(keyword in " ".join(doc["keywords"]).lower() for keyword in seed.keywords)
            or doc["area"] in {"ai-navigation", "guardrails"}
        ]

        result.append(
            {
                "id": subsystem_id,
                "title": seed.title,
                "summary": seed.summary,
                "projects": [project["name"] for project in subsystem_projects],
                "projectPaths": [project["path"] for project in subsystem_projects],
                "commonTasks": list(seed.common_tasks),
                "keywords": sorted(keywords),
                "keyContracts": sorted(dict.fromkeys(contracts)),
                "entrypoints": sorted(dict.fromkeys(entrypoints)),
                "relatedDocs": sorted(dict.fromkeys(related_docs)),
                "recommendedStart": subsystem_projects[0]["name"],
                "docCoverageHint": "high" if any(keyword in docs_by_keyword for keyword in seed.keywords) else "medium",
            }
        )

    return result


def build_dependencies(projects: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """All declared source-to-source references, independent of curated routing coverage."""
    projects = [project for project in projects if project.get("area", "source") == "source"]
    known = {project["name"] for project in projects}
    dependencies: list[dict[str, Any]] = []
    for project in projects:
        for reference in project["projectReferences"]:
            if reference not in known:
                continue
            dependencies.append(
                {
                    "from": project["name"],
                    "to": reference,
                    "reason": f"{project['name']} references {reference} directly via project reference.",
                }
            )
    return dependencies


def build_routes(subsystems: list[dict[str, Any]], symbols: list[dict[str, Any]]) -> list[dict[str, Any]]:
    subsystem_lookup = {subsystem["id"]: subsystem for subsystem in subsystems}
    symbol_lookup = {symbol["name"]: symbol for symbol in symbols}
    routes: list[dict[str, Any]] = []

    for item in TASK_ROUTE_SEEDS:
        matched_subsystems = [subsystem_lookup[subsystem_id]["title"] for subsystem_id in item["subsystems"] if subsystem_id in subsystem_lookup]
        matched_symbols = [
            {
                "name": symbol_lookup[name]["name"],
                "path": symbol_lookup[name]["path"],
                "reason": symbol_lookup[name]["reason"],
            }
            for name in item["startSymbols"]
            if name in symbol_lookup
        ]
        routes.append(
            {
                "id": item["id"],
                "title": item["title"],
                "description": item["description"],
                "keywords": item["keywords"],
                "subsystems": item["subsystems"],
                "subsystemTitles": matched_subsystems,
                "startProjects": item["startProjects"],
                # Folders that own the work inside a project several routes share.
                "startPaths": item.get("startPaths", []),
                "startSymbols": matched_symbols,
                "authoritativeDocs": item["docs"],
                "recommendedSkill": item["recommendedSkill"],
                "recommendedAgent": item["recommendedAgent"],
            }
        )

    return routes


def _subsystem_for_path(path: str, subsystems: list[dict[str, Any]]) -> str:
    for subsystem in subsystems:
        for project_path in subsystem.get("projectPaths", []):
            if path == project_path or path.startswith(f"{project_path}/"):
                return subsystem["title"]
    return "Unmapped"


def collect_recent_source_changes(
    root: Path,
    subsystems: list[dict[str, Any]],
    *,
    days: int,
    limit: int,
) -> list[dict[str, Any]]:
    if days < 1 or limit < 1:
        return []

    result = subprocess.run(
        [
            "git",
            "log",
            f"--since={days} days ago",
            "--name-only",
            "--date=iso-strict",
            "--pretty=format:%ad\t%h\t%s",
            "--",
            "src",
        ],
        cwd=root,
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode != 0:
        return []

    file_index: dict[str, dict[str, Any]] = {}
    current_header: tuple[str, str, str] | None = None
    for raw_line in result.stdout.splitlines():
        line = raw_line.strip()
        if not line:
            continue

        if "\t" in line:
            parts = line.split("\t", 2)
            if len(parts) == 3:
                current_header = (parts[0], parts[1], parts[2])
            continue

        if current_header is None or not line.startswith("src/"):
            continue

        if line.startswith(RECENT_CHANGE_EXCLUDED_PREFIXES):
            continue

        if not (root / line).exists():
            continue

        record = file_index.get(line)
        if record is None:
            record = {
                "path": line,
                "subsystem": _subsystem_for_path(line, subsystems),
                "lastModified": current_header[0],
                "lastCommit": current_header[1],
                "lastSummary": current_header[2],
                "touches": 0,
            }
            file_index[line] = record
        record["touches"] += 1

    ordered = sorted(
        file_index.values(),
        key=lambda entry: (entry["lastModified"], entry["touches"]),
        reverse=True,
    )
    return ordered[:limit]


def build_dataset(root: Path, *, recent_days: int = DEFAULT_RECENT_CHANGES_DAYS, recent_limit: int = DEFAULT_RECENT_CHANGES_LIMIT) -> dict[str, Any]:
    projects = discover_projects(root)
    project_index = discover_project_index(root)
    docs = discover_documents(root)
    symbols = discover_symbols(root)
    subsystems = build_subsystems(projects, docs)
    dependencies = build_dependencies(project_index)
    routes = build_routes(subsystems, symbols) + build_financial_routes(root, projects)
    recent_changes = collect_recent_source_changes(
        root,
        subsystems,
        days=recent_days,
        limit=recent_limit,
    )

    return {
        "generatedAt": now_iso(),
        "generatorVersion": GENERATOR_VERSION,
        "repositoryRoot": root.name,
        "subsystems": subsystems,
        "projects": projects,
        "projectIndex": project_index,
        "documents": docs,
        "symbols": symbols,
        "taskRoutes": routes,
        "dependencies": dependencies,
        "recentChanges": recent_changes,
        "recentChangesWindowDays": recent_days,
        "notes": {
            "purpose": "Orientation-first navigation dataset for assistants working inside Meridian.",
            "scope": "High-signal subsystems, contracts, docs, and task routes rather than exhaustive symbol search.",
            "projectIndex": "Every src/ and tests/ project. 'projects' and 'subsystems' cover curated seeds and selected registry-backed financial owners.",
            "dependencies": "All declared source-to-source ProjectReference edges, including unseeded projects; excludes test edges. XML inventory, not evaluated MSBuild.",
        },
    }


def render_project_index(index: list[dict[str, Any]]) -> list[str]:
    source = [item for item in index if item["area"] == "source"]
    tests = [item for item in index if item["area"] == "test"]
    uncatalogued = [item["name"] for item in source if not item["catalogued"]]

    lines = [
        "## Project Index",
        "",
        f"Every project under `src/` ({len(source)}) and `tests/` ({len(tests)}). "
        "Subsystem routing above covers curated seeds and selected registry-backed financial owners.",
        "",
    ]
    if uncatalogued:
        lines.extend([
            f"{len(uncatalogued)} source project(s) are uncatalogued: they have no `PROJECT_SEEDS` entry in "
            "`build/scripts/docs/generate-ai-navigation.py` and no selected registry-backed financial route, "
            "so no subsystem or task route points at them yet.",
            "",
        ])

    lines.extend([
        "### Source projects",
        "",
        "| Project | Path | Subsystem |",
        "|---|---|---|",
    ])
    for item in source:
        subsystem = f"`{item['subsystem']}`" if item["subsystem"] else "_uncatalogued_"
        lines.append(f"| `{item['name']}` | `{item['path']}` | {subsystem} |")

    lines.extend([
        "",
        "### Test projects",
        "",
        "| Project | Path | Covers |",
        "|---|---|---|",
    ])
    for item in tests:
        covers = ", ".join(f"`{name}`" for name in item.get("covers", [])) or "—"
        lines.append(f"| `{item['name']}` | `{item['path']}` | {covers} |")

    lines.append("")
    return lines


def render_markdown(dataset: dict[str, Any]) -> str:
    lines = [
        "# Meridian AI Repo Navigation",
        "",
        f"> Auto-generated on {dataset['generatedAt']} by `build/scripts/docs/generate-ai-navigation.py`. Do not edit manually.",
        "",
        "## Quick Start",
        "",
        "Use this file when an assistant needs fast orientation before reading subsystem-specific guidance.",
        "",
        "| Task shape | Start here | Authoritative docs |",
        "|---|---|---|",
    ]

    for route in dataset["taskRoutes"]:
        docs = ", ".join(f"`{path}`" for path in route["authoritativeDocs"][:3])
        starts = ", ".join(f"`{start}`" for start in [*route["startProjects"], *route.get("startPaths", [])])
        lines.append(f"| {route['title']} | {starts} | {docs} |")

    lines.extend([
        "",
        "## Subsystems",
        "",
    ])

    for subsystem in dataset["subsystems"]:
        lines.append(f"### {subsystem['title']}")
        lines.append("")
        lines.append(subsystem["summary"])
        lines.append("")
        lines.append(f"- Projects: {', '.join(f'`{name}`' for name in subsystem['projects'])}")
        lines.append(f"- Entrypoints: {', '.join(f'`{path}`' for path in subsystem['entrypoints'][:4])}")
        lines.append(f"- Key contracts: {', '.join(f'`{path}`' for path in subsystem['keyContracts'][:4])}")
        lines.append(f"- Common tasks: {', '.join(subsystem['commonTasks'])}")
        lines.append(f"- Related docs: {', '.join(f'`{path}`' for path in subsystem['relatedDocs'][:4])}")
        lines.append("")

    lines.extend(render_project_index(dataset.get("projectIndex", [])))

    lines.extend([
        "## High-Signal Symbols",
        "",
        "| Symbol | Kind | Project | Why it matters |",
        "|---|---|---|---|",
    ])

    for symbol in dataset["symbols"]:
        lines.append(
            f"| `{symbol['name']}` | {symbol['kind']} | `{symbol['project']}` | {symbol['reason']} |"
        )

    lines.extend([
        "",
        "## Dependency Highlights",
        "",
        "| From | To | Why it matters |",
        "|---|---|---|",
    ])

    for dependency in dataset["dependencies"][:20]:
        lines.append(
            f"| `{dependency['from']}` | `{dependency['to']}` | {dependency['reason']} |"
        )

    lines.extend([
        "",
        "## What Changed Recently",
        "",
        f"Recent source-file activity from the last {dataset.get('recentChangesWindowDays', DEFAULT_RECENT_CHANGES_DAYS)} days.",
        "",
    ])

    if dataset["recentChanges"]:
        lines.extend([
            "| File | Subsystem | Last commit | Touches |",
            "|---|---|---|---|",
        ])
        for item in dataset["recentChanges"][:15]:
            lines.append(
                f"| `{item['path']}` | {item['subsystem']} | `{item['lastCommit']}` ({item['lastModified']}) | {item['touches']} |"
            )
    else:
        lines.append("_No recent source changes detected for the configured window._")

    lines.append("")
    return "\n".join(lines)


def render_recent_changes_markdown(dataset: dict[str, Any]) -> str:
    lines = [
        "# Meridian AI Recent Changes",
        "",
        f"> Auto-generated on {dataset['generatedAt']} by `build/scripts/docs/generate-ai-navigation.py`. Do not edit manually.",
        "",
        f"Rolling source-file activity for the last {dataset.get('recentChangesWindowDays', DEFAULT_RECENT_CHANGES_DAYS)} days.",
        "",
    ]

    if not dataset["recentChanges"]:
        lines.append("_No recent source changes found in the configured window._")
        lines.append("")
        return "\n".join(lines)

    lines.extend([
        "| File | Subsystem | Last modified | Commit | Summary | Touches |",
        "|---|---|---|---|---|---|",
    ])
    for item in dataset["recentChanges"]:
        summary = item["lastSummary"].replace("|", "\\|")
        lines.append(
            f"| `{item['path']}` | {item['subsystem']} | {item['lastModified']} | `{item['lastCommit']}` | {summary} | {item['touches']} |"
        )
    lines.append("")
    return "\n".join(lines)


def main() -> int:
    args = parse_args()
    root = args.root.resolve()
    dataset = build_dataset(root, recent_days=args.recent_days, recent_limit=args.recent_limit)

    args.json_output.parent.mkdir(parents=True, exist_ok=True)
    args.markdown_output.parent.mkdir(parents=True, exist_ok=True)

    args.json_output.write_text(json.dumps(dataset, indent=2) + "\n", encoding="utf-8")
    args.markdown_output.write_text(render_markdown(dataset) + "\n", encoding="utf-8")
    if args.recent_changes_output:
        args.recent_changes_output.parent.mkdir(parents=True, exist_ok=True)
        args.recent_changes_output.write_text(render_recent_changes_markdown(dataset) + "\n", encoding="utf-8")

    if args.summary:
        print(
            json.dumps(
                {
                    "generatedAt": dataset["generatedAt"],
                    "subsystems": len(dataset["subsystems"]),
                    "projects": len(dataset["projects"]),
                    "documents": len(dataset["documents"]),
                    "symbols": len(dataset["symbols"]),
                    "routes": len(dataset["taskRoutes"]),
                    "dependencies": len(dataset["dependencies"]),
                    "recentChanges": len(dataset["recentChanges"]),
                },
                indent=2,
            )
        )

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
