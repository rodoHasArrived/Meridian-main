# External financial connectivity review: rate publishers and price files without a connector

**Status:** Strategic review and implementation record
**Owner:** core-team
**Reviewed:** 2026-12-24
**Baseline:** `9f501e3d` on `origin/main`. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [22 December review](financial-connectivity-review-2026-12-22-broker-account-changes.md). Its item 17 (a declarative connector for a rate series) is implemented for daily interest-rate fixings, and its item 18 (a file import for bond marks and fixings) in full, in the accompanying pull request. Item numbers continue that review's table.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and not rechecked; **hypothesis** means a product idea with no defect behind it.

## What the source showed

| Area | State at the baseline |
|---|---|
| Declarative connectors | **verified:** `historicalBars`, `corporateActions` and, since 22 December, `fxFixings`. The earlier reviews' "bars and corporate actions only" was out of date. Interest-rate fixings, valuation series, local files and SFTP were absent. |
| Interest-rate sources | **verified:** `ISecurityRateObservationProvider` has two implementations, both compiled: the New York Fed (USD only) and FRED. A loan or floating bond on SONIA, €STR, SARON or any non-USD index has no publisher to compare with and every fixing is typed by hand. |
| Who may supply a contractual fixing | **verified:** `PublishedIndexFixingReview.RecordAsync` and the observed bond fixing route refuse FRED by comparing the provider name with `"fred"`. No source states whether it is a rate's publisher of record. A configured source would have passed that check whatever it was. |
| Bond market inputs | **verified:** `POST /api/reference-data/bonds/market-observations` takes typed JSON, and the browser takes it as pasted JSON. Each row repeats the source name, evidence reference and a SHA-256 the operator must compute. A refusal names no row. No CSV path. |
| Consumers of those inputs | **verified:** `BondMarketWorkflowObservationSource` reads retained fixings and index levels and refuses competing values for one date; bond screening reads ratings; opportunity research and the workflow read quotes. Importing selects no valuation price and posts nothing. |
| Custom REST sources | **verified:** still as recorded: the credential reference is validated and never sent, and paging other than a cursor is refused. |
| Financing costs against a benchmark (item 7) | **verified:** charges, the latest statement's loan and New York Fed rates all exist and nothing joins them. The blocker is a readable balance series: the condition history overwrites `LastConfirmed`, the raw sync snapshots have no range reader, and Interactive Brokers interest carries no rate, principal or period. `FinancingCostReadService` states that it infers no rate. |
| Treasury margin balance (item 9) | **verified:** `TreasuryMarginBasis` still falls back to zero, and no browser or desktop screen displays the field. |
| Inbox item for a narrowed permission (item 11b) | **verified:** nothing produces one. The pull pattern used by the discovery monitor would fit; there is no acknowledgement state. |
| Open pull requests | **verified:** about fifty are open. Ten touch connection settings, bindings, broker sync or bank transfers. None touches `src/Meridian.ProviderSdk/Declarative`, the declarative adapters, the reference-rate routes or the bond market data service. |

## Institutions, connections, accounts and capabilities

Unchanged from the 21 December review, with two additions.

A **capability** of a configured connector is now one of four independently declared reads: daily bars, corporate actions, exchange-rate fixings and interest-rate fixings. A definition declares only what its publisher has. One that declares only fixings is never offered as a price source, and each is published under the contract its consumers already use.

**Authority to supply a contractual fixing** is now a statement a source makes about itself (`IRateFixingAuthorityDeclaration`), separate from being connected, entitled (`PermittedUses`) or permitted (`ManageDirectLending`, `ModifySecurityMaster`). A source declared as a distributor can be read and compared and cannot be recorded from.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| A publisher Meridian has never seen is configured, with no code | It is a rate source; each fixing carries the declared unit, currency and the instance revision | `UnknownPublisher_ConfiguredOnly_IsARateSource_WithDeclaredUnitCurrencyAndTraceableRevision` |
| The same rate published as 4.7031 percent, 470.31 basis points and 0.047031 | Each is 0.047031; -0.58 percent is -0.0058; zero is a rate | `DeclaredUnit_DecidesTheRate_AndIsNeverGuessedFromItsSize` |
| The publisher states null for a Saturday | Absent, counted, never zero, never filled from Friday | `DateThePublisherDidNotFix_IsAbsent_NeverZero_AndNeverCarriedForward` |
| A row is not a number, uses a decimal comma, or belongs to another series | The whole response is refused | `UntrustworthyRow_RefusesTheWholeResponse` |
| The response changes shape or is an error page | Refused, not read as "no fixings" | `ChangedResponseShape_IsRefused_NotReadAsNoFixings` |
| One date has two rates, or a rate and a null | Refused; an exact repeat collapses | `RepeatedRow_Collapses_ButTwoRatesOrARateAndANullForOneDateAreRefused` |
| A rate dated three days ahead | Refused as not yet set | `RowsOutsideTheWindowAreIgnored_AndAFutureDatedRateIsRefused` |
| An undeclared series, or a window past the declared limit | Refused before anything is sent | `UndeclaredSeriesOrOversizedWindow_IsRefusedBeforeAnythingIsSent` |
| The instance is not entitled for valuation | Nothing is sent | `InstanceNotEntitledForValuation_SendsNothing` |
| One instance's credential is revoked, another's secret is missing | Each failure is its own; a working instance still answers | `FailingInstance_DoesNotAffectAnother_AndFailuresStayDistinct` |
| The publisher is down, or the caller cancels | An explicit HTTP failure; cancellation propagates | `TransportFailuresAreExplicit_AndCallerCancellationPropagates` |
| The definition revision cannot be retained | No fixing is returned | `RevisionIsRetainedBeforeFixingsAreReturned_AndAnUnretainableOneReturnsNothing` |
| A publisher of record's fixing is recorded for a loan | Recorded as 4.7031 percent, fraction 0.047031, through the existing review | `PublisherOfRecord_RecordsALoanIndexFixing_ThroughTheExistingReview_InTheDeclaredUnit` |
| A declared distributor is asked to record | Compared, then refused; nothing written and nothing read | `DeclaredDistributor_CanBeComparedButNotRecordedAsContractual_AndNothingIsWritten` |
| An instance is named `nyfed` | Refused at discovery; nothing is published under it | `HostProviderComposition_RegistersThePublisher_DisablingItRemovesIt_AndABuiltInNameIsRefused` |
| A file of 10,005 rows with blank lines between them | Refused whole; 10,000 rows are accepted | `FileLongerThanOneImportCanRead_IsRefusedWhole_AndNeverReadAsItsFirstPart` |
| `4.31` arrives again as `4.310`; a stored row has since been corrected | The same fact; the correction is named and stays in force | `SameNumberWrittenWithTrailingZeros_IsTheSameFact_AndAStoredRowSinceCorrectedIsSaid` |
| The store step sends another file than the one checked | Nothing stored | `StoreThatNamesAnotherFileThanTheOneChecked_StoresNothing` |
| A publisher refuses or times out on the Security Master rate route | A conflict answer | `Read_WhenThePublisherRefusesOrTimesOut_ReturnsAConflictNotAnUnhandledError` |
| A definition omits the unit, the authority, a date bound, or dates rows by publication | Refused with a diagnostic | `DefinitionThatLeavesMeaningOrBoundsOpen_IsRefused` |
| A file of a quote, a fixing, a factor and a rating is checked | Four new rows listed; nothing retained | `Preview_SaysWhatWouldBeRetained_AndRetainsNothing` |
| The file is stored | Four observations carrying the file's digest; the bond workflow reads 4.31 percent as 0.0431 and fills no other date | `Commit_RetainsEveryRowWithTheFileAsItsEvidence_AndTheBondWorkflowReadsTheFixing` |
| The same file, or the same facts in a later file, arrives again | Nothing stored; the first delivery stays the evidence | `SameFileAgain_StoresNothing_AndTheSameFactsInALaterFileAreNotANewObservation` |
| A stored fixing is changed at the same revision | The whole file is refused with the stored value; revision 2 is a correction and the earlier value stays readable at its knowledge time | `ChangedValueAtTheSameRevision_RefusesTheWholeFile_AndAHigherRevisionIsACorrectionThatKeepsHistory` |
| A cell reads `99,875`, `1e2`, blank, `30/11/2026`, or has no unit | The whole file is refused, naming row 3 | `UnreadableOrAmbiguousCell_RefusesTheWholeFile_NamingTheRow` |
| A quote has no clean or dirty basis | Refused | `QuoteWithoutItsBasis_IsRefused_AndAPriceIsNeverAssumedClean` |
| Two sources state different fixings for one date | Both are kept; the workflow still asks for a selection | `TwoSourcesThatDisagree_AreBothRetained_AndTheWorkflowStillDemandsASelection` |
| Another tenant stored the same file | Not seen and not counted | `AnotherTenantsFile_IsNeitherSeenNorCountedAsRetained` |
| A caller who may only view Security Master posts a file | Forbidden; nothing stored | `Route_PreviewsThenCommits_AndAReaderWithoutChangeRightsIsRefused` |

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | What this change alters |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbols | Attribute discovery, registry, backfill routing, declarative connector | A rate publisher with a JSON API and one row per date is now a definition file. Before, it was a compiled provider, a registration, an HTTP client and tests. |
| Multi-capability brokerage | Gateway, account sync, activity and entitlement mapping | Execution SDK, adapter catalog, capability and entitlement reports, borrowing read, change history | Nothing. |
| Read-only bank | Client, transaction and balance mapping | Bank lines, cash reconciliation, Plaid path | Nothing. |
| Financing, custody or file-delivered source | Field mapping, identifiers | Statement connectors, mapping profiles | A pricing, factor or ratings file needs a column mapping in a spreadsheet and no code. A facility or credit-line file still has no typed observation to land in (item 6). |

Accidental complexity that remains: the three fixing capabilities each have their own spec, admission loop and source adapter. They share the URL builder, transport, budget, secret handling and revision evidence. A fourth family should extract the shared row loop first.

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 17a | Interest-rate fixings through configuration | Loan and bond operations, data engineer · declarative connectors | verified: two compiled sources, USD only | A `rateFixings` capability published as an ordinary rate source. **Implemented.** |
| 36 | A source states whether it is a rate's publisher of record | Accounting, security reviewer · reference rates | verified: a name comparison with `"fred"` | One interface and one rule, applied where fixings are recorded. **Implemented.** |
| 18 | File import for bond marks, fixings, factors and ratings | Operations, valuation · fixed income | verified: JSON only, no row in a refusal | A strict CSV reader, a check step and a store step. **Implemented.** |
| 37 | Preview a rate definition against copied responses | Data engineer · declarative connectors | verified: preview covered bars and FX | `rateSeries` on the existing preview. **Implemented.** |
| 17b | Declarative valuation or curve series | Researcher · declarative connectors | verified: none | A curve is several tenors on one date and needs its own shape. Next. |
| 38 | Extract the shared fixing admission loop | Maintainer · declarative connectors | verified: three near-copies | Do it with the fourth family, not before. |
| 39 | Acquisition receipts and instance health for fixings | Operator · declarative connectors | verified: fixings write no receipt | Needs the capability-neutral receipt of the universal assessment's item 40. |
| 40 | Scheduled pickup of a delivered file from a folder | Operations · fixed income | hypothesis | The reader is transport-free; a watched folder needs an actor and an approval rule for unattended storage. |
| 41 | Saved column mappings for a vendor's own file layout | Operations · fixed income | hypothesis | The statement mapping profiles are the pattern. Wait for a second vendor layout. |
| 42 | Compare two sources' marks for one bond and date | Valuation · fixed income | hypothesis | Both are retained already; the read is a join. |
| 43 | CSV import on the desktop | Desktop operator · WPF | verified: the route is shared | Needs a Windows run. |
| 7 | Charged financing against a benchmark rate | Treasurer · financing | verified: no balance series | A range reader over raw sync snapshots first, USD only, labelled as inferred. |
| 9 | Treasury margin balance stops falling back to zero | Treasury · reporting | verified: undisplayed | Small; make it nullable when a screen first shows it. |
| 11b | Inbox item for a narrowed permission or a maintenance shortfall | Operator · operator inbox | verified: no producer | A pull producer over the change log; needs a recency rule in place of acknowledgement. |
| 6 | Typed liability observations | Treasury, risk · financial domains | carried | Still the largest gap; needs a domain decision on ownership. |
| 12, 13 | Cash ladder from broker settled cash; cash and borrowing by institution | Treasury | carried | Basis and double-count rules; an authoritative institution link. |
| 14 | Order admission keeps "not reported" apart from "not blocked" | Risk · execution | carried | Level 3. |
| 15, 16 | Custom REST sources send their credential; page-number paging | Data engineer | verified | Secret handling (Level 3); manifest identity. |
| 19 | Conformance kit for brokerage account sync | Developer · tests | carried | |
| 20, 21 | Mapping profiles for CAMT and BAI2; expected-statement calendar | Operations | carried | |
| 22, 24 | Orphaned collateral contracts; competing provider-name normalizers | Maintainer | carried | |
| 23 | Plaid balance carries the institution's timestamp and credit limit | Treasury | carried | |
| 29 to 33 | Activity history on relink; raw snapshot backfill; permission change against orders; desktop change history; per-field provenance | Various | carried | |
| 44 | Let a configured distributor record with a second approval | Operations | hypothesis | **Rejected:** a distributor's number is someone else's fixing. Record it by hand with its real source. |
| 45 | Accept publication-dated rows and shift them by the declared lag | Data engineer | hypothesis | **Rejected:** the shift depends on the publisher's holiday calendar, and a one-day error moves an accrual. |
| 46 | Store the acceptable rows of a file with refused rows | Operations | hypothesis | **Rejected:** a partly stored price file reads as complete to everything downstream. |

## Ranking

| Rank | Horizon | Items | Why here |
|---|---|---|---|
| 1 | Now | 17a, 36 | Every non-USD floating loan and bond had no publisher, and the rule deciding who may supply a contractual fixing was a string comparison. |
| 2 | Now | 18, 37 | A file is how most pricing, factor and ratings sources deliver. The JSON path needed a programmer and a hash tool. |
| 3 | Next | 11b, 9 | Small, and each makes an existing read harder to miss or misread. |
| 4 | Next | 7 with its balance reader | The first financing figure that says whether a broker's rate is fair. |
| 5 | Next | 17b, 42 | Curves and a second source's marks are the next things a valuation reviewer asks for. |
| 6 | Next | 6, then 13 | Borrowing that is not broker margin still has no home. |
| 7 | Later | 38 to 41, 43, 12, 15, 16, 19 to 24, 29 to 33 | Each waits on a second consumer, a policy or a security decision. |
| – | Leave unchanged | 14 (its own Level 3 lane), 44 to 46; the FRED refusals; the append-only market data store; order admission | Sound as they are, or unsafe to widen here. |

## What was implemented

### Interest-rate fixings through configuration

`DeclarativeRateFixingsCapability` (`src/Meridian.ProviderSdk/Declarative/DeclarativeRateFixings.cs`) is a fourth capability of a connector definition. It declares the request, the row mapping, each series with its unit and currency, and the semantics: the observation is a published fixing, rows are dated by the day the rate applies to, and the source is an administrator or a distributor. Validation refuses a definition that leaves any of these open.

`DeclarativeHistoricalDataProvider.GetRateFixingsAsync` reads one series for a window through the instance's existing URL builder, transport, request budget and credential. Admission is all-or-nothing. `DeclarativeReferenceRateSource` presents it as an `ISecurityRateObservationProvider` and `IReferenceRateSourceDescriptor`, and `AddDeclarativeReferenceRateSources` registers one per configured instance in the host composition. The loan index review, observed bond fixings, Security Master rate observations and the source list use it unchanged.

### Publisher of record

`IRateFixingAuthorityDeclaration` and `RateFixingAuthority.RecordingRefusal` (`src/Meridian.Contracts/ReferenceRates/RateFixingAuthority.cs`) are the one rule. `PublishedIndexFixingReview.RecordAsync` and the observed bond fixing route call it before reading the publisher. The existing FRED refusals are kept as they are. A source that declares nothing is treated as before.

### CSV import for bond market inputs

`BondMarketCsvImportService` (`src/Meridian.Application/FixedIncome/`) reads the file, applies `BondMarketDataService.PrepareForImport` to each row (the rule the typed import applies, moved into one method), compares the rows with what is retained for the source, and stores through `IBondMarketDataService.ImportAsync` only when asked and nothing is refused. `POST /api/reference-data/bonds/market-observations/csv` exposes it with the permission of the typed import. The browser form is under **Retained quotes, fixings and market inputs**, with a check step, a store step and a template.

### Review

A separate agent read the changed files and reported one blocker and five further findings. All six were fixed with tests:

- A file with blank lines between its rows filled the line bound before the row bound, so its tail was dropped and the rest accepted under a digest of the whole file. The bound now counts every line and a file past it is refused whole.
- A refused or slow publisher response reached the Security Master rate routes as an unhandled error. They now answer with a conflict, as they do for an unreachable publisher.
- `4.31` re-delivered as `4.310` was refused as "different facts" and the advice given would have created an empty correction. Numbers are compared without trailing zeros.
- A series code of `..` could address another path of the publisher's host. Codes and series names containing `..`, and codes with surrounding spaces, are refused.
- The store step re-read the file with nothing binding it to the checked one. It now sends the checked file's digest and the server refuses any other text.
- Typing in a source field during a store abandoned a request the server might already have completed. The fields are locked while a request is in flight.

Also from that review: an unreachable name guard was removed (discovery already refuses a built-in provider's name), kind and unit cells must be exactly one name, and a stored row that has since been corrected is said. Recorded as limits below: environment is not part of recording authority, and the untested branches. That review is not human review.

## Limits

- Everything is `synthetic-verified`. No publisher was contacted. The example definition is illustrative and describes no real API.
- `authority` is the definition author's statement and is not verified. An operator who declares a distributor as an administrator can record its fixings. The definition is retained with each fixing, so the statement can be audited afterwards.
- A configured rate source returns no publication time, no vintage and no revision indicator. A publisher that restates a rate simply returns the new value; a fixing already recorded shows as **Differs** in the loan review.
- One row is one date of one series. A response with several series as columns, CSV responses and pagination are not supported. A window is at most 366 days.
- The future-date rule allows one day beyond UTC today.
- Fixings write no acquisition receipt, so instance health does not cover them (item 39).
- A non-production instance declared `administrator` can record fixings. Its environment shows in its display name and not in the recorded fixing's source reference.
- The loan review shows a publisher note for any observation whose transformation text contains "revision". An instance whose identifier contains that word would show the note on every row.
- Not covered by a test: the distributor refusal on the observed bond fixing route (the rule it calls is tested through the loan path), quote detail columns and timestamps in the CSV reader, and a store that fails in transport in the browser form.
- The observed bond fixing route matches a source's series name to the bond's index name. A definition must name its series as the bond terms do.
- The CSV file's digest is of its text as the browser read it, encoded as UTF-8. It equals the digest of the file on disk only for a UTF-8 file without a byte-order mark.
- The check and the store are two requests. Another import between them can make the store refuse; the store's own rules decide, and nothing partial is written.
- The same facts under a new delivery reference are "already stored" and the new reference is not kept.
- The check compares with every retained row of the source on each request. A source with a very long history makes the check slower; the store itself is indexed.
- At most 50 rows are returned for display and 50 problems are listed.
- No desktop form (item 43). No scheduled pickup (item 40). The form uses fixed column names (item 41).
- Storing a file selects no valuation price, changes no terms and posts nothing.
- Behaviour change: a definition with none of the three read capabilities is now told "historicalBars, fxFixings or rateFixings". The preview request accepts `rateSeries` and its result may carry `rateFixings`. `ImportAsync` behaves as before.

## Expansion shortlist

| Source | What it adds | Feasibility | Account, licence and authority | Upkeep |
|---|---|---|---|---|
| Bank of England database (SONIA) | Sterling overnight fixings from the administrator | A definition if its JSON or CSV endpoint returns one row per date; otherwise needs CSV support for fixings | No account; public terms to confirm for accounting use; `administrator` | Low |
| ECB Data Portal (€STR) | Euro short-term rate from the administrator | Its API returns SDMX-JSON or CSV, which the row mapping may not reach; likely a compiled source beside the existing ECB one | No account; `administrator` | Low |
| SIX (SARON), Bank of Japan (TONA), Bank of Canada (CORRA) | Other risk-free rates | Per publisher; Bank of Canada's Valet API is row-per-date JSON and is the likeliest fit | SIX licenses SARON data; confirm before use | Low |
| A pricing vendor's end-of-day file | Evaluated bond prices | The CSV import, today, after a column rename | Vendor licence decides permitted use | None in code |
| Custodian holdings and factor files | Factors and, later, positions | Factors today through the CSV import; positions need the statement path | Custody agreement | None in code for factors |

The brokers, banks and financing sources of the [10 December review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md) are unchanged. None of the feasibility notes above was tested against a live service.
