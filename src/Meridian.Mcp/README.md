---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-MCP
path: src/Meridian.Mcp
status: active
owner_lane: Docs and Automation
last_reviewed: 2026-12-24
---

# src/Meridian.Mcp

## Purpose

Meridian MCP is the minimal MCP host surface for tools, prompts, and resources: repository tooling (navigation, guidance, audits and preview-first edits), read-only ledger reads, read-only operations reads (inbox, reconciliation breaks, close readiness, Security Master, audit trail) and read-only strategy-run reads.

## Layer responsibility

This layer should expose AI/tooling access without mixing MCP mechanics into UI or application feature code.

## Key folders and files

- `Meridian.Mcp.csproj` - minimal MCP host project.
- `McpProfile.cs` and `McpServerComposition.cs` - the profile switch and what each profile registers.
- `Tools/RepoEditTools.cs` - preview/apply wrappers for deterministic scoped repo edits.
- `Tools/LedgerTools.cs`, `Tools/OperationsTools.cs`, `Tools/StrategyRunTools.cs`,
  `Tools/PaperSessionTools.cs`, `Tools/PortfolioTools.cs`, `Tools/CapabilityTools.cs` and
  `Tools/WorkstationReads.cs` - the read-only host-API tools described below.
- `Tools/ToolFailureFilter.cs` - turns a refused or invalid tool call into a statement the caller can act on.
- `Tools/AdrTools.cs`, `Tools/ConventionTools.cs`, `Tools/KnownErrorTools.cs`,
  `Tools/ProviderTools.cs` and `Tools/AuditTools.cs` - repository guidance and audit tools; see
  [Repository guidance and audit tools](#repository-guidance-and-audit-tools).
- `Resources/AdrResources.cs`, `Resources/ConventionResources.cs` and
  `Resources/TemplateResources.cs` - the `mdc://` guidance resources.
- `Tools/RepoNavigationTools.cs`, `Resources/RepoNavigationResources.cs` and
  `Services/RepoNavigationCatalog.cs` - read-only orientation over the committed navigation dataset.
- `Tools/ToolProcessRunner.cs` and `Tools/ToolProcessExecution.cs` - bounded tool execution and
  operating-system process containment.
- `Prompts/` - the `implement_provider`, `review_code`, and `write_tests` prompt builders.
- `Services/ProviderTemplateCatalog.cs` - the one mapping from provider template type to scaffold
  file, shared by the template tool, resource, and prompt.
- Tool, resource, and prompt entrypoints for MCP clients.

## Accounting reads

`get_run_trial_balance(runId, asOf)` reads the workstation trial-balance endpoint at an explicit
inclusive timestamp using the same issued-session flow as the other ledger tools. Configure
`MDC_API_URL` (default `http://localhost:8080/`) and either `MDC_LEDGER_SESSION_TOKEN` or
`MDC_LEDGER_USERNAME`/`MDC_LEDGER_PASSWORD`, as described below. HTTPS is required for non-loopback
hosts; redirects are disabled. Authentication, tenant scope and run
visibility remain enforced by the workstation API. The tool does not open ledger archives directly,
mutate books, or expose refused response bodies. Large responses direct callers to the export flow.
Never commit session tokens.

`get_run_ledger_integrity(runId)` reads `/api/workstation/runs/{runId}/ledger/integrity`, which
re-verifies the run's append-only, hash-chained ledger journal from its first record and reports
whether it is intact, the verified entry count, the head hash, the functional currency and the
first broken record. It uses the same session flow and never opens journal files itself.

## Profiles

A server process offers one of two profiles:

| Profile | Offers |
|---|---|
| `developer` (default) | Everything on this page. Existing client configurations keep this without a change. |
| `analyst` | Only the read-only product tools: ledger, operations, capability, portfolio, strategy-run and paper-session reads. No repository tools (including the repository edit tools), no resources and no prompts, and no repository checkout is needed. |

Choose it with `--profile analyst` or the environment variable `MDC_MCP_PROFILE=analyst`; the
argument wins. A missing or unknown value stops the server instead of falling back to `developer`.
The active profile is written to standard error at startup.

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj -- --profile analyst
```

A profile decides what a client is offered. It grants nothing: every read still uses the signed-in
operator's permissions. A new tool class joins `analyst` only when it is added to
`McpServerComposition.ProductReadTools`; `McpProfileTests` checks both surfaces.

## Important workflows

Use this module for MCP host behavior and AI-assisted tool/resource access.

### Prompts

Prompts quote repository files instead of restating them, so a prompt cannot drift from the guide
or scaffold it describes.

| Prompt | Arguments | Text it quotes |
| --- | --- | --- |
| `implement_provider` | `providerName`, `providerType` (`streaming`, `historical`, `symbol-search`), `description` | The class declaration and scaffold from `docs/examples/provider-template/` for that type, then `docs/ai/claude/CLAUDE.providers.md` |
| `review_code` | `code`, `focus` (`all`, `mvvm`, `performance`, `errors`, `tests`, `provider`, `conventions`, `storage`, `financial`) | `all`: the whole of `.github/agents/code-review-agent.md` plus the financial and security overlay from `.claude/skills/meridian-code-review/SKILL.md`. One lens: that lens and the output format. `financial`: the overlay only |
| `write_tests` | `componentType`, `className`, optional `sourceCode` | `docs/ai/claude/CLAUDE.testing.md`, after the test location and scaffold for the component type |

An unknown `providerType`, `focus`, or `componentType`, or a name that is not a valid identifier,
is refused with JSON-RPC "invalid params" and the accepted values; nothing falls back to a default.
A missing scaffold, review guide, or lens heading is an error, not a shorter prompt. Pasted `code`
and `sourceCode` are placed in a fence longer than any backtick run they contain and labelled as
material to assess.

`PromptTests` runs each prompt against this checkout: every decision record, type, method, path,
focus, and test location a prompt names must exist. Renaming a `### Lens N: …` heading in the review
guide, or the provider base classes in the scaffolds, fails that test until the prompt agrees.

### Ledger reads

`LedgerTools` forwards journal, current/as-of trial-balance, account-summary, running-balance,
per-symbol and accounting-completeness reads to the workstation API. Run tools accept a retained
`runId`; posted-book tools accept a `periodId`, and completeness requires the exact book, period,
aggregate and financial-account scope. The API applies its usual permissions and tenant visibility;
these tools do not read journal files directly or grant posting authority.

#### Ledger tool routing

Pick the tool by the question and by which ledger holds the answer. A **run** ledger belongs to one
retained strategy run (backtest or paper) and is keyed by `runId`. The **posted** books are the
governed accounting ledger, keyed by an accounting `periodId`. All thirteen tools are read-only.

| Question | Tool | Required inputs |
|---|---|---|
| Run trial balance at an exact instant | `get_run_trial_balance` | `runId`, `asOf` (UTC offset required) |
| Run trial balance, current or optional as-of, filterable by financial account | `get_ledger_trial_balance` | `runId` (`asOf`, `financialAccountId` optional) |
| Account summaries with balances, totals, posting counts and dates | `get_ledger_accounts` | `runId` |
| Running balance of one run account | `get_ledger_running_balance` | `runId`, `accountName` (qualify with `accountType`, `symbol`, `financialAccountId` when ambiguous) |
| Full run journal with audit metadata (paged) | `get_ledger_journal` | `runId` (`from`, `to`, `offset`, `limit` optional) |
| Journals that touch one symbol, including cash legs (paged) | `get_symbol_ledger` | `runId`, `symbol` |
| Whether the run's hash-chained journal is intact | `get_run_ledger_integrity` | `runId` |
| Posted journal entries for an accounting period | `get_posted_ledger_journal` | `periodId` |
| Posted trial balance for an accounting period | `get_posted_trial_balance` | `periodId` |
| Posted running balance of one account | `get_posted_running_balance` | `periodId`, `account` |
| Whether every fill, asset and loan event reached the posted books | `get_ledger_completeness` | `ledgerBookId`, `periodId`, `aggregateId`, `financialAccountId` |
| Which accounting policy and policy rule posting would select for a fund scope, and why (ambiguous or missing selections are reported, never guessed) | `explain_accounting_policy_resolution` | `fundProfileId` (`accountingBasis`, `effectiveDate`, `policyId`, `policyVersion`, `instrumentId`, `ruleId`, `treatmentKind`, `sourceEventType` optional) |
| What changes between two accounting-policy versions: rule changes, loosened approval or automatic-posting controls, and how each source event type would be routed | `compare_accounting_policy_versions` | `fundProfileId`, `baselinePolicyId`, `baselineVersion`, `candidateVersion` (`candidatePolicyId`, `accountingBasis`, `candidateAccountingBasis`, `sourceEventTypes` optional) |

To post, correct or close a ledger, use the workstation's governed accounting flows. No MCP tool
writes to a ledger. A refused or unavailable result means the session lacks access or the ledger is
not retained; do not fall back to reading journal files. Every ledger, operations and strategy-run
tool states its failures as described in [Failure results](#failure-results). Assistants route here through the
`meridian-accounting` skill. `LedgerToolRoutingTests` fails when a tool in `Tools/LedgerTools.cs`
is missing from this table, the Claude project context, or that skill.

Set `MDC_API_URL` to the API origin (default `http://localhost:8080/`). HTTPS is required for
non-loopback hosts. HTTP password sign-in on loopback is supported only when the server explicitly
declares its `LocalWorkstation` posture and receives a loopback connection. Other server postures
issue Secure session cookies and require an HTTPS API URL, including on localhost; the client
honors those cookie flags and reports a configuration error instead of downgrading them.
Configure one of these authentication modes in the MCP process's secret
environment settings:

- `MDC_LEDGER_SESSION_TOKEN`: the value of an already-issued Meridian `mdc-session` cookie,
  without the cookie name or other headers. Obtain it through the deployment's existing operator
  sign-in flow (`POST /api/auth/login`). The token is a secret with the session's expiry and
  revocation behavior. Replace it when the operator signs out or it expires.
- `MDC_LEDGER_USERNAME` and `MDC_LEDGER_PASSWORD`: an existing enabled Meridian operator account.
  The client signs in through `POST /api/auth/login`, keeps the issued session cookie in process
  memory, and renews it once if a read returns 401. Concurrent reads share that renewal. If a
  token and credentials are both configured, the token is tried first, then the same configured
  operator credentials may establish a fresh session.

The account must have a server-configured company and the applicable strategy/ledger read
permissions. Tenant and company are resolved from that authenticated account; caller-supplied
tenant headers never establish scope. `MDC_API_KEY` alone cannot authenticate these scoped
session-owned reads. If the deployment additionally requires an API key at its login endpoint,
that existing key may be configured and is sent only on the sign-in request. Its existing policy
must already allow that sign-in; otherwise use an issued operator session. No role or API gate
is widened by the MCP client.

Redirects are disabled. Credentials and session cookies are never returned by tools or persisted
by the MCP client. A 403 or 404 is stated without another sign-in or a fallback identity.
Journal and symbol tools use `offset`/`limit` pagination (default 500, maximum 10,000).

#### Failure results

The workstation-backed tools (ledger, operations and strategy-run reads) answer a failed read with
a plain statement that starts with what was asked for. No statement relays the API's response body.

| Statement | Meaning | What an assistant may conclude |
|---|---|---|
| `... access refused by the workstation API` | HTTP 401 or 403 for the configured operator | The session lacks the permission or scope. No identity other than the configured operator was tried. |
| `... not found or not visible to this operator` (or a tool-specific "not visible or has no retained ledger") | HTTP 404 | Not evidence that the record does not exist. |
| `... request was rejected ... as invalid (HTTP 400)` | The API refused the identifiers or filters | Correct the inputs. |
| `... has not configured the service that answers it` | HTTP 501 or 503 | Nothing can be inferred from the absence. |
| `... unavailable: workstation API returned HTTP <code>` | Any other status | The read did not complete. |
| `... unavailable: cannot reach the configured workstation API` | No connection | The read did not complete. |
| `... did not answer before the MCP client timeout` | The 30-second client timeout elapsed before the sign-in or the response headers arrived | No data was returned. The call only signs in and reads, so repeating it is safe. A response body that stalls after its headers is not covered by this timeout and ends only when the caller cancels. |
| `... no usable workstation operator session` | The session settings are missing or malformed, the issued session was refused or expired with no sign-in credentials, sign-in failed (its HTTP status is given), or sign-in issued no usable cookie | Nothing was read; this says nothing about the data or the operator's permissions on it. The statement names the setting to correct and never its value. |
| `... exceeds the MCP response size limit` | The bounded tools refused a response over 1,048,576 characters | Narrow the filters or use the workstation. |

A statement is never a financial answer: do not treat any of them as zero, empty or reconciled.

An argument a tool refuses (an unknown status, an out-of-range limit, an identifier with a path
separator) is returned as a tool error whose text starts `Invalid argument.`, carries the tool's
own message and the parameter name. A malformed `MDC_API_URL` is refused when the session client
is first created, so it is also a tool error, starting `The MCP server has no usable workstation
operator session.` `ToolFailureFilter` relays only those two kinds, for every tool in the server.
Any other exception keeps the host's unexplained `An error occurred invoking '<tool>'.` so that
paths, process output and server detail are not relayed. A value the host cannot bind to the
declared type (for example text where a GUID is required) is still reported that way.

### Operations reads

`OperationsTools` lets an assistant answer the questions an operator asks at the start of a session
or while working an exception: what needs attention, which reconciliation breaks are open and why,
whether an account can close, which capabilities this installation can run and what to configure
next, what the Security Master holds for an instrument and how it changed,
and what the retained audit trail recorded. They use the same session client, credentials and
`MDC_API_URL` as the ledger reads.

#### Operations tool routing

| Question | Tool | Required inputs |
|---|---|---|
| What needs attention now (the list Today shows) | `get_operator_inbox` | none (`fundAccountId` optional) |
| What this installation can do, why a capability is unavailable, and what to configure next (the Setup Assistant on Settings) | `get_setup_readiness` | none |
| Why one workstation page is empty, refusing or limited on this host | `get_page_readiness` | `page` |
| Which workstation feature switches are on, which surfaces honour each one, the desktop pages each hides and the setup readiness it depends on (a switch no surface reads changes nothing when off) | `get_feature_capabilities` | none |
| Which reconciliation breaks are open, for whom, how large | `list_reconciliation_breaks` | none (`status`, `fundAccountId`, `ledgerBookId`, `team`, `assignee`, `counterparty` optional) |
| One break's measures, lineage, explanation, disposition and sign-offs | `get_reconciliation_break` | `breakId` (an identifier from the list or inbox; `taxonomy` is refused) |
| Who assigned, reviewed, resolved or reopened a break, and why | `get_reconciliation_break_history` | `breakId` |
| Why a fund account cannot close yet | `get_close_readiness` | `accountId` |
| What the operator is investigating, the pages gathered and the figures kept for each question (personal working state, never a record) | `list_investigations` | none |
| Whether the record behind each page of an investigation changed since the page was added, and what each kept figure was and is now | `get_investigation_changes` | `investigationId` (from `list_investigations`) |
| Which security a ticker, name or identifier refers to | `search_security_master` | `query` (`take`, `activeOnly` optional) |
| A security's classification and economic definition in force | `get_security_master_record` | `securityId` |
| Whether a security's terms changed, when and by whom | `get_security_master_history` | `securityId` (`take` optional) |
| What the retained audit trail recorded for an order, object, actor or window | `search_audit_trail` | none (`searchText`, `orderId`, `objectKind`, `objectId`, `actor`, `runId`, `fromUtc`, `toUtc`, `limit` optional) |

#### Capability tool routing

`CapabilityTools` answer "can Meridian do this here, now?" before an assistant proposes an action.
They read through the same allowlist and operator session as the operations tools and follow the
same rules below.

| Question | Tool | Required inputs |
|---|---|---|
| Which order types, time in force and session, fractional and short-sale terms the routed gateway accepts, and which of them admission refuses on (the order ticket's terms panel) | `get_execution_order_terms` | none |
| Which execution gateway is selected and whether the broker is actually connected, not just configured | `get_execution_gateway_health` | none |
| Which provider family implements streaming, history, search, corporate actions, options or brokerage for an instrument type (implementation support, not configuration or entitlement) | `get_provider_capability_matrix` | none (needs ManageProviders) |
| Whether streaming, backfill, symbol search, corporate actions or an options chain for an instrument type works in this installation now (Available, Impaired, NotConfigured, Unsupported), which providers implement it and the next step for the closest one; flags workflows served only by synthetic data | `get_instrument_capability_availability` | none (`instrumentType` optional) |
| Whether a symbol or asset class can be backtested, by a coded strategy, a Strategy Builder definition or canonical corporate-action replay, and what limits the result | `get_backtest_support` | none (`symbols` optional) |
| Which asset classes are ready for pricing, corporate actions, accruals, valuation and accounting, and what blocks the rest | `get_multi_asset_coverage` | none (`fundAccountId` as a GUID, `entity`, `assetClass` optional) |

#### Portfolio tool routing

`PortfolioTools` answer "what do we hold, how exposed are we, is the desk ready, and what does cash
look like?" with the same server-computed figures the Portfolio and Trading workspaces show. They
read through the same allowlist and operator session and follow the rules below. Every route
requires ViewTrades, and the server removes contributions from accounts the operator cannot see.

| Question | Tool | Required inputs |
|---|---|---|
| Which positions the operator's accounts hold across strategy runs, with each run's own contribution | `get_portfolio_positions` | none |
| Gross, net, long and short exposure and the top concentrations, on the basis pre-trade risk enforces (cost basis times multiplier, not a market valuation) | `get_portfolio_exposure` | none |
| How much of one symbol is already held, net and gross, before proposing an order | `get_symbol_exposure` | `symbol` |
| Whether the desk is ready for paper or live operation, and which gates and blockers stand in the way | `get_trading_readiness` | none (`fundAccountId` optional) |
| Which cash-ladder stress scenarios exist and what each models and assumes | `get_cash_ladder_scenarios` | none |

MCP exposes the scenario catalog. Cash projections require a fund-account scoped service before
they can be exposed through MCP. These tools only read data.

Behavior an assistant can rely on:

- **Read-only by construction.** `LedgerApiClient.OperationsReadRoutes` is the allowlist of GET
  routes these tools may read; a route outside it is refused before any request is sent. No tool
  assigns, resolves, signs off, approves, posts, submits or changes configuration; those stay in the
  workstation's governed flows.
- **Server-owned scope.** Permissions and tenant/company scope come from the signed-in operator.
  Another company's break reads exactly like an unknown one.
- **Refusals are stated, never relayed.** 401/403, 404, 400, 501/503 and other failures return a
  sentence naming the subject without the response body. "Not found or not visible" is not evidence
  that a record does not exist, and an unconfigured service is not evidence of a clean state.
- **Filters the server would ignore are refused.** An unknown break `status` would return every
  break and an unknown audit `objectKind` would return nothing, so both are rejected with the
  accepted values. Identifiers are validated as single path segments or GUIDs.
- **Bounded responses.** Responses above 1 MiB are refused with guidance to narrow the filters.
- **Financial meaning is relayed unchanged.** Break variances and measures are the server's figures
  in their own account and basis; do not add them across accounts or currencies. The close-readiness
  score is a weighted summary; explain readiness from its blockers.

`OperationsToolsTests` and `PortfolioToolsTests` cover routes, encoding, refusals and validation. The workstation endpoint
tests run the tools through a real operator session against the real endpoints, including the
company boundary, and check that every allowlisted route is a mapped GET endpoint.

### Repository navigation reads

`RepoNavigationTools` answer "where does this live and what do I read first" from the committed
`docs/ai/generated/repo-navigation.json`. They need no API session and never write.

| Tool | Answers |
|---|---|
| `route_task` | Best subsystem and task route for a task (optionally with the files it will touch): start projects, start paths and symbols, docs to read first, recommended skill and agent. It names a subsystem with no route when the task has no keyword or file of any one route |
| `find_subsystem` | Subsystems whose keywords match a topic, with their projects and key contracts |
| `find_entrypoints` | Curated entrypoints, contracts, related docs and catalogued symbols of one project |
| `find_related_projects` | A project's references and its consumers from the dependency graph — check consumers before changing a shared contract |
| `find_authoritative_docs` | Catalogued documents and route docs for a topic |

Resources: `mdc://repo-navigation/catalog` (full JSON) and `mdc://repo-navigation/quick-start`
(condensed Markdown). Every answer names the dataset's `generatedAt` stamp; a missing or corrupt
dataset, an unknown project, or a request with no keyword match returns an explicit message and no
inferred answer. Matching uses case-insensitive literal words and phrases with the weights of
`build/scripts/ai/context_budget.py`. The [navigation guide](../../docs/ai/navigation/README.md)
describes term boundaries and target paths. Inputs are capped at 2,000 characters and
50 target files.
### Strategy-run reads

`StrategyRunTools` lets an assistant follow a strategy from research into deployment without the
workstation open: find the runs, ask whether a paper or live run is trading like the backtest it
descends from, see what changed between strategy versions and whether that change was assessed,
say which instruments drove a result, read the review packet, read the reviews retained for a run,
and list the deployed runs that need a reviewer. They use the same session
client, allowlist (`LedgerApiClient.OperationsReadRoutes`), credentials and refusal wording as the
operations reads.

#### Strategy-run tool routing

| Question | Tool | Required inputs |
|---|---|---|
| Which runs exist for a strategy, mode or status, and their identifiers and lineage | `list_strategy_runs` | none (`mode`, `status`, `strategyId`, `limit` optional) |
| Is this paper or live run trading like its research (frequency, turnover, fill size, commission, drawdown) | `compare_run_with_research` | `runId` (`researchRunId` optional) |
| Did the strategy version change between research and this run, and was the change assessed | `get_strategy_revision_assessment` | `runId` (`againstRunId` optional) |
| Exactly which parameters or definition lines changed between two versions | `get_strategy_version_diff` | `runId` (`againstRunId` optional) |
| Which instruments drove a run's realized and unrealized P&L and commissions | `get_strategy_run_attribution` | `runId` |
| Everything a reviewer reads before acting on a run | `get_strategy_run_review_packet` | `runId` (`fundAccountId` optional) |
| Who reviewed this paper or live run, what they concluded, and whether that review still describes the run | `get_strategy_run_reviews` | `runId` (`maxAgeDays` optional) |
| Which deployed runs need a reviewer now, and why | `get_strategy_run_review_queue` | none (`maxAgeDays`, `limit` optional) |
| What a paper or live run has done so far, whether it is still running, and whether it is outside its research or past its loss tolerance | `get_strategy_run_monitoring` | `runId` (`asOf` optional) |
| Which deployment configuration a paper or live run was approved under, and which drafts were written from a run | `get_strategy_run_deployment_drafts` | `runId` |
| Whether a deployment draft can be cited by a promotion: its findings, capital beside the source run, and requested parameters | `get_strategy_deployment_draft` | `draftId` |

A typical drift investigation: `list_strategy_runs` with `mode: "Paper,Live"` to find the deployed
run, `compare_run_with_research` for its readings, then `get_strategy_revision_assessment` when the
comparison reports a different strategy version, and `get_strategy_run_attribution` to name the
instruments behind an out-of-range reading.

A typical review round: `get_strategy_run_review_queue` to see which runs need a reviewer and why,
`get_strategy_run_reviews` on one of them for what the latest review read and what has changed
since, then `compare_run_with_research` for the figures as they are now. The tools cannot record a
review; that stays with a signed-in reviewer in the workstation.

A typical deployment check: `get_strategy_run_deployment_drafts` on the backtest or paper run to
list the drafts written from it, then `get_strategy_deployment_draft` for the findings that block a
citation. A draft's planned capital, feed and schedule are a record for the approver and are not
enforced; the tools cannot write, revise or withdraw a draft.

Behavior an assistant can rely on, in addition to the operations-read guarantees:

- **Read-only.** No tool starts, pauses, stops, promotes, approves or submits; those stay in the
  workstation's governed flows. Per-run access is enforced by the same endpoint filter the
  workstation uses, so another company's run reads exactly like an unknown one.
- **Filters the server would ignore are refused.** The run history drops an unknown `mode` and
  returns every run, so `mode` must be `Backtest`, `Paper` or `Live` (comma-separated for several);
  `status` must be a `StrategyRunStatus` name. Run identifiers are single path segments.
- **Financial meaning is relayed unchanged.** Comparison readings are arithmetic observations of
  retained figures against stated ranges, not a statistical test and not a cause; `small-sample`
  means too little was observed to read. Simulated (backtest, paper) and live results are different
  evidence and must not be added together. A within-range reading says nothing about future
  profitability.

`StrategyRunToolsTests` covers routes, encoding, refusals and validation; the workstation endpoint
tests run the tools through real operator sessions, including the company boundary.

### Paper-session reads

`PaperSessionTools` answer "which paper sessions exist and what did their fills cost?" with the same
server-computed transaction cost analysis the Trading workspace's paper-session detail shows under
**Transaction costs**. They read through the same allowlist and operator session; every route
requires ViewTrades and per-session scope is enforced by the endpoint, so another company's session
reads exactly like an unknown one.

#### Paper-session tool routing

| Question | Tool | Required inputs |
|---|---|---|
| Which paper sessions are visible, with their strategy, initial cash and whether they are active | `list_paper_sessions` | none |
| What a paper session's fills cost: commissions, commission rate and its coverage, per-symbol costs, commission outliers and limit-price improvement | `get_paper_session_tca` | `sessionId` |

- **Read-only.** Neither tool creates, closes, restores or replays a session, trades or posts
  financing.
- **Coverage before rate.** `costSummary.commissionRateBps` divides by every fill's notional. When
  `commissionCoverage.reportedFills` is below `totalFills`, relay `commissionCoverage.reportedRateBps`
  and say how many fills carried no commission amount.
- **Scope of the analysis.** Commission and limit-price evidence only; there is no arrival-price,
  VWAP or market-impact benchmark. Paper results are simulated and must not be added to live
  evidence.

`PaperSessionToolsTests` covers routes, encoding, refusals and the documented tool set.

### Preview-first repository edits

The repo edit tools expose a thin MCP wrapper over `build/scripts/ai/ai-edit-tool.py`:

- `preview_repo_edit(recipeJson, scope)` creates a JSON and Markdown plan under
  `.codex/tmp/ai-edit-plans/` and returns a compact summary.
- `explain_repo_edit_plan(planPath)` summarizes touched files, edit counts, risk flags, and
  suggested validation from an existing plan.
- `apply_repo_edit(planPath)` applies only a plan that `preview_repo_edit` wrote in the same server
  session and that is byte-for-byte unchanged since, then the Python tool verifies per-file SHA-256
  hashes and planned snippets.

`RepoEditPlanRegistry` holds the preview record: the SHA-256 of each plan file a successful preview
wrote, in memory only. `apply_repo_edit` refuses, without running the CLI, a plan no preview in this
session produced (hand-written, copied in, or from before a server restart), a plan edited after
preview, and a plan already applied. Run `preview_repo_edit` again to get a fresh plan. The record
does not cover a file swapped between the hash check and the CLI reading it.

The MCP layer validates JSON arguments, resolves plan paths through `RepoPathService`, and keeps all
rewrite policy in the CLI. It must not bypass the CLI guardrails or write directly to repository
files.

Repository-edit subprocesses run inside a kill-on-close Job Object on Windows and a dedicated
process group on Linux. Windows child creation uses an explicit standard-handle allowlist. Linux
startup verifies the `setsid` process group before releasing the edit tool and keeps that group
identity pinned until parent cleanup. Cancellation, deadline expiry, and a root-process exit
terminate the containment boundary before bounded output draining, preventing an ordinary
descendant from continuing a repository mutation. Linux hosts must provide the util-linux `setsid`
executable and `/bin/sh`; startup fails closed when either containment prerequisite is unavailable.
The Linux boundary is process-group based rather than cgroup based, so repository-edit tools must
not deliberately create a new session or otherwise detach themselves from the inherited process
group.

### Repository guidance and audit tools

These tools read the checked-out repository under `MDC_REPO_ROOT`; none calls the host API.

| Tool | Returns |
| --- | --- |
| `list_adrs`, `get_adr(id)` | The ADR index (active and historical) or one ADR's text. `id` accepts `007`, `ADR-007` or `7`. |
| `get_coding_conventions`, `get_anti_patterns` | Must-follow C# conventions and the anti-pattern list. |
| `get_known_errors(area)`, `search_known_errors(query)` | Entries from `docs/ai/ai-known-errors.md`, filtered by area token or keyword. |
| `list_providers` | Providers found by scanning `[DataSource]` attributes under the adapters folder. This is a source scan, not a statement of runtime registration or credentials. |
| `get_provider_template(type)` | A scaffold for `streaming`, `historical`, `symbol-search`, `factory`, `config` or `constants`. |
| `run_code_audit(pathFilter)`, `run_provider_audit`, `run_test_audit`, `run_full_audit` | Run `build/scripts/ai-repo-updater.py` (`audit-code`, `audit-providers`, `audit-tests`, `audit`) with a 60-second limit and return its findings as Markdown. They need Python on the host. |
| `get_diff_summary` | `ai-repo-updater.py diff-summary`: a summary of uncommitted changes. |

Resources: `mdc://adrs` and `mdc://adrs/{id}` (ADRs), `mdc://conventions` (coding conventions),
`mdc://known-errors` (the known-errors registry), `mdc://guides/{name}` (`providers`, `testing`,
`storage`, `fsharp`, `code-review` or `provider-implementation`) and `mdc://templates/{type}`
(provider scaffolds), alongside the two repository-navigation resources above.

## Audit hardening (2026-11)

- **Repository path boundary.** `RepoPathService.ResolveInsideRoot` compares paths case-sensitively except on Windows and macOS. It resolves symbolic links on every existing path component before checking containment, and tolerates a trailing separator in `MDC_REPO_ROOT`. A symlink inside the repository that points outside it is rejected.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-MCP -->
| Roadmap item | Title |
| --- | --- |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-MCP -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj -- --help
dotnet build src/Meridian.Mcp/Meridian.Mcp.csproj
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ToolProcessRunnerTests"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~Meridian.Tests.Mcp.PromptTests"
python -m unittest build.scripts.ai.tests.test_ai_edit_tool
```

## Change rules

Keep MCP access explicit, documented, and separate from user-facing workflow behavior.

## Related docs

- `docs/ai/navigation/README.md`
- `docs/ai/generated/repo-navigation.md`
