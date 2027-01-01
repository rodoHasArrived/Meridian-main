# Decision evidence opportunity register

[Investigation and evidence key](decision-evidence.md). Ranked by judgment, with ties ordered by ID. Stable IDs connect the two tables. Existing processes and adoption frictions are hypotheses. The proposed workflow column describes the incremental implementation. Each rationale combines a user benefit with a reason to build on the named Meridian evidence. Alternatives indicate where users could do the work today, without implying equivalent features.

X cross-domain, D decision, V verification, W workflow, U unconventional, E mostly existing, L longer horizon. Counts X 60, D 28, V 37, W 27, U 14, E 8, L 10. S roughly 2–5 engineering days, M 1–4 weeks, H 1–3+ months assuming prerequisites. Scores from 1–5 in order of value, differentiation, leverage, feasibility, trust, workflow, reuse and speed multiplied by 4,4,3,2,2,2,2,1. Trial high scores in synthetic cases first. Probe lower scores for evidence before commitment. Defer high complexity until dependencies and control costs are demonstrated.

|ID|Capability and user|Assumed current problem|Proposed change|Reuse|Value and distinction|Alternative|
|---|---|---|---|---|---|---|
|1|Sale against pledges · Treasurer|Rekey positions and notices to size sale|Compare full releases against reserve|HF|avoid encumbered sale · current pledge versions explain the gap|Treasury suite|
|13|Unsettled dividend bridge · Accountant|Net receipts in workbook|Bridge gross entitlement through withheld tax to cash|SLR|explain net match · exposes offsetting misposts|GL reconciliation|
|39|Compensating errors search · Controller|Sign off on equal net balances|Expose opposing unmatched legs by instrument|RSL|prevent false close · identifies cross-security cancellation|ERP exception report|
|46|NAV unexplained budget · Auditor|Allocate remainder to market move|Walk ledger flows to sourced NAV components|NLP|avoid spurious attribution · ties residual to coverage gaps|Audit sampler|
|26|Unfilled intent ledger · Manager|Discard cancelled trades from report|Pair approved quantities to final fills and residual|TE|explain implementation drift · includes zero-fill decisions|Portfolio system|
|25|Execution assumption envelope · Quant|Rerun notebook for each cost|Solve first fee that reverses a thesis|TB|bound executable edge · ties break-even to retained thesis|LEAN notebook|
|35|Thesis income checkpoint · Manager|Manually tick off issuer promises|Compare frozen income floor with received net legs|TSR|catch broken income case · ties criteria to settlement proof|Portfolio system|
|38|Borrow rate volume bridge · Treasurer|Compare monthly statement totals|Split balance rate and day changes with residual|FRL|focus lender dispute · checks actual charge against reconstructed basis|Treasury suite|
|56|Settlement date compression · Operations|Maintain separate fails and funding sheets|Move failed proceeds out of eligible ladder|ERP|detect dependent payments · evidence changes usable dates|Custodian portal|
|16|Provisional reset exposure · Insurance|Search floating positions for estimated rates|Rank projected income tied to unresolved resets|SP|prioritize fixing research · forecast sensitivity identifies missing history|ALM platform|
|21|Zero receipt proof · Operations|Treat blank import as unpaid|Distinguish explicit zero from missing statement coverage|RP|avoid false collections · coverage qualifies cash exceptions|Custodian portal|
|2|Pledge migration audit · Operations|Search old links after relinking|Pair old and new custody evidence for review|HS|avoid lost liens · shows identity break before reuse|Custodian portal|
|17|Principal return mislabel · Controller|Read voucher descriptions|Match amortization to income-coded postings|SL|avoid inflated income · event class checks journal meaning|ERP exception report|
|20|Accrued purchase recovery · Accountant|Subtract dirty price on worksheet|Trace bought accrual into first receipt|SEL|avoid overstated yield · execution cost meets receipt legs|GL reconciliation|
|45|Manual mark expiry impact · Controller|Review stale list alphabetically|Revalue affected reports under last admissible range|DNL|prioritize close work · propagates missing evidence to outputs|ERP exception report|
|51|Historical currency trap · Analyst|Apply current quote unit to old series|Check price scaling around unit changes|SD|avoid hundredfold errors · joins dated terms to acquisition|Research terminal|
|55|Fund cash classification · Accountant|Infer flows from generic deposits|Match owner capital events to book postings|RLN|protect returns denominator · connects cash evidence to reporting basis|GL reconciliation|
|18|Call-date reinvestment hole · Insurance|Roll ladder in two sheets|Replace called cash flows and inspect liability gaps|SPF|see early payoff risk · links conditional terms to funding|ALM platform|
|6|Split-adjusted pledge warning · Operations|Manually rescale notices after split|Compare effective split with broker unit jump|HS|find stale units · aligns term corrections and liens|Custodian portal|
|9|Unconfirmed lender concentration · Principal|Group by lender spelling in sheet|Show confirmed exposures and unresolved aliases|HF|avoid false diversification · uses versioned institution confirmation|Private workbook|
|19|Correction knowledge lag · Auditor|Diff exported schedules manually|Separate known-then terms from restated terms|SLT|explain changed expectations · time axes preserve original decision|Audit sampler|
|42|Refinancing evidence ladder · Treasurer|Assume every line renews|Stress unconfirmed maturities by expiry|FP|surface rollover reliance · separates signed amounts from negotiations|Treasury suite|
|43|Position age conflict · Operations|Trust latest row per screen|Compare account and report observation windows|HPN|avoid mixing vintages · links published view to custody read|Custodian portal|
|60|Constraint contradiction witness · Manager|Relax rules until allocation runs|Find minimal conflicting reserve and mandate set|OPH|make infeasibility actionable · names financial evidence behind solver rows|Portfolio system|
|10|Carry versus release · Manager|Compare coupons to loan headline rate|Bridge lost income and avoided debt service by date|SFP|size break-even holding period · links payoff terms with projections|Portfolio system|
|14|Ex-date disposal fork · Manager|Consult calendar before selling|Compare entitlement under two settlement paths|SPE|avoid income surprises · retains rule and execution assumptions|Portfolio system|
|31|Overnight mandate gap · Manager|Compare end positions to limits|Insert open orders in worst permitted sequence|EP|find temporary breaches · uses linked exposure and order states|Portfolio system|
|3|Duplicate collateral notices · Controller|Scan PDFs for repeated quantities|Group references across facilities|HF|avoid duplicate deductions · ties references to free units|ERP exception report|
|5|Pending delivery collision · Trader|Check blotter then custody portal|Subtract confirmed reserved deliveries before modeling|HE|avoid double selling · reconciles venue and manual locks|Broker terminal|
|8|Replacement basket stress · Risk|Try substitutions in lender portal|Remove one eligible asset and rerun coverage|HFO|expose single points of failure · links eligibility to actual free units|Risk system|
|29|Signal correction counterfactual · Quant|Overwrite data and rerun|Replay one corrected bar against frozen inputs|DBT|isolate data sensitivity · retains decision-time view|LEAN notebook|
|33|Provider replacement experiment · Developer|Migrate feeds before testing|Replay paired signals on aligned windows|DB|measure source dependence · ranks disagreements by changed decisions|Local test harness|
|34|Revision-safe watchlist · Analyst|Replace symbols in research sheet|Rebind watch items using historical aliases|ST|avoid wrong issuer · preserves original thesis scope|Research terminal|
|37|Fee reversal pair finder · Accountant|Hand-match reversing debits|Match dated credits to original fee accruals|RL|avoid repeated disputes · retains ledger reversal chain|GL reconciliation|
|40|Cash transfer quarantine · Family office|Pool accounts before allocation|Build owner-specific capacity by permitted corridor|PHF|avoid inaccessible capital · combines custody restrictions with timing|Entity cash workbook|
|44|Lot reserve frontier · Principal|Run tax optimizer on gross position|Restrict lot candidates by confirmed release rights|HOL|avoid infeasible relief · tests custody constraints before tax ranking|Private workbook|
|47|Correction replay receipt · Developer|Compare serialized reports bytewise|Diff normalized economic inputs before rerun|NLT|reduce noisy investigations · isolates changed policy from presentation|Local test harness|
|48|Recovery day rehearsal · Principal|Trust backup file counts|Restore private checkpoint and compare trial balances|LNT|test operational resilience · verifies decisions alongside books|Private workbook|
|50|Provider outage rehearsal · Developer|Disable adapter in staging|Mask one retained feed and replay affected reports|DN|identify hidden dependency · offline test traces financial omissions|Local test harness|
|52|Model choice witness · Risk|Compare two final marks|Swap one admissible curve at a time|SDN|bound model dependence · identifies smallest input that flips decision|Risk system|
|57|Evidence expiry digest · Auditor|Open all review records before close|Filter unresolved records by expiring observation|HNR|reduce stale signoff · connects expiry with dependent output|Audit sampler|
|4|Release sequencing · Treasurer|Phone lenders sequentially to cover a gap|Enumerate minimal approved release sets|HFO|reduce consent requests · solver certificate tied to pledges|Treasury suite|
|24|Missing income falsifier · Auditor|Sample high income accounts|Remove one event from a replay and check detectors|SLR|measure blind spots · known omission tests end-to-end controls|Audit sampler|
|28|Rejected strategy archive · Quant|Review only surviving notebooks|Count rejected siblings in validation cohort|TB|reduce selection bias · attaches search denominator to approved idea|LEAN notebook|
|41|Wire cutoff alternatives · Treasurer|Operate from due date list|Compare earliest arrival per verified route|FP|identify late transfers · links holidays to actual trough|Treasury suite|
|54|Risk headroom provenance · Risk|Copy limit and position summaries|Trace binding limit to source positions|EP|identify blocking exposure · retains pre-trade scope|Risk system|
|59|Decision reversal cost · Principal|Assume sale and repurchase restore state|Bridge fees spreads and changed lots under round trip|ELD|quantify irreversibility · tax lot identity survives economic offset|Private workbook|
|15|Stub coupon challenge · Analyst|Rebuild first coupon in calculator|Compare actual schedule days with provider accrual|SD|locate stub errors · isolates term version and quote date|Research terminal|
|11|Wrong-way collateral pairs · Risk|Inspect issuer and lender lists|Trace common guarantor under issuer default|SHF|find coupled losses · identity graph links both sides|Risk system|
|7|Collateral exit deadline · Treasurer|Count backward from repayment date|Overlay notice days with custody holidays|HF|miss fewer windows · computes deadline per held link|Treasury suite|
|12|Release outcome diary · Auditor|Read email chain after failed release|Compare intended release with next custody evidence|HT|detect unconfirmed changes · preserves approval context|Audit sampler|
|22|Rounding residue census · Developer|Inspect failed tie-outs individually|Cluster residuals by instrument scale and source|RSL|prioritize parser fixes · repeated unit signatures trace posting path|Local test harness|
|23|Calendar disagreement cost · Analyst|Compare exchange dates by eye|Price funding days between alternative calendars|SFP|bound timing exposure · ties date drift to borrowing assumption|Research terminal|
|27|Timing versus price · Trader|Compare close to average fill|Bridge decision arrival and fill marks|DET|separate delay component · distinguishes stale thesis snapshot|Broker terminal|
|30|Risk refusal opportunity range · Risk|Value blocked trades at best price|Bound shadow fills with contemporaneous depth|EBD|review rule costs · pairs refusal with uncertain outcomes|Risk system|
|32|Exit participation clock · Trader|Divide size by typical volume|Show liquidation days under coverage masks|DP|avoid illiquid rebalance · known zeros differ from absent bars|Broker terminal|
|49|Coverage purchase threshold · Analyst|Buy full backfill for one exception|Rank missing bars by unresolved exposure per quote cost|DP|reduce low-value requests · ties provider budget to held positions|Research terminal|
|53|Paper financing completeness · Trader|Read simulator profits before fees|Trace daily borrowing to paper charges|FB|qualify strategy comparison · distinguishes modeled and charged cost|Broker terminal|
|36|Market beta falsification · Quant|Credit entire gain to thesis|Contrast frozen hedge path with realized series|TBD|test market dependence · retains ex ante hedge ratio|LEAN notebook|
|58|Local training replay · Developer|Share production screenshots to debug|Generate synthetic cases preserving break structure|RT|reduce data disclosure · captures workflow shape without client amounts|Local test harness|

|ID|Effort and dependency|Correctness risk|Adoption friction|Acceptance fixture|Extension|Tags|Ratings|Total|Decision|
|---|---|---|---|---|---|---|---|---|---|
|1|M · matching read|consent unknown|lender approval workflow|30.25 required on demo|partial releases|XDVWE|55555545|98|Draft|
|13|M · tax leg IDs|gross versus net|book mapping|100 less 15 ties 85 once|country breakdown|XVW|55545454|95|Trial|
|39|M · gross lines|line grouping|close signoff policy|plus and minus 9 remain two breaks|materiality bands|XVW|55545454|95|Trial|
|46|M · basis alignment|FX convention|evidence retention|100 change less 92 leaves 8|materiality routing|XVW|55545454|95|Trial|
|26|M · order lineage|replacements|mandate review|100 less 2 fills of 30 leaves 40|exposure attribution|XVW|55545453|94|Trial|
|25|M · frozen fills|selection bias|research reproducibility|10 gain on 5 units eroded at 2 each|nonlinear costs|XDV|55544454|93|Trial|
|35|M · dated criteria|tax changes|mandate review|unsettled coupon remains pending|revision diary|XVW|55544454|93|Trial|
|38|M · daily balances|tier changes|lender approval workflow|components plus residual equal change|fee alerts|XVW|55544454|93|Trial|
|56|M · settlement status|partial receipts|manual exception queue|60 of 100 settled leaves 40 unresolved|fail aging|XDW|55544454|93|Trial|
|16|M · reset lineage|lookahead|scenario certification|future fixing excluded at cutoff|curve shocks|XDV|55544453|92|Trial|
|21|S · coverage markers|truncated files|manual exception queue|empty file leaves unknown|collector queue|XVWE|54455545|91|Trial|
|2|M · custody IDs|symbol collisions|manual exception queue|no ticker auto-match|bulk confirmations|XVW|55444544|90|Trial|
|17|M · posting links|mixed legs|close signoff policy|one principal leg flagged in composite receipt|reclassification review|XVW|55445444|90|Trial|
|20|M · settled lot links|partial sales|book mapping|12 receipt less 5 bought shows 7 before fees|lot rollforward|XVW|55544443|90|Trial|
|45|M · mark provenance|range assumptions|close signoff policy|unbounded item suppresses combined range|export holds|XDV|55444453|89|Probe|
|51|M · unit history|pence vs pounds|data rights|100 pence maps to 1 pound once|redenomination|XV|55445443|89|Probe|
|55|M · owner registry|intercompany legs|book mapping|internal transfer excluded from external flows|return replay|XVW|55445443|89|Probe|
|18|H · exercise scenarios|double principal|scenario certification|called path drops later coupons|scenario weights|XD|55533453|88|Defer|
|6|M · split history|fractional treatment|manual exception queue|2 for 1 flags unchanged pledge|merger exchange|XV|55444443|87|Probe|
|9|S · confirmed IDs|name drift|setup cost|same names remain distinct|group parents|XVWE|44455545|87|Probe|
|19|H · historical versions|backdating|evidence retention|late correction absent from original|restatement packs|XVUL|55524452|87|Defer|
|42|M · renewal receipts|undrawn limits|lender approval workflow|unsigned extension leaves deficit|renewal calendar|XD|55444443|87|Probe|
|43|S · source timestamps|clock skew|manual exception queue|later read cannot validate earlier report|archive views|XVWE|44455545|87|Probe|
|60|H · typed constraint IDs|multiple conflicts|mandate review|remove each member restores feasibility in fixture|interactive relaxation|XDUL|55533452|87|Defer|
|10|H · payoff quotes|prepayment fee|mandate review|fee of 10 offsets first 10 savings|tax cases|XD|55533443|86|Defer|
|14|H · venue rules|due bills|mandate review|unknown rules withhold result|cross-listings|XD|55533443|86|Defer|
|31|H · mandate scopes|exclusive orders|mandate review|mutually exclusive legs never sum|approval rehearsal|XD|55533443|86|Defer|
|3|S · stable references|shared documents|close signoff policy|two references retained on same amount|notice import|XVWE|44455445|85|Probe|
|5|H · reservation IDs|cancel races|latency and screen switching|one reservation across retries|multi-venue|XDVW|55524442|85|Defer|
|8|H · haircuts|wrong netting set|model validation|ineligible asset contributes nothing|joint exclusions|XDUL|55523452|85|Defer|
|29|H · vintage bars|future leakage|research reproducibility|unchanged prefix until correction|source swaps|XDU|45534452|85|Defer|
|33|M · licensed overlap|split normalization|fixture maintenance|one changed signal maps to one disputed bar|provider routing|XDV|45444453|85|Probe|
|34|S · effective aliases|ticker reuse|data rights|reused symbol yields two dated identities|watch history|XVWE|44455445|85|Probe|
|37|S · posting IDs|partial reversals|book mapping|10 debit and 7 credit leave 3|aging|XVWE|44455445|85|Probe|
|40|H · legal approvals|FX settlement|delegated access|no corridor contributes no capacity|network solver|XDL|55523452|85|Defer|
|44|H · lot lien mapping|fungibility|setup cost|locked lot excluded despite gain advantage|transition path|XDL|55523452|85|Defer|
|47|M · stable versions|volatile metadata|fixture maintenance|font change leaves economics identical|portable manifests|XV|45444453|85|Probe|
|48|H · isolated restore|sensitive files|setup cost|missing journal fails drill|scheduled recovery|XVUL|45534452|85|Defer|
|50|M · source inventory|fallback freshness|fixture maintenance|expired fallback marked incomplete|resilience map|XUV|45444453|85|Probe|
|52|H · stored curves|interaction residual|model validation|unchanged curve yields zero delta|dependency graph|XDU|45534452|85|Defer|
|57|S · expiry policy|timeless records|evidence retention|unknown expiry in separate queue|renewal requests|XVWE|44455445|85|Probe|
|4|H · consent matrix|partial terms|lender approval workflow|40 and 30 both needed for 50|cutoff costs|XDU|55434442|84|Defer|
|24|H · isolated replay|accidental writes|evidence retention|seeded omission recovered once|control library|XVUL|45524452|83|Defer|
|28|M · experiment IDs|missing trials|research reproducibility|9 failures and winner show 10|holdout locks|XVW|45444443|83|Probe|
|41|M · verified cutoffs|time zones|lender approval workflow|after cutoff shifts one business day|fees|XDW|54444443|83|Probe|
|54|M · limit versions|aggregation basis|model validation|changed limit creates distinct result|proposal comparison|XDV|54444443|83|Probe|
|59|H · lot rules|wash sales|setup cost|flat market still incurs both fees|liquidity paths|XDU|45533452|83|Defer|
|15|M · basis metadata|end-of-month|data rights|one short stub differs from regular period|amortizers|XV|44445444|82|Probe|
|11|H · guarantor hierarchy|joint guarantees|model validation|one shared parent surfaced|network shocks|XUL|45523452|81|Defer|
|7|M · calendar terms|holiday roll|lender approval workflow|Friday cutoff precedes Monday holiday|renewals|XDW|44444443|79|Probe|
|12|M · dated receipts|absence ambiguous|evidence retention|unknown until receipt|consent latency|XVW|44444443|79|Probe|
|22|M · raw precision|false attribution|fixture maintenance|opposite signs never disappear|provider regression fixtures|XV|44444443|79|Probe|
|23|M · day rates|compounding|data rights|one day at 1 per day costs 1|cutoff forks|XD|44444443|79|Probe|
|27|M · venue times|clock drift|latency and screen switching|missing arrival leaves explicit residual|queue model|XV|44444443|79|Probe|
|30|H · retained book|optimistic fills|model validation|no depth means unknown|rule calibration|XDUL|45523442|79|Defer|
|32|M · observed volume|survivor bias|latency and screen switching|missing day blocks point estimate|stress profiles|XD|44444443|79|Probe|
|49|M · tariff metadata|license limits|data rights|shared gap billed once|budget constraints|XDW|44444443|79|Probe|
|53|M · paper ledger IDs|day count|latency and screen switching|unpriced day stays unknown|rate stress|XVW|44444443|79|Probe|
|36|H · benchmark history|basis risk|research reproducibility|unit hedge cancels identical series before costs|multiple factors|XDU|45433442|78|Defer|
|58|H · approved synthetic generator|reidentification|fixture maintenance|no original identifiers in export|fixture catalog|XUWL|45423452|78|Defer|
