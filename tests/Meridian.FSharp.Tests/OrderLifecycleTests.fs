module Meridian.FSharp.Tests.OrderLifecycleTests

open System
open Meridian.Execution.Sdk
open Meridian.FSharp.Trading
open Xunit

let private retained status =
    OrderState(OrderId = "order", Symbol = "ABC", Side = OrderSide.Sell, Type = OrderType.Market,
               Quantity = 10m, FilledQuantity = 4m, AverageFillPrice = Nullable 100m, Status = status)

let private report kind status quantity price =
    ExecutionReport(OrderId = "order", Symbol = "abc", Side = OrderSide.Sell,
                    ReportType = kind, OrderStatus = status, OrderQuantity = 1000m,
                    FilledQuantity = quantity, FillPrice = price)

let private apply state evidence =
    BrokerOrderRules.Apply(state, evidence, Nullable(), Nullable())

[<Fact>]
let ``A cumulative average is resolved against the latest accepted value before booking`` () =
    let state = retained OrderStatus.PartiallyFilled
    let resolve amount price isLookup =
        let ack = report ExecutionReportType.New OrderStatus.Accepted amount price
        BrokerOrderRules.ResolveIncrementPrice(state, ack, isLookup)
    Assert.Equal(IncrementPrice.Unchanged, resolve 10m (Nullable 130m) false)
    Assert.Equal(IncrementPrice.Unchanged, resolve 4m (Nullable 130m) true)
    Assert.Equal(IncrementPrice.Derived 150m, resolve 10m (Nullable 130m) true)
    Assert.Equal(IncrementPrice.MissingEconomics, resolve 10m (Nullable()) true)
    Assert.Equal(IncrementPrice.ContradictoryEconomics, resolve 10m (Nullable 40m) true)

[<Fact>]
let ``Late acknowledgements cannot erase accepted fills or alter their average`` () =
    for status in [ OrderStatus.PendingNew; OrderStatus.Accepted ] do
        for cumulative in [ 0m; 3m; 4m ] do
            let ack = report ExecutionReportType.New status cumulative (Nullable 300m)
            let actual = apply (retained OrderStatus.PartiallyFilled) ack
            Assert.Equal(BrokerReportChange.Update(OrderStatus.PartiallyFilled, 10m, 4m, Nullable 100m), actual)

[<Fact>]
let ``A terminal order can bind evidence or accept a later execution but cannot reopen`` () =
    for status in [ OrderStatus.Cancelled; OrderStatus.Expired; OrderStatus.Rejected ] do
        let state = retained status
        let partial filled price = report ExecutionReportType.PartialFill OrderStatus.PartiallyFilled filled price
        Assert.Equal(BrokerReportChange.BindAccount, apply state (partial 4m (Nullable 125m)))
        Assert.Equal(BrokerReportChange.BindAccount, apply state (partial 5m (Nullable())))
        Assert.Equal(BrokerReportChange.BindAccount, apply state (partial 5m (Nullable 0m)))
        Assert.Equal(BrokerReportChange.Update(status, 10m, 5m, Nullable 105m),
                     apply state (partial 5m (Nullable 125m)))
        Assert.Equal(BrokerReportChange.Update(OrderStatus.Filled, 10m, 10m, Nullable 115m),
                     apply state (partial 15m (Nullable 125m)))
        let unrelated =
            ExecutionReport(OrderId = "order", Symbol = "XYZ", Side = OrderSide.Sell,
                            ReportType = ExecutionReportType.Fill, OrderStatus = OrderStatus.Filled,
                            FilledQuantity = 10m, FillPrice = Nullable 125m)
        Assert.Equal(BrokerReportChange.Ignore, apply state unrelated)

[<Fact>]
let ``Only local modification authority or a priced pending fill can raise the quantity cap`` () =
    let state = retained OrderStatus.PartiallyFilled
    let modified = report ExecutionReportType.Modified OrderStatus.Accepted 4m (Nullable())
    let change size = BrokerOrderRules.Apply(state, modified, Nullable size, Nullable())
    Assert.Equal(BrokerReportChange.Update(OrderStatus.PartiallyFilled, 10m, 4m, Nullable 100m), apply state modified)
    Assert.Equal(BrokerReportChange.Update(OrderStatus.PartiallyFilled, 4m, 4m, Nullable 100m), change 1m)
    Assert.Equal(BrokerReportChange.Update(OrderStatus.PartiallyFilled, 12m, 4m, Nullable 100m), change 12m)
    let pending price =
        let fill = report ExecutionReportType.Fill OrderStatus.Filled 20m price
        BrokerOrderRules.Apply(state, fill, Nullable 1000m, Nullable 15m)
    Assert.Equal(BrokerReportChange.Update(OrderStatus.Filled, 15m, 15m, Nullable 111m), pending (Nullable 115m))
    Assert.Equal(BrokerReportChange.Update(OrderStatus.Filled, 10m, 10m, Nullable 100m), pending (Nullable()))

[<Fact>]
let ``A resting stop does not spend an immediate attempt but a rejected candidate does`` () =
    for duration in [ FillDuration.ImmediateOrCancel; FillDuration.FillOrKill ] do
        Assert.Equal(AttemptOutcome.Unchanged, SimulatedOrderRules.AfterAttempt(duration, 10L, 0L, false, false))
        Assert.Equal(AttemptOutcome.Cancelled, SimulatedOrderRules.AfterAttempt(duration, 10L, 0L, true, false))
        Assert.Equal(AttemptOutcome.Filled, SimulatedOrderRules.AfterAttempt(duration, 10L, -10L, true, false))
    Assert.Equal(AttemptOutcome.PartiallyFilled,
                 SimulatedOrderRules.AfterAttempt(FillDuration.Resting, 10L, -5L, true, false))
    Assert.Equal(AttemptOutcome.Cancelled,
                 SimulatedOrderRules.AfterAttempt(FillDuration.Resting, 10L, 0L, false, true))

let private generated =
    FsCheck.Config.QuickThrowOnFailure.WithMaxTest(500)
        .WithReplay(Some { Rnd = FsCheck.Rnd(20261221UL); Size = None })

[<Fact>]
let ``Sibling reductions cannot resell units already executed or affect another group`` () =
    let group = Guid("12345678-0000-0000-0000-000000000001")
    let filledId = Guid("12345678-0000-0000-0000-000000000002")
    let siblingId = Guid("12345678-0000-0000-0000-000000000003")
    let property (size: int) (prior: int) (next: int) (shortEntry: bool) =
        let direction = if shortEntry then 1L else -1L
        let quantity = 1L + abs (int64 size)
        let filled = abs (int64 prior) % quantity
        let increment = 1L + abs (int64 next)
        let change id key =
            SimulatedOrderRules.ReconcileSibling(filledId, group, direction * increment, id, key,
                                                 direction * quantity, direction * filled)
        Assert.Equal(SiblingChange.Keep, change filledId (Nullable group))
        Assert.Equal(SiblingChange.Keep, change siblingId (Nullable filledId))
        Assert.Equal(SiblingChange.Keep, change siblingId (Nullable()))
        let outstanding =
            match change siblingId (Nullable group) with
            | SiblingChange.Cancel -> 0L
            | SiblingChange.Resize total ->
                Assert.Equal(direction, int64 (sign total))
                Assert.True(abs total > filled)
                abs total - filled
            | SiblingChange.Keep -> failwith "An execution must consume the sibling's remaining quantity."
        Assert.Equal(max 0L (quantity - filled - increment), outstanding)
        true
    FsCheck.Check.One(generated, property)

[<Fact>]
let ``Reordered broker acknowledgements cannot reduce cumulative fills or grant a resize`` () =
    let property (quantity: int) (executed: int) (cumulative: int) =
        let size = 1m + abs (decimal quantity)
        let watermark = abs (decimal executed) % size
        let requested = abs (decimal cumulative)
        let current =
            OrderState(OrderId = "order", Symbol = "ABC", Side = OrderSide.Sell, Type = OrderType.Limit,
                       Quantity = size, FilledQuantity = watermark, AverageFillPrice = Nullable 50m,
                       Status = OrderStatus.Accepted)
        let evidence = report ExecutionReportType.New OrderStatus.PendingNew requested (Nullable 50m)
        match apply current evidence with
        | BrokerReportChange.Update (status, total, filled, price) ->
            Assert.Equal(size, total)
            Assert.Equal(min size (max watermark requested), filled)
            Assert.Equal((if filled > 0m then OrderStatus.PartiallyFilled else OrderStatus.Accepted), status)
            Assert.Equal(Nullable 50m, price)
        | _ -> failwith "The working order must retain its execution watermark."
        true
    FsCheck.Check.One(generated, property)

[<Fact>]
let ``Booking uses the admitted advance exactly once even on a status-only report`` () =
    let modified = report ExecutionReportType.Modified OrderStatus.Accepted 1200m (Nullable 100m)
    let increment previous accepted = BrokerOrderRules.Increment(modified, previous, Nullable accepted)
    Assert.Equal(FillDelta.NoFill, increment 21m 20m)
    Assert.Equal(FillDelta.NoFill, increment 20m 20m)
    Assert.Equal(FillDelta.Book(20m, 5m, ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled),
                 increment 15m 20m)
    Assert.Equal(FillDelta.Book(1000m, 20m, ExecutionReportType.Fill, OrderStatus.Filled),
                 increment 980m 1000m)
    let late = report ExecutionReportType.PartialFill OrderStatus.Cancelled 10m (Nullable 95m)
    Assert.Equal(FillDelta.Book(10m, 3m, ExecutionReportType.PartialFill, OrderStatus.Cancelled),
                 BrokerOrderRules.Increment(late, 7m, Nullable()))
