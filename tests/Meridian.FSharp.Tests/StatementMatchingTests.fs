module Meridian.FSharp.Tests.StatementMatchingTests

open System
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Ledger

let private day = DateOnly(2026, 1, 30)

let private position id quantity value : StatementPositionRow =
    { Id = id
      Evidence = "e-" + id
      Account = "A1"
      SecurityId = "AAPL"
      AsOf = day
      Quantity = quantity
      MarketValue = value
      Price = Nullable()
      ValueNotComparable = false }

let private cash id amount : StatementCashRow =
    { Id = id
      Evidence = "e-" + id
      Account = "A1"
      Currency = "USD"
      AsOf = day
      Amount = amount
      IsPeriodEnd = true }

let private trade id amount : StatementTransactionRow =
    { Id = id
      ExternalId = null
      Evidence = "e-" + id
      Account = "A1"
      SecurityId = "AAPL"
      Currency = "USD"
      TradeDate = day
      SettlementDate = day.AddDays 2
      TransactionType = "BUY"
      Quantity = 0m
      NetAmount = amount
      Price = Nullable() }

let private noLimits: TransactionLimits = { Quantity = 0m; NetAmount = 0m; CandidateDays = 2 }

let private transactionsWith limits rules statements internals =
    StatementMatching.Transactions(statements, internals, Nullable(), Nullable(), limits, rules, 4, 24)

let private transactions statements internals = transactionsWith noLimits null statements internals

let private only (result: TransactionDecisions) = result.Decisions |> Array.exactlyOne

[<Fact>]
let ``positions match exactly across case and spacing`` () =
    let internalRow = { position "b" 5m (Nullable()) with Account = " a1 "; SecurityId = "aapl" }
    let result = StatementMatching.Positions([| position "a" 5m (Nullable 50m) |], [| internalRow |], 0m, 0m, null)
    let pair = result.Pairs |> Array.exactlyOne
    pair.Stage |> should equal StatementMatchStage.Exact
    pair.Confidence |> should equal 1m
    pair.AmountVariance.HasValue |> should equal false

[<Fact>]
let ``the closest position within the limits wins and the rest stays unmatched`` () =
    let internals = [| position "far" 103m (Nullable()); position "near" 101m (Nullable()) |]
    let result = StatementMatching.Positions([| position "a" 100m (Nullable()) |], internals, 4m, 0m, null)
    let pair = result.Pairs |> Array.exactlyOne
    pair.Internal |> should equal 1
    pair.Confidence |> should equal 0.9m
    result.UnmatchedInternals |> should equal [| 0 |]

[<Fact>]
let ``an implied price keeps positions apart only when rules are configured`` () =
    let statement = [| { position "a" 10m (Nullable()) with Price = Nullable 11m } |]
    let internals = [| position "b" 10m (Nullable 100m) |]
    let stage rules = (StatementMatching.Positions(statement, internals, 0m, 0m, rules).Pairs |> Array.exactlyOne).Stage
    stage null |> should equal StatementMatchStage.Exact
    stage [| { Quantity = 0m; MarketValue = 0m; Price = 0.5m; MarketValueBasisPoints = Nullable() } |] |> should equal StatementMatchStage.Candidate
    stage [| { Quantity = 0m; MarketValue = 0m; Price = 1m; MarketValueBasisPoints = Nullable() } |] |> should equal StatementMatchStage.Tolerance

[<Fact>]
let ``a position whose value cannot be compared is only a candidate`` () =
    let statement quantity = [| { position "a" quantity (Nullable()) with ValueNotComparable = true } |]
    let internals = [| position "b" 10m (Nullable 100m) |]
    let rules = [| { Quantity = 1m; MarketValue = 1000m; Price = 1000m; MarketValueBasisPoints = Nullable() } |]

    let candidate quantity rules =
        let pair = StatementMatching.Positions(statement quantity, internals, 1m, 0m, rules).Pairs |> Array.exactlyOne
        pair.Stage |> should equal StatementMatchStage.Candidate
        pair.OnlyValueUnavailable

    candidate 10m null |> should equal true
    candidate 11m rules |> should equal true
    candidate 12m rules |> should equal false

[<Fact>]
let ``a value that cannot be compared does not matter when the book states none`` () =
    let statement = [| { position "a" 10m (Nullable()) with ValueNotComparable = true } |]
    let blank = position "b" 10m (Nullable())
    let rules = [| { Quantity = 1m; MarketValue = 0m; Price = 0m; MarketValueBasisPoints = Nullable() } |]
    let pair book rules = StatementMatching.Positions(statement, [| book |], 1m, 0m, rules).Pairs |> Array.exactlyOne

    (pair blank null).Stage |> should equal StatementMatchStage.Exact
    (pair { blank with Quantity = 11m } null).Stage |> should equal StatementMatchStage.Tolerance
    (pair { blank with Quantity = 11m } rules).Stage |> should equal StatementMatchStage.Tolerance
    // Rules that also reviewed blank book values mark the internal side.
    let reviewed = pair { blank with ValueNotComparable = true } null
    reviewed.Stage |> should equal StatementMatchStage.Candidate
    reviewed.OnlyValueUnavailable |> should equal true

[<Fact>]
let ``earlier rules claim positions first and leftovers become candidates`` () =
    let rules = [| { Quantity = 1m; MarketValue = 0m; Price = 0m; MarketValueBasisPoints = Nullable() }; { Quantity = 5m; MarketValue = 0m; Price = 0m; MarketValueBasisPoints = Nullable() } |]
    let statements = [| position "a" 100m (Nullable()); position "b" 104m (Nullable()) |]
    let result = StatementMatching.Positions(statements, [| position "x" 103m (Nullable()); position "y" 109m (Nullable()) |], 5m, 0m, rules)
    result.Pairs |> Array.map (fun pair -> struct (pair.Statement, pair.Internal, pair.Rule)) |> should equal [| struct (1, 0, 0); struct (0, 1, -1) |]
    result.Pairs[1].Stage |> should equal StatementMatchStage.Candidate

[<Fact>]
let ``cash that is not period end never matches`` () =
    let result = StatementMatching.Cash([| { cash "a" 10m with IsPeriodEnd = false } |], [| cash "b" 10m |], 0m, null)
    result.Pairs |> should be Empty
    result.UnmatchedStatements |> should equal [| 0 |]

[<Fact>]
let ``only a configured rule matches cash across dates`` () =
    let later = { cash "b" 10m with AsOf = day.AddDays 1 }
    let run rules = StatementMatching.Cash([| cash "a" 10m |], [| later |], 100m, rules)
    (run null).Pairs |> should be Empty
    let rule: CashTolerance = { Absolute = 0m; BasisPoints = Nullable(); SettlementWindow = TimeSpan.FromDays 1.0 }
    ((run [| rule |]).Pairs |> Array.exactlyOne).Rule |> should equal 0

[<Fact>]
let ``transactions outside the window are not compared`` () =
    let early = { trade "a" 10m with TradeDate = day.AddDays -1 }

    let result =
        StatementMatching.Transactions([| early |], [| trade "b" 10m |], Nullable day, Nullable(), noLimits, null, 4, 24)

    (only result).Outcome |> should equal TransactionOutcome.OutsideWindow
    result.UnmatchedInternals |> should equal [| 0 |]

[<Fact>]
let ``a shared external id is compared even when the details disagree`` () =
    let shared id amount = { trade id amount with ExternalId = "x1" }
    let difference statement internalRow = (only (transactions [| statement |] [| internalRow |])).Difference
    let statement = shared "a" 10m
    difference statement { shared "b" 10m with ExternalId = " X1" } |> should equal TransactionDifference.None
    difference statement (shared "b" 11m) |> should equal TransactionDifference.Amount
    difference statement { shared "b" 10m with SettlementDate = day } |> should equal TransactionDifference.Timing
    difference statement { shared "b" 11m with SettlementDate = day } |> should equal TransactionDifference.AmountAndTiming

    let conflict = only (transactions [| statement |] [| { shared "b" 11m with Currency = "EUR" } |])
    conflict.Difference |> should equal TransactionDifference.Identity
    conflict.AmountVariance.HasValue |> should equal false

[<Fact>]
let ``a repeated external id sends every row to review`` () =
    let shared id = { trade id 10m with ExternalId = "x1" }
    let decision = only (transactions [| shared "a"; shared "b" |] [| shared "c" |])
    decision.Outcome |> should equal TransactionOutcome.RepeatedExternalId
    decision.Statements |> should equal [| 0; 1 |]
    decision.Internals |> should equal [| 0 |]

[<Fact>]
let ``rows with different external ids never pair on economics`` () =
    let result = transactions [| { trade "a" 10m with ExternalId = "x1" } |] [| { trade "b" 10m with ExternalId = "x2" } |]
    result.Decisions |> should be Empty

[<Fact>]
let ``tied transactions go to review together`` () =
    let decision = only (transactions [| trade "a" 10m |] [| trade "b" 10m; trade "c" 10m |])
    decision.Outcome |> should equal TransactionOutcome.AmbiguousPairs
    decision.Internals |> should equal [| 0; 1 |]

[<Fact>]
let ``splits are found from either side`` () =
    let legs = [| trade "z" 40m; trade "y" 60m |]
    let fromStatement = only (transactions [| trade "a" 100m |] legs)
    fromStatement.Outcome |> should equal TransactionOutcome.Split
    fromStatement.Internals |> should equal [| 1; 0 |]

    let limits = { noLimits with NetAmount = 1m }
    let fromInternal = only (transactionsWith limits null legs [| trade "a" 101m |])
    fromInternal.Stage |> should equal StatementMatchStage.Tolerance
    fromInternal.AmountVariance |> should equal (Nullable -1m)

[<Fact>]
let ``a split with the wrong quantity is not accepted`` () =
    let statement = { trade "a" 100m with Quantity = 3m }
    let leg id amount = { trade id amount with Quantity = 1m }
    let result = transactions [| statement |] [| leg "b" 40m; leg "c" 60m |]
    result.Decisions |> Array.exists (fun decision -> decision.Outcome = TransactionOutcome.Split) |> should equal false

[<Fact>]
let ``two possible splits go to review`` () =
    let decision = only (transactions [| trade "a" 100m |] [| trade "b" 40m; trade "c" 60m; trade "d" 60m |])
    decision.Outcome |> should equal TransactionOutcome.AmbiguousSplits
    decision.Internals |> should equal [| 0; 1; 2 |]

[<Fact>]
let ``splits that share a leg go to review together`` () =
    let decision = only (transactions [| trade "a" 100m; trade "b" 90m |] [| trade "x" 40m; trade "y" 60m; trade "z" 50m |])
    decision.Outcome |> should equal TransactionOutcome.AmbiguousSplits
    decision.Statements |> should equal [| 0; 1 |]
    decision.Internals |> should equal [| 0; 1; 2 |]

[<Fact>]
let ``an earlier rule finishes its splits before a later rule pairs`` () =
    let rule amount : TransactionTolerance = { Amount = amount; SettlementWindow = TimeSpan.Zero; Price = 0m }
    let internals = [| trade "x" 40m; trade "y" 60.5m; trade "z" 105m |]
    let result = transactionsWith noLimits [| rule 1m; rule 10m |] [| trade "a" 100m |] internals
    let decision = only result
    decision.Outcome |> should equal TransactionOutcome.Split
    decision.Rule |> should equal 0
    decision.Internals |> should equal [| 0; 1 |]
    result.UnmatchedInternals |> should equal [| 2 |]

/// The larger of 1.00 and 10 basis points, with no price tolerance of its own.
let private oneOrTenBasisPoints =
    [| { Quantity = 0m; MarketValue = 1m; Price = 0m; MarketValueBasisPoints = Nullable 10m } |]

[<Theory>]
[<InlineData(100000.0, 100100.0, true)>] // 10 bp of 100,000 is 100
[<InlineData(100000.0, 100100.01, false)>]
[<InlineData(100000.0, 99900.0, true)>]
[<InlineData(100.0, 101.0, true)>] // 10 bp is 0.10, so the fixed 1.00 applies
[<InlineData(100.0, 101.01, false)>]
[<InlineData(-100000.0, -100100.0, true)>] // short position
let ``a position value may differ by the larger of the fixed and basis point allowance`` (book: float, stated: float, accepted: bool) =
    let quantity = if book < 0.0 then -10m else 10m
    let statement = [| position "a" quantity (Nullable(decimal stated)) |]
    let internals = [| position "b" quantity (Nullable(decimal book)) |]
    let pair = StatementMatching.Positions(statement, internals, 0m, 1m, oneOrTenBasisPoints).Pairs |> Array.exactlyOne
    pair.Stage |> should equal (if accepted then StatementMatchStage.Tolerance else StatementMatchStage.Candidate)
    pair.AllowedAmount |> should equal (Math.Max(1m, abs (decimal book) / 1000m))

[<Fact>]
let ``a stated price outside the basis point allowance still keeps positions apart`` () =
    let internals = [| { position "b" 10m (Nullable 100000m) with Price = Nullable 10000m } |]

    let stage price =
        let statement = [| { position "a" 10m (Nullable 100050m) with Price = Nullable price } |]
        (StatementMatching.Positions(statement, internals, 0m, 1m, oneOrTenBasisPoints).Pairs |> Array.exactlyOne).Stage

    stage 10005m |> should equal StatementMatchStage.Tolerance
    stage 10011m |> should equal StatementMatchStage.Candidate

[<Fact>]
let ``the basis point price allowance needs a value on both sides`` () =
    let statement = [| { position "a" 10m (Nullable()) with Price = Nullable 10005m } |]
    let internals = [| position "b" 10m (Nullable 100000m) |]
    let pair = StatementMatching.Positions(statement, internals, 0m, 1m, oneOrTenBasisPoints).Pairs |> Array.exactlyOne
    pair.Stage |> should equal StatementMatchStage.Candidate

[<Fact>]
let ``without basis points a zero price tolerance still blocks a value difference`` () =
    let statement = [| position "a" 10m (Nullable 100.50m) |]
    let internals = [| position "b" 10m (Nullable 100m) |]

    for basisPoints in [ Nullable(); Nullable 0m ] do
        let rules = [| { Quantity = 0m; MarketValue = 1m; Price = 0m; MarketValueBasisPoints = basisPoints } |]
        let pair = StatementMatching.Positions(statement, internals, 0m, 1m, rules).Pairs |> Array.exactlyOne
        pair.Stage |> should equal StatementMatchStage.Candidate

[<Fact>]
let ``a large fixed value allowance does not hide a stated price break`` () =
    let rules = [| { Quantity = 0m; MarketValue = 1000m; Price = 0m; MarketValueBasisPoints = Nullable 1m } |]

    let stage (statementPrice: Nullable<decimal>) (internalPrice: Nullable<decimal>) =
        let statement = [| { position "a" 10m (Nullable 1500m) with Price = statementPrice } |]
        let internals = [| { position "b" 10m (Nullable 500m) with Price = internalPrice } |]
        (StatementMatching.Positions(statement, internals, 0m, 1000m, rules).Pairs |> Array.exactlyOne).Stage

    stage (Nullable 150m) (Nullable 50m) |> should equal StatementMatchStage.Candidate
    stage (Nullable 150m) (Nullable()) |> should equal StatementMatchStage.Candidate
    stage (Nullable()) (Nullable()) |> should equal StatementMatchStage.Tolerance

[<Fact>]
let ``a value difference exactly at the limit matches despite price rounding`` () =
    let statement = [| position "a" 3m (Nullable 1001m) |]
    let internals = [| position "b" 3m (Nullable 1000m) |]
    let pair = StatementMatching.Positions(statement, internals, 0m, 1m, oneOrTenBasisPoints).Pairs |> Array.exactlyOne
    pair.Stage |> should equal StatementMatchStage.Tolerance
