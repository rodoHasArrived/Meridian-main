# Investment review · Level 2 evidence index

Independent review pending. Synthetic inputs only. The checks below characterize a bounded read-only implementation. They do not sign off all acceptance gates.

## Reproduction and authority

Kickoff main `b528cb3e37542e7143225053e9f677f8b1c2b0ed`. First refresh `8b7b84a126eea7f7acfc406d7f77b34585455e0a` added #4931 with no same-file edits. Repository branch `codex/wave-1-cross-asset-foundations`. The original work checkout had no edits. Its cached remote ref was stale. The initial build during checkout and a subsequent build interrupted before test execution give no baseline test result. The five new projections have no measured base equivalent. Base and candidate use the same Linux x64 cloud computer, .NET SDK 10.0.100, four CPU quota, 16 GiB limit, Xeon Platinum 8573C. The base strict dashboard check lacked write-excel-file/browser in the installed modules. Candidate uses npm ci at the dashboard lock.

Use Portfolio → positions → Review investment evidence, or the trading ticket → Review available inventory. Select one evidence family, exact identifiers, USD or CAD, economic date and UTC knowledge cutoff. Review all lines or follow the source links into selected evidence. Refresh by submitting again. Close to clear, or cancel and retry. The JSON export repeats the authorized GET and rejects response changes. Results have no journal, approval or execution semantics.

The operator needs ViewTrades, plus ViewReporting for F/H or ViewDirectLending for G. Server configuration `InvestmentReview:Grants` is an array of {Actor, Scope, Path}. Each record maps an authenticated actor to one read-only file outside web roots. Scope is {Tenant, Company, Entity, Account, InstrumentRevision, Population, Currency, Family}. Use a unique opaque population per lot and book pair, series and entitlement set, property and loan, LP agreement and tranche, or owner, custody, location and pool respectively. The administrator must verify the entire population against upstream permissions and restrict access to the file. One file must contain only that scope. No record grants access by default. Never accept user-uploaded paths or use live data for testing.

Supply a PascalCase JSON array of ReviewSnapshot records (see Review.cs) by atomic replacement from a trusted publisher. Each record contains the same Scope, AsOf date, Known timestamp with offset, stable Source, Revision starting at 1, Replaces (null on first), Policy and Facts. Facts has the exact constructor shape in the matching service file. Include explicit nulls. Only publish fully attested, native currency populations with all facts known by Known. Materialize corrections as complete replacements. Keep old revisions and dates. Do not modify files in place. Only the latest continuous revision available at cutoff is selected. A missing date, divergent duplicate, gap or mismatched population withholds the report. An 8 MiB source limit, 4096 snapshots and 10000 items per top-level fact array bound the input. Pages are slices of one server response. No server cache or new tables. If a file is unavailable, restore the trusted archive, revalidate the scope and replay. Remove that family’s mapping to disable reads. Revert the endpoint and component integrations to remove the UI. Neither operation removes source facts or changes books.

### Lineage and assumptions

The five services live in src/Meridian.Ui.Shared/Services/InvestmentReview. Each path is grant → ReviewReader.ReadAsync → Review.Select → family Project → GET /api/workstation/investment-review → investment-review.tsx → ProjectionTests. The source adapter is for externally prepared historical evidence. **Automatic extraction from Meridian domain stores is outstanding.** The server relies on publishers for completeness, upstream identity normalization, instrument type, entitlements and the truth of policy elections. Do not activate these views for operating decisions without validation of those dependencies.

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
| W07, W08 | Three cutoffs isolate mark and notice corrections. Different actor and CAD account denied before file access. No populated cross-currency export trial. |
| W09, W10 | Conflict rejects whole report. Separate equal receipts sum to 1400. Loaded old result stays −18 when next read is −15. No concurrent mid-page mutation test. |
| W11, W12 | Missing, stale and unknown components exercised. Cancellation, simultaneous pure projections and unchanged input checked. No outbox, command bus, provider or financial table interception. |

GeneratedConservation exercises 99 sale sizes, loan maturities, calls and inventory sizes. Additional cap, timing, final-principal, adverse ordering and calendar permutations remain. Browser test investment-review.test.tsx exercises all five selectors, repeated reads, cancellation and account remount with mocked responses. This is component coverage, not full operator certification.

## Receipts and measurement

The focused Release harness compiles the exact files in src/Meridian.Ui.Shared/Services/InvestmentReview and tests/Meridian.Tests/InvestmentReview in a temporary net10.0 xUnit project with FluentAssertions 8.11.0, xUnit 2.9.3 and Microsoft.NET.Test.Sdk 18.10.1. `dotnet test ../check -c Release --no-restore --logger trx --results-directory /workspace/isolated3` returned 0 with 55 passed, 0 failed, 0 skipped. This includes BoundaryProfiles and RejectBrokenHistoryAndUnsupportedTerms. The candidate server sources are at b84e908aafcce95b969ab63946acc61c90cc58b9, with boundary tests added afterward. To reproduce in the repository run `dotnet test tests/Meridian.Tests -c Release --filter FullyQualifiedName~InvestmentReview` which additionally includes the HTTP test InvestmentReview_RequiresExactScopeAndReplaysOneLot. For the browser run `npx vitest run src/screens/investment-review.test.tsx` from the dashboard. The initial five tests passed, as did the 62-test combined run with portfolio-screen.test.tsx. The shared table replacement passed five tests and the workstation governance script. Final integration and check status are tracked in the draft. The environment-gated scan lists 118 tests in 16 classes by textual association. No PostgreSQL runs are implied.

Run `bash benchmarks/InvestmentReview/run.sh` from the repository root. Candidate b84e908aafcce95b969ab63946acc61c90cc58b9 returned 0 in 34.562 s including compilation. Seed 413, Release, sequential, in-memory, zero database trips. Inputs constructed before timing. Times in ms include oracle checks and result formatting. First observation per family in one process, then 20 warm observations with nearest-rank p95. Allocation is the upper middle warm observation in bytes. Gen 0 collections include first observation. Peak RSS is cumulative process high water in bytes.

| Workload | First | Median | p95 | Allocated | Gen 0 | RSS |
|---|---:|---:|---:|---:|---:|---:|
| E 1000 × 80 | 436.97 | 99.48 | 546.69 | 49181544 | 7 | 203309056 |
| F 10000 × 12, two bases | 156.32 | 117.44 | 235.95 | 72165640 | 12 | 205082624 |
| G 2000 × 60–360 | 554.86 | 293.52 | 372.13 | 121129240 | 19 | 205582336 |
| H 5000 × 100 | 509.41 | 192.75 | 535.21 | 192560040 | 30 | 207855616 |
| K 50000 × 2 | 435.95 | 153.42 | 246.36 | 186000040 | 29 | 208539648 |
| Mixed 25 + 100 and drills | 6.18 | 5.83 | 9.87 | 4228048 | 1 | 208539648 |

Zero delta on the harness assertions for accumulation, relieved basis and cost residual, principal conservation, uncalled balance and range union. The mixed pass repeats those checks. This is a partial benchmark. No comparable legacy implementation was timed. CPU contention makes these numbers exploratory. E lacks sparse correction and drill timings. F lacks checkpoint and query comparisons. G has no separate streamed calculation. H uses current cancelled notices and lacks incremental and paging measurements. K uses a small overlapping set oracle and a released unit within the overlap. Repeated release invalidation and storage latency were not measured. Mixed omits network, scope change, cancellation latency, cache invalidation and retained memory. No regression threshold conclusion.

## Concurrent work

Open at inspection, all owned by rodoHasArrived. Same-file changes require integration review. #4856 ecb7544be6e5 and #4748 9b0ec101f480 touch portfolio. #4855 97442fb1d2ce touches the order form. #4846 987769783331 and #4800 3c34c1dd2b24 touch workstation routing. #4812 dc9ee90ef3bd touches both portfolio and routing. #4862 0430c1e9b591 historical NAV and #4861 868918f20ebd margin balances are separate sources. No open branch was imported. The review GET is additive. Preserve both registrations and the account reset behavior when resolving future route or form conflicts.
