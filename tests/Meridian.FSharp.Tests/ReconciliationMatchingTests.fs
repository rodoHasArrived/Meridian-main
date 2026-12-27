module Meridian.FSharp.Tests.ReconciliationMatchingTests

open System
open System.Collections.Generic
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Ledger

let private find target (legs: (string * decimal) list) tolerance maxLegs maxCandidates accept unique =
    let ids = legs |> List.map fst |> List.toArray
    let result =
        ReconciliationMatching.FindSplit(
            target, ids, legs |> List.map snd |> List.toArray, tolerance, maxLegs, maxCandidates, accept, unique)
    result.Status, result.Legs |> Array.map (fun i -> ids[i]) |> Array.toList, result.Residual

[<Fact>]
let ``a smaller residual wins, then fewer legs, then the lowest ids`` () =
    find 100m [ "a", 60m; "b", 41m; "c", 30m; "d", 10m ] 1m 4 24 null false
    |> should equal (SplitSearchStatus.Found, [ "a"; "c"; "d" ], 0m)

    find 100m [ "a", 60m; "b", 40m; "c", 30m; "d", 10m ] 0m 4 24 null false
    |> should equal (SplitSearchStatus.Found, [ "a"; "b" ], 0m)

    find 100m [ "d", 50m; "c", 50m; "b", 50m; "a", 50m ] 0m 4 24 null false
    |> should equal (SplitSearchStatus.Found, [ "a"; "b" ], 0m)

[<Fact>]
let ``a unique search reports a second qualifying split as ambiguous`` () =
    find 100m [ "a", 50m; "b", 50m ] 0m 4 24 null true
    |> should equal (SplitSearchStatus.Found, [ "a"; "b" ], 0m)

    find 100m [ "a", 50m; "b", 50m; "c", 50m ] 0m 4 24 null true
    |> should equal (SplitSearchStatus.Ambiguous, List.empty<string>, 0m)

[<Fact>]
let ``too many candidates are ambiguous for a unique search and cut to the largest otherwise`` () =
    let legs = [ "a", 5m; "b", 4m; "c", 1m; "d", 1m ]
    find 2m legs 0m 4 3 null true |> should equal (SplitSearchStatus.Ambiguous, List.empty<string>, 0m)
    find 2m legs 0m 4 3 null false |> should equal (SplitSearchStatus.NotFound, List.empty<string>, 0m)
    find 2m legs 0m 4 4 null false |> should equal (SplitSearchStatus.Found, [ "c"; "d" ], 0m)

[<Fact>]
let ``legs of the opposite sign never take part`` () =
    find -100m [ "a", -60m; "b", -40m; "c", 40m; "d", 0m ] 0m 4 24 null true
    |> should equal (SplitSearchStatus.Found, [ "a"; "b" ], 0m)

[<Fact>]
let ``each group is offered to the caller at most once and a rejected one does not hide the next`` () =
    let seen = List<string>()
    let accept =
        Func<int array, bool>(fun legs ->
            seen.Add(String.Join(",", legs))
            legs <> [| 0; 1 |])

    find 100m [ "a", 50m; "b", 50m; "c", 50m; "d", 7m ] 0m 4 24 accept false
    |> should equal (SplitSearchStatus.Found, [ "a"; "c" ], 0m)

    seen |> Seq.distinct |> Seq.length |> should equal seen.Count

[<Fact>]
let ``assignment takes a pair only when all its members are free`` () =
    let pairs = [ 1, [| "s1"; "l1" |]; 2, [| "s1"; "l2" |]; 3, [| "s2"; "l2" |]; 4, [| "s3"; "l2" |]; 5, [| "S1"; "L1" |] ]
    ReconciliationMatching.SelectAssignment(pairs, fun (_, keys) -> keys :> IReadOnlyList<string>)
    |> Seq.map fst
    |> Seq.toList
    |> should equal [ 1; 3; 5 ]
