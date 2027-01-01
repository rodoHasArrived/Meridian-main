// Build src/Meridian.FSharp in Release first. Run with dotnet fsi --exec benchmarks/PricingProbe.fsx.
#I "../src/Meridian.FSharp/bin/Release/net10.0"
#r "Meridian.Contracts.dll"
#r "Meridian.FSharp.Pricing.dll"
#r "Meridian.FSharp.dll"

open System
open System.Diagnostics
open Meridian.Contracts.SecurityMaster
open Meridian.FSharp.Pricing.PriceSelection
open Meridian.FSharp.Calculations
open Meridian.FSharp.Domain.MarketEvents

let at = DateTimeOffset.UnixEpoch
let security = Guid.Parse("edc19db9-0c4b-491c-b80a-3a8644d3ee00")
let count = 100000
let measure name action =
    action()
    let samples =
        Array.init 5 (fun _ ->
            let sw = Stopwatch.StartNew()
            let before = GC.GetAllocatedBytesForCurrentThread()
            action()
            let bytes = GC.GetAllocatedBytesForCurrentThread() - before
            sw.Stop()
            sw.Elapsed.TotalMilliseconds,bytes)
        |> Array.sortBy fst
    let ms,bytes = samples.[2]
    printfn "%s | %d rows | median %.1f ms | %.1f bytes/row" name count ms (float bytes / float count)

let entries = Array.init 16 (fun i -> PricingHierarchyEntryDto(i,string i,string i,1))
let policy = SecurityPricingHierarchyDto(security,null,entries,at.AddDays(-3.),"synthetic")
let rows =
    Array.init count (fun i ->
        SecurityRawPriceDto(string (i%entries.Length),100m + decimal (i%16)/100m,
                            at.AddTicks(int64 (i-count)),SecurityPriceUnit.CurrencyPerUnit))
measure "selection" (fun () ->
    let result = evaluate security null "USD" policy rows at AdvisoryTolerancePercent
    if result.Selected.Price <> 100m || result.Evidence.ComparableCount <> 16 then failwith "Incorrect source selection")
let quote: QuoteEvent =
    { Symbol="SYN"; BidPrice=100m; BidSize=20L; AskPrice=101m; AskSize=20L
      SequenceNumber=1L; Timestamp=at; ExchangeTimestamp=None; StreamId=None }
measure "spread" (fun () ->
    let mutable passes = 0
    let input = seq {
        passes <- passes + 1
        for i in 1..count do yield {quote with SequenceNumber=int64 i; AskPrice=101m + decimal (i%10)/100m}
    }
    let result = Spread.calculateStatistics input |> Option.get
    if passes <> 1 || result.Count <> count || result.AvgSpreadBps <= 0m then failwith "Stream was lost")
