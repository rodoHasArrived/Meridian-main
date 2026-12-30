module Meridian.FSharp.Tests.StatementTradeRulesTests

open System
open Xunit
open Meridian.FSharp.Ledger

let private day = DateOnly(2026, 1, 20)

let private trade id units price fees : TradeObservation =
    { Id = id
      ProviderId = null
      OrderId = null
      Instrument = "ABC"
      Currency = "USD"
      Date = day
      SignedQuantity = units
      Price = price
      Fees = Nullable fees }

[<Fact>]
let ``Net and gross trade amounts include charges once and conserve proceeds`` () =
    for quantity in [1m; 1.25m; 100m; 1000m] do
        for fee in [0m; 0.01m; 0.50m; 3m] do
            for units in [quantity; -quantity] do
                let gross = -units * 100m
                for amount in [gross; gross - fee] do
                    let cash = StatementTradeRules.consideration units 100m amount (-fee)
                    Assert.True(cash.HasValue)
                    Assert.Equal(abs (gross - fee), cash.Value.Net)
                    Assert.Equal(fee, cash.Value.Fees)
    Assert.Equal(0.01m, StatementTradeRules.brokerGross 0.00001m 1000m)
    Assert.Equal(1.0000000001m, StatementTradeRules.brokerGross -0.001m 1000.00000005m)
    Assert.False((StatementTradeRules.consideration 1m 10m 10m 0m).HasValue)
    Assert.False((StatementTradeRules.consideration Decimal.MaxValue 10m -1m 0m).HasValue)
    Assert.False((StatementTradeRules.consideration -1m 1m 1m 2m).HasValue)

[<Fact>]
let ``Reported losses and zero gains require equality to the relieved basis`` () =
    Assert.Equal(-21m, (StatementTradeRules.gain 219m 240m (Nullable -21m)).Value)
    Assert.Equal(0m, (StatementTradeRules.gain 219m 219m (Nullable 0m)).Value)
    Assert.False((StatementTradeRules.gain 219m 240m (Nullable 0m)).HasValue)
    Assert.False((StatementTradeRules.gain 219m 0m (Nullable())).HasValue)

[<Fact>]
let ``Split matches are order independent and sum charges once`` () =
    let sale = trade "sale" -5m 116m 2m
    let a, b = trade "a" -2m 110m 0.75m, trade "b" -3m 120m 1.25m
    for legs in [ [| a; b |]; [| b; a |] ] do
        let decision = (StatementTradeRules.matchOrders [| sale |] legs)[0]
        Assert.False(decision.Disputed)
        Assert.Equal<int>([| 0; 1 |], Array.sort decision.Receipts)
        Assert.Equal(0m, decision.FeeDifference.Value)
        let changed = (StatementTradeRules.matchOrders [| { sale with Fees = Nullable 3m } |] legs)[0]
        Assert.Equal(1m, changed.FeeDifference.Value)

[<Fact>]
let ``Ties and repeated identifiers do not consume a fill`` () =
    let a = trade "a" 2m 10m 0m
    let b = { a with Id = "b" }
    let receipt = { a with Id = "fill" }
    for rows in [ [| a; b |]; [| b; a |]; [| a; a |] ] do
        for decision in StatementTradeRules.matchOrders rows [| receipt |] do
            Assert.True(decision.Disputed)
            Assert.Empty(decision.Receipts)
    let tied = (StatementTradeRules.matchOrders [| a |] [| receipt; { receipt with Id = "fill2" } |])[0]
    Assert.True(tied.Disputed)
    Assert.Empty(tied.Receipts)

[<Fact>]
let ``A provider identity cannot overwrite a conflicting security side price order date or currency`` () =
    let row = { trade "statement" 2m 10m 0m with ProviderId = "a"; OrderId = "order" }
    let fill = { row with Id = "fill" }
    for wrong in [ { fill with Instrument = "XYZ" }; { fill with SignedQuantity = -2m }; { fill with Price = 9m }
                   { fill with OrderId = "other" }; { fill with Date = day.AddDays(1) }; { fill with Currency = "EUR" } ] do
        let decision = (StatementTradeRules.matchOrders [| row |] [| wrong |])[0]
        Assert.True(decision.Disputed)
        Assert.Empty(decision.Receipts)

[<Fact>]
let ``Only consistent signed long trade evidence is eligible`` () =
    let supported units codes = StatementTradeRules.supported units day (Nullable(day.AddDays(1))) (Nullable()) codes
    Assert.True(supported 1m [| "trade"; "Buy"; null |])
    Assert.True(supported -1m [| "trade"; "Sell"; "TradeFill" |])
    for label in [ "SELL"; "SELL_SHORT"; "transfer"; "credit"; "BuyToCover"; "expiry"; "split" ] do
        Assert.False(supported 1m [| "trade"; label |])
    Assert.False(StatementTradeRules.supported -1m day (Nullable(day.AddDays(-1))) (Nullable()) [| "trade" |])
    Assert.False(StatementTradeRules.supported 1m day (Nullable()) (Nullable 0m) [| "trade" |])
    Assert.True(StatementTradeRules.commissionDate day (Nullable(day.AddDays(1))) (day.AddDays(1)))
    Assert.False(StatementTradeRules.commissionDate day (Nullable()) (day.AddDays(1)))

[<Fact>]
let ``A whole order summary can have its own reference but cannot take a different or incomplete order`` () =
    let item id reference quantity = { trade id quantity 10m 0m with ProviderId = reference; OrderId = "parent" }
    let a, b = item "a" "execution-a" 2m, item "b" "execution-b" 3m
    let total = item "order" "summary" 5m
    let evaluate row legs = (StatementTradeRules.matchOrders [| row |] legs)[0]
    for fills in [ [| a; b |]; [| b; a |] ] do
        Assert.Equal<int>([| 0; 1 |], Array.sort (evaluate total fills).Receipts)
        Assert.Empty((evaluate { total with OrderId = null } fills).Receipts)
        Assert.Empty((evaluate { total with ProviderId = b.ProviderId } fills).Receipts)
    Assert.Empty((evaluate total [| a; { b with OrderId = "other" } |]).Receipts)
    Assert.Empty((evaluate total [| a; b; item "c" "execution-c" 7m |]).Receipts)
    Assert.Empty((evaluate total [| a; { b with ProviderId = a.ProviderId } |]).Receipts)

[<Fact>]
let ``Only complete and uniquely identified execution components can confirm net statement cash`` () =
    let observation reference amount kind : ReturnCashObservation =
        { TransactionId = reference; Date = day; Amount = amount; Currency = "USD"; Category = kind; Statement = false }
    let proof =
        { Net = { observation "order" 577m "Sale" with Statement = true }; Symbol = "XYZ"
          Parts = [| { Reference = "first"; Cash = 220m; Charge = false }
                     { Reference = "second"; Cash = 360m; Charge = false }
                     { Reference = "fee"; Cash = -3m; Charge = true } |] }
    let entry id amount kind : BrokerTradeCash = { Observation = observation id amount kind; Symbol = "XYZ" }
    let a, b, c = entry "first" 220m "Trade", entry "second" 360m "Trade", entry "fee" -3m "Fee"
    let covered = [| { First = day; Last = day } |]
    let check rows = TradeConfirmations.classify [| proof |] [| "order" |] covered rows
    for rows in [ [| a; b; c |]; [| b; c; a |]; [| c; b; a |] ] do
        Assert.True(check rows |> Array.forall ((=) CashTreatment.ConfirmingCopy))
    for rows in [ [| a; b |]; [| a; c |]; [| a; b; c; c |]; [| a; b; { c with Symbol = "OTHER" } |]
                  [| a; b; entry "fee" -3m "Withdrawal" |]; [| a; b; entry "other" -3m "Fee" |]
                  [| a; b; c; entry "order" 577m "Trade" |] ] do
        Assert.Contains(CashTreatment.ConflictingIdentity, check rows)
        Assert.DoesNotContain(CashTreatment.ConfirmingCopy, check rows)
    let neither = TradeConfirmations.classify [| proof; proof |] [| "order" |] covered [| a; b; c |]
    Assert.True(neither |> Array.forall ((=) CashTreatment.ConflictingIdentity))
    let unrelated = check [| entry "other" 580m "Trade"; entry "unknown" -3m "Fee" |]
    Assert.True(unrelated |> Array.forall ((=) CashTreatment.Include))

[<Fact>]
let ``Unkeyed fees require an identified principal and complete coverage of a unique symbol and date`` () =
    let net : ReturnCashObservation =
        { TransactionId = "principal"; Date = day; Amount = -326m; Currency = "USD"; Category = "Purchase"; Statement = true }
    let proof =
        { Net = net; Symbol = "ABC"
          Parts = [| { Reference = "principal"; Cash = -325m; Charge = false }
                     { Reference = null; Cash = -1m; Charge = true } |] }
    let principal = { Observation = { net with Category = "Trade"; Statement = false; Amount = -325m }; Symbol = "ABC" }
    let fee id = { Observation = { net with TransactionId = id; Category = "Fee"; Amount = -1m; Statement = false }; Symbol = "ABC" }
    let covered = [| { First = day; Last = day } |]
    let check windows ids entries = TradeConfirmations.classify [| proof |] ids windows entries
    let ids = [| net.TransactionId |]
    let charged = [| principal; fee "cost" |]
    Assert.True(check covered ids charged |> Array.forall ((=) CashTreatment.ConfirmingCopy))
    for result in [ check [||] ids charged; check covered ids [| principal; fee "a"; fee "b" |]
                    check covered [| net.TransactionId; "cost" |] charged; check covered ids [| principal; { fee "cost" with Symbol = null } |] ] do
        Assert.Contains(CashTreatment.ConflictingIdentity, result)
        Assert.DoesNotContain(CashTreatment.ConfirmingCopy, result)
