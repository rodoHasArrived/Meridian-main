# Investment review · Level 2 evidence index

Independent review pending. Synthetic inputs only. The checks below characterize a bounded read-only implementation. They do not sign off all acceptance gates.

## Follow-up to merged PR #4937

GitHub recorded #4937 as merged on 2026-12-28. The follow-up branch `codex/investment-review-replay-audit` starts at `91c5c83011423de7d8a47c63e92be2ed2dcf65eb`. Tested implementation `6954da5c9336885af3be89938f36e928782fdf70`. The original Wave 1 receipts and in-memory timings below are historical. The follow-up changes server replay and isolated verification. It adds no production schema, migration, backfill, credentials, financial command or approval.

### Historical input contract

Open the same Portfolio or ticket review described below. Request the original economic date, replay with a cutoff before a correction was accepted, then advance only the cutoff. Use Selected evidence to inspect Owner, Projection and Revisions. Refresh the original cutoff to reproduce the earlier result. Independent retained balances remain visible when a supplement fails validation.

Version `investment-review/3` still accepts complete snapshots. To reconstruct from dated facts, the existing accepted ReviewedTerms vault document can also include History with CompleteThrough equal to the exact reporting date and Rows of the matching type in [ReviewedHistory.cs](../../src/Meridian.Ui.Shared/Services/InvestmentReview/ReviewedHistory.cs). Provide explicit arrays, including empty arrays only for confirmed complete negative coverage. Do not populate both historical event arrays and equivalent snapshot transactions. Continue using the owner digest, exact grant and independent document acceptance described below. A new correction requires a replacement document with a continuous outer revision chain. An operator read cannot accept new terms.

Each typed row has Id, Revision, Replaces, Effective, Known, Reversed, Value and optional Prospective. Use a stable ID per fact and payload type, version 1 with null predecessor, then continuous replacements. Each accepted document freezes inner knowledge at its acceptance. Exact duplicates count once. Out-of-order arrivals are sorted by ID and revision. Conflicting duplicates, broken chains and ambiguous same-day sale order withhold the dependent calculation. Only selected payloads appear alongside revision metadata. Future knowledge is excluded. A correction can move an event outside the economic period. Prospective amendments preserve the previous revision until effective. A reversal removes the selected amount without adding counter-cash. Each array is limited to 10000 rows within the existing 1 MiB document limit.

| Workflow and test in HistoryTests.cs | Supported reconstruction and independent assertion |
|---|---|
| E · RecordOwnershipSurvivesSaleAndFixingCorrectionsRespectCutoff | PreferredHistory contains signed depositary-unit trades, dated index observations, complete quarterly periods and allocated calls. Under the supported regular-way convention, trade precedes ex and settlement occurs by record. Entitled shares must reconcile. After sale, current units are 0, bank cash is 900, holder unpaid is 1000 and the revised per-share undeclared balance moves from 0.175 to 0.30. Missing fixing leaves cash intact. |
| F · ElectedSalesRoundInOrderAndFinalDisposalReceivesResidual | BookHistory pins policy, lot, inception, elected book pair, opening and retained balances. Trade-date sales in the final reported coupon interval follow dated reductions and impairments. Six equal units with cost 100 give two successive 16.67 reliefs and 66.66 retained. The final four absorb 66.66. Proceeds, sold accrued and fees stay separate. |
| G · CorrectedReceiptCanMoveBeyondDateWithoutMovingEscrowExpense | LoanHistory supplies dated mixed payment allocations and separate tax and insurance expenses. A 500 principal and 200 escrow allocation moving beyond cutoff restores principal from 1199500 to 1200000 and lowers escrow from 600 to 400. The tax expense remains. The owner bridge checks transaction IDs, dates and each component. Undated void state withholds the affected preview. Future appraisals are excluded. |
| H · CommitmentAmendmentAndTransferRespectInvestorWindow | InvestorHistory requires the authorized investor, agreement and tranche. Notices and movements are selected individually. An amendment moves uncalled capacity from 580 to 780. On the effective outgoing transfer date that investor's projection is refused. |
| K · DeliveredSaleAndReversedClaimsAreNotDeductedAgain | CustodyHistory selects restrictions and the confirmed single-stock contract. A delivered sale leaves the settled pool intact. A reversed lien restores 6000 to 8000 free, or 40 to 53 additional 150-share contracts. Gaps and conflicting payloads are refused. |

The history path needs accepted complete coverage. It cannot infer older facts from a current balance. Exclusions include special ex-date rules, trades spanning earlier coupon intervals, changing-rate or shared-lien mortgages, reconstruction of an unrecorded void time, automatic allocation to a transferee and unverified settlement or option delivery. Unavailable evidence remains unavailable. Disable the optional history path by withdrawing its grant or replacing it with separately reviewed snapshot evidence. Keep original documents for replay and revert the implementation commits to remove the feature.

### Verification boundary

The test `ScopedOwners_RequireAcceptanceAndNeverDispatchCommands` runs for all five families. The HTTP graph uses the normal workstation GET, configured grants, MeridianReviewSource, pre-acceptance replay, simultaneous reads, cancellation while opening evidence, retry and another account denial. A tampered document is rejected separately. The tests intercept orders, risk reservations, journal drafts and storage, security change outbox and brokerage sync. Only explicitly enumerated read methods are allowed on owner doubles.

Run `bash benchmarks/InvestmentReview/postgres.sh audit` after the Release test build. The script starts an isolated networkless PostgreSQL 16 container with a private Unix socket and no external connection parameters. The fixture installs the existing fund-account migrations in a unique schema per case. E/F/K use PostgresFundAccountStore. G loan events, H commitment and each vault document use synthetic PostgreSQL-backed doubles. Authorization, vault metadata and remaining owner dependencies use local doubles. Fixture setup writes finish before the measured operator requests. The application role has SELECT privileges and read-only transactions. Each case compares row counts and full-row checksums across every table in its schema. The script checks pg_stat_statements and PostgreSQL modification/error logs independently of final balances. This checks attempted SQL mutations as well as committed changes. No production finance data, provider connections or application posting jobs participate.

### PostgreSQL benchmark

Run `bash benchmarks/InvestmentReview/postgres.sh` twice. Each run starts a new cluster and seeds 68113 immutable synthetic rows, including revisions and a second account, and a 499999-entry upcoming-call index. The role executing projections cannot modify either. PostgreSQL 16.16, Linux x64, Xeon Platinum 8370C, four-CPU quota, .NET SDK 10.0.100, Release, sequential, seed 413. The original generator and in-memory reference remain available via `bash benchmarks/InvestmentReview/run.sh`. Benchmarks exercise a synthetic IReviewSource and the application projections. The separate HTTP audit above exercises the scoped owner bridge.

The E, F, G, H and K workloads use 1000 × 80 periods, 10000 × 12 periods across two books, 2000 schedules up to 360 months, 5000 × 100 notices and 50000 × 2 claims. Full scans issue one query per bounded 1000-record batch. F and H replay only the 100 corrected lots and one revised interest against in-memory checkpoints. G streams maturities and checks each against full detail. K checks the independent unit union before and after release. Mixed verifies five reports against isolated results, drills, switches account and replays a correction. Cancel interrupts a separate slow SQL request with a 10 ms cancellation timer. It includes the delay. Query counts exclude connection setup and metadata.

Run `bash benchmarks/InvestmentReview/postgres.sh base` then `bash benchmarks/InvestmentReview/postgres.sh bench` and repeat in that order. Base mode extracts the original projection directory with git archive at the pinned follow-up base. These four fresh runs used identical fixture generation. The storage adapter reads actual rows through Npgsql. Metrics include fetching, deserializing, projecting and checking the requested result unless the row is a fetch-only page. Counts are measured and asserted per iteration. The first measurement per workload is separate from 20 warm measurements. Each pair shows median / nearest-rank p95 in milliseconds. Last columns are candidate run 2 first observation (ms), upper median current-thread allocated bytes, Gen 0 count, process high-water bytes and managed heap delta after collection. Heap changes include collection noise.

| Workload | SQL | Base 1 | Candidate 1 | Base 2 | Candidate 2 | First | Bytes | Gen 0 | Peak | Heap delta |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| E | 1 | 301.50 / 502.00 | 270.67 / 1016.86 | 282.63 / 608.00 | 273.50 / 603.05 | 1045.17 | 175944520 | 149 | 118685696 | 360824 |
| F | 10 | 153.50 / 241.14 | 152.13 / 194.95 | 149.13 / 178.05 | 139.29 / 212.67 | 194.77 | 104858664 | 89 | 118091776 | 131056 |
| G | 2 | 239.86 / 318.11 | 231.79 / 258.41 | 234.07 / 254.62 | 228.80 / 284.42 | 231.34 | 128920944 | 108 | 121810944 | 143592 |
| H | 5 | 1036.93 / 1152.02 | 1111.22 / 1203.07 | 1076.68 / 1209.95 | 1084.72 / 1247.61 | 1185.58 | 698231872 | 585 | 126078976 | 144608 |
| K | 50 | 788.24 / 1926.57 | 750.23 / 798.38 | 710.40 / 792.50 | 740.68 / 835.87 | 861.27 | 522091960 | 438 | 126078976 | 104752 |
| F-incremental | 1 | 3.26 / 3.56 | 2.54 / 2.93 | 2.49 / 2.92 | 3.11 / 3.44 | 10.18 | 1183344 | 1 | 126078976 | 624 |
| H-incremental | 1 | 1.28 / 1.69 | 1.37 / 1.57 | 1.32 / 2.34 | 1.34 / 1.53 | 1.54 | 221944 | 2 | 126078976 | 600 |
| G-stream | 2 | 87.97 / 112.24 | 85.67 / 95.95 | 87.15 / 115.47 | 81.91 / 93.46 | 98.52 | 7241344 | 7 | 126078976 | 110272 |
| E-drill | 2 | 2.18 / 2.52 | 2.29 / 2.74 | 2.33 / 3.16 | 2.08 / 2.58 | 18.93 | 458816 | 1 | 126078976 | 124344 |
| K-release | 4 | 1.70 / 1.87 | 1.68 / 2.56 | 1.69 / 2.50 | 1.69 / 1.84 | 2.87 | 64168 | 1 | 126078976 | 552 |
| F-page-25 | 1 | 0.41 / 0.50 | 0.38 / 0.45 | 0.38 / 0.50 | 0.42 / 0.52 | 1.15 | 49624 | 1 | 126078976 | 1872 |
| H-page-25 | 1 | 0.27 / 0.60 | 0.24 / 0.39 | 0.21 / 0.35 | 0.23 / 0.32 | 4.71 | 1696 | 1 | 126078976 | -136 |
| Cancel-25 | 1 | 15.67 / 17.00 | 16.18 / 17.40 | 16.34 / 29.69 | 16.05 / 16.82 | 37.38 | 4912 | 1 | 126078976 | 14848 |
| Mixed-25 | 24 | 26.94 / 52.01 | 19.94 / 27.65 | 27.83 / 57.06 | 19.13 / 27.06 | 21.62 | 2618688 | 3 | 126078976 | 2096 |
| F-page-100 | 1 | 0.58 / 0.74 | 0.84 / 1.28 | 0.52 / 0.62 | 0.65 / 0.77 | 0.97 | 191224 | 1 | 126078976 | 624 |
| H-page-100 | 1 | 0.32 / 0.37 | 0.25 / 2.00 | 0.20 / 0.37 | 0.30 / 0.47 | 0.55 | 3496 | 1 | 126078976 | -504 |
| Cancel-100 | 1 | 15.76 / 18.20 | 16.53 / 19.81 | 16.06 / 18.38 | 16.36 / 21.00 | 17.24 | 3888 | 1 | 126078976 | -104 |
| Mixed-100 | 24 | 16.22 / 22.59 | 18.93 / 24.00 | 17.64 / 22.21 | 15.28 / 21.41 | 17.65 | 2618552 | 3 | 131145728 | 2072 |

Both paired runs returned zero numerical differences for the asserted totals, deltas, order and page lengths. The 25- and 100-line mixed paths each issue 24 queries. Each F and H page is one query. The base and candidate share the same synthetic PostgreSQL adapter. This isolates the projection change and cannot predict the production service latency of every owner. Performance comparisons above the proposed 10% investigation threshold in both pairs include F-page-100 median, F-page-100 p95, H-page-100 p95. Timings are exploratory on shared hardware. There is no timing assertion.

The first paired comparison showed a repeatable F full-replay p95 increase of about 30% (190.00 → 247.75 and 177.25 → 231.33 ms). The initial implementation constructed a disposal list even for a single aggregate sale. Commit 6954da5c93 restores the direct path and computes explicit historical allocations in one pass. Full F allocation fell from 109579464 to 104858664 bytes versus 104058664 at base. The full p95 flag did not recur in both final pairs.

The three remaining flags are fetch-only microbenchmarks. F 100-row median increases were 0.26 and 0.13 ms. Its p95 increases were 0.54 and 0.15 ms. The optional Disposals property adds 17 serialized bytes per lot when null and the reader allocated roughly 7 KiB more per 100 rows. H 100-row p95 rose by 1.63 and 0.10 ms despite identical SQL and 3496 bytes allocated on both paths. Cumulative PostgreSQL execution time across all 42 H pages was 2.05 versus 1.62 ms and 1.67 versus 1.91 ms. Server time does not show a sustained increase. Scheduling and client overhead remain plausible contributors. These flags remain visible for performance review. They are not financial mismatches.

Each cluster recorded 2715 completed snapshot queries returning 1490892 rows and 42 upcoming-page queries returning 2625 rows. These totals include preparation reads and repeats. A cancelled statement does not contribute a completed query. Final wall times including installation, seeding and cleanup were 87.913, 83.317, 78.089 and 76.063 seconds in table order. The audit took 42.987 seconds including setup.

### Follow-up receipts

`dotnet build src/Meridian.Ui.Shared -c Release --no-restore -p:RunAnalyzers=false -p:BuildProjectReferences=false` with Release dependencies already built returned 0 in 3m01.11s with 117 warnings. `dotnet test tests/Meridian.Tests -c Release --no-restore -p:RunAnalyzers=false -p:BuildProjectReferences=false --filter FullyQualifiedName~InvestmentReview --logger trx --results-directory /workspace/w3final` returned 0. The fresh TRX SHA-256 was `3ff818ed76d2ea42f939d6cd59fbddc2a0cc01c0a59feee963c566eae8b3c473`. Verified 67 unique passes including the 52 case IDs below, five historical tests, four additional boundary and conservation checks, five owner journeys and the existing HTTP replay. No failures or skips.

The PostgreSQL audit returned 0 with five passing journeys. No financial commands were observed at the intercepted boundaries. Schema counts and checksums matched before and after. PostgreSQL recorded no attempted modifications by the reader. The proof covers these five journeys under the isolated store and doubles. It does not certify an arbitrary deployment. Initial diagnostic runs with a metadata query classifier error, concurrent script edit and an incomplete build were excluded. An early synthetic one-year bond had already matured on its test date. The final HTTP fixture uses a two-year performing bond at the first anniversary with the same 968 cost and 950 mark. A separate AI review identified rounding, effective-date correction, historical disclosure and coverage issues that were addressed before the measured runs. Independent human review remains pending.

The follow-up overlaps #4965 (rodoHasArrived, 0b7c3e95217c) and #4800 (rodoHasArrived, 3c34c1dd2b24) at the shared UI project level. No open branch was imported.

## Original Wave 1 reproduction and authority

Kickoff main `b528cb3e37542e7143225053e9f677f8b1c2b0ed`. First refresh `8b7b84a126eea7f7acfc406d7f77b34585455e0a` added #4931 with no same-file edits. Repository branch `codex/wave-1-cross-asset-foundations`. The original work checkout had no edits. Its cached remote ref was stale. The initial build during checkout and a subsequent build interrupted before test execution give no baseline test result. The five new projections have no measured base equivalent. Base and candidate use the same Linux x64 cloud computer, .NET SDK 10.0.100, four CPU quota, 16 GiB limit, Xeon Platinum 8573C. The base strict dashboard check lacked write-excel-file/browser in the installed modules. Candidate uses npm ci at the dashboard lock.

Use Portfolio → positions → Review investment evidence, or the trading ticket → Review available inventory. Select one evidence family, exact identifiers, USD or CAD, economic date and UTC knowledge cutoff. Review all lines or follow the source links into selected evidence. Refresh by submitting again. Close to clear, or cancel and retry. The JSON export repeats the authorized GET and rejects response changes. Results have no journal, approval or execution semantics.

The operator needs ViewTrades, plus ViewReporting for F/H or ViewDirectLending for G. Server configuration `InvestmentReview:Grants` is an array of {Actor, Scope, OwnerId, FamilyOfficeId, Documents}. Scope is {Tenant, Company, Entity, Account, InstrumentRevision, Population, Currency, Family}. No mapping or duplicate mappings deny access. Actor and every scope field must match exactly before any detail read. Use a distinct population per approved lot and book pair, series and entitlement set, property and loan, LP agreement and tranche, or owner, custody, location and pool. Assign only populations independently authorized for the operator. In particular the loan service takes a loan ID and the LP service takes family office and entity. The grant must establish their relationship to this company, account and instrument. No data file paths are accepted. Remove old Path mappings before enabling this version.

### Retained inputs

* E, F and K use a security GUID as OwnerId. Entity and Account are GUIDs. MeridianReviewSource.HoldingAsync requires current tenant/company fund authorization via IReconciliationApiService.GetAuthorizedFundAccountAsync. IFundAccountStore.GetAccountAsync must agree on fund, account and entity. GetCustodianSnapshotAsync must return the accepted complete statement for the exact date and knowledge cutoff, with one long line for that security and currency. E binds current units. F verifies remaining units and uses BondHoldingNormalization.Calculate for clean value, leaving accrued separate. K requires independent support for the settled pool matching statement quantity.
* G uses a loan GUID as OwnerId. LoanAsync filters IDirectLendingService.GetHistoryAsync by recorded and effective dates and replays a contiguous history with DirectLendingEventRebuilder in memory. GetCashTransactionsAsync and GetPaymentAllocationsAsync supply settlement and allocation evidence. Mixed payments must match by ID, currency, date and amounts. A single drawdown and real property are required for the full schedule. Retained balances, collateral and contractual terms constrain the reviewed projection.
* H uses commitment ID as OwnerId. FamilyOfficeId is mandatory. CapitalAsync calls IPrivateCapitalLifecycleSource.ReadAsync with one entity and the two time coordinates. It selects the exact investor commitment, matching activity, source revision, NAV and appraisal age. Manager issuance endpoints are never called.

### Supplemental evidence and recovery

First read with Documents empty to inspect independent balances and the ownerVersion digest. Missing owner history returns unavailable. Missing supplements leave only retained lines. The digest covers scope, date, owner, revision, observed time and retained facts. It is a consistency check. An accepted document in the existing evidence vault supplies independently reviewed terms absent from owner records. No document ingestion, review or acceptance happens here.

Documents contains {VaultId, DocumentId, AsOf, Known} pins, with Known equal to the acceptance timestamp including offset. Document content is one PascalCase JSON ReviewedTerms object with OwnerVersion and Snapshot. Snapshot has Scope, AsOf, Known, Source, Revision (start at 1), Replaces (null on first), Policy and Facts. Use exact constructor fields from Review.cs and the corresponding domain record including explicit nulls. Use one stable source per population and date. Publish a complete replacement per correction and retain prior pins. Snapshot knowledge cannot exceed acceptance. Replay uses acceptance as the earliest operator knowledge. IEvidenceArtifactStore verifies tenant/company identity, accepted review and retained bytes. The adapter checks SHA-256, scope, continuous revisions, conflicting duplicates and the owner digest. Maximum 16 pinned documents per date at cutoff, 1 MiB each, 10000 entries per top-level array. No ad hoc file fallback.

The GET repeats the complete collection and discards changes with HTTP 409. Page, basis, evidence and export requests repeat authorization and compare the full result. Retry with the original cutoff to reproduce history. On missing or changed evidence check the grant and original source revisions. Reconcile the accepted supplement against the current digest before exposing revised amounts. Remove a family's grants to disable it. Revert the panel and GET to withdraw the feature. No migration, new store, financial backfill or book reversal is needed.

### Lineage and assumptions

The route is grant → ReviewReader.ReadAsync → MeridianReviewSource → Review.Select → family Project → GET /api/workstation/investment-review → investment-review.tsx → ProjectionTests. See src/Meridian.Ui.Shared/Services/InvestmentReview and its sibling MeridianReviewSource files. Independent balances use the owner's read models. Completeness of supplemental terms, historical elections, allocations and permissions still depends on the reviewed evidence. A statement quantity alone cannot prove historic entitlement or settled capacity. Keep operating decisions outside this review.

* F. SecurityTradePostingProjector.Validate and TradeAccounting.AllocateSlice concern posting and lot relief. OpenLotCapitalReturn.Project handles a capital return. DailyMarkToMarketService uses carrying value keys and pricing quality. None is invoked to manufacture an opening. Bullet takes an approved inception balance for one performing fixed bullet, regular annual 30/360 cash flows, annual effective yield validated by backward decimal discounting to cents, trade-date sale after coupon, one end-period basis reduction and impairment before relief. Purchased accrued stays separate. Nearest cent ties to even, maturity absorbs remaining accretion and last disposal absorbs the basis residual. The fair mark is total clean value of retained units. Complex disposal sequences, adjustment attribution, independent historical election lookup and full opening/timing/price attribution remain open.
* E. PreferredDividendDimensions.TryResolve distinguishes calculation from accumulation. PreferredSeriesSymbol.Format, PreferredValuation.Yield and PreferredDividendSchedule.Create do not prove record ownership or cash. DividendSettlementEventProducer.ProduceAsync and the attestation panel concern settlement evidence. Preferred consumes confirmed period allocations per underlying share with attested record holdings. Four equal quarters, start-anchored calendar months, actual-day weighting for a split quarter, index plus bp divided by 10000, then floor/cap. No cash rounding on per-share projections. The unit ratio means depositary units per share. Approved call previews reduce forward quantity. Settled balances already reflect delivery. Fixing publications, ex-date lot reconstruction, optional call calendars and incomplete notice coverage need source integration.
* G. DirectLoanAssetModule and DirectLoanStorageModule classify and retain loan terms. IDirectLendingService.GetServicingStateAsync and GetTermsVersionsAsync are separate from contractual prepayment scenarios. Mortgage consumes preallocated receipts. Fixed nominal divided by twelve, decimal repeated discounting, nearest even cents, first-due anchored unadjusted monthly dates, final true-up or one residual balloon. Recurring service covers the year ending YearEnd. Thresholds are inclusive. No lien adjudication, waterfall derivation, holiday adjustment, yield maintenance or defeasance. Curtailments do not alter the original schedule. Aggregate shortfall age assumes FIFO applied service. A dated penalty rate applies to the whole outstanding balance. Property and maturity screens still need direct links and filters.
* H. CapitalCallDraftFactory, CapitalCallFundingIntake.Produce, CapitalCallIssuanceIntake, PrivateCapitalPostingAuthority and BankJournalReviewAdapter concern manager or journal workflows. EuropeanDistributionWaterfall allocations do not establish LP receipts. Interest accepts investor-side notice components and allocated movements. Commitment declines on qualifying funding. Each recall right is valid through expiry. NAV changes after the inclusive statement date are explicit signed deltas. Multiples use gross distributions and qualifying paid-in. Agreement transfer history, partial recall consumption, fund notice feeds and cash-ladder aggregation remain open.
* K. #4865 merged. WorkstationEndpoints.Collateral, OtcCollateral, CollateralExposureDtos and ProviderAccountCapabilityCatalog.Covers do not grant owned inventory. Inventory unions explicit half-open unit ranges within one settled pool. Releases shorten the right edge. Provider net is reconciled against already-excluded ranges. Permissions are ordered account, instrument, broker, market, mandate, freshness. Eligibility, delivery date, pending sales, exercise and adjusted deliverables require upstream proof. No synthetic borrow or incoming settlement counts as owned cover. Account, symbol, quantity or side changes reset the ticket panel. A ticket is not automatically matched to a contract or authorized by a preview.

## Acceptance trace

The method name is the case ID in tests/Meridian.Tests/InvestmentReview. Each line reports the hand expectation asserted. A passing subset leaves the qualifications above and below open.

| Tests | Expected and observed subset |
|---|---|
| E1, E2 | 15000 annual, 3750 quarter. Four omissions give 15000 issuer accumulation with zero declared and gross. |
| E3, E4 | Noncumulative carry 0. Partial declaration leaves 7500 undeclared, 2500 holder unpaid and 10000 issuer outstanding at current size. |
| E5, E6 | 10 underlying, 600 annual. Capped floating annual 15000, missing fixing unavailable. |
| E7, E8 | 50000 consideration, 8000 remaining, 3000 forward. Corrected allocation survives current holdings of zero. |
| F1, F2 | 48 income, +8, 968 then 0. Premium 52 income and −8. |
| F3, F4 | 968 vs 950, −18. Disposal −242, gain 8, cost 726. |
| F5, F6 | 992 cash out split 980 + 12. Observed less projected −3. |
| F7, F8 | Independent cost preserved, no missing-opening residual. Replay −18 and −15. |
| G1, G2 | 6000 monthly interest on 1200000. Regular 1000 and 60000 balloon. |
| G3, G4 | Payment prefix 50751.243781 and total principal 100000. LTV 0.75 or stale. |
| G5, G6 | Inclusive threshold passes at 1.25. Escrow 1700 with principal unchanged. |
| G7, G8 | Payoff 511250. Duplicate corrected receipt reduces 1200000 to 1199300 once. |
| H1, H2 | 700 unfunded. Open 120, uncalled 580, unfunded still 700. |
| H3, H4 | 630 unfunded, 50 open, 580 uncalled. Outside fee outflow 10 leaves 700 unfunded. |
| H5, H6 | Reinstatement gives 670 and 620. Interim NAV 535, residual −3. |
| H7, H8 | 0.25, 1.25, 1.5 and unavailable at zero. Notice 50 → 30 → 0. |
| K1, K2 | 5000 free and 50 contracts. Pending sale leaves 4875, 48 and 75. |
| K3, K4 | Duplicate pledge leaves 8000, absent identity unresolved. Net reconciliation leaves 5000. |
| K5, K6 | Six contracts plus 100. Deficit 100 with zero free. |
| K7, K8 | Blocked or unverified, independent capacity. Release replay 8500 → 8200. |
| W01, W02 | 8000 free with 3750 entitlement. Preview keeps 10000 settled, delivered state 8000 and 3000 next quarter. |
| W03, W04 | 5000 gross, 500 tax, 4500 net on duplicate snapshot. Cost 726 and free 75 on both sides of delivery. No actual cross-feed adapter exercised. |
| W05, W06 | Distinct IDs yield 800 net. 930 cash and 880 projected with 580 separate. Combined arithmetic is test-only. |
| W07, W08 | Three cutoffs isolate mark and notice corrections. Separate USD and CAD 100 open calls. Other account, actor or currency denied before detail. No cross-currency export trial. |
| W09, W10 | Conflict rejects whole report. Separate equal receipts sum to 1400. Loaded old result stays −18 when next read is −15. Mutation between reads rejects the response. Browser checks changed source before paging. |
| W11, W12 | Missing, stale and unknown components exercised. Cancellation, simultaneous pure projections and unchanged input checked. Owner tests whitelist read calls. See the follow-up for command interception and the PostgreSQL census. |

GeneratedConservation exercises 99 sale sizes, loan maturities, calls and inventory sizes. The same loop tests issuer conservation across 99 partial declarations. LeapMonthEndAndFinalPrincipal checks Jan 31 → Feb 29 → Mar 31, a 33.34 residual installment and receipt boundaries. Browser test investment-review.test.tsx exercises all five selectors, repeated reads, cancellation and account remount with mocked responses. This is component coverage, not full operator certification.

## Original Wave 1 receipts and measurement

Base draft 63480b6cdd6dc318af58e5e1481a3ebb835f4795 passed hosted verify-dotnet, verify-docs-workflows and integration-gate. Hosted verify-browser rejected raw timestamps and an unavailable label, blocking quality-gate. Commit 8f3148e1ca uses the shared timestamp and state formatters. Original draft run of 231 repository tests is historical evidence only.

Source candidate 0bae5ebda7e5c93a4e45a0e56b29e52bf4f3af68. The application tests use only local doubles. ScopedOwners_RequireAcceptanceAndNeverDispatchCommands runs for each of E, F, G, H and K. VerifyScopedReviewAsync uses the workstation HTTP graph, exact configuration binding, concurrent requests and wrong-account denial. InvestmentReview_RequiresExactScopeAndReplaysOneLot separately uses a controlled source for correction replay. The server read whitelist is checked at owner boundaries. No claim is made about production storage, provider mutation, cash cross-matching or outbox counts.

Run `dotnet build src/Meridian.Ui.Shared --no-restore -c Release -p:RunAnalyzers=false -p:BuildProjectReferences=false` with Release dependencies built. Run `dotnet test tests/Meridian.Tests -c Release --no-restore -p:RunAnalyzers=false -p:BuildProjectReferences=false --filter 'FullyQualifiedName~InvestmentReview|FullyQualifiedName~DividendSettlement|FullyQualifiedName~CapitalCallFunding|FullyQualifiedName~CollateralExposure|FullyQualifiedName~BondCouponRecognition|FullyQualifiedName~DirectLoan' --logger trx --results-directory /workspace/w2suite` using a fresh results directory.

From src/Meridian.Ui/dashboard run `npx tsc --noEmit -p tsconfig.strict.json` and `npx vitest run src/design-system/design-system-ratchets.test.ts src/screens/investment-review.test.tsx`. The first combined run on the expanded panel passed 52 tests and timed out on one design scan at 60 seconds under concurrent compilation. All 13 panel tests passed, including simulated cancellation, repeated reads, account change, denied stale paging, evidence and export, and refreshed family-specific filters.

Release server build exited 0 in 15m51.76s with 116 warnings. The first 237-test receipt used an earlier server binary and was excluded. Repeated with the final Release server assembly (SHA-256 7e0b835c21f09c0442de1a7aac898a61622823c77e0aedc59c5ba26cdb0f762f) and repository test output in a separate directory. `dotnet vstest /workspace/w2bin/Meridian.Tests.dll --TestCaseFilter:'FullyQualifiedName~InvestmentReview|FullyQualifiedName~DividendSettlement|FullyQualifiedName~CapitalCallFunding|FullyQualifiedName~CollateralExposure|FullyQualifiedName~BondCouponRecognition|FullyQualifiedName~DirectLoan' --logger:trx --ResultsDirectory:/workspace/w2direct` exited 0 in 3m20.369s. The TRX digest was d1e71ccd1e44f6b6465e5870d2e523fd10efe5c73b9534b76367b8229bd4ad54. Verified 237 unique passes, zero failed or skipped. All 52 case names occurred exactly once. The 62 review tests include the five owner paths, four additional projection checks and HTTP replay. The remaining 175 characterize existing consumers selected by the filter. Passing case methods establish the specific assertions in the table. The financial and integration qualifications still apply.

Strict TypeScript exited 0. Browser rerun with the unchanged timeout passed 53/53 in 47.89s, exit 0. Both benchmark runs returned 0 in 3m33.640s and 1m34.751s including compilation. Raw synthetic data, test binaries and run directories are local only. Hosted checks, full solution validation, Windows and PostgreSQL audit coverage are separate from these results.


### Performance

Run `bash benchmarks/InvestmentReview/run.sh` from the root. Both Release passes used .NET 10, seed 413, sequential in-memory projections on the candidate machine above. No external store, SQL or HTTP. Construction is outside timing. The first observation is per workload within a shared process. Each has 20 warm observations, median and nearest-rank p95 in ms. The table reports the second run, plus warm timings from the first run. Bytes are upper median current-thread allocation. Gen 0 collection count includes the first observation. Peak working set is process-wide in bytes. Retained heap change after forced collections includes runtime noise and can be negative. Values below timing resolution display as 0.00.

| Workload | First | Median | p95 | Bytes | Gen 0 | Peak | Heap delta | Prior median / p95 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| E | 1132.68 | 231.31 | 387.67 | 49200440 | 43 | 96325632 | 47656 | 166.00 / 370.62 |
| F | 467.66 | 287.29 | 354.21 | 72165640 | 61 | 102813696 | 648 | 231.27 / 249.06 |
| G | 1118.28 | 920.82 | 1038.67 | 121481240 | 102 | 102731776 | 888 | 1387.76 / 2929.18 |
| H | 1448.71 | 742.29 | 830.71 | 192480056 | 162 | 105508864 | 864 | 2481.35 / 4879.11 |
| K | 1040.64 | 534.47 | 594.12 | 214400040 | 180 | 104968192 | 1152 | 1170.81 / 4052.86 |
| E-drill | 0.37 | 0.08 | 0.20 | 49280 | 1 | 104968192 | 600 | 0.05 / 0.05 |
| E-ledger | 11.76 | 5.07 | 8.84 | 40 | 1 | 104968192 | 600 | 7.75 / 28.06 |
| F-full | 307.63 | 196.03 | 290.19 | 72261704 | 62 | 107286528 | 600 | 433.39 / 1011.90 |
| F-checkpoint | 3.66 | 1.41 | 5.08 | 728200 | 1 | 107286528 | 624 | 1.31 / 3.14 |
| H-full | 463.70 | 355.51 | 451.47 | 192736120 | 163 | 107679744 | 600 | 996.06 / 1347.92 |
| H-checkpoint | 0.14 | 0.10 | 0.82 | 38552 | 1 | 106872832 | 600 | 0.16 / 3.02 |
| G-stream | 140.98 | 133.68 | 176.74 | 352040 | 2 | 112386048 | 600 | 387.28 / 706.57 |
| K-release | 1.26 | 0.01 | 0.01 | 8616 | 1 | 112386048 | 600 | 0.01 / 0.01 |
| H-page-25 | 4.71 | 0.00 | 0.00 | 664 | 2 | 155508736 | 640 | 0.00 / 0.01 |
| Mixed-25 | 49.13 | 33.27 | 62.15 | 1799864 | 2 | 155508736 | 186744 | 89.25 / 109.80 |
| Cancel-25 | 28.28 | 0.05 | 1.37 | 2376 | 1 | 155508736 | 22440 | 0.05 / 1.45 |
| H-page-100 | 0.02 | 0.00 | 0.00 | 2464 | 1 | 155508736 | 600 | 0.00 / 0.01 |
| Mixed-100 | 20.52 | 30.80 | 36.11 | 1800464 | 2 | 155508736 | 1736 | 79.52 / 112.67 |
| Cancel-100 | 2.11 | 0.07 | 0.40 | 2376 | 1 | 155508736 | 672 | 0.04 / 4.47 |

Both passes assert zero numerical difference for the following measured outputs. The workload names match Program.cs.

* E projects 1000 series × 80 quarters with 10 corrected declarations. Outstanding remains 300000 and 3750 transfers for each corrected series. E-ledger sums cash-adjusted periods. E-drill projects a single corrected account.
* F covers 10000 lots × 12 periods × two bases. 100 amended basis reductions invalidate their entries. Sold and retained basis sum to 999 or 1000. The cost residual is 0.75 or 0. F-full and F-checkpoint compare every cost residual.
* G covers 2000 loans over 60 to 360 months. G-stream uses the same iterator as detail without formatting the schedule. Each balloon agrees with full detail and principal sums to 120000 per loan.
* H covers 5000 interests × 100 notices. One cancellation invalidates one interest and increases uncalled from 900 to 901. H-full and H-checkpoint compare uncalled per interest. H-page copies 25 or 100 already sorted notices from 499999 open entries.
* K covers 50000 pools × two indexed claims. The independent integer union has 5000 units. One release increases free from 5000 to 5001. K-release compares both states of that pool.
* Mixed loads 25 or 100 lines from five authorized reports, reopens each, changes account and replays one corrected F overlay of −7. All lines agree with isolated projections. ReviewReader makes 24 synthetic source calls for 12 requests in either size, including two collections per request. Cancel measures cancellation of a suspended source separately.

The checkpoint comparison uses immutable fixture identities in a harness, with no production cache. These timings include checks and formatted lines. Source call counts do not establish database query counts. Real adapter storage, network latency, memory retained by a live operator session, row growth in the underlying stores and full financial side-effect audits remain unverified. The shared machine also ran compilations during measurement. Large timing changes exceed the proposed 10% investigation threshold and differ across repeats under contention. No equivalent base implementation or isolated regression verdict is available. The extra K permission output changes allocations versus the original draft. A performance gate remains open.

## Original Wave 1 concurrent work

Refresh 39dab84b5c6c3043660eddb78e8e41e4958dbcc9 includes 312 main commits since the branch point. The merge simulation was clean. Same-file changes affect API and settings references, WorkstationEndpoints registration, portfolio and order ticket. Full integration against current main requires hosted checks.

Rechecked rodoHasArrived overlaps. Merged heads include portfolio #4856 0e6b2b980740, #4748 f96476fa7f5c, ticket #4855 74b0ac59f3b8, routing #4846 c876043fa4ca, portfolio and routing #4812 dc9ee90ef3bd, NAV #4862 55b87034d486 and margin #4861 dfabf65473da. #4800 3c34c1dd2b24 remains open on routing. No active branch was imported. Preserve additive routing and account reset behavior.
