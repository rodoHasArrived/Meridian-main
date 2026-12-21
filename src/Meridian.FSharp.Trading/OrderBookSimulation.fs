namespace Meridian.FSharp.Trading

open System
open System.Buffers
open System.Collections.Generic
open Meridian.Contracts.Domain.Enums
open Meridian.Contracts.Domain.Models

/// Shared participation order for bar and book budgets. Placement breaks ties
/// so an unstable sort still preserves submission order for identical signals.
[<Struct; NoComparison; NoEquality>]
type OrderPriority =
    { IsLimit: bool
      IsBuy: bool
      LimitPrice: Nullable<decimal>
      SubmittedAt: DateTimeOffset
      Placement: int }

    static member Compare(left: OrderPriority, right: OrderPriority) =
        let mutable result = left.IsLimit.CompareTo(right.IsLimit)
        if result = 0 then result <- right.IsBuy.CompareTo(left.IsBuy)
        if result = 0 then
            let price = Decimal.Compare(left.LimitPrice.GetValueOrDefault(), right.LimitPrice.GetValueOrDefault())
            result <- if left.IsBuy then -price else price
        if result = 0 then result <- left.SubmittedAt.CompareTo(right.SubmittedAt)
        if result = 0 then result <- left.Placement.CompareTo(right.Placement)
        result

type BookAdmission =
    | InvalidDepth = 0
    | Future = 1
    | Stale = 2
    | OutsideSession = 3
    | OneSided = 4
    | Locked = 5
    | Crossed = 6
    | Admitted = 7

/// Raw displayed quantities before the simulated queue and participation limit.
[<Struct>]
type BookStatistics =
    { BestBid: decimal
      BestAsk: decimal
      MidPrice: decimal
      MicroPrice: decimal
      SpreadBps: decimal
      BidDepth: decimal
      AskDepth: decimal
      TopImbalance: decimal
      DepthImbalance: decimal
      BidVwap: decimal
      AskVwap: decimal }

[<Struct>]
type BookSlice =
    { IsBuy: bool
      Level: int
      QuotedPrice: decimal
      Price: decimal
      Quantity: int64
      Available: int64 }

type SweepStatus =
    | InvalidObservation = 0
    | InsufficientDepth = 1
    | PriceRejected = 2
    | Unrepresentable = 3
    | Partial = 4
    | Complete = 5

/// Positive slippage is adverse on either side. Unfilled all-or-none plans contain no slices.
type BookSweep =
    { Status: SweepStatus
      Slices: BookSlice array
      Filled: int64
      Unfilled: int64
      Vwap: Nullable<decimal>
      SlippageBps: Nullable<decimal> }

[<Struct>]
type private DepthRow =
    { Price: decimal
      Size: decimal
      mutable Remaining: int64 }

module private Depth =
    let prepare (levels: IReadOnlyList<OrderBookLevel>) side maxLevels queue participation =
        // Read each provider entry once. Most feeds already deliver price order.
        let source = Array.zeroCreate<OrderBookLevel> levels.Count
        let sign = if side = OrderBookSide.Bid then -1 else 1
        let mutable sorted = true
        for i = 0 to source.Length - 1 do
            let level = levels[i]
            if isNull level || level.Side <> side || level.Price <= 0m || level.Size < 0m then
                invalidArg (nameof levels) "Invalid order book side, price or quantity."
            if sorted && i > 0 && sign * Decimal.Compare(source[i-1].Price, level.Price) > 0 then
                sorted <- false
            source[i] <- level
        if not sorted then
            Array.sortInPlaceWith (fun (a: OrderBookLevel) b -> sign * Decimal.Compare(a.Price, b.Price)) source
        let mutable rows = Array.zeroCreate<DepthRow> (min maxLevels source.Length)
        let mutable i, used = 0, 0
        while i < source.Length && used < rows.Length do
            let price = source[i].Price
            let mutable size = 0m
            while i < source.Length && source[i].Price = price do
                size <- size + source[i].Size
                i <- i + 1
            if size > 0m then
                // Aggregate venue fragments first so the queue is reserved only once per price.
                let available = FillLiquidity.VisibleQuantity(size, queue)
                rows[used] <- { Price = price; Size = size; Remaining = int64 (decimal available * participation) }
                used <- used + 1
        if used <> rows.Length then Array.Resize(&rows, used)
        rows

    let statistics (bids: DepthRow array) (asks: DepthRow array) =
        let totals (side: DepthRow array) =
            let mutable depth, amount = 0m, 0m
            for level in side do
                depth <- depth + level.Size
                amount <- amount + level.Price * level.Size
            struct (depth, amount / depth)
        let struct (bidDepth, bidVwap) = totals bids
        let struct (askDepth, askVwap) = totals asks
        let bid, ask = bids[0], asks[0]
        let spread = ask.Price - bid.Price
        let mid = bid.Price + spread / 2m
        let topSize = bid.Size + ask.Size
        { BestBid = bid.Price; BestAsk = ask.Price; MidPrice = mid
          MicroPrice = bid.Price + spread * bid.Size / topSize
          SpreadBps = spread / mid * 10000m
          BidDepth = bidDepth; AskDepth = askDepth
          TopImbalance = (bid.Size - ask.Size) / topSize
          DepthImbalance = (bidDepth - askDepth) / (bidDepth + askDepth)
          BidVwap = bidVwap; AskVwap = askVwap }

/// Local to one replay event. Planning is read-only. The account acknowledges
/// individual slices only after accepting them, in deterministic price-time order.
[<Sealed>]
type SnapshotDepth private (snapshot: LOBSnapshot, status, quote: Nullable<BookStatistics>,
                            bids: DepthRow array, asks: DepthRow array) =
    member _.Admission: BookAdmission = status
    member _.Statistics = quote
    member _.Snapshot = snapshot

    static member Prepare(snapshot: LOBSnapshot, eventTime: DateTimeOffset, maximumAge: TimeSpan,
                          queueAhead: decimal, participation: decimal, maxLevels: int) =
        ArgumentNullException.ThrowIfNull snapshot
        if queueAhead < 0m || queueAhead > 1m then invalidArg (nameof queueAhead) "Expected a queue fraction in [0, 1]."
        if participation <= 0m || participation > 1m then invalidArg (nameof participation) "Expected participation in (0, 1]."
        if maxLevels <= 0 then invalidArg (nameof maxLevels) "Expected at least one price level."
        if maximumAge < TimeSpan.Zero then invalidArg (nameof maximumAge) "Maximum age cannot be negative."
        let rejected issue = SnapshotDepth(snapshot, issue, Nullable(), Array.empty, Array.empty)
        if eventTime < snapshot.Timestamp then rejected BookAdmission.Future
        elif eventTime - snapshot.Timestamp > maximumAge then rejected BookAdmission.Stale
        elif snapshot.MarketState <> MarketState.Normal then rejected BookAdmission.OutsideSession
        elif isNull snapshot.Bids || isNull snapshot.Asks then rejected BookAdmission.InvalidDepth
        else
            try
                let bids = Depth.prepare snapshot.Bids OrderBookSide.Bid maxLevels queueAhead participation
                let asks = Depth.prepare snapshot.Asks OrderBookSide.Ask maxLevels queueAhead participation
                if bids.Length = 0 || asks.Length = 0 then rejected BookAdmission.OneSided
                elif bids[0].Price = asks[0].Price then rejected BookAdmission.Locked
                elif bids[0].Price > asks[0].Price then rejected BookAdmission.Crossed
                else
                    let observations = Depth.statistics bids asks
                    SnapshotDepth(snapshot, BookAdmission.Admitted, Nullable observations, bids, asks)
            with
            | :? ArgumentException
            | :? OverflowException -> rejected BookAdmission.InvalidDepth

    member _.CanAttempt(submitted: DateTimeOffset, latency: TimeSpan, allowSameInstant: bool) =
        if latency < TimeSpan.Zero then invalidArg (nameof latency) "Latency cannot be negative."
        status = BookAdmission.Admitted && (allowSameInstant || snapshot.Timestamp > submitted)
        && snapshot.Timestamp - submitted >= latency

    member _.Plan(isBuy: bool, requested: int64, bound: PriceConstraint, tick: decimal, partial: bool) =
        if requested <= 0L then invalidArg (nameof requested) "Expected a positive quantity."
        let noFill reason =
            { Status = reason; Slices = Array.empty; Filled = 0L; Unfilled = requested
              Vwap = Nullable(); SlippageBps = Nullable() }
        if status <> BookAdmission.Admitted then noFill SweepStatus.InvalidObservation
        else
            let levels = if isBuy then asks else bids
            // One slice consumes at least one whole unit at a distinct price.
            // Only the populated prefix is copied into the caller-owned plan.
            let buffer = ArrayPool<BookSlice>.Shared.Rent(int (min requested (int64 levels.Length)))
            try
                try
                    let mutable count = 0
                    let mutable left, cost, i = requested, 0m, 0
                    let mutable reason = SweepStatus.InsufficientDepth
                    while left > 0L && i < levels.Length do
                        let row = levels[i]
                        if row.Remaining > 0L then
                            let decision = FillPricing.Replay(isBuy, bound, row.Price, tick)
                            match decision with
                            | FillPriceDecision.Rejected PricingIssue.Unrepresentable -> reason <- SweepStatus.Unrepresentable
                            | FillPriceDecision.Rejected _ -> reason <- SweepStatus.PriceRejected
                            | FillPriceDecision.Accepted price
                            | FillPriceDecision.Retained(price, _) ->
                                let size = min left row.Remaining
                                cost <- cost + decimal size * price
                                buffer[count] <-
                                    { IsBuy = isBuy; Level = i; Price = price; QuotedPrice = row.Price
                                      Quantity = size; Available = row.Remaining }
                                count <- count + 1
                                left <- left - size
                        i <- i + 1
                    if left = requested || (left > 0L && not partial) then noFill reason
                    else
                        let vwap = cost / decimal (requested - left)
                        let mid = quote.Value.MidPrice
                        let difference = if isBuy then vwap - mid else mid - vwap
                        { Status = if left > 0L then SweepStatus.Partial else SweepStatus.Complete
                          Slices = Array.sub buffer 0 count; Filled = requested - left; Unfilled = left
                          Vwap = Nullable vwap; SlippageBps = Nullable(difference / mid * 10000m) }
                with :? OverflowException -> noFill SweepStatus.Unrepresentable
            finally
                ArrayPool<BookSlice>.Shared.Return(buffer)

    member _.Accept(slice: BookSlice) =
        let levels = if slice.IsBuy then asks else bids
        if slice.Level < 0 || slice.Level >= levels.Length then invalidArg (nameof slice) "Unknown level."
        let row = levels[slice.Level]
        if row.Price <> slice.QuotedPrice || row.Remaining <> slice.Available
           || slice.Quantity <= 0L || slice.Quantity > row.Remaining then
            invalidOp "A stale or invalid fill cannot consume displayed depth."
        levels[slice.Level].Remaining <- row.Remaining - slice.Quantity
