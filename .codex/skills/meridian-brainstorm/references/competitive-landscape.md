# Competitive Landscape Research Map

Use this reference to choose comparisons when a Meridian task needs competitive analysis.
These are research prompts, not verified vendor limitations, current prices, market-share claims,
or proof of Meridian superiority. Read the current product charter for positioning hypotheses;
verify Meridian capability against the inspected source revision and acceptance evidence.

## Evidence Rules

- Use official product documentation, API references, support matrices, release notes, pricing
  pages, or license text for current factual claims. Record the source link and checked date.
- Compare the specific product, edition, deployment mode, and workflow. Do not generalize one
  product's limitations to an entire category or conflate a research engine with a full platform.
- Distinguish documented support, directly tested behavior, inference, and unknown. A capability
  not found in reviewed documentation is unverified, not proven absent.
- Recheck unstable details such as pricing, hosting options, provider coverage, licensing, and
  entitlements. When pricing is quote-only or access is unavailable, say so; do not recycle figures.
- Treat user demand, switching costs, and willingness to pay as hypotheses until supported by
  user evidence. Scores and simulated persona feedback are prioritization aids, not market validation.
- Include competitive research only when it changes the recommendation or the user requested it.

## Comparison Questions

The names below are search seeds to verify, not endorsements or a current product inventory.

| Category and research seeds | Questions that can change a Meridian recommendation |
| --- | --- |
| Close and controls: BlackLine, Trintech | Which reconciliation, reviewer, materiality, and evidence workflows are documented? How do they integrate with the authoritative ledger? |
| Fund and private-capital operations: Carta, Investran-class products | Which capital-account, allocation, fee, waterfall, notice, and investor workflows are supported, and for which customer profiles? |
| Portfolio accounting and asset servicing: Geneva, eFront, Addepar | What are the declared asset, multi-book, valuation, currency, consolidation, and report-line provenance capabilities? |
| Ledger/payment APIs: Modern Treasury and comparable APIs | What do the idempotency, ledger, bank-format, reconciliation, and operator-approval contracts guarantee? What must an integrator build? |
| Market data: Bloomberg, Databento, Polygon-related offerings | Which data products, adjustments, timestamps, completeness signals, entitlements, usage limits, and retention rights are documented? |
| Research/execution engines: LEAN, NautilusTrader, Backtrader, Zipline | Which asset, simulation, execution, recovery, and integration contracts are supported? What do the actual license and deployment terms permit? |

## Assess Meridian's Fit

For each useful comparison, connect the evidence to one user workflow, an existing Meridian seam,
and a measurable synthetic scenario. Distinguish a current capability from a proposed improvement.
Assess data migration, provider coverage, deployment effort, ongoing maintenance, and switching cost
alongside the feature difference. A small workflow addition can be valuable without replacing an
incumbent system; demonstrate the benefit and the handoff.

Potential comparison dimensions include source-to-report provenance, cross-provider reconciliation,
shared instrument identity, reproducible as-of results, explicit missing/partial states, recovery,
operator workflow, and self-hosted operation. These are dimensions to investigate, not automatically
unique strengths or implemented guarantees.

## Reuse Patterns Selectively

Consider reviewer ergonomics, report clarity, idempotent APIs, bank-format handling, data-quality
signals, and developer onboarding where they solve a specific Meridian problem. Preserve the
current charter's architecture, supported workspaces, evidence discipline, and authority boundaries.
Do not infer rights to reuse source code from public availability; verify the actual license before
recommending integration.
