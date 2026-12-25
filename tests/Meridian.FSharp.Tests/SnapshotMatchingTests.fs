module Meridian.FSharp.Tests.SnapshotMatchingTests

open System
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Ledger

let private friday = DateTimeOffset(2026, 1, 2, 15, 0, 0, TimeSpan.Zero)

let private cash source id amount : CashLine =
    { Key = $"{source}/{id}"
      Id = id
      SnapshotId = $"s{source}"
      SourceOrder = source
      Amount = amount
      PostedAt = friday
      Period = DateOnly(2026, 1, 2)
      CounterpartyReference = null
      SettlementId = null
      Comment = null }

let private position source id quantity : PositionLine =
    { Key = $"{source}/{id}"
      Id = id
      SnapshotId = $"s{source}"
      SourceOrder = source
      Currency = "USD"
      Quantity = quantity
      Price = 10m
      MarketValue = quantity * 10m }

let private within absolute window : CashTolerance =
    { Absolute = absolute
      BasisPoints = Nullable()
      SettlementWindow = window }

/// Friday to Monday is one business day.
let private oneBusinessDay = Func<DateOnly, DateOnly, int>(fun left right -> if left = right then 0 else 1)

let private pairIds (lines: CashLine array) (pairs: seq<CashPair>) =
    pairs |> Seq.map (fun pair -> lines[pair.Left].Id, lines[pair.Right].Id) |> Seq.toList

[<Fact>]
let ``the cash tolerance is the larger of absolute and basis points and ignores signs`` () =
    let tolerance = { within -1m (TimeSpan.FromMinutes -5.0) with BasisPoints = Nullable -100m }
    tolerance.AllowedFor 50m |> should equal 1m
    tolerance.AllowedFor -1000m |> should equal 10m
    tolerance.Allows(-1000m, -1010m, TimeSpan.FromMinutes 5.0) |> should equal true
    tolerance.Allows(-1000m, -1010.01m, TimeSpan.Zero) |> should equal false
    tolerance.Allows(-1000m, -1000m, TimeSpan.FromMinutes 5.1) |> should equal false

[<Fact>]
let ``equal positions match once per source and extra duplicates stay unmatched`` () =
    let lines = [| position 0 "a" 5m; position 0 "b" 5m; position 1 "c" 5.0m; position 2 "d" 5m; position 0 "e" 7m; position 0 "f" 7m |]
    SnapshotMatching.ExactPositions lines |> should equal [| [| 0; 2; 3 |] |]

[<Fact>]
let ``the closest position wins over the first one listed`` () =
    let lines = [| position 0 "a" 100m; position 1 "b" 102m; position 1 "c" 101m |]
    let tolerance = { Quantity = 5m; MarketValue = 50m; Price = 0m; MarketValueBasisPoints = Nullable() }
    let pair = SnapshotMatching.PositionPairs(lines, [| tolerance |]) |> Seq.exactlyOne
    lines[pair.Right].Id |> should equal "c"
    pair.Score |> should equal 0.16m

[<Fact>]
let ``positions in different currencies or from one source never pair`` () =
    let lines = [| position 0 "a" 100m; position 0 "b" 100m; { position 1 "c" 100m with Currency = "EUR" } |]
    let tolerance = { Quantity = 5m; MarketValue = 50m; Price = 0m; MarketValueBasisPoints = Nullable() }
    SnapshotMatching.PositionPairs(lines, [| tolerance |]) |> Seq.length |> should equal 0

[<Fact>]
let ``a position split must also agree on market value`` () =
    let lines =
        [| position 0 "whole" 100m
           { position 1 "a" 60m with MarketValue = 900m }
           position 1 "b" 40m
           position 1 "c" 60m |]

    let split = SnapshotMatching.PositionSplits(lines, [| { Quantity = 0m; MarketValue = 0m; Price = 0m; MarketValueBasisPoints = Nullable() } |], 4, 24) |> Seq.exactlyOne
    split.Anchor |> should equal 0
    split.Legs |> should equal [| 3; 2 |]

[<Fact>]
let ``a shared reference decides between equal cash amounts`` () =
    let lines =
        [| { cash 0 "a" 10m with SettlementId = "X" }
           { cash 1 "b" 10m with PostedAt = friday }
           { cash 1 "c" 10m with SettlementId = "x"; PostedAt = friday.AddHours 2.0 } |]

    let matches = SnapshotMatching.ExactCash lines
    matches.Groups |> should be Empty
    matches.Pairs |> should equal [| struct (0, 2) |]

[<Fact>]
let ``three sources reporting one amount form a single group`` () =
    let matches = SnapshotMatching.ExactCash [| cash 0 "a" 10m; cash 1 "b" 10m; cash 2 "c" 10m |]
    matches.Groups |> should equal [| [| 0; 1; 2 |] |]
    matches.Pairs |> should be Empty

[<Fact>]
let ``a window of a day counts business days but a shorter one does not`` () =
    let monday = { cash 1 "b" 10m with PostedAt = friday.AddDays 3.0; Period = DateOnly(2026, 1, 5) }
    let lines = [| cash 0 "a" 10m; monday |]
    let pair = SnapshotMatching.CashPairs(lines, [| within 0m (TimeSpan.FromDays 1.0) |], oneBusinessDay) |> Seq.exactlyOne
    pair.ByBusinessDay |> should equal true
    pair.Score |> should equal 0.3m

    SnapshotMatching.CashPairs(lines, [| within 0m (TimeSpan.FromHours 23.0) |], oneBusinessDay)
    |> Seq.length
    |> should equal 0

[<Fact>]
let ``the first tolerance that allows a cash pair governs it`` () =
    let lines = [| cash 0 "a" 10m; cash 1 "b" 11m |]
    let rules = [| within 0.5m TimeSpan.Zero; within 1m TimeSpan.Zero; within 5m TimeSpan.Zero |]
    let pair = SnapshotMatching.CashPairs(lines, rules, oneBusinessDay) |> Seq.exactlyOne
    pair.Rule |> should equal 1
    pair.Allowed |> should equal 1m

[<Fact>]
let ``cash pairs prefer the smaller difference`` () =
    let lines = [| cash 0 "a" 10m; cash 1 "b" 10.4m; cash 1 "c" 10.5m |]
    SnapshotMatching.CashPairs(lines, [| within 1m TimeSpan.Zero |], oneBusinessDay)
    |> pairIds lines
    |> should equal [ "a", "b" ]

[<Fact>]
let ``a row taken by one split is not used by another`` () =
    let lines = [| cash 1 "a" 40m; cash 1 "b" 60m; cash 0 "x" 100m; cash 0 "y" 100m |]
    let splits = SnapshotMatching.CashSplits(lines, [| within 0m TimeSpan.Zero |], oneBusinessDay, 4, 24)
    splits |> Array.map (fun split -> lines[split.Anchor].Id, split.Legs) |> should equal [| "x", [| 1; 0 |] |]

[<Fact>]
let ``a row id repeated within one source is refused by the split search`` () =
    let lines = [| cash 0 "x" 100m; cash 1 "a" 40m; cash 1 "a" 60m |]
    (fun () -> SnapshotMatching.CashSplits(lines, [| within 0m TimeSpan.Zero |], oneBusinessDay, 4, 24) |> ignore)
    |> should throw typeof<ArgumentException>

[<Fact>]
let ``comments only pair rows in small populations`` () =
    let lines = [| { cash 0 "a" 10m with Comment = "wire 7" }; { cash 1 "b" 99m with Comment = "Incoming WIRE 7" } |]
    (SnapshotMatching.ReferencePairs(lines, 2) |> Seq.exactlyOne).MatchedOn |> should equal SharedReference.Comment
    SnapshotMatching.ReferencePairs(lines, 1) |> Seq.length |> should equal 0

[<Fact>]
let ``snapshot pairs and splits use the basis point value allowance`` () =
    let tolerance basisPoints =
        [| { Quantity = 0m; MarketValue = 0m; Price = 0m; MarketValueBasisPoints = basisPoints } |]

    let row source id quantity value =
        { position source id quantity with MarketValue = value; Price = value / quantity }

    let pair = [| row 0 "a" 100m 1000m; row 1 "b" 100m 1001m |]
    SnapshotMatching.PositionPairs(pair, tolerance (Nullable 10m)) |> Seq.length |> should equal 1
    SnapshotMatching.PositionPairs(pair, tolerance (Nullable 9m)) |> Seq.length |> should equal 0

    let split = [| row 0 "whole" 100m 1000m; row 1 "x" 60m 600m; row 1 "y" 40m 401m |]
    SnapshotMatching.PositionSplits(split, tolerance (Nullable 10m), 4, 24) |> Seq.length |> should equal 1
    SnapshotMatching.PositionSplits(split, tolerance (Nullable()), 4, 24) |> Seq.length |> should equal 0
