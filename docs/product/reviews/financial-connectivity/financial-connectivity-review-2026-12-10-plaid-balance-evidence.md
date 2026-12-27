# Financial connectivity review for deposit balance evidence

- **Status** Strategic review and implementation record
- **Reviewed** 2026-12-10
- **Baseline** `23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0` on `origin/main`

Meridian already has different integration paths for the financial work they support. Market-data
adapters serve research and pricing, brokerage adapters supply order and account observations,
and file and API connectors supply reconciliation evidence. The review found a gap at the bank API
boundary. A Plaid balance read could substitute available funds or zero for missing current
balance, default absent currency to USD, or store an investment or credit balance as bank cash.
The bank workspace can display the retained snapshot, so the substitution can outlast the sync.

This extends the earlier reviews of [connection capabilities](financial-connectivity-review-2026-12-07.md)
and [statement selection](financial-connectivity-review-2026-12-05-statement-selection.md).
Since those reviews, #3937 added Plaid transaction recovery, #3928 tightened Plaid transfer and
entitlement boundaries, #4077 improved brokerage borrowing and margin semantics, and #4088
added declarative connector failure receipts and drift checks. The open work reviewed included
#4093 (FIX drop copy), #4108 (provider simulation and certification), #4112 (shared treasury
projection), #4111 (retained fund account headline), and #4114 (servicer remittance identity).
The selected change sits at Plaid balance ingress and keeps the treasury projections and the
provider certification boundaries as they stood. Open issues #2657 and #2743 remain relevant to
ingress hardening and connection configuration. [Provider capability matrix](../../../reference/provider-capability-matrix.md)

Draft #4108 overlaps the Plaid HTTP and orchestration files. It removes the USD default and
rejects a whole balance batch if a linked account lacks a current amount or matching currency.
This batch fills a separate operator gap through partial admission and per-account diagnosis. It
also requires response Item identity, provider account type and unambiguous bindings. On
integration, retain one balance admission path and update the simulator fixtures to identify the
Item and account type. Its certification surface remains separately reviewable. [Draft #4108](https://github.com/rodoHasArrived/Meridian-main/pull/4108)

## Architecture and capability assessment

| Layer | Baseline evidence and operating implications |
| --- | --- |
| Institution and connection | A configured provider connection identifies a family, tenant, mode and external account in the routing model. Plaid's institution identifies a bank or investment institution while an Item represents the consented connection and can have many accounts. Operational IDs and mapping metadata support routing and diagnosis. Institution identity remains provider-local. |
| Capability and entitlement | `ProviderConnectionCapabilitySupport` labels declarations, configured support and family/type assumptions. Connection mode constrains instruction capabilities. Vendor feed subscriptions, Plaid product consent and broker-reported account permissions have their own evidence. A supported route alone supplies no live entitlement. |
| Authorization | Workstation permissions and tenant composition govern access, the credential vault holds provider secrets, and execution/transfer paths check separate account and approval controls. Changes to shared host credentials remain governed by ADR-023. |
| Market data and reference | Alpaca, IBKR, Polygon and other installed families intersect across streams and history with different feeds and timestamp semantics. FRED, ECB, NY Fed and EDGAR serve different reference and research roles. Declarative daily bars have manifest, provenance and bounded admission seams. Live subscriptions and vendor data rights require evidence for the actual deployment. |
| Brokerage | Alpaca provides gateway, account and activity paths with reported account entitlements. IBKR combines SDK-dependent brokerage/data with a separate Flex statement path. Robinhood's runtime is unofficial and has narrower read/stream coverage. TradeStation and Tradier have mapping evidence without attested runtime support. |
| Bank, custody and servicing | Plaid offers Item/account discovery, balances and transactions, plus separately gated investment, identity and transfer workflows. The bank transaction feed has recovery and retains corrections. OFX, CAMT.053, BAI2, CSV, IB Flex and Alpaca statements use the separate statement ingress. Servicer and custodian delivery retain account/security identifiers through reconciliation. |
| Internal consumers | PortfolioRecords owns fund-account observations, FinancialOperations owns reconciliation and payment workflows, Execution and Risk own trading controls, and Ledger owns postings. Treasury and Accounting read shared operational evidence and statements. A provider snapshot can inform a discrepancy and enters no new posting or settlement path through this batch. |
| Partial or unverified | Plaid investment counts establish fetch results. A durable, reconciled investment observation stream or dedicated loan-balance ingestion would be separate work. Margin, collateral and borrow availability differ by broker. Multi-provider liquidity certification requires defined source precedence and time/currency coverage. No live credentials, account data or transactions participated in this work. |

Relevant source ownership and decisions include
[connection capability support](../../../../src/Meridian.Application/ProviderRouting/ProviderConnectionCapabilitySupport.cs),
[bank statement closing balance authority](../../../../src/Meridian.PortfolioRecords/FundAccounts/BankStatementClosingBalanceAuthority.cs),
[declarative statement mapping](../../../adr/018-declarative-statement-mapping-profiles.md),
[host-wide credential ownership](../../../adr/023-host-wide-provider-credential-ownership.md), and
[brokerage account snapshots](../../../domain/brokerage-account-snapshot.md).

## Extension experiments

These are source walkthroughs of the smallest useful delivery for each integration. The Plaid
scenario also exercises actual adapter and service code with synthetic HTTP. Provider account
onboarding, live compatibility and commercial terms were outside the experiments.

| Experiment | Reusable path | Provider and financial work still required | Complexity found and effect of proposals |
| --- | --- | --- | --- |
| Licensed end-of-day equity bars | Define a daily-bar instance, bind the host-owned credential, scope the HTTP request, qualify symbols and drive retained observations through admission, evidence and health. Research uses the shared catalog; no financial-account discovery is required. | Map symbol/session/venue, adjustment, currency and price units; validate gaps and corrections with vendor fixtures, monitor quota and schema drift, check display and redistribution rights. | The declarative seam already covers a static daily endpoint. A new streaming or tick format adds meaningful transport and storage work. Preserve the current paths and extend only for a proved buyer or research need. |
| Brokerage with positions, activity and order support | Reuse the account catalog, portfolio/activity sync, statement intake, capability report, order admission and credential/connection policy. Route account evidence to Portfolio and Accounting with separate permission checks for trading. | Implement vendor session or OAuth, discover accounts, map orders/fills and restrictions, capture partial fills and executions after reconnect, handle exchange time/currency/fees and independently reconcile against statements. Use replay and synthetic account scenarios. | Provider families can still acquire assumed capabilities from type. Explicit per-capability declarations and comparison with a reported entitlement shrink repeated onboarding work. Order lifecycle remains provider-specific. |
| Read-only bank with multiple accounts | Use one connection for consent, exact account mapping and local account service; feed current balances and retain transaction corrections separately from statement close authority. Return status through the shared sync result. | Implement institution consent/authentication, account discovery, product/region coverage, cursor semantics and real balance meanings. Test missing amounts, zero, duplicate delivery, different currencies and revocation. Monitor staleness and mapping drift. | A receipt and strict balance admission make missing evidence visible. A second provider with meaningfully different currency/account semantics would justify extracting shared bank observation contracts. |
| Custodian or lender delivering a file | Use a controlled upload or scheduled statement fetch, retained evidence, declarative statement mapping and Security Master resolution. Keep casework and journals behind existing Accounting controls. | Agree on file entitlements and distribution, account and instrument identifiers, revision handling, principal/fee/interest/collateral semantics and period completeness. Verify totals against statements and custody records, monitor missing files and retain raw evidence. | Read-only file delivery is the smallest experiment. A common financing exposure view needs typed evidence, source precedence, identifiers and dates. Observations cannot initiate drawdowns, repayments, substitutions or collateral moves. |

The walkthroughs cover the primary concerns of setup operators, integrators, traders and quant
researchers in the interface and adapter columns. Accountants, treasury, portfolio operations and
risk care about joining identity, dates and currency without changing the financial meaning.
Support and security need actionable failures, scoped credentials and preserved evidence. For the
maintainer, a reusable foundation pays off when a second integration can use it with fewer
provider-specific exceptions.

| Perspective | Practical criterion |
| --- | --- |
| First-time user | Separate authorization, account selection, mapping and first successful evidence. |
| Quantitative researcher | Reproduce the source, coverage and adjustment basis used in a historical run. |
| Portfolio manager | Attribute positions and unsupported observations to the correct broker account. |
| Investment accountant | Match a traceable observation to the intended statement period and currency. |
| Treasury manager | Separate current balances, available funds, credit and unsettled cash. |
| Investment operations | See missing, revised and duplicated observations before trying to resolve the differences. |
| Execution trader | Require a supported order expression and account permission before dispatch. |
| Risk manager | Keep borrow availability, margin debit and collateral eligibility independently observable. |
| Data engineer | Capture bounded requests, failure receipts and idempotent replay. |
| Adapter developer | Implement only the contracts the provider supports and use the existing test seams. |
| Operator | Distinguish transport success from usable evidence when troubleshooting. |
| Security reviewer | Bind each credential, consent and authorization decision to its actual scope. |
| Financial-domain architect | Preserve ledger ownership and the economic meaning of unsupported or absent amounts. |
| Product strategist | Compare provider access by the operational workflow it unlocks. |
| Solo maintainer | Prefer small additions to established seams and expand a reusable contract after a second use. |

## Opportunity portfolio and rank

Ideas considered include currency-specific bank accounts, partial synchronization receipts, source
freshness, last-known-good cash, statement comparison, pending-versus-booked cash traces,
credit and collateral observations, improved broker borrow-fee coverage, qualified account and
instrument identity, custodian onboarding from example files, read-only FX and corridor rates,
host-wide licensing evidence, reusable provider replay fixtures, and typed connection capabilities.
A universal provider interface, automatic posting from feeds, and automatic balance currency
conversion were rejected. They would conflate unrelated operations, remove a control boundary, or
manufacture a value without dated FX evidence.

| Rank | When | Proposal and owner | Smallest useful proof and tradeoff |
| --- | --- | --- | --- |
| 1 | Now | Admit only evidenced deposit balances and report each mapped account result. Owner is Plaid ingress over PortfolioRecords. | Exercise real HTTP mapping, exact active-account/currency checks and retained cash. A warning alone would still admit invalid amounts. The narrower bank-only rule excludes previously accepted values for non-deposit or mismatched accounts. |
| 2 | Next | Carry balance time, source and coverage into the shared treasury projection. Owner is the treasury read model and PortfolioRecords. | Display retained observation date and explicit last-known, missing, and statement-backed states for one bank account in both clients. Compare a later provider read with a statement and retain both. Wait for #4111/#4112 and settle source precedence. A second read model would create drift. |
| 3 | Next | Add a reviewer-only exception for an as-of-matched statement/provider balance discrepancy. Owner is FinancialOperations. | Show amounts side by side with provenance, comparable scope and a deterministic exception identity. Replaying a feed must neither clear the discrepancy nor post a journal. Needs date/period semantics from rank 2. |
| 4 | Later | Turn inherited financial capability assumptions into explicit declarations, starting with one bank, one broker and file-only custody. Owner is ProviderRouting and adapter contracts. | Report configured, vendor-reported, and unavailable separately, including an expired entitlement and a disabled route. Keep legacy read compatibility during migration and reject declarations that imply the adapter can issue instructions it cannot send. |
| 5 | Later | Add typed liability and secured financing observations. Owner is financial domains and adapter normalization. | Map a single consented principal, interest or credit limit value with an explicit unavailable field and reconcile it to the appropriate statement. Keep collateral eligibility, loan principal, available credit and cash independent. Price and scope provider contracts before adopting a live feed. |
| 6 | Experiment | Compare institutional custody or lender reporting against an existing standardized file profile. Owner is statement ingress and Security Master. | Use known fixtures with a revised file and unresolved instrument. Stop if unavoidable custom code dominates or contractual access is unavailable. Hosted generic connector work should reuse the current capture/receipt path and wait for proven need. |

## Selected delivery and acceptance

The order of implementation follows the observation path. The adapter first preserves missing
currency/amount and carries the account type from Plaid. The service then admits current balances
only for exact response Item/account bindings, active matching bank accounts, recognized matching
currency, and amounts that fit existing storage. A real zero, negative balance or positive balance
is retained as the institution's observation. Results with duplicate observations or competing
eligible links targeting the same bank account have no cash side effect. The final
step adds a per-account result to the existing sync response while preserving the aggregate count and
transaction cursor on a balance-only call. The Item's last sync timestamp advances on a balance-only
call when evidence is saved. This uses the existing fund-account store without a
migration. Previously retained observations need a separate provenance and reconciliation review
before any correction.

The acceptance cases include available funds with missing current balance, absent and unofficial
currencies, product-specific liabilities or investment values, currency mismatch, incompatible
entity mapping, wrong Item identity, provider ID case changes, competing active Items, repeated
observations, and a mixed account result. The
tests run the workstation endpoint, Plaid adapter and fund-account history with isolated data.
[Operator procedure](../../../operators/plaid-provider-operations.md)

## Expansion shortlist

| Service | Distinctive capability and first increment | Access, rights and maintenance |
| --- | --- | --- |
| Plaid Liabilities | Read principal and terms for eligible credit or lending products. Start with one liability type and no payment operations. | Requires institution support, consent and product approval. Validate commercial rights and permitted retention for the deployment. Medium maintenance for product-specific fields. [API](https://plaid.com/docs/api/products/liabilities/) |
| IBKR Flex | Extend the established custody/statement path to carry broker financing and commission evidence through the same reconciliation controls. | Requires an eligible IBKR account, a configured query and a Flex token. Customer reporting access and service terms govern use. Medium maintenance for report schema and correction handling. [IBKR Web API documentation](https://www.interactivebrokers.com/campus/ibkr-api-page/webapi-doc/) |
| Wise Business | Currency-specific statement evidence and FX transfer history for operations with several currencies. Start with a statement import. | Requires an eligible business profile and statement access. API and partner terms govern authorization and data use. Medium burden for currency, fees, transfer matching and reversals. [Balance Statement API](https://docs.wise.com/api-reference/balance-statement) |
| TrueLayer Data | Consent-based bank account, balance and transaction evidence for supported markets. Start with one read-only account and preserve booked and pending semantics. | Requires developer onboarding and eligible institutions, region and consent scopes. Verify redistribution, retention and applicable regulated access terms. Medium maintenance for coverage, schema and consent renewal. [Data API](https://docs.truelayer.com/docs/data-api-basics) |
| Custodian CAMT.053 | Use an existing ISO 20022 intake path for a custodian's bank cash statements. Pair it with separately authorized custody position evidence. | Requires institution relationship, entitled accounts and file delivery rights. Extend profiles for bank-specific variations and test statement revisions. Lower transport burden for controlled upload. [ISO 20022](https://www.swift.com/standards/iso-20022) |
| Databento | Licensed normalized market-event history for equities or futures and cross-feed research validation. Begin with one dataset and bounded historical collection. | Requires a data account and dataset rights. Check venue fees and display/redistribution terms. Medium to high maintenance for symbology, venue semantics and amendments. [Documentation](https://databento.com/docs) |
| Alpaca Broker API | Embedded customer account and brokerage-platform coverage, distinct from the existing Trading API. Evaluate business fit before writing an adapter. | Requires commercial onboarding and a separate access, tenant and identity model. High compliance and maintenance burden. Provider approval, account disclosures and data rights apply. [Broker API](https://docs.alpaca.markets/docs/about-broker-api) |

Follow the current batch with shared source/date coverage and a read-only balance discrepancy for
one bank-account workflow. Validate same-currency authority and stale/missing states against #4111
and #4112 before exposing portfolio totals. Defer live onboarding, financing promotion, multi-item
account consolidation, retroactive balance repair and expanded transaction authority pending the
required product, financial and independent human review.

The remaining deployment questions include how to associate Plaid Items with independent tenant
owners, how to partition test and production evidence after an Item retires, which timestamp and
source control statement comparison, and which institution contracts permit long-term storage or
cross-provider redisplay. This iteration prevents simultaneous eligible bindings to the same account
from writing cash history across environments. It introduces no environment partition or change to
Item ownership, and the provider's production behavior remains live-untested.
