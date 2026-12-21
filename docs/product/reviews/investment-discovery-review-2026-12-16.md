# Investment discovery review: reported fundamentals (2026-12-16)

Reviewed baseline: `origin/main` at `0c2a2b73`. Earlier reviews:
[2026-12-07](investment-discovery-review-2026-12-07.md),
[2026-12-08](investment-discovery-review-2026-12-08.md),
[2026-12-12](investment-discovery-review-2026-12-12.md),
[2026-12-13](investment-discovery-review-2026-12-13.md) and, for bonds,
[2026-12-10](bond-opportunity-origination-2026-12-10.md). Behaviour and contracts are in
[Strategy builder discovery](../../engineering/strategy-builder-discovery.md#reported-facts).

Open PRs checked for overlap in `src/Meridian.Backtesting/StrategyBuilder/`, the discovery
endpoints and the discovery screen: none of the 22 open PRs at the baseline touches them
(#4408 and #4410 change economic comparisons and contract economics; #4368 changes backfill
receipts and research source selection).

Question: discovery screens equities on calculated price metrics and says "Meridian holds no
reported fundamentals". Is that still true, and if not, can a researcher screen and rank on what
issuers actually reported, as of a past date, without look-ahead?

## What Meridian holds

| Information | Where | Financial meaning and limits |
| --- | --- | --- |
| Retained XBRL facts per CIK | `IEdgarReferenceDataStore.LoadFactsAsync`, written by `EdgarIngestOrchestrator` | Every reported value with taxonomy, concept, unit, period, form, accession and filing date. Issuer-level, not share-class. |
| Content-addressed research datasets | `SaveResearchDatasetAsync` / `LoadResearchDatasetAsync` (`FileEdgarReferenceDataStore`) | Frozen only when historical filing coverage was verified and every fact and filing carries a canonical source digest. |
| Point-in-time fact selection | `EdgarFundamentalSelection.Select` (`Meridian.Contracts`) | Exact period; filing-date admission excludes the research day; conflicts and gaps are statuses, never zeros. **No consumer outside a storage test.** |
| Security → issuer → CIK | `IEntityMasterStore.GetIssuerAsync(securityId, asOf)` (ADR-033), `LegalEntityDto.Cik` | Dated link; the EDGAR ingest creates it. A ticker is never used to choose a CIK. |
| Calculated screen metrics, saved screens, monitor, populations, readiness | `StrategyBuilderDiscovery*` | As in the 2026-12-13 review. |
| Interactive Brokers fundamentals | `ProviderFundamentalReport`, `ProviderDividendEarnings` | Raw provider read model, current only, no filing date: not admissible for point-in-time screening. |
| Sector / industry | Legacy `SymbolMetadata` (ticker-keyed, current); EDGAR SIC codes | Not in the Security Master; not offered. |

So the discovery limitation was out of date: point-in-time issuer fundamentals were retained and
had a selection kernel, but no screen, ranking, saved screen or population could use them.

## Opportunity portfolio

| # | Opportunity | User and question | Evidence | Smallest useful step | Effort | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Reported-fact screening criteria | Equity researcher: which candidates were profitable, or had revenue above X, by what was filed before the date? | `EdgarFundamentalSelection`, research datasets, entity-master issuer links | `ReportedFact` metric with concept/unit/period, read through the issuer link | M | **Selected** |
| 2 | Latest-period selection | Researcher who does not know each filer's fiscal calendar | `Select` needs an exact period | `SelectLatest` by period shape, refusing to fall back past incomplete evidence | S | **Selected** (part of 1) |
| 3 | Reported-fact ranking terms | PM ranking a shortlist by revenue or income | Ranking engine percentile scoring | Same `fact` on rank terms | XS | **Selected** |
| 4 | Filing evidence on every value and change | Reviewer: which filing put this candidate in or out? | Accession, form, filing date on facts | `reported` evidence, criterion `evidence`, membership-change explanation names the filing | S | **Selected** |
| 5 | Browser criteria and evidence | Researcher in the workstation | Discovery panel | Concept/unit/period fields with presets; filing shown beside values | S | **Selected** |
| 6 | Earnings yield / book to price | Value investor | EPS facts + as-traded close | — | M | Next, with guards: share-class-level EPS and splits between period end and screen date must be checked first |
| 7 | Growth between two reported periods | Growth researcher | Two annual periods of one concept | Difference of the two latest admissible years, same unit | S | Next: needs a rule for restated prior years |
| 8 | Margin ratios (net income / revenue) | Quality screen | Two concepts, same period | Same-period, same-unit ratio | S | Next: concept choice for revenue differs between filers (`Revenues`, `RevenueFromContractWithCustomer…`) |
| 9 | Concept-alias resolution | Researcher who types "Revenue" | us-gaap concept variety | — | M | Rejected for now: silently swapping concepts is the substitution this design forbids; presets are offered instead |
| 10 | Sector filter from EDGAR SIC | Sector researcher | `EdgarFilerRecord.Sic` | Filter on SIC as of retention | S | Later: SIC is current, not dated; needs an as-of rule |
| 11 | Reported-fact coverage report | Data steward | Research dataset presence per issuer | List which screened candidates lack a frozen dataset | S | Later: rows already say why |
| 12 | WPF discovery parity | Desktop operator | Shared routes | View model over the same routes | M | Next (carried from 2026-12-13); needs Windows validation |
| 13 | Bond quote and terms readiness | Fixed-income researcher | `BondScreeningService` | Explicit price/terms preflight | M | Next (bond lane O04) |
| 14 | Cross-asset bond/equity ranking | Multi-asset PM | Two workflows | — | M | Rejected: no financially compatible common axis |
| 15 | IB fundamentals in screens | Researcher with IB | `ProviderDividendEarnings` | — | S | Rejected: current snapshot without filing time would introduce look-ahead |
| 16 | Use the latest dataset's restated value for past dates | Researcher | Restatements | — | — | Rejected: filing-date admission already reads what was filed before the date from the latest dataset |
| 17 | Treat missing facts as zero to keep candidates ranked | Researcher | — | — | — | Rejected: missing stays unknown and unranked |
| 18 | MCP read tools for discovery | AI-assisted research | No discovery tools in `Meridian.Mcp` | Read-only screen tool | M | Later |

### Ranked priorities

1. **Reported-fact criteria through the issuer link (1, 2).** *Simpler alternative:* look facts
   up by ticker in `EdgarTickerAssociation`. Rejected: associations are current, so a reassigned
   ticker would read another company's filings; ADR-033 links issuers through the entity master.
2. **Filing evidence (4).** *Simpler alternative:* the value alone. Rejected: a restatement moves
   candidates, and without the accession a monitored change cannot be explained.
3. **Ranking terms (3).** *Simpler alternative:* criteria only. Accepted cheaply because the
   ranking engine already handles missing values as unranked.
4. **Browser fields (5).** *Simpler alternative:* API only. Rejected: discovery is a browser
   workflow and a fact term must be authorable there.
5. **Valuation multiples (6)** deferred: a price-to-earnings figure built from issuer-level EPS
   and an as-traded close is wrong for multi-class issuers and across splits, and the guards need
   their own batch.

## Delivered

- `EdgarFundamentalSelection.SelectLatest` and `HasShape` (`Meridian.Contracts`): latest
  admissible period of one shape, delegating to `Select`.
- `StrategyBuilderReportedFactSource` (`Meridian.Backtesting`): security → issuer (as of date) →
  CIK → frozen research dataset, with a stated reason at each missing step. Registered in
  `AddMeridianStrategyBuilder` from the host's `IEntityMasterStore` and `IEdgarReferenceDataStore`.
- `StrategyBuilderDiscoveryMetric.ReportedFact`, `StrategyBuilderDiscoveryFact`,
  `StrategyBuilderDiscoveryReportedEvidence`; `fact` on criteria and rank terms (omitted from the
  serialized request when null, so existing saved screens keep their criteria hashes).
- Saved-screen membership changes name the filing now read and the one before.
- Browser: "Reported fact (EDGAR)" metric, concept/unit/period fields with presets, filing shown
  beside each value and criterion.

## Acceptance scenarios and where they are tested

`tests/Meridian.Tests/Ui/StrategyBuilderDiscoveryReportedFactEndpointsTests.cs` writes synthetic
bars, entity-master links and EDGAR research datasets; every expectation comes from those filings.

| Scenario | Test |
| --- | --- |
| Several criteria → independently expected candidates, with the filing behind each value | `Screen_OnReportedFacts_ShortlistsTheExpectedIssuers_WithTheFilingBehindEachValue` |
| Missing value stays unavailable (no issuer link; no retained facts) under `Exclude` | same test |
| Missing value under `KeepAsUnverified` is shortlisted unverified and unranked, never zero | `Screen_KeepAsUnverified_ShortlistsMissingFactsUnranked_AndNeverAsZero` |
| Historical screen excludes a filing made on or after the screen date; stale period refused | `Screen_AsOfAPastDate_ReadsOnlyFilingsMadeBeforeIt` |
| Two securities sharing a ticker read their own issuers' facts | `Screen_TellsTwoSecuritiesSharingATickerApart_ByTheirOwnIssuersFacts` |
| Saved screen survives restart; a 10-K/A restatement moves a candidate with the filing named; frozen population unchanged | `SavedScreen_AfterRestartAndRestatement_ExplainsWhichFilingMovedTheCandidate_WhileTheFrozenPopulationStays` |
| Malformed fact terms refused | `Screen_RefusesAReportedFactTermWithoutAFact_AndACalculatedMetricWithOne` |
| Cancellation gives no partial result | `Screen_WhenCancelled_ReturnsNoPartialResult` |
| Period shapes, no fallback past incomplete evidence, ambiguous periods | `tests/Meridian.Tests/SecurityMaster/EdgarFundamentalLatestSelectionTests.cs` |
| Browser: fact term sent with concept/unit/period; filing evidence shown; axe | `strategy-builder-discovery.test.tsx` ("reported facts") |

Raw-versus-adjusted substitution and portfolio-restriction scenarios are unchanged and covered by
the 2026-12-07/08 tests; reported facts are not price-based, so price basis does not apply to them.

End-to-end journey (in the saved-screen test): screen on reported income → save → run →
freeze the shortlist as a research population → restatement arrives → rerun explains the exit →
the population, which the existing population scan and readiness check consume, keeps its members
and the filing that selected them.

## Recommended next batch

Guarded valuation multiples (6) and two-period growth (7), reusing `SelectLatest`; then WPF
discovery parity.
