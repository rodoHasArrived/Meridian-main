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
