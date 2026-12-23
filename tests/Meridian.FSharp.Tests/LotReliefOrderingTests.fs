module Meridian.FSharp.Tests.LotReliefOrderingTests

open System
open System.Collections.Generic
open Xunit
open FsCheck.Xunit
open Meridian.FSharp.Ledger

type private Lot = { Id: int; Opened: DateTimeOffset; Cost: decimal }

let private at day hour = DateTimeOffset(2026, 2, day, hour, 0, 0, TimeSpan.Zero)
let private lot id opened cost = { Id = id; Opened = opened; Cost = cost }

let private durable order lots =
    LotReliefOrdering.ByDurableIdentity(
        lots, order, (fun l -> DateOnly.FromDateTime l.Opened.UtcDateTime), (fun l -> l.Cost), (fun l -> l.Id), Comparer<int>.Default)
    |> Seq.map (fun l -> l.Id) |> List.ofSeq

let private opening order lots =
    LotReliefOrdering.ByOpeningTime(lots, order, (fun l -> l.Opened), (fun l -> l.Cost))
    |> Seq.map (fun l -> l.Id) |> List.ofSeq

// Lots 3, 2 and 1 share a date, with identities running against opening time.
let private lots = [ lot 9 (at 1 10) 5m; lot 3 (at 2 9) 7m; lot 2 (at 2 10) 7m; lot 1 (at 2 11) 6m ]

[<Fact>]
let ``Durable identity breaks same-date ties ascending in every order`` () =
    Assert.Equal<int list>([ 9; 1; 2; 3 ], durable LotReliefOrder.Fifo lots)
    Assert.Equal<int list>([ 1; 2; 3; 9 ], durable LotReliefOrder.Lifo lots)
    Assert.Equal<int list>([ 2; 3; 1; 9 ], durable LotReliefOrder.Hifo lots)

[<Fact>]
let ``Opening time breaks same-date ties without the identity`` () =
    Assert.Equal<int list>([ 9; 3; 2; 1 ], opening LotReliefOrder.Fifo lots)
    Assert.Equal<int list>([ 1; 2; 3; 9 ], opening LotReliefOrder.Lifo lots)
    Assert.Equal<int list>([ 3; 2; 1; 9 ], opening LotReliefOrder.Hifo lots)

[<Fact>]
let ``Lots opened at one instant follow list order, newest first for Lifo`` () =
    let same = [ lot 5 (at 1 9) 1m; lot 8 (at 1 9) 1m; lot 2 (at 1 9) 1m ]
    Assert.Equal<int list>([ 5; 8; 2 ], opening LotReliefOrder.Fifo same)
    Assert.Equal<int list>([ 2; 8; 5 ], opening LotReliefOrder.Lifo same)
    Assert.Equal<int list>([ 5; 8; 2 ], opening LotReliefOrder.Hifo same)

[<Property>]
let ``Both orderings agree when every lot has its own date`` (costs: byte list) =
    let lots = costs |> List.truncate 25 |> List.mapi (fun i cost -> lot i (at (i + 1) 12) (decimal cost))
    [ LotReliefOrder.Fifo; LotReliefOrder.Lifo; LotReliefOrder.Hifo ]
    |> List.forall (fun order -> durable order lots = opening order lots)

[<Property>]
let ``Durable order does not depend on input order`` (rows: (byte * byte) list) =
    let lots = rows |> List.mapi (fun i (day, cost) -> lot i (at (int day % 5 + 1) (i % 24)) (decimal (cost % 4uy)))
    [ LotReliefOrder.Fifo; LotReliefOrder.Lifo; LotReliefOrder.Hifo ]
    |> List.forall (fun order -> durable order lots = durable order (List.rev lots))

[<Fact>]
let ``Unknown order is rejected`` () =
    Assert.Throws<ArgumentOutOfRangeException>(fun () -> opening (enum 9) lots |> ignore) |> ignore
