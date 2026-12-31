namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// A range of whole, inclusive accounting days.
[<Struct>]
type ReturnWindow = { First: DateOnly; Last: DateOnly }

[<Struct>]
type ReturnCashObservation =
    { TransactionId: string
      Date: DateOnly
      Amount: decimal
      Currency: string
      Category: string
      Statement: bool }

type CashTreatment =
    | Include = 0
    | ConfirmingCopy = 1
    | Invalid = 2
    | ConflictingIdentity = 3
    | PossibleDuplicate = 4
    | MissingFromOtherSource = 5
    | IncompleteBrokerDay = 6

[<Struct>]
type ReturnCashBalance = { Date: DateOnly; Cash: decimal; Invested: decimal }

[<Struct>]
type CashResidual = { Date: DateOnly; Difference: decimal }

[<Struct>]
type ReturnCashControl = { Date: DateOnly; Cash: decimal; Source: string }

[<Struct>]
type ReturnBridge =
    { Opening: decimal
      Capital: decimal
      InvestmentCash: decimal
      Revaluation: decimal
      Closing: decimal
      Residuals: CashResidual array }

/// All inputs refer to one account in one currency. Evidence readers establish
/// ownership, statement revisions, posted journals and independently approved exclusions.
[<RequireQualifiedAccess>]
module StatementReturns =
    // These are cash movements. An account deposit and a security in the
    // deposit asset class have different economic roles.
    type private CashRole = Contribution | Distribution | AccountTransfer | Investment | Unresolved

    let private role = function
        | "Deposit" -> Contribution
        | "Withdrawal" -> Distribution
        | "Transfer" -> AccountTransfer
        | "Other" | "Transfer of Holdings" -> Unresolved
        | category when String.IsNullOrWhiteSpace category -> Unresolved
        | _ -> Investment

    [<CompiledName("IsCapital")>]
    let isCapital category =
        match role category with
        | Contribution | Distribution | AccountTransfer -> true
        | Investment | Unresolved -> false

    let private validMovement (row: ReturnCashObservation) =
        match role row.Category with
        | Contribution -> row.Amount > 0m
        | Distribution -> row.Amount < 0m
        | AccountTransfer -> row.Amount <> 0m
        | Investment -> true
        | Unresolved -> false

    /// An exclusion resolves accounting scope only. Never infer economic purpose
    /// from an amount, a security name or a free-text description.
    let private activity (code: string) =
        match (if isNull code then "" else code.Trim().Replace("-", "").Replace("_", "").ToUpperInvariant()) with
        | "" | "TRADE" | "TRANSACTION" | "OTHER" | "CASH" -> None
        | "DEPOSIT" | "CONTRIBUTION" | "CASHDEPOSIT" -> Some("Deposit", 1)
        | "WITHDRAWAL" | "CASHWITHDRAWAL" -> Some("Withdrawal", -1)
        // An independently excluded trade can explain cash without authorizing a lot posting.
        | "BUY" | "PURCHASE" -> Some("Purchase", -1)
        | "SELL" | "SALE" -> Some("Sale", 1)
        | "DIVIDEND" | "DIVIDENDRECEIPT" | "CASHDIVIDEND" | "DIV" -> Some("Dividend", 1)
        | "INTEREST" | "CREDITINTEREST" | "INT" -> Some("Interest", 1)
        | "FEE" | "COMMISSION" -> Some("Fee", -1)
        | "TAX" | "WITHHOLDING" | "WITHHOLDINGTAX" | "TAXWITHHOLDING" | "DIVIDENDWITHHOLDING" -> Some("Withholding Tax", -1)
        | "HTB" | "MARGININTEREST" | "BORROWFEE" | "PAYMENTINLIEU" | "FINANCING" -> Some("Financing", -1)
        | _ -> Some("", 0)

    /// Generic transaction/trade labels occur on serialized cash rows. Preserve
    /// explicit provider and subtype evidence, refusing conflicts and unknown codes.
    [<CompiledName("ExcludedCategory")>]
    let excludedCategory (codes: string array) (amount: decimal) (security: bool) =
        let labels = codes |> Array.map activity
        // The canonical CSV renderer has only "fee" and "dividend" for several
        // more specific provider codes. Preserve the specific, signed evidence.
        let retained =
            match labels with
            | [| Some("Fee", _); Some(("Financing" | "Withholding Tax"), _); _ |]
            | [| Some("Dividend", _); Some("Financing", _); _ |] -> labels[1..]
            | _ -> labels
        match retained |> Array.choose id |> Array.distinct with
        | [| (category, sign) |] when sign <> 0 && Math.Sign(amount) = sign
                                     && not (isCapital category && security) -> category
        | _ -> null

    /// The broker summary groups borrow fees with fees and margin interest with
    /// interest. Only a verified typed debit can confirm a financing charge.
    [<CompiledName("BrokerCategory")>]
    let brokerCategory (category: string) (financing: bool) amount =
        match category with
        | _ when not financing -> category
        | "Fee" | "Interest" when amount < 0m -> "Financing"
        | _ -> "Other"

    /// The provider's "FILL" code carries no side. Require signed units,
    /// symbol and price as well as an independently approved cash disposition.
    [<CompiledName("ReviewedCategory")>]
    let reviewedCategory (kind: string) (provider: string) (subtype: string) amount quantity price hasSecurity (symbol: string) =
        let isCode text (expected: string) = String.Equals(text, expected, StringComparison.OrdinalIgnoreCase)
        let hasSymbol = not (String.IsNullOrWhiteSpace symbol)
        let security = quantity <> 0m || price <> 0m || hasSecurity || hasSymbol
        let provider =
            if isCode provider "INT" && (isCode subtype "BorrowFee" || isCode subtype "MarginInterest") then ""
            else provider
        let category =
            if isCode subtype "TradeFill" then
                if quantity = 0m || price <= 0m || not hasSymbol then null
                else
                    let code = if isCode provider "FILL" then "" else provider
                    excludedCategory [| kind; code; (if quantity > 0m then "Purchase" else "Sale") |] amount security
            else excludedCategory [| kind; provider; subtype |] amount security
        match category with
        | "Purchase" when quantity < 0m -> null
        | "Sale" when quantity > 0m -> null
        | _ -> category

    /// A part-day sync never attests to the whole UTC day.
    [<CompiledName("CompleteDays")>]
    let completeDays (start: DateTimeOffset) (untilExclusive: DateTimeOffset) =
        let utc = start.UtcDateTime
        let first = (DateOnly.FromDateTime utc).DayNumber + (if utc.TimeOfDay = TimeSpan.Zero then 0 else 1)
        let last = (DateOnly.FromDateTime untilExclusive.UtcDateTime).DayNumber - 1
        if first > last then Nullable()
        else Nullable({ First = DateOnly.FromDayNumber first; Last = DateOnly.FromDayNumber last })

    /// Reconcile (opening, closing] without enumerating calendar days. Day numbers
    /// also avoid constructing the day beyond DateOnly.MaxValue.
    [<CompiledName("Gaps")>]
    let gaps (opening: DateOnly) (closing: DateOnly) (windows: ReturnWindow array) =
        let missing = ResizeArray<ReturnWindow>()
        let mutable cursor = opening.DayNumber + 1
        let finish = closing.DayNumber
        let add first last =
            if first <= last then
                missing.Add({ First = DateOnly.FromDayNumber first; Last = DateOnly.FromDayNumber last })
        for window in Array.sortBy (fun w -> w.First) windows do
            if window.First <= window.Last && window.Last.DayNumber >= cursor && window.First <= closing then
                add cursor (window.First.DayNumber - 1)
                cursor <- window.Last.DayNumber + 1
        add cursor finish
        missing.ToArray()

    let private consistent (left: ReturnCashObservation) (right: ReturnCashObservation) =
        let kind row =
            match row.Category with
            | "Purchase" | "Sale" -> "Trade"
            | other -> other
        left.Date = right.Date && left.Amount = right.Amount && left.Currency = right.Currency
        && kind left = kind right

    /// Equal transaction references must agree on economics. A weaker amount
    /// match alone cannot discard a cash movement. A complete overlapping
    /// source must independently confirm the same capital movements.
    [<CompiledName("Classify")>]
    let classify (currency: string) (statement: ReturnWindow array) (broker: ReturnWindow array)
                 (rows: ReturnCashObservation array) =
        let result = Array.create rows.Length CashTreatment.Include
        let amounts = HashSet<struct (DateOnly * decimal)>()
        let covered date windows = windows |> Array.exists (fun w -> w.First <= date && date <= w.Last)
        for row in rows do
            if row.Statement then amounts.Add(struct (row.Date, row.Amount)) |> ignore
        let groups = [| 0 .. rows.Length - 1 |] |> Array.groupBy (fun i -> rows[i].TransactionId)
        for (id, indices) in groups do
            let fromStatement = indices |> Array.tryFind (fun i -> rows[i].Statement)
            let chosen = defaultArg fromStatement indices[0]
            let row = rows[chosen]
            if String.IsNullOrWhiteSpace id || String.IsNullOrWhiteSpace currency || row.Currency <> currency
               || not (validMovement row) then
                for i in indices do result[i] <- CashTreatment.Invalid
            elif not (indices |> Array.forall (fun i -> consistent row rows[i]))
                 || (indices.Length > 1 && fromStatement.IsNone) then
                for i in indices do result[i] <- CashTreatment.ConflictingIdentity
            else
                for i in indices do
                    if i <> chosen then result[i] <- CashTreatment.ConfirmingCopy
                if not row.Statement && amounts.Contains(struct (row.Date, row.Amount)) then
                    result[chosen] <- CashTreatment.PossibleDuplicate
                // An incomplete read may confirm a statement identity. It cannot
                // independently add cash, even if two unverified rows net to zero.
                elif not row.Statement && not (covered row.Date broker) then
                    result[chosen] <- CashTreatment.IncompleteBrokerDay
                elif isCapital row.Category
                     && ((row.Statement && covered row.Date broker && indices |> Array.forall (fun i -> rows[i].Statement))
                         || (not row.Statement && covered row.Date statement)) then
                    result[chosen] <- CashTreatment.MissingFromOtherSource
        result

    /// Compare absolute control amounts, including dates between valuations.
    /// Changes alone cannot detect equal errors in opening and closing cash.
    [<CompiledName("DisputedControls")>]
    let disputedControls (opening: ReturnCashBalance) (closing: DateOnly)
                         (movements: ReturnCashObservation array) (controls: ReturnCashControl array) =
        let ordered = movements |> Array.sortBy (fun row -> row.Date)
        let mutable cursor, cash = 0, opening.Cash
        [| for control in controls |> Array.sortBy (fun c -> c.Date) do
               if control.Date >= opening.Date && control.Date <= closing then
                   while cursor < ordered.Length && ordered[cursor].Date <= control.Date do
                       cash <- cash + ordered[cursor].Amount
                       cursor <- cursor + 1
                   if control.Cash <> cash then yield control |]

    /// Reconcile the actual change in cash at each balance independently.
    /// A later offsetting error must never hide an earlier missing movement.
    [<CompiledName("Bridge")>]
    let bridge (balances: ReturnCashBalance array) (movements: ReturnCashObservation array) =
        if balances.Length < 2 then invalidArg "balances" "At least two closing balances are required."
        let first, last = balances[0], balances[balances.Length - 1]
        let residuals = ResizeArray<CashResidual>()
        let rows = Array.sortBy (fun (row: ReturnCashObservation) -> row.Date) movements
        let mutable cursor = 0
        let mutable capital = 0m
        let mutable investment = 0m
        for i = 1 to balances.Length - 1 do
            let prior, current = balances[i - 1], balances[i]
            if current.Date <= prior.Date then invalidArg "balances" "Daily balances must be distinct and ascending."
            let mutable difference = current.Cash - prior.Cash
            while cursor < rows.Length && rows[cursor].Date <= current.Date do
                let row = rows[cursor]
                if row.Date <= first.Date then invalidArg "movements" "Opening activity is already in the balance."
                if isCapital row.Category then capital <- capital + row.Amount
                else investment <- investment + row.Amount
                difference <- difference - row.Amount
                cursor <- cursor + 1
            if difference <> 0m then residuals.Add({ Date = current.Date; Difference = difference })
        if cursor <> rows.Length then invalidArg "movements" "Activity extends beyond the closing date."
        { Opening = first.Cash + first.Invested
          Capital = capital
          InvestmentCash = investment
          Revaluation = last.Invested - first.Invested
          Closing = last.Cash + last.Invested
          Residuals = residuals.ToArray() }
