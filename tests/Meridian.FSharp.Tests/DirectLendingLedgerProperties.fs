/// Checks the lending books over generated loan histories: every journal balances, the ledger's carrying
/// value equals the replayed loan, and projecting the same history twice gives the same journals.
module Meridian.FSharp.Tests.DirectLendingLedgerProperties

open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open FsCheck
open FsUnit.Xunit
open NSubstitute
open Meridian.Application.DirectLending
open Meridian.Contracts.DirectLending
open Meridian.Contracts.SecurityMaster
open Meridian.FinancialOperations.Ledger
open Meridian.Ledger
open Meridian.Storage.DirectLending
open Meridian.Storage.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(150).WithReplay(Some { Rnd = Rnd(20261224UL); Size = None })

let private json = JsonSerializerOptions(JsonSerializerDefaults.Web)
let private loanId = Guid "91111111-1111-4111-8111-111111111111"
let private securityId = Guid "92222222-2222-4222-8222-222222222222"
let private start = DateOnly(2026, 3, 22)
let private recorded = DateTimeOffset(2026, 3, 22, 12, 0, 0, TimeSpan.Zero)

let private terms =
    DirectLendingTermsDto(
        start, start.AddYears 3, 1_000_000_000m, CurrencyCode.USD, RateTypeKind.Fixed, Nullable 0.08m, null,
        Nullable(), Nullable(), Nullable(), DayCountBasis.Act360, PaymentFrequency.Quarterly,
        AmortizationType.InterestOnly, Nullable(), Nullable(), true, null,
        SecurityMasterReference =
            DirectLendingSecurityMasterReferenceDto(securityId, "SYNLOAN", "synthetic", "synthetic-approval", "synthetic-map"))

let private event version eventType (payload: IDictionary<string, obj>) =
    LoanEventLineageDto(
        Guid(int version, 0s, 0s, Array.zeroCreate<byte> 8), version, eventType, 1, Nullable start,
        recorded.AddMinutes(float version), JsonSerializer.Serialize(payload, json),
        Nullable(), Nullable(), Nullable(), "synthetic-ledger-property", false)

let private cents seed limit = decimal (abs (int64 seed) % limit + 1L) / 100m

/// The loan as the test expects it, tracked independently of the rebuilder and the journal templates.
type private Expected =
    { Principal: decimal
      Discount: decimal
      Premium: decimal
      CashPaid: decimal }

    member this.CarryingValue = this.Principal - this.Discount + this.Premium

/// Turns generated numbers into a valid loan history: drawdowns at, below or above par, amortization,
/// principal receipts and write-offs. The final step always amortizes both balances to zero.
let private buildHistory (seeds: (int * int) array) =
    let history = List<LoanEventLineageDto>()
    let add eventType fields = history.Add(event (int64 history.Count + 1L) eventType (dict fields))
    add "loan.created"
        [ "loanId", box loanId
          "facilityName", box "Synthetic facility"
          "borrower", box (BorrowerInfoDto(Guid "93333333-3333-4333-8333-333333333333", "Synthetic borrower", Nullable()))
          "effectiveDate", box start
          "terms", box terms ]
    add "loan.activated" [ "activationDate", box start ]

    let mutable state = { Principal = 0m; Discount = 0m; Premium = 0m; CashPaid = 0m }

    let drawdown seed priceSeed =
        let par = cents seed 100_000_000L
        let difference = Math.Round(par * decimal (abs (int64 priceSeed) % 20L) / 100m, 2)
        let discount, premium =
            match abs (int64 priceSeed) % 3L with
            | 0L -> 0m, 0m
            | 1L -> difference, 0m
            | _ -> 0m, difference
        add "loan.drawdown-booked"
            [ "lotId", box (Guid(1000 + history.Count, 0s, 0s, Array.zeroCreate<byte> 8))
              "amount", box par
              "tradeDate", box start
              "settleDate", box start
              if discount > 0m then "discountAmount", box discount
              if premium > 0m then "premiumAmount", box premium ]
        state <-
            { Principal = state.Principal + par
              Discount = state.Discount + discount
              Premium = state.Premium + premium
              CashPaid = state.CashPaid + par - discount + premium }

    let amortize discount premium =
        add "loan.discount-premium-amortized"
            [ "accrualDate", box start
              "discountAmortization", box discount
              "premiumAmortization", box premium
              "unamortizedDiscountBefore", box state.Discount
              "unamortizedDiscountAfter", box (state.Discount - discount)
              "unamortizedPremiumBefore", box state.Premium
              "unamortizedPremiumAfter", box (state.Premium - premium) ]
        state <- { state with Discount = state.Discount - discount; Premium = state.Premium - premium }

    let checkpoints = ResizeArray<int * Expected>()
    drawdown 5_000_000 1
    for action, seed in Array.truncate 20 seeds do
        match abs (int64 action) % 4L with
        | 0L -> drawdown seed (action / 4)
        | 1L -> amortize (min state.Discount (cents seed 500_000L)) (min state.Premium (cents seed 300_000L))
        | 2L when state.Principal > 0m ->
            let applied = min state.Principal (cents seed 50_000_000L)
            add "loan.principal-payment-applied" [ "appliedAmount", box applied; "effectiveDate", box start ]
            state <- { state with Principal = state.Principal - applied; CashPaid = state.CashPaid - applied }
        | 3L when state.Principal > 0m ->
            let applied = min state.Principal (cents seed 10_000_000L)
            add "loan.write-off-applied"
                [ "requestedAmount", box applied; "appliedAmount", box applied; "reason", box "Synthetic loss"; "effectiveDate", box start ]
            state <- { state with Principal = state.Principal - applied }
        | _ -> ()
        checkpoints.Add(history.Count, state)

    amortize state.Discount state.Premium
    checkpoints.Add(history.Count, state)
    history, checkpoints

let private contract =
    LoanContractDetailDto(
        loanId, "Synthetic facility",
        BorrowerInfoDto(Guid "93333333-3333-4333-8333-333333333333", "Synthetic borrower", Nullable()),
        LoanStatus.Active, start, Nullable start, Nullable(), 1, terms, [||])

let private projector =
    let period =
        LedgerAccountingPeriod(
            Guid "94444444-4444-4444-8444-444444444444", Nullable(), 2026, 3, "2026-P03",
            DateOnly(2026, 3, 1), DateOnly(2026, 3, 31), "Open", recorded, Nullable(), 1L)
    let store = Substitute.For<ILedgerJournalStore>()
    store.ListPeriodsAsync().ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<LedgerAccountingPeriod>>([| period |])) |> ignore
    let emptyTerms = JsonSerializer.SerializeToElement(dict [ "currency", "USD" ])
    let security =
        SecurityDetailDto(
            securityId, "CustomAsset", SecurityStatusDto.Active, "SYNLOAN", "USD", emptyTerms, emptyTerms,
            [||], [||], 1L, recorded, Nullable())
    let securities = Substitute.For<ISecurityMasterQueryService>()
    securities.GetByIdAsync(Guid.Empty, CancellationToken.None).ReturnsForAnyArgs(Task.FromResult security) |> ignore
    LoanAccountingProjector(store, AccountingPolicyService(), securities)

let private project (item: LoanEventLineageDto) =
    use payload = JsonDocument.Parse item.PayloadJson
    projector.ProjectAsync(
        loanId, contract, item.EventType, item.EffectiveDate, payload, item.EventId,
        DirectLendingEventWriteMetadata(Nullable(), Nullable(), Nullable(), "synthetic-ledger-property", false),
        CancellationToken.None).GetAwaiter().GetResult()
    |> Seq.map (fun write -> write.Entry)
    |> Seq.toArray

/// Debit-positive balance of one registered role over a set of journals.
let private debitBalance role (journals: JournalEntry seq) =
    let name = StandardChartOfAccounts.Instance.GetDefinition(role).Name
    journals
    |> Seq.collect (fun entry -> entry.Lines)
    |> Seq.filter (fun line -> line.Account.Name = name)
    |> Seq.sumBy (fun line -> line.Debit - line.Credit)

[<Fact>]
let ``Every generated loan journal has equal debits and credits`` () =
    let property (seeds: (int * int) array) =
        let history, _ = buildHistory seeds
        for entry in Seq.collect project history do
            entry.Lines.Count |> should be (greaterThan 1)
            Seq.sumBy (fun (line: LedgerEntry) -> line.Debit) entry.Lines
            |> should equal (Seq.sumBy (fun (line: LedgerEntry) -> line.Credit) entry.Lines)
    Check.One(config, property)

[<Fact>]
let ``Ledger carrying value and cash equal the loan after every event and amortize to par`` () =
    let property (seeds: (int * int) array) =
        let history, checkpoints = buildHistory seeds
        let journals = history |> Seq.map project |> Seq.toArray
        for count, expected in checkpoints do
            let posted = journals |> Seq.take count |> Seq.collect id |> Seq.toArray
            let loan = DirectLendingEventRebuilder().Rebuild(loanId, history |> Seq.take count |> Seq.toArray)
            let servicing = loan.Servicing

            servicing.Balances.PrincipalOutstanding |> should equal expected.Principal
            servicing.UnamortizedDiscount |> should equal expected.Discount
            servicing.UnamortizedPremium |> should equal expected.Premium

            debitBalance LedgerAccountRole.LoanPrincipal posted |> should equal servicing.Balances.PrincipalOutstanding
            -(debitBalance LedgerAccountRole.LoanDiscount posted) |> should equal servicing.UnamortizedDiscount
            debitBalance LedgerAccountRole.LoanUnamortizedPremium posted |> should equal servicing.UnamortizedPremium
            debitBalance LedgerAccountRole.LoanPrincipal posted
            + debitBalance LedgerAccountRole.LoanDiscount posted
            + debitBalance LedgerAccountRole.LoanUnamortizedPremium posted
            |> should equal expected.CarryingValue
            -(debitBalance LedgerAccountRole.Cash posted) |> should equal expected.CashPaid

        let _, final = checkpoints[checkpoints.Count - 1]
        final.CarryingValue |> should equal final.Principal
    Check.One(config, property)

[<Fact>]
let ``Projecting the same loan history twice gives identical journals with distinct ids`` () =
    let property (seeds: (int * int) array) =
        let history, _ = buildHistory seeds
        let run () = history |> Seq.collect project |> Seq.toArray
        let first = run ()
        JsonSerializer.Serialize(run (), json) |> should equal (JsonSerializer.Serialize(first, json))

        let ids =
            [| for entry in first do
                   entry.JournalEntryId
                   for line in entry.Lines do
                       line.EntryId |]
        Array.distinct ids |> Array.length |> should equal ids.Length
    Check.One(config, property)

[<Theory>]
[<InlineData(98, 0)>]
[<InlineData(0, 3)>]
let ``Origination pays par less discount plus premium`` (discount: int) (premium: int) =
    let payload = JsonDocument.Parse(sprintf """{"amount":100,"discountAmount":%d,"premiumAmount":%d}""" discount premium)
    let lines = DirectLendingJournalLines.ForEvent("loan.drawdown-booked", payload.RootElement, loanId.ToString("D"))
    let net role =
        lines
        |> Seq.filter (fun line -> line.AccountRole = Nullable role)
        |> Seq.sumBy (fun line -> line.Debit - line.Credit)
    net LedgerAccountRole.LoanPrincipal |> should equal 100m
    net LedgerAccountRole.Cash |> should equal -(100m - decimal discount + decimal premium)
    net LedgerAccountRole.LoanDiscount |> should equal -(decimal discount)
    net LedgerAccountRole.LoanUnamortizedPremium |> should equal (decimal premium)
