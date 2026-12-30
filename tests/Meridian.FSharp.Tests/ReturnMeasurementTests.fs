module Meridian.FSharp.Tests.ReturnMeasurementTests

open System
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Ledger

// Golden worked examples for the W10-PERF-001 return kernels. Expected values were computed
// independently (exact decimal arithmetic for time-weighted and Modified Dietz, bisection on the
// NPV for money-weighted), not by running this implementation.

let private d (y: int) (m: int) (day: int) = DateOnly(y, m, day)

let private point date value =
    { AsOf = date; Value = value; Currency = "USD"; Basis = ReturnInputBasis.Posted }

let private flow date amount =
    { Date = date; Amount = amount; Currency = "USD"; Basis = ReturnInputBasis.Posted }

let private valueOf (figure: ReturnFigure) =
    figure.Value.HasValue |> should equal true
    figure.Value.Value

// Q3 scenario: 1,000,000 on 1 Jul; a 200,000 subscription on 15 Aug lifts the value to
// 1,230,000; 1,242,300 at 30 Sep. Performance is +3% then +1%; the subscription is not return.
let private q3Points =
    [ point (d 2026 7 1) 1_000_000m
      point (d 2026 8 15) 1_230_000m
      point (d 2026 9 30) 1_242_300m ]

let private q3Flows = [ flow (d 2026 8 15) 200_000m ]

[<Fact>]
let ``Time-weighted return breaks at the external flow and excludes it from performance`` () =
    // 1,030,000 / 1,000,000 × 1,242,300 / 1,230,000 − 1 = 1.03 × 1.01 − 1 = 0.0403
    let result = ReturnMeasurement.timeWeighted "USD" q3Points q3Flows
    result.Convention |> should equal ReturnConvention.TimeWeighted
    result.Status |> should equal ReturnFigureStatus.Reported
    valueOf result |> should equal 0.0403000000m
    result.SubPeriodCount |> should equal 2
    result.Reasons |> should be Empty
    result.PeriodStart |> should equal (d 2026 7 1)
    result.PeriodEnd |> should equal (d 2026 9 30)
    result.Currency |> should equal "USD"

[<Fact>]
let ``Time-weighted return handles a withdrawal at a valuation boundary`` () =
    // (420,000 + 100,000) / 500,000 × 441,000 / 420,000 − 1 = 1.04 × 1.05 − 1 = 0.092
    let points = [ point (d 2026 1 1) 500_000m; point (d 2026 3 31) 420_000m; point (d 2026 6 30) 441_000m ]
    let result = ReturnMeasurement.timeWeighted "USD" points [ flow (d 2026 3 31) -100_000m ]
    valueOf result |> should equal 0.0920000000m
    result.Status |> should equal ReturnFigureStatus.Reported

[<Fact>]
let ``Missing valuation at a flow date is labeled as a Modified Dietz approximation`` () =
    // 91-day period, flow weight 46/91: 42,300 / (1,000,000 + 200,000 × 46/91) = 0.0384161677
    let points = [ point (d 2026 7 1) 1_000_000m; point (d 2026 9 30) 1_242_300m ]
    let result = ReturnMeasurement.timeWeighted "USD" points q3Flows
    result.Convention |> should equal ReturnConvention.LinkedModifiedDietz
    result.Status |> should equal ReturnFigureStatus.Reported
    valueOf result |> should equal 0.0384161677m
    result.Reasons |> Array.exists (fun r -> r.Contains "Approximation" && r.Contains "2026-08-15") |> should equal true

[<Fact>]
let ``Single-period Modified Dietz matches the hand-computed figure`` () =
    let result = ReturnMeasurement.modifiedDietzReturn "USD" q3Points q3Flows
    result.Convention |> should equal ReturnConvention.ModifiedDietz
    valueOf result |> should equal 0.0384161677m

[<Fact>]
let ``A flow dated on the opening valuation is already in the opening value and is ignored`` () =
    let points = [ point (d 2026 7 1) 1_000_000m; point (d 2026 9 30) 1_010_000m ]
    let result = ReturnMeasurement.timeWeighted "USD" points [ flow (d 2026 7 1) 1_000_000m ]
    valueOf result |> should equal 0.0100000000m
    result.Convention |> should equal ReturnConvention.TimeWeighted

[<Fact>]
let ``Unposted activity makes the figure pro-forma rather than reported`` () =
    let flows = [ { flow (d 2026 8 15) 200_000m with Basis = ReturnInputBasis.ProForma } ]
    let result = ReturnMeasurement.timeWeighted "USD" q3Points flows
    result.Status |> should equal ReturnFigureStatus.ProForma
    valueOf result |> should equal 0.0403000000m
    result.Reasons |> Array.exists (fun r -> r.Contains "Pro-forma") |> should equal true

[<Fact>]
let ``Fewer than two valuation points is review-required with no number`` () =
    let result = ReturnMeasurement.timeWeighted "USD" [ point (d 2026 7 1) 1_000_000m ] []
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.Value.HasValue |> should equal false

[<Fact>]
let ``A non-positive opening value is review-required rather than infinite`` () =
    let points = [ point (d 2026 7 1) 0m; point (d 2026 9 30) 100m ]
    let result = ReturnMeasurement.timeWeighted "USD" points []
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.Value.HasValue |> should equal false

[<Fact>]
let ``Inputs in another currency are never summed and block the figure`` () =
    let flows = [ { flow (d 2026 8 15) 200_000m with Currency = "EUR" } ]
    let result = ReturnMeasurement.timeWeighted "USD" q3Points flows
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.Value.HasValue |> should equal false
    result.Reasons |> Array.exists (fun r -> r.Contains "EUR" && r.Contains "2026-08-15") |> should equal true

[<Fact>]
let ``Translation at the flow's as-of rate admits the figure; a missing rate still blocks`` () =
    let eurFlow = [ { flow (d 2026 8 15) 160_000m with Currency = "EUR" } ]
    let rate = Func<string, DateOnly, Nullable<decimal>>(fun ccy date ->
        if ccy = "EUR" && date = d 2026 8 15 then Nullable 1.25m else Nullable())

    let translated = ReturnMeasurement.translateFlows "USD" rate eurFlow
    translated[0].Amount |> should equal 200_000m
    translated[0].Currency |> should equal "USD"
    valueOf (ReturnMeasurement.timeWeighted "USD" q3Points translated) |> should equal 0.0403000000m

    let noRate = Func<string, DateOnly, Nullable<decimal>>(fun _ _ -> Nullable())
    let untranslated = ReturnMeasurement.translateFlows "USD" noRate eurFlow
    (ReturnMeasurement.timeWeighted "USD" q3Points untranslated).Status
    |> should equal ReturnFigureStatus.ReviewRequired

[<Fact>]
let ``Money-weighted return of a one-year 10 percent gain`` () =
    let points = [ point (d 2025 1 1) 1_000m; point (d 2026 1 1) 1_100m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points []
    result.Convention |> should equal ReturnConvention.MoneyWeighted
    result.Status |> should equal ReturnFigureStatus.Reported
    float result.AnnualizedValue.Value |> should (equalWithin 1e-9) 0.10
    float result.Value.Value |> should (equalWithin 1e-9) 0.10

[<Fact>]
let ``Money-weighted return honors the timing of a mid-year contribution`` () =
    // -1,000,000 on 1 Jan, -500,000 on 1 Jul, +1,600,000 on 31 Dec (Actual/365):
    // annualized 0.0804503618; over the 364-day period 0.0802213366.
    let points = [ point (d 2026 1 1) 1_000_000m; point (d 2026 12 31) 1_600_000m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points [ flow (d 2026 7 1) 500_000m ]
    result.Status |> should equal ReturnFigureStatus.Reported
    float result.AnnualizedValue.Value |> should (equalWithin 1e-9) 0.0804503618
    float result.Value.Value |> should (equalWithin 1e-9) 0.0802213366
    result.Reasons |> should be Empty

[<Fact>]
let ``A series admitting two rates is review-required and both candidates are returned`` () =
    // Investor side: -100, +230, -132 at yearly intervals — NPV roots at exactly 10% and 20%.
    let points = [ point (d 2025 1 1) 100m; point (d 2027 1 1) 0m ]
    let flows = [ flow (d 2026 1 1) -230m; flow (d 2027 1 1) 132m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points flows
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.Value.HasValue |> should equal false
    result.CandidateRates |> should haveLength 2
    float result.CandidateRates[0] |> should (equalWithin 1e-8) 0.10
    float result.CandidateRates[1] |> should (equalWithin 1e-8) 0.20

[<Fact>]
let ``A series with no rate is review-required as non-convergent`` () =
    // Paid in 100, nothing ever returned: no rate above -99% zeroes the NPV.
    let points = [ point (d 2025 1 1) 100m; point (d 2026 1 1) 0m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points []
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.Value.HasValue |> should equal false
    result.Reasons |> Array.exists (fun r -> r.Contains "did not converge") |> should equal true

[<Fact>]
let ``Two crossings inside one old grid cell and a third farther away all block reporting`` () =
    // Multiply NPV by (1+r)^3: -1,000,000 (r-.1002)(r-.1005)(r-.2).
    let points = [ point (d 2025 1 1) 1000000m; point (d 2028 1 1) 1452924.12m ]
    let flows = [ flow (d 2026 1 1) -3400700m; flow (d 2027 1 1) 3851610.10m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points flows
    result.Status |> should equal ReturnFigureStatus.ReviewRequired
    result.XirrStatus |> should equal XirrStatus.MultipleRoots
    result.Value.HasValue |> should equal false
    result.AnnualizedValue.HasValue |> should equal false
    result.CandidateRates |> should haveLength 3
    Array.iter2 (fun (actual: decimal) expected -> float actual |> should (equalWithin 1e-9) expected)
        result.CandidateRates [| 0.1002; 0.1005; 0.20 |]

[<Fact>]
let ``A touching root cannot be mistaken for a unique crossing`` () =
    let points = [ point (d 2025 1 1) 100m; point (d 2027 1 1) 0m ]
    let flows = [ flow (d 2026 1 1) -220m; flow (d 2027 1 1) 121m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points flows
    result.XirrStatus |> should equal XirrStatus.Unresolved
    result.AnnualizedValue.HasValue |> should equal false
    result.Value.HasValue |> should equal false

[<Fact>]
let ``Same-day payments net before sign variation and zero series has no unique root`` () =
    let points = [ point (d 2025 1 1) 100m; point (d 2026 1 1) 110m ]
    let flows = [ flow (d 2025 6 1) -200m; flow (d 2025 6 1) 200m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points flows
    result.XirrStatus |> should equal XirrStatus.Unique
    result.AnnualizedValue.Value |> should equal 0.1m
    let empty = ReturnMeasurement.moneyWeighted "USD" (points |> List.map (fun p -> { p with Value = 0m })) flows
    empty.XirrStatus |> should equal XirrStatus.Unresolved
    empty.Value.HasValue |> should equal false

[<Fact>]
let ``A root on the reporting boundary does not hide the second rate`` () =
    let points = [ point (d 2025 1 1) 100m; point (d 2027 1 1) 0m ]
    let result = ReturnMeasurement.moneyWeighted "USD" points [ flow (d 2026 1 1) -111m; flow (d 2027 1 1) 1.10m ]
    result.XirrStatus |> should equal XirrStatus.MultipleRoots
    result.CandidateRates |> Array.toList |> should equal [ -0.99m; 0.10m ]

[<Fact>]
let ``A ten year doubling rounds the period independently of the annual figure`` () =
    let start = d 2025 1 1
    let result = ReturnMeasurement.moneyWeighted "USD" [ point start 100m; point (start.AddDays 3650) 200m ] []
    result.Value.Value |> should equal 1m

[<Fact>]
let ``Coverage union agrees with a calendar day oracle for overlapping partial statements`` () =
    let start = DateOnly(2024, 2, 25)
    let finish = start.AddDays(10)
    let windows =
        [| for i = -2 to 12 do
               for j = i to 12 do
                   yield { First = start.AddDays(i); Last = start.AddDays(j) } |]
    for a in windows do
        for b in windows do
            let covered day interval = interval.First <= day && day <= interval.Last
            let expected =
                [| for i = 1 to 10 do
                       let day = start.AddDays(i)
                       if not (covered day a || covered day b) then yield day |]
            let missing =
                StatementReturns.gaps start finish [| b; a; a |]
                |> Array.collect (fun gap ->
                    [| for day = gap.First.DayNumber to gap.Last.DayNumber do yield DateOnly.FromDayNumber day |])
            Assert.Equal<DateOnly>(expected, missing)

[<Fact>]
let ``Complete days respect partial UTC boundaries and dates at either calendar limit`` () =
    let start = DateTimeOffset(2026, 3, 8, 23, 0, 0, TimeSpan.FromHours(-4.0))
    let endExclusive = DateTimeOffset(2026, 3, 11, 0, 0, 0, TimeSpan.Zero)
    let whole = StatementReturns.completeDays start endExclusive
    whole.Value |> should equal { First = d 2026 3 10; Last = d 2026 3 10 }
    (StatementReturns.completeDays start (endExclusive.AddTicks(-1L))).HasValue |> should equal false
    (StatementReturns.completeDays DateTimeOffset.MinValue DateTimeOffset.MinValue).HasValue |> should equal false
    (StatementReturns.gaps (DateOnly.MaxValue.AddDays(-1)) DateOnly.MaxValue
        [| { First = DateOnly.MaxValue; Last = DateOnly.MaxValue } |]).Length |> should equal 0

[<Fact>]
let ``Cash movement roles enforce direction without treating a security as a contribution`` () =
    let read category amount =
        let row = { TransactionId = "movement"; Date = d 2026 7 10; Amount = amount
                    Currency = "USD"; Category = category; Statement = true }
        (StatementReturns.classify "USD" [||] [||] [| row |])[0]
    for category, sign in [ "Deposit", 1m; "Withdrawal", -1m ] do
        StatementReturns.isCapital category |> should equal true
        read category sign |> should equal CashTreatment.Include
        read category (-sign) |> should equal CashTreatment.Invalid
        read category 0m |> should equal CashTreatment.Invalid
    for sign in [ -1m; 1m ] do
        read "Transfer" sign |> should equal CashTreatment.Include
    read "Transfer" 0m |> should equal CashTreatment.Invalid
    for name in [ null; " "; "Other"; "Transfer of Holdings" ] do
        read name 1m |> should equal CashTreatment.Invalid
    StatementReturns.isCapital "Purchase" |> should equal false
    read "Purchase" -1m |> should equal CashTreatment.Include

[<Fact>]
let ``Statement and broker order cannot change the surviving cash identity`` () =
    let statement = { TransactionId = "deposit"; Date = d 2026 7 10; Amount = 100m
                      Currency = "USD"; Category = "Deposit"; Statement = true }
    let broker = { statement with Statement = false }
    for order in [ [| statement; broker |]; [| broker; statement |] ] do
        let result = StatementReturns.classify "USD" [||] [||] order
        order[Array.findIndex ((=) CashTreatment.Include) result] |> should equal statement
        result |> Array.filter ((=) CashTreatment.ConfirmingCopy) |> Array.length |> should equal 1
    StatementReturns.classify "USD" [||] [||] [| statement; { broker with Amount = 101m } |]
    |> Array.forall ((=) CashTreatment.ConflictingIdentity) |> should equal true

[<Fact>]
let ``A broker row only adds new cash when its entire day is covered`` () =
    let day = d 2026 7 10
    let covered = [| { First = day; Last = day } |]
    let broker = { TransactionId = "credit"; Date = day; Amount = 100m
                   Currency = "USD"; Category = "Dividend"; Statement = false }
    StatementReturns.classify "USD" covered [||] [| broker |]
    |> should equal [| CashTreatment.IncompleteBrokerDay |]
    StatementReturns.classify "USD" covered covered [| broker |]
    |> should equal [| CashTreatment.Include |]
    StatementReturns.classify "USD" covered [||] [| broker; { broker with Statement = true } |]
    |> should equal [| CashTreatment.ConfirmingCopy; CashTreatment.Include |]
