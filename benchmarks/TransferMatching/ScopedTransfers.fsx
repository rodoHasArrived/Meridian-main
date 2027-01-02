// Build src/Meridian.FSharp.Ledger in Release, then run dotnet fsi this-file.fsx.
// Timed work includes identity admission, graph construction, resolution and
// projection. Fixtures are prepared outside the measurements.
#r "../../src/Meridian.FSharp.Ledger/bin/Release/net10.0/Meridian.FSharp.Ledger.dll"

open System
open System.Diagnostics
open Meridian.FSharp.Ledger

let period = [| DateOnly(2026, 7, 1); DateOnly(2026, 7, 31) |]
let accounts = Array.init 4 (fun i -> Guid(i + 1, 0s, 0s, Array.zeroCreate<byte> 8))

let fixture count =
    Array.init count (fun i ->
        let amount = if count = 100 then 1m + decimal (i / 2) else 100m
        let offset =
            if count <= 1000 || i < 2 then 10
            elif count = 10000 then -1000
            else -100 - (i / 2) % 3650
        { AccountId = accounts[i % (if count = 100000 then 4 else 2)]
          TransactionId = string i
          Amount = if i % 2 = 0 then -amount else amount
          Date = period[0].AddDays(offset)
          Currency = "USD"
          Evidence = TransferEvidence.Declared })

let run count =
    let legs = fixture count
    let classify () = TransferMatching.classify "USD" accounts period legs
    let decisions = classify ()
    for i = 0 to count - 1 do
        let expected =
            if count = 1000 then FlowTreatment.SearchLimit
            elif count > 1000 && i >= 2 then FlowTreatment.OutsideScope
            else FlowTreatment.Internal
        if decisions[i].Treatment <> expected then failwithf "Unexpected decision at %d: %A" i decisions[i]
    let samples = Array.init 7 (fun _ ->
        let baseline = GC.GetAllocatedBytesForCurrentThread()
        let start = Stopwatch.GetTimestamp()
        let result = classify ()
        let elapsed = Stopwatch.GetElapsedTime(start)
        let allocated = GC.GetAllocatedBytesForCurrentThread() - baseline
        GC.KeepAlive(result)
        elapsed.TotalMilliseconds, allocated)
    let median project = samples |> Array.map project |> Array.sort |> Array.item 3
    printfn "%d,%.3f,%d" count (median fst) (median snd)

printfn "legs,median_ms,median_allocated_bytes"
[100; 1000; 10000; 100000] |> List.iter run
