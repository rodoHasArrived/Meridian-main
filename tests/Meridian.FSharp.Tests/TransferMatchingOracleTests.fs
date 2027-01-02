module Meridian.FSharp.Tests.TransferMatchingOracleTests

open System
open Xunit
open Meridian.FSharp.Ledger

[<Fact>]
let ``Scoped decisions and original partner indices agree with exhaustive assignments after shuffling`` () =
    let rng = Random(20270101)
    let accounts = [|for i=1 to 4 do Guid(i,0s,0s,Array.zeroCreate<byte> 8)|]
    let d = DateOnly(2026,7,1)
    let data a id day amount evidence = {AccountId=accounts[a]; TransactionId=string id; Date=d.AddDays(day); Amount=amount; Currency="USD"; Evidence=evidence}
    // Force indexed discovery. The padding cannot touch a credit, but it is
    // exactly five days before the first debit and stays in its time partition.
    let pad = Array.init 512 (fun i -> data (i%4) (i+100) 0 -100m TransferEvidence.Declared)
    let scope = accounts[0..2]
    let period = [|d.AddDays(4);d.AddDays(11);d.AddDays(19)|]
    let measured (l:TransferLeg) = Array.contains l.AccountId scope && l.Date > period[0] && l.Date <= period[2]
    let verify (legs: TransferLeg array) =
        let supports i j = legs[i].Amount = -legs[j].Amount && legs[i].AccountId <> legs[j].AccountId && abs(legs[i].Date.DayNumber - legs[j].Date.DayNumber) <= 5
        // Repeated all-pairs scans and exhaustive assignments are independent of
        // the production date buckets, sorted sets and forced-pair elimination.
        let rec close subset =
            let next = [0..legs.Length-1] |> List.filter (fun i -> List.contains i subset || List.exists (supports i) subset)
            if next.Length = List.length subset then next else close next
        let rec solve subset =
            match subset with
            | [] -> [[]]
            | i::tail -> [for j in tail do
                              if supports i j then
                                  for pairs in solve (List.except [j] tail) do
                                      yield ((i,j)::(j,i)::pairs)]
        let expected i =
            let componentSet = close [i]
            if not (measured legs[i]) then FlowTreatment.OutsideScope, -1
            elif legs[i].Evidence <> TransferEvidence.Declared then FlowTreatment.InvalidEvidence, -1
            elif componentSet.Length=1 then FlowTreatment.MissingCounterparty, -1
            elif componentSet |> List.exists (fun j -> legs[j].Evidence <> TransferEvidence.Declared) then FlowTreatment.Ambiguous, -1
            else
                match solve componentSet with
                | [only] ->
                    let partner = Map.ofList only |> Map.find i
                    let treatment =
                        if not (measured legs[partner]) then FlowTreatment.External
                        elif (legs[i].Date <= period[1]) = (legs[partner].Date <= period[1]) then FlowTreatment.Internal
                        else FlowTreatment.InTransit
                    treatment, partner
                | _ -> FlowTreatment.Ambiguous,-1
        let result = TransferMatching.classify "USD" scope period (Array.append legs pad)
        for i=0 to legs.Length-1 do
            let actual = result[i].Treatment, result[i].Counterparty
            let wanted = expected i
            if actual <> wanted then failwithf "Mismatch at %i: %A vs %A %A" i actual wanted legs
    for _ = 1 to 500 do
        let sample = [| for i in 0..7 do
                            let day = 5 + 2*i + (if i=0 then 0 else rng.Next(0,2))
                            let amount = if i=0 || rng.Next(0,2)=0 then -100m else 100m
                            let evidence = if rng.Next(0,12)=0 then TransferEvidence.Unconfirmed else TransferEvidence.Declared
                            yield data (rng.Next(0,4)) i day amount evidence |]
        verify sample
        rng.Shuffle(sample)
        verify sample
