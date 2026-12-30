namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// A signed principal or charge read from an independently verified journal.
[<Struct>]
type TradeCashPart =
    { Reference: string
      Cash: decimal
      Charge: bool }

[<Struct>]
type TradeCashProof =
    { Net: ReturnCashObservation
      Symbol: string
      Parts: TradeCashPart array }

[<Struct>]
type BrokerTradeCash =
    { Observation: ReturnCashObservation
      Symbol: string }

/// A single net statement entry can be confirmed by a gross fill and separate
/// commissions, or by a unique set of booked fills. Never drop a fee based on
/// proximity alone. Do not infer identity for anything classified as capital.
[<RequireQualifiedAccess>]
module TradeConfirmations =
    [<CompiledName("Classify")>]
    let classify (proofs: TradeCashProof array) (retained: string array)
                 (covered: ReturnWindow array) (rows: BrokerTradeCash array) =
        let result = Array.create rows.Length CashTreatment.Include
        let owners = HashSet<string>(retained, StringComparer.Ordinal)
        let byId = Dictionary<string, ResizeArray<int>>(StringComparer.Ordinal)
        let byFee = Dictionary<struct (DateOnly * string * decimal), ResizeArray<int>>()
        let add (index: Dictionary<'a, ResizeArray<int>>) key i =
            match index.TryGetValue key with
            | true, values -> values.Add i
            | _ -> index.Add(key, ResizeArray([| i |]))
        for i = 0 to rows.Length - 1 do
            let r = rows[i].Observation
            if not (String.IsNullOrWhiteSpace r.TransactionId) then
                add byId r.TransactionId i
                if r.Category = "Fee" && r.Amount < 0m then
                    add byFee (struct (r.Date, r.Currency, r.Amount)) i

        let withId id =
            if String.IsNullOrWhiteSpace id then [||]
            else
                match byId.TryGetValue id with
                | true, items -> items.ToArray()
                | _ -> [||]
        let flag i = result[i] <- CashTreatment.ConflictingIdentity
        let confirm i =
            if result[i] = CashTreatment.Include then result[i] <- CashTreatment.ConfirmingCopy
            else flag i
        for proof in proofs do
            let net = proof.Net
            let sameSymbol i =
                not (String.IsNullOrWhiteSpace proof.Symbol || String.IsNullOrWhiteSpace rows[i].Symbol)
                && String.Equals(proof.Symbol.Trim(), rows[i].Symbol.Trim(), StringComparison.OrdinalIgnoreCase)
            let agrees isFee amount i =
                let r = rows[i].Observation
                r.Date = net.Date && r.Currency = net.Currency && r.Amount = amount
                && (String.IsNullOrWhiteSpace rows[i].Symbol || String.IsNullOrWhiteSpace proof.Symbol || sameSymbol i)
                && (if isFee then r.Category = "Fee" else r.Category = "Trade" || r.Category = net.Category)
            let own = withId net.TransactionId
            let principal, charges = proof.Parts |> Array.partition (fun part -> not part.Charge)
            let related =
                proof.Parts
                |> Array.collect (fun part -> withId part.Reference)
                |> Array.filter (fun i -> rows[i].Observation.TransactionId <> net.TransactionId)
            let dispute () =
                Array.iter flag own
                Array.iter flag related
            if own.Length > 0 && Array.forall (agrees false net.Amount) own then
                // A net confirmation still goes through normal identity and date checks.
                if related.Length > 0 then dispute ()
            elif own.Length > 0 || related.Length > 0 then
                let fullDay = covered |> Array.exists (fun w -> w.First <= net.Date && net.Date <= w.Last)
                let pick (part: TradeCashPart) =
                    let candidates =
                        if not (String.IsNullOrWhiteSpace part.Reference) then withId part.Reference
                        elif part.Charge && fullDay then
                            // A broker commission without its own reference must be the
                            // unique same-symbol debit attached to an identified principal.
                            match byFee.TryGetValue(struct (net.Date, net.Currency, part.Cash)) with
                            | true, items -> items |> Seq.filter sameSymbol |> Seq.toArray
                            | _ -> [||]
                        else [||]
                    match candidates with
                    | [| i |] when agrees part.Charge part.Cash i &&
                                   (not (owners.Contains rows[i].Observation.TransactionId) ||
                                    (not part.Charge && rows[i].Observation.TransactionId = net.TransactionId)) -> Some i
                    | _ -> None
                let gross = principal |> Array.sumBy (fun p -> p.Cash)
                let parts =
                    if own.Length = 1 && agrees false gross own[0] then
                        Array.append [| { Reference = net.TransactionId; Cash = gross; Charge = false } |] charges
                    else proof.Parts
                let consumed = Array.choose pick parts
                if principal.Length = 0 || charges |> Array.exists (fun p -> p.Cash >= 0m)
                   || gross + Array.sumBy (fun p -> p.Cash) charges <> net.Amount
                   || consumed.Length <> parts.Length || (Array.distinct consumed).Length <> consumed.Length
                   || Array.append own related |> Array.exists (fun i -> not (Array.contains i consumed)) then
                    dispute ()
                else
                    Array.iter confirm consumed
        result
