namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// Net cash magnitude, including the stated purchase costs or net of selling costs.
[<Struct>]
type StatementConsideration =
    { Net: decimal
      Fees: decimal }

/// Both arrays for a reading are scoped to a single book, account and currency.
/// A broker activity ID and an internal execution ID have different authority.
[<Struct>]
type TradeObservation =
    { Id: string
      ProviderId: string
      OrderId: string
      Instrument: string
      Currency: string
      Date: DateOnly
      SignedQuantity: decimal
      Price: decimal
      Fees: Nullable<decimal> }

/// Refer to the original input arrays. A disputed fill cannot be proposed as a new posting.
[<Struct>]
type StatementFillDecision =
    { Receipts: int array
      Disputed: bool
      FeeDifference: Nullable<decimal> }

[<RequireQualifiedAccess>]
module StatementTradeRules =
    /// Per-fill scale of the broker lot book. Round each principal before combining executions.
    [<CompiledName("BrokerGross")>]
    let brokerGross (quantity: decimal) (price: decimal) =
        Decimal.Round(abs quantity * price, 10, MidpointRounding.AwayFromZero)

    /// Preserve Meridian's statement convention. A custodian can report gross or net
    /// cash, fees in either sign, and an average price rounded to four decimal places.
    /// Always preserve the stated cash, never plug a residual into trading income.
    [<CompiledName("Consideration")>]
    let consideration (quantity: decimal) (price: decimal) (cash: decimal) (fees: decimal) =
        try
            if quantity = 0m || price <= 0m || cash = 0m || Math.Sign(quantity) = Math.Sign(cash) then Nullable()
            else
                let value, fee, units = abs cash, abs fees, abs quantity
                let gross = units * price
                let charged = if quantity > 0m then fee else -fee
                let netError, grossError = abs (value - (gross + charged)), abs (value - gross)
                let net = if netError <= grossError then value else value + charged
                if min netError grossError > max 0.01m (units * 0.00005m) || net <= 0m then Nullable()
                else Nullable({ Net = net; Fees = fee })
        with :? OverflowException -> Nullable()

    /// Sale proceeds are net. Acquisitions include fees in the relieved carrying basis.
    [<CompiledName("Gain")>]
    let gain (net: decimal) (basis: decimal) (reported: Nullable<decimal>) =
        if net <= 0m || basis <= 0m then Nullable()
        else
            let actual = TradeAccounting.RealizedPnl(false, net, basis)
            if reported.HasValue && reported.Value <> actual then Nullable()
            else Nullable actual

    /// Do not turn a short sale, transfer or corporate action into a cash trade.
    /// A generic trade code is common in retained exports. Explicit sides must agree.
    [<CompiledName("Supported")>]
    let supported (quantity: decimal) (date: DateOnly) (settlement: Nullable<DateOnly>)
                  (reported: Nullable<decimal>) (codes: string array) =
        let compatible (name: string) =
            match (if isNull name then "" else name.Trim().Replace("_", "").Replace("-", "").ToUpperInvariant()) with
            | "" | "TRANSACTION" | "TRADE" | "TRADES" | "TRADEFILL" | "FILL" -> true
            | "BUY" | "PURCHASE" | "INVBUY" | "BUYSTOCK" | "BUYMF" | "BOT" -> quantity > 0m
            | "SELL" | "SALE" | "INVSELL" | "SELLSTOCK" | "SELLMF" | "SLD" -> quantity < 0m
            | _ -> false
        quantity <> 0m && date <> DateOnly.MinValue
        && (not settlement.HasValue || settlement.Value >= date)
        && (quantity < 0m || not reported.HasValue) && Array.forall compatible codes

    /// Both trade and settlement days are possible commission dates.
    [<CompiledName("CommissionDate")>]
    let commissionDate (tradeDate: DateOnly) (settlement: Nullable<DateOnly>) (chargeDate: DateOnly) =
        tradeDate = chargeDate || (settlement.HasValue && settlement.Value = chargeDate)

    let private same (a: string) (b: string) =
        String.IsNullOrWhiteSpace a || String.IsNullOrWhiteSpace b
        || String.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)

    // Some custodians give the order summary and each individual execution
    // different activity IDs. Accept that shape only for one explicit parent
    // and its entire set of independently identified children.
    let private summaries (trades: TradeObservation array) (fills: TradeObservation array) =
        let key (v: string) = if isNull v then "" else v.Trim().ToUpperInvariant()
        let byOrder rows = rows |> Array.groupBy (fun (r: TradeObservation) -> key r.OrderId) |> dict
        let counts rows =
            rows |> Array.countBy (fun (r: TradeObservation) -> key r.ProviderId) |> dict
        let children, identifiers = byOrder fills, counts (Array.append trades fills)
        let unique (r: TradeObservation) =
            let id = key r.ProviderId
            id <> "" && identifiers[id] = 1
        let result = Dictionary<string, int>(StringComparer.Ordinal)
        for KeyValue(order, parents) in byOrder trades do
            match parents, children.TryGetValue(order) with
            | [| parent |], (true, legs)
                when order <> "" && legs.Length >= 2 && legs.Length <= 8
                     && unique parent && Array.forall unique legs ->
                result[parent.Id] <- legs.Length
            | _ -> ()
        result

    // Compare principal first. A charge on a split must be checked once, over all
    // receipts, and can never cause the broker transaction to be posted again.
    let private row (sharedOrders: HashSet<string>) (activity: TradeObservation) : StatementTransactionRow =
        let instrument =
            if String.IsNullOrWhiteSpace activity.OrderId || not (sharedOrders.Contains(activity.OrderId.Trim())) then
                activity.Instrument
            else activity.Instrument + "\u001f" + activity.OrderId.Trim()
        { Id = activity.Id; Evidence = activity.Id; Account = "scoped"
          ExternalId = activity.ProviderId; SecurityId = instrument; Currency = activity.Currency
          TradeDate = activity.Date; SettlementDate = activity.Date
          TransactionType = if activity.SignedQuantity < 0m then "Sell" else "Buy"
          Quantity = abs activity.SignedQuantity; NetAmount = -activity.SignedQuantity * activity.Price
          Price = Nullable activity.Price }

    /// Shared identifiers never override side, security, date or money. Bounded
    /// split matching rejects competing subsets and consumes each receipt once.
    [<CompiledName("Match")>]
    let matchOrders (trades: TradeObservation array) (fills: TradeObservation array) =
        let unknown = { Receipts = [||]; Disputed = false; FeeDifference = Nullable() }
        let conflict = { unknown with Disputed = true }
        let result = Array.create trades.Length unknown
        try
            let ids = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let orders (items: TradeObservation array) =
                items |> Array.choose (fun item ->
                    if String.IsNullOrWhiteSpace item.OrderId then None else Some(item.OrderId.Trim()))
            let shared = HashSet<string>(orders trades, StringComparer.OrdinalIgnoreCase)
            shared.IntersectWith(orders fills)
            let parents = summaries trades fills
            let convert isStatement (rows: TradeObservation array) =
                ids.Clear()
                rows |> Array.map (fun item ->
                    if String.IsNullOrWhiteSpace item.Id || not (ids.Add(item.Id.Trim())) then
                        invalidArg "rows" "Each trade or fill needs a unique evidence key."
                    if isStatement && parents.ContainsKey(item.Id) then row shared { item with ProviderId = null }
                    else row shared item)
            let decisions =
                StatementMatching.Transactions(
                    convert true trades, convert false fills, Nullable(), Nullable(),
                    { Quantity = 0m; NetAmount = 0m; CandidateDays = 0 }, null, 8, 16)
            for decision in decisions.Decisions do
                let indexes = decision.Internals
                let legs = indexes |> Array.map (fun i -> fills[i])
                match decision.Statements with
                | [| i |] when indexes.Length > 0 && decision.Stage = StatementMatchStage.Exact
                               && decision.Difference = TransactionDifference.None ->
                    let trade = trades[i]
                    let summary = parents.TryGetValue(trade.Id) = (true, legs.Length)
                    let agrees (fill: TradeObservation) =
                        (same trade.ProviderId fill.ProviderId || summary && not (String.IsNullOrWhiteSpace fill.OrderId))
                        && same trade.OrderId fill.OrderId
                        && Math.Sign(trade.SignedQuantity) = Math.Sign(fill.SignedQuantity)
                        && trade.Date = fill.Date && fill.Price > 0m && not (String.IsNullOrWhiteSpace fill.Instrument)
                    if Array.forall agrees legs && trade.SignedQuantity <> 0m
                       && not (String.IsNullOrWhiteSpace trade.Instrument) && trade.Date <> DateOnly.MinValue
                       && not (String.IsNullOrWhiteSpace trade.Currency)
                       && Array.sumBy (fun leg -> leg.SignedQuantity) legs = trade.SignedQuantity
                       && Array.sumBy (fun leg -> leg.Price * leg.SignedQuantity) legs = trade.Price * trade.SignedQuantity then
                        let delta =
                            if trade.Fees.HasValue && (legs |> Array.forall (fun leg -> leg.Fees.HasValue)) then
                                Nullable(trade.Fees.Value - (legs |> Array.sumBy (fun leg -> leg.Fees.Value)))
                            else Nullable()
                        result[i] <- { Receipts = indexes; Disputed = false; FeeDifference = delta }
                    else result[i] <- conflict
                | _ ->
                    for i in decision.Statements do result[i] <- conflict
            result
        with
        | :? ArgumentException
        | :? OverflowException -> Array.create trades.Length conflict
