namespace Meridian.FSharp.Ledger

open System

[<Struct>]
type LossParcel =
    { Quantity: decimal
      Loss: decimal
      SecurityId: Nullable<Guid> }

[<Struct>]
type ReplacementCapacity =
    { Quantity: decimal
      SecurityId: Nullable<Guid> }

/// Index into the original loss-only sequence so the ledger can retain the
/// original selection, including its exact basis and carried holding period.
[<Struct>]
type LossContribution =
    { SourceIndex: int
      Quantity: decimal
      Amount: decimal }

type WashSaleAllocation =
    { DisallowedLoss: decimal
      MatchedQuantity: decimal
      ByReplacement: LossContribution array array }

[<RequireQualifiedAccess>]
module WashSaleMatching =
    /// Legacy missing identities keep the caller's relief scope.
    let SecurityMatches (sold: Nullable<Guid>, replacement: Nullable<Guid>) =
        not sold.HasValue || not replacement.HasValue || sold.Value = replacement.Value

    /// Losses are in relief order. Replacements have already been scoped,
    /// deduplicated and sorted by the ledger. Each share can be used only once.
    let Allocate (losses: LossParcel array, replacements: ReplacementCapacity array, decimals: int) =
        let available = replacements |> Array.map (fun r -> r.Quantity)
        let sources = Array.init replacements.Length (fun _ -> ResizeArray<LossContribution>())
        let mutable deferred = 0m
        let mutable matched = 0m
        let matches = ResizeArray<struct (int * decimal)>()

        for sourceIndex = 0 to losses.Length - 1 do
            let parcel = losses[sourceIndex]
            let mutable remaining = parcel.Quantity
            matches.Clear()
            let mutable i = 0
            while i < replacements.Length && remaining > 0m do
                if available[i] > 0m && SecurityMatches(parcel.SecurityId, replacements[i].SecurityId) then
                    let quantity = Math.Min(remaining, available[i])
                    available[i] <- available[i] - quantity
                    remaining <- remaining - quantity
                    matches.Add(struct (i, quantity))
                i <- i + 1

            let consumed = parcel.Quantity - remaining
            if consumed <> 0m then
                // Preserve the recorded order of decimal operations. Round once
                // per source, then give its last replacement the exact residual.
                let loss = Math.Min(parcel.Loss, TaxLotRelief.Round(parcel.Loss * (consumed / parcel.Quantity), decimals))
                let mutable allocated = 0m
                for j = 0 to matches.Count - 1 do
                    let struct (index, quantity) = matches[j]
                    let residual = loss - allocated
                    let amount =
                        if j = matches.Count - 1 then residual
                        else Math.Min(residual, TaxLotRelief.Round(loss * (quantity / consumed), decimals))
                    allocated <- allocated + amount
                    // Even a zero amount is evidence that shares were consumed.
                    sources[index].Add { SourceIndex = sourceIndex; Quantity = quantity; Amount = amount }
                deferred <- deferred + loss
                matched <- matched + consumed

        { DisallowedLoss = deferred
          MatchedQuantity = matched
          ByReplacement = sources |> Array.map (fun entries -> entries.ToArray()) }
