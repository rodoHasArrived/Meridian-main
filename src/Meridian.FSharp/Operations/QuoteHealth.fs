namespace Meridian.FSharp.Operations

open System
open Meridian.Contracts.SecurityMaster

/// Per-symbol evidence, separate from transport health. Counts use one observation per
/// source and decision even when several conflicting rows were retained.
[<RequireQualifiedAccess>]
module QuoteHealth =
    type Reading = {
        Symbol: string
        Provider: string
        Evaluations: int
        Stale: int
        Missing: int
        Divergent: int
        Invalid: int
        FailureFraction: decimal
        Degraded: bool
    }

    let summarize (symbol: string) (provider: string) (threshold: decimal) (evaluations: PriceSelectionEvidenceDto seq) =
        if String.IsNullOrWhiteSpace symbol || String.IsNullOrWhiteSpace provider || threshold <= 0m || threshold > 1m then
            invalidArg (nameof threshold) "Specify the symbol, provider and a threshold in (0,1]."
        let mutable count,stale,missing,divergent,invalid = 0,0,0,0,0
        for evidence in evaluations do
            let rows =
                evidence.Sources |> Seq.filter (fun s ->
                    String.Equals(s.SourceId.Trim(),provider.Trim(),StringComparison.OrdinalIgnoreCase) &&
                    s.Reason <> "OutsideHierarchy") |> Seq.toArray
            if rows.Length > 0 then
                count <- count + 1
                match rows.[0].Reason with
                | "Stale" | "StaleFallback" -> stale <- stale + 1
                | "Missing" -> missing <- missing + 1
                | "Selected" | "LowerPriority" ->
                    if rows.[0].IsOutlier then divergent <- divergent + 1
                | _ -> invalid <- invalid + 1
        if count = 0 then None
        else
            let rate = decimal (stale + missing + divergent + invalid) / decimal count
            Some { Symbol=symbol; Provider=provider; Evaluations=count; Stale=stale; Missing=missing
                   Divergent=divergent; Invalid=invalid; FailureFraction=rate; Degraded=rate >= threshold }
