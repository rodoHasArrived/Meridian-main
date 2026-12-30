# Sixty decisions worth testing

[Assessment, evidence key and selection](README.md)

Rows join by ID. Old work is a plausible substitute, not a claim about actual users. Read the proposed workflow as the new work required. The evidence codes identify reusable parts, never a claim that the proposed combination already runs. Each distinctive outcome is the reason to pursue the row conditional on its dependency. The acceptance column is a proposed synthetic check. No customer results are implied.

Tags count overlapping cross-domain X, decisions D, verification or explanation V, workflow changes W, unconventional U, primarily existing E and longer-term L. Counts are X 60, D 25, V 34, W 25, U 12, E 8, L 11. S means a small integration (roughly 1–5 developer days), M a bounded new calculation or join (1–3 weeks), H substantial data or governance work (one month or more). Estimates assume prerequisites. They exclude obtaining feeds and human acceptance.

Scores run from 1 to 5 in order of user value, differentiation, cross-domain leverage, feasibility, correctness and trust, workflow improvement, long-term leverage and speed. Multiply the eight digits by 4, 4, 3, 2, 2, 2, 2 and 1 respectively to obtain points out of 100. These are comparative judgments. Ties use ID. Pilot means validate with a principal before scheduling. Defer means first resolve the stated dependency. Draft means included in this branch.

## Opportunities 1–10

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 1 Settlement and split frontier | Treasurer | Closing cash hides later pressure in a payment sheet | Test one outflow across retained stress paths | AF | Find the binding day and feasible split without rekeying | Treasury spreadsheet |
| 2 Missing trough detector | Controller | Matching monthly totals conceal dropped dates | Replay signed movements against each close | AF | Detect lost positive troughs invisible to peak checks | Close workbook |
| 3 Settlement reversal diary | Operations | Bank and ledger exports count a returned receipt twice | Pair return with original and reopen its affected obligations | CL | Expose obligations relying on reversed money | Bank portal |
| 4 Mandate expiry before settlement | Risk manager | Order tickets test only current permission | Intersect expected settlement with effective approval window | EG | Catch a future governance discontinuity | OMS rules |
| 5 Thesis break price after carry | Manager | Target sheet ignores actual borrowing | Solve for exit price covering booked charges and stated hurdle | TRN | Turn a research threshold into an auditable net hurdle | Research notebook |
| 6 Liability revision funding bridge | Treasurer | Two runs mix receipt shifts and liability changes | Freeze assets and replay old versus new dated payments | AF | Attribute changed cash requirement to profile revision | ALM workbook |
| 7 Last reliable valuation date | Accountant | A late correction invalidates a series of NAV exports | Trace each mark revision to first affected issued cut | DNL | Bound restatement review by actual downstream use | Report archive |
| 8 Silent security substitution | Operations | Reused symbols survive statement matching | Compare historical issuer and unit semantics before carrying basis | SLC | Stop false continuity despite a matching ticker | Security master queue |
| 9 Dual-clock evidence expiry | Auditor | Approved research loses replay inputs during retention | Show earliest purge affecting each live decision | DTG | Protect only inputs that still anchor approval | Storage report |
| 10 Delayed fill liability collision | Trader | Broker fill estimates ignore scheduled draws | Insert remaining order cash at earliest and latest settlement | EAF | Bound a partial fill by dated account needs | Broker what-if |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 | M | Complete dated legs | No pooling or assumed top-ups | Trust in stress scope | 60k splits 20k and 40k in demo | Two instalment deadlines | 55555545 | 98 | XDVWE | Draft |
| 2 | S | Exact opening and schedules | Never interpolate omitted movements | Legacy snapshots | Removing one positive dip blocks comparison | Cross-run repair hints | 54555545 | 94 | XVWE | Draft |
| 3 | M | Stable return references | Never net across books | Bank coding | One reversal reopens exactly one covered item | Partial returns | 55534443 | 88 | XVW | Pilot |
| 4 | M | Mandate dates and calendars | Preview never extends approval | Policy mapping | Expiry between order and settlement flagged | Settlement fail reruns | 54444443 | 83 | XDV | Pilot |
| 5 | M | Versioned thesis and fee attribution | Distinguish estimated future carry | Attribution effort | 100 cost plus 3 charged needs 103 before future fees | Scenario bands | 55434443 | 85 | XD | Pilot |
| 6 | M | Comparable versions | Retain interaction residual | Frozen inputs | Unchanged schedule gives zero delta | Multiple revisions | 54544443 | 86 | XDV | Pilot |
| 7 | H | Export manifests | Use recorded and effective dates | Manifest coverage | A future correction never alters an earlier known-at replay | Recipient recall list | 55533452 | 87 | XVWL | Defer |
| 8 | M | Dated identifier history | Require canonical ID plus economic unit | Incomplete history | Two issuers sharing a ticker remain distinct | Merger ratios | 54544453 | 88 | XVW | Pilot |
| 9 | M | Retention schedule and run links | Retention rights override pins | Storage limits | Expiring one shared input names both affected runs | Offline manifests | 45444444 | 84 | XUVW | Pilot |
| 10 | H | Remaining quantity and fees | No fill assumed certain | Order-state freshness | Cancel removes only unfilled exposure | Basket fills | 55533442 | 85 | XDWL | Defer |

## Opportunities 11–20

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 11 Borrow fee sign audit | Investment accountant | Manual short-fee sheet confuses rebates and expenses | Reconcile signed lender lines with ledger charges | RL | Surface reversed economics even when magnitudes agree | Stock loan report |
| 12 Interest reset cash deadline | Insurance investor | Rate notices and funding ladders are separate | Rank missing fixings by first affected reserve date | SA | Prioritize resets with near funding impact | Terminal calendar |
| 13 Research veto replay | Quant | Rejected models disappear from winner reports | Replay every logged veto on a frozen holdout | BTG | Quantify selection sensitivity without revising history | Experiment tracker |
| 14 Custody quantity bridge | Operations | End holdings match despite offsetting errors | Replay signed movements through each statement checkpoint | CLS | Find the first divergence that self-corrects | Custody workbook |
| 15 Exposure through pledged lots | Risk manager | Free positions list omits encumbrance chains | Trace eligible lots to linked margin obligations | KLS | Reveal concentration of funding on a single issuer | Collateral platform |
| 16 Source outage decision queue | Analyst | Provider outages create hundreds of equal alerts | Order stale observations by affected approvals and settlements | DGA | Reduce outage triage to decisions with deadlines | Provider alerts |
| 17 Principal-only repayment check | Lender | Servicer cash totals conceal misapplied principal | Compare principal reductions against contract and carrying balance | SLC | Separate paid interest from debt retirement | Loan servicing sheet |
| 18 Tax-lot liquidity haircut | Manager | Gross proceeds drive reinvestment decisions | Compare lot elections after known fees and declared tax reserves | OLA | See constrained cash before submitting a sale | Lot selector |
| 19 Settlement-aware experiment split | Quant | Adjacent test windows share unsettled trades | Purge crossed settlements from independent evaluation | BE | Reveal contamination from economic completion dates | Notebook splitter |
| 20 Unpriced exit inventory | Principal | Aggregate NAV obscures unmarketable exits | Join open positions to last executable side and size | DSE | Separate marked value from covered exit size | Quote screen |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 11 | S | Fee code mapping | Respect day basis and sign | Statement formats | A 12 rebate versus 12 expense leaves 24 | Accrual aging | 44454534 | 82 | XVWE | Pilot |
| 12 | M | Index calendar and bounded rates | Future reset stays conditional | Curve access | One unknown reset yields range or unavailable | Cap and floor bounds | 54544443 | 86 | XDW | Pilot |
| 13 | H | Rejected candidates retained | Lock test windows before review | Compute burden | Results retain all rejects and cutoff dates | Prospective shadow cohort | 45433452 | 80 | XUVL | Defer |
| 14 | M | Checkpoint quantities | Adjust units only on evidenced splits | Sparse statements | Offsetting plus and minus ten leave two dated breaks | Intraday checkpoints | 55544453 | 92 | XVW | Pilot |
| 15 | H | Pledge identifiers and haircut rules | Do not infer release rights | Custodian feeds | Same pledged lot counted once across two reports | Cross-default exposure | 55523442 | 83 | XDL | Defer |
| 16 | M | Dependency index | Stale inputs remain blocked | Graph upkeep | Ten stale prices with two consumers yield two impacted decisions | Backup route costs | 45444444 | 84 | XW | Pilot |
| 17 | M | Payment allocations | Unapplied cash remains separate | Allocation identifiers | 100 paid with 15 interest reduces principal by 85 | Prepayment fees | 54544443 | 86 | XVW | Pilot |
| 18 | H | Jurisdiction policy and basis | Tax remains modeled and lot-specific | Policy review | Missing basis blocks after-tax ranking | Wash-sale windows | 54423442 | 76 | XDL | Defer |
| 19 | M | Order-to-settlement links | Do not change original run | Reduced sample | One crossing fill marks both affected windows | Corporate event purges | 45444443 | 83 | XUV | Pilot |
| 20 | M | Bid size and age | No extrapolation beyond quoted depth | Data entitlements | Bid size 20 against 50 leaves 30 uncovered | Depth curves | 54444443 | 83 | XDV | Pilot |

## Opportunities 21–30

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 21 Opening cash evidence locator | Treasurer | Repeatedly search for the source of a reserve assumption | Show opening source next to retained path and book | AC | Reduce accidental reuse of stale cash | Statement search |
| 22 Negative control for factor signals | Researcher | Backtest uplift may come from calendar artifacts | Shuffle release labels within admissible time blocks | BD | Expose signals insensitive to economic identity | Research script |
| 23 Trade-to-thesis drift budget | Manager | Ticket changes silently alter approved risk size | Compare signed exposure after amendments with thesis bands | TEG | Track intent decay before execution | Order blotter |
| 24 Unsettled income provenance | Accountant | Accrued income is treated as bank cash | Show accrual, entitlement, allocation and final settlement together | SLC | Prevent recognizing one economic payment twice | Ledger plus bank CSV |
| 25 First broken assumption | Analyst | Model versions change several inputs at once | Find earliest observation contradicting a saved thesis bound | TD | Time-stamp falsification using originally available facts | Research notes |
| 26 Unwind sequence rehearsal | Trader | Net order economics hide interim cash troughs | Compare permitted order sequences by worst cash day | EOA | Find settlement sequences feasible without implicit credit | Basket simulator |
| 27 Risk change from taxonomy edits | Risk manager | Sector reclassification resembles market drift | Replay holdings under old and new issuer maps | SND | Isolate label changes from price and quantity effects | Risk reports |
| 28 Cost of waiting for evidence | Operations | A slow reconciliation has no decision context | Bracket financing exposure until a release is confirmed | RCA | Connect operational delay to conditional cash cost | Case spreadsheet |
| 29 Historical permission reconstruction | Auditor | Current entitlements obscure past approvals | Resolve active policy version at each order transition | GE | Prove which rule applied to which amendment | Audit log |
| 30 Minimum-liquidity quote expiry | Treasurer | Cheap funding quote expires before the projected shortfall | Intersect quote validity with dated stressed gaps | AR | Expose unusable low rates before choosing funding | Dealer quote sheet |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 21 | S | Retained request access | Declared opening stays declared | Old runs | One jump reaches matching account and date | Fresh observation comparison | 43455535 | 81 | XWE | Pilot |
| 22 | M | Release times and seed | No causal inference | Statistical literacy | Identical seed reproduces null distribution | Multiple-test controls | 45334443 | 78 | XUV | Pilot |
| 23 | M | Stable amendment chain | No retroactive permission | Thesis discipline | Split tickets aggregate once per intent | Risk-adjusted drift | 54534443 | 84 | XDV | Pilot |
| 24 | M | Allocation keys | Record withholding separately | Gross versus net mapping | 100 gross with 15 tax explains 85 bank cash | Partial claims | 55544443 | 90 | XVW | Pilot |
| 25 | M | Machine-readable bounds | Use publication time | Structured input burden | Restatement appears only after release | Notify affected reviews | 45444443 | 83 | XVW | Pilot |
| 26 | H | Venue and settlement constraints | Show unfilled branches | Combinatorial growth | Two opposite orders expose different funding needs | Partial fills | 55523442 | 83 | XDL | Defer |
| 27 | M | Historical taxonomy versions | No look-ahead mapping | Old classifications | Constant holdings reconcile reclassified sector deltas to zero | Mandate history | 45444443 | 83 | XV | Pilot |
| 28 | M | Restricted balance and rate band | Association only | Uncertain resolution dates | Zero delay produces zero incremental modeled carry | Queue thresholds | 45434443 | 81 | XDU | Pilot |
| 29 | M | Policy snapshots | Missing version is unresolved | Retention | A later policy cannot validate an old ticket | Signed case bundle | 54534443 | 84 | XVW | Pilot |
| 30 | M | Commitment terms | Indicative terms never guarantee capacity | Dealer data | Expired offer excluded even when cheapest | Renewal comparison | 54444443 | 83 | XD | Pilot |

## Opportunities 31–40

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 31 Valuation dispute sampling | Auditor | Uniform sampling misses high-leverage disagreements | Choose smallest set covering a target NAV discrepancy | DNO | Concentrate checking on contested economic value | Audit sampler |
| 32 Accrual cutoff calendar | Controller | Manual books miss holidays near month end | Flag expected posting dates straddling period locks | SL | Anticipate close exceptions from economic schedules | Close checklist |
| 33 Missing execution cost ceiling | Manager | Blank fees appear as zero in P&L | Calculate maximum missing charge consistent with target outcome | ENT | Decide whether more fee evidence could reverse the verdict | P&L sheet |
| 34 Research data purchase threshold | Quant | Buy entire feed to fill small experiment gaps | Estimate admissible windows recovered per licensed query | DB | Connect spend to actual out-of-sample coverage | Provider catalog |
| 35 Accrued collateral dispute | Treasurer | Clean quotes and dirty collateral marks appear inconsistent | Separate accrued component before haircut review | SKD | Avoid chasing convention breaks as market loss | Margin spreadsheet |
| 36 Thesis expiration queue | Analyst | Expired assumptions survive active portfolio reviews | Find still-held names linked to expired dated claims | TS | Prioritize research by present holdings | Calendar reminders |
| 37 Run-to-custody shadow units | Developer | Backtest lots cannot be compared with broker positions | Normalize multiplier and split changes in both paths | BSC | Expose a sizing defect before copying a strategy | Custom replay |
| 38 Settlement collision by time zone | Trader | Same date masks differing bank cutoffs | Intersect exchange settlement with local release windows | CEA | Find cash unavailable before intraday cutoff | Broker calendar |
| 39 Last reversible decision | Principal | Investment approvals list no cancellation deadline | Trace contract notice cutoff back through approval lead time | SG | Find last date for a permitted reconsideration | Task calendar |
| 40 Ledger basis contradiction | Accountant | Per-book exceptions obscure inconsistent recognition | Compare one event across allowed reporting bases | LS | Separate permitted policy differences from omissions | GL exports |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 31 | M | Independent price pairs | Include residual and correlated sources | Independence assessment | 80 of 100 disputed units covered at 80 percent | Stratify by issuer | 45444443 | 83 | XV | Pilot |
| 32 | S | Book calendar | No date rewriting | Calendar upkeep | Holiday crossing one lock yields one exception | Accrual reversal tracking | 44454534 | 82 | XWE | Pilot |
| 33 | M | Net target and fills | A bound cannot certify profit | Target calibration | 105 gross versus 100 goal leaves 5 | Venue comparisons | 45444443 | 83 | XDU | Pilot |
| 34 | M | Prices and license rights | Only genuinely new windows count | Price changes | Overlapping ranges count once | Budget solver | 45434443 | 81 | XD | Pilot |
| 35 | M | Agreement price basis | No inferred eligibility | Agreement extraction | 99 clean plus 1 accrued bridges 100 dirty | Dispute history | 54444443 | 83 | XVW | Pilot |
| 36 | S | Position to thesis link | Expired differs from false | Link completeness | Sold names removed without deleting thesis | Scheduled revalidation | 43454535 | 79 | XWE | Pilot |
| 37 | H | Contract version history | Do not merge substitute instruments | Vendor formats | One 100 multiplier change reconciles quantity and value | Multi-venue derivatives | 45533442 | 81 | XV | Defer |
| 38 | H | Zone-specific bank terms | Reject ambiguous local times | Time rule maintenance | DST boundary keeps correct release order | Intraday forecast | 54423442 | 76 | XDL | Defer |
| 39 | M | Notice evidence and lead assumptions | No exercise instruction | Policy entry | Three-day lead moves review before notice | Delegate availability | 45444443 | 83 | XDU | Pilot |
| 40 | M | Policy map by book | Never consolidate parallel views | Basis definitions | Allowed difference suppressed and unexplained leg retained | Multi-basis reports | 54544443 | 86 | XVW | Pilot |

## Opportunities 41–50

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 41 Invoice versus realized carry | Lender | Rate invoices are reviewed apart from draw histories | Recompute daily draw-weighted interest with observed resets | RSL | Identify which day and balance explain a difference | Servicer report |
| 42 Reserve-adjusted limit order | Trader | Order quantity ignores reserve and commission tiers | Find greatest whole lot passing each retained path | AEO | Translate cash constraints into conditional size | Broker preview |
| 43 Implied haircut from call | Risk manager | Collateral call differs from published terms | Invert observed call to feasible haircut interval | KC | Reveal hidden agreement assumptions for investigation | Margin tool |
| 44 Deferred expense cash trail | Controller | Prepayments appear as recurring cash drains | Distinguish original settlement from later releases | LC | Prevent noncash releases inflating treasury forecasts | Journal export |
| 45 Credit line renewal cliff | Treasurer | Capacity tables silently span facility maturity | Remove unrenewed lines from daily funding alternatives | RA | Show first dependency on uncommitted refinancing | Facility register |
| 46 Paydown factor timing | Insurance investor | Revised pool factors change expected principal after close | Replay current face with factor known at each report | SLN | Bound income corrections attributable to late factors | Factor spreadsheet |
| 47 Mandate denominator sensitivity | Risk manager | Threshold proximity ignores uncertain prices elsewhere | Vary disputed marks in both exposure and NAV | DNG | Identify breaches caused by denominator movement | Risk terminal |
| 48 Frozen-universe comparison | Researcher | Index changes contaminate strategy reviews | Run retained weights on original and current membership | BDT | Distinguish survivorship effects from selection | Research notebook |
| 49 Account evidence passport | Developer | Support cases require sending sensitive exports | Build local synthetic reproduction from failure invariants | CLG | Reproduce a control failure without sharing actual amounts | Support attachment |
| 50 Cost of settlement netting loss | Operations | Netting assumptions fail after allocation changes | Compare gross versus permitted net cash by counterparty day | EKA | Price loss of an agreement boundary | Prime broker report |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 41 | H | Draw log and day-count terms | Unknown fixing blocks interval | Servicer latency | Midperiod draw changes only subsequent accrual | Late fee reconstruction | 54533443 | 82 | XV | Defer |
| 42 | M | Lot and fee grids | Do not assume partial execution | Tier discontinuities | One extra lot violates at least one constraint | Multi-fill bounds | 54534443 | 84 | XD | Pilot |
| 43 | M | Complete eligible set | Nonunique solution stays a range | Netting ambiguity | Two valid haircuts never shown as unique | Threshold inference | 45434443 | 81 | XUV | Pilot |
| 44 | S | Prepayment links | Separate amortization from payments | Memo-only entries | One payment with twelve releases counts once | Lease schedules | 44454534 | 82 | XVWE | Pilot |
| 45 | M | Dated terms and utilization | No automatic renewal | Facilities maintained manually | Only committed period counts | Draw restrictions | 54444443 | 83 | XD | Pilot |
| 46 | M | Dated factor evidence | Preserve original close | Sparse vintages | Factor 0.8 on face 100 leaves 80 | Prepayment scenarios | 45444443 | 83 | XV | Pilot |
| 47 | M | Mandate basis and mark intervals | No mixing accounting and market values | Price interval selection | Constant numerator can cross limit when NAV falls | Joint constraints | 54534443 | 84 | XDV | Pilot |
| 48 | H | Delisted history | Only historical universe eligible ex ante | Data licensing | Delisted winner and loser both retained | Benchmark revisions | 45433442 | 78 | XV | Defer |
| 49 | H | Validated transformations | Never expose customer identifiers | Redaction assurance | Reproduce seeded break with zero original IDs | Offline regression packs | 45433452 | 80 | XUWL | Defer |
| 50 | H | Enforceable netting sets | No implied legal offset | Legal review | Moving one leg outside set restores gross requirement | Contingent novation | 54523442 | 79 | XD | Defer |

## Opportunities 51–60

| ID and capability | User | Problem in current workaround | Workflow to build | Reuse | Distinctive benefit | Alternative |
|---|---|---|---|---|---|---|
| 51 Unwindable cash sweep | Treasurer | Yield ranking ignores withdrawal penalties | Compare maturity proceeds with dated reserve and break fees | ASR | Bound incremental income after forced recall | Rate table |
| 52 Backtest journal conservation | Developer | Simulation P&L diverges from replayed cash | Check fill, fee, position and journal conservation at checkpoints | BEL | Expose the first inconsistent leg instead of final drift | Unit tests |
| 53 Approval-ready exception packet | Operations | Break evidence is copied into tickets repeatedly | Collect only conflicting scoped inputs and reviewer state | CLG | Cut re-entry while keeping posting separate | Case tracker |
| 54 Provider clock disagreement | Developer | Timestamp normalization hides provider lag | Replay availability by receipt versus exchange time | DB | Show strategies sensitive to late delivery | Feed monitor |
| 55 Covenant headroom after distribution | Principal | Book profits mask contractual leverage limits | Test a distribution against dated covenant formula and reserve | LAR | Expose which independent limit binds | Legal workbook |
| 56 Operational near-miss archive | Auditor | Corrected errors vanish from clean reports | Retain pre-correction exception with later resolution and exposed amount | CLN | Quantify exposure to repeated process defects | Incident register |
| 57 Dividend substitution check | Accountant | Manufactured income resembles issuer dividends | Join loan interval and entitlement before character review | RSL | Detect a payment needing distinct evidence | Tax report |
| 58 Hedge expiry liability gap | Insurance investor | Duration matches today despite expiring protection | Remove hedge at expiry and remeasure dated liability coverage | ASK | Expose future uncovered time bands | ALM package |
| 59 Cash shock minimal witness | Treasurer | Long ladders hide which subset breaks reserve | Find smallest omitted receipt set sufficient for first breach | AO | Offer a reproducible counterexample for stress design | Scenario grid |
| 60 Decision regret decomposition | Principal | Retrospective profit invites hindsight stories | Compare approved alternatives at historical quotes and realized costs | TBEN | Distinguish feasible opportunity cost from perfect foresight | Investment diary |

| ID | Effort | Needs | Correctness boundary | Adoption friction | Acceptance | Extend to | Ratings | Points | Tags | Decision |
|---|---|---|---|---|---|---|---|---|---|---|
| 51 | M | Withdrawal terms | Exclude restricted principal | Changing rates | Fee above interest reverses ranking | Ladder optimization | 54434443 | 81 | XD | Pilot |
| 52 | H | Deterministic event adapter | Isolate synthetic books | Engine differences | Duplicate fee produces exact dated residual | Cross-engine suite | 55533452 | 87 | XVL | Defer |
| 53 | S | Read-only evidence links | Exclude other tenants | Reviewer workflow | One packet reproduces both values and source timestamps | Expiring local links | 44455535 | 85 | XWE | Pilot |
| 54 | M | Both timestamps | No negative lag correction without proof | Clock drift | A delayed bar changes only post-arrival features | Routing thresholds | 45444443 | 83 | XV | Pilot |
| 55 | H | Reviewed formula and ownership | Never infer permission to distribute | Counsel involvement | Tighter of two verified bounds governs | Conditional waivers | 55523442 | 83 | XDL | Defer |
| 56 | M | Immutable links | Exposure differs from realized loss | Retention limits | Reopened case counted once per lineage | Control testing cohorts | 45444443 | 83 | XUW | Pilot |
| 57 | M | Lending dates and issuer record | No automatic tax determination | Beneficial ownership evidence | Loan overlapping record date raises review only | Withholding review | 54534443 | 84 | XVW | Pilot |
| 58 | H | Hedge schedule and exposure mapping | No rollover assumed | Derivative terms | Protected interval ends on contract date | Replacement premium scenarios | 54523442 | 79 | XD | Defer |
| 59 | M | Positive receipt IDs | No likelihood inferred | Joint dependency interpretation | Removing any one from minimal pair restores coverage | Common payer groups | 45434443 | 81 | XUD | Pilot |
| 60 | H | Frozen opportunity set | Do not substitute later prices at entry | Sparse rejected orders | Unavailable quote excludes alternative with reason | Decision calibration cohorts | 45523452 | 81 | XUVL | Defer |
