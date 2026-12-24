namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// How far two transactions may differ and still match. Signs are ignored.
[<Struct>]
type TransactionTolerance =
    { Amount: decimal
      SettlementWindow: TimeSpan
      Price: decimal }

    member this.Allows
        (expectedAmount: decimal, actualAmount: decimal, settlementDelta: TimeSpan, expectedPrice: decimal, actualPrice: decimal)
        =
        abs (actualAmount - expectedAmount) <= abs this.Amount
        && settlementDelta.Duration() <= this.SettlementWindow.Duration()
        && abs (actualPrice - expectedPrice) <= abs this.Price

/// A position on the statement or in the internal book.
type StatementPositionRow =
    { Id: string
      Evidence: string
      Account: string
      SecurityId: string
      AsOf: DateOnly
      Quantity: decimal
      MarketValue: Nullable<decimal>
      Price: Nullable<decimal>
      /// This side has a market value that cannot be compared, for example without an FX rate. A
      /// statement position with one can only be a candidate, unless the internal position it is paired
      /// with states no market value at all: then there was nothing to compare.
      ValueNotComparable: bool }

/// A cash balance on the statement or in the internal book. Only a period-end balance can match.
type StatementCashRow =
    { Id: string
      Evidence: string
      Account: string
      Currency: string
      AsOf: DateOnly
      Amount: decimal
      IsPeriodEnd: bool }

/// A transaction on the statement or in the internal ledger.
type StatementTransactionRow =
    { Id: string
      ExternalId: string
      Evidence: string
      Account: string
      SecurityId: string
      Currency: string
      TradeDate: DateOnly
      SettlementDate: DateOnly
      TransactionType: string
      Quantity: decimal
      NetAmount: decimal
      Price: Nullable<decimal> }

type StatementMatchStage =
    | Exact = 0
    | Tolerance = 1
    /// Looks related but needs operator review.
    | Candidate = 2

/// One statement row matched to one internal row. Indexes are into the caller's arrays; Rule is -1
/// when no configured tolerance governs. Variances are statement minus internal.
[<Struct>]
type StatementPair =
    { Statement: int
      Internal: int
      Stage: StatementMatchStage
      Rule: int
      Confidence: decimal
      QuantityVariance: Nullable<decimal>
      AmountVariance: Nullable<decimal>
      AllowedQuantity: decimal
      AllowedAmount: decimal
      /// A position candidate that would match if its market value could be compared.
      OnlyValueUnavailable: bool }

/// Pairs in decision order. Unmatched internal rows are in id order.
type StatementPairs =
    { Pairs: StatementPair array
      UnmatchedStatements: int array
      UnmatchedInternals: int array }

type TransactionOutcome =
    /// Traded outside the statement window, so not compared.
    | OutsideWindow = 0
    /// Paired by a shared external id.
    | SharedExternalId = 1
    /// Paired by economics.
    | Pair = 2
    /// One row settled as several.
    | Split = 3
    /// An external id occurs more than once on one side.
    | RepeatedExternalId = 4
    /// Several pairs qualify under one rule.
    | AmbiguousPairs = 5
    /// No unique split can be established.
    | AmbiguousSplits = 6

/// Why two transactions that share an external id still need review.
type TransactionDifference =
    | None = 0
    | Identity = 1
    | AmountAndTiming = 2
    | Timing = 3
    | Amount = 4

/// Indexes are into the caller's arrays; Rule is -1 when no configured tolerance governs. Variances
/// are statement minus internal, and absent when the two sides cannot be compared.
type TransactionDecision =
    { Outcome: TransactionOutcome
      Statements: int array
      Internals: int array
      Stage: StatementMatchStage
      Rule: int
      Confidence: decimal
      Difference: TransactionDifference
      QuantityVariance: Nullable<decimal>
      AmountVariance: Nullable<decimal>
      AllowedQuantity: decimal
      AllowedAmount: decimal }

/// Decisions in order. Unmatched internal rows are in id order.
type TransactionDecisions =
    { Decisions: TransactionDecision array
      UnmatchedStatements: int array
      UnmatchedInternals: int array }

/// Limits that apply to transactions when no tolerance rules are configured. Quantity also bounds
/// splits, and CandidateDays the review stage, when they are.
[<Struct>]
type TransactionLimits =
    { Quantity: decimal
      NetAmount: decimal
      CandidateDays: int }

/// What rows must share before they are compared. Text parts are trimmed; case is ignored.
[<Struct; CustomEquality; NoComparison>]
type private MatchKey =
    { Account: string
      Instrument: string
      Currency: string
      Type: string
      Day: int }

    interface IEquatable<MatchKey> with
        member this.Equals other =
            let same (left: string) (right: string) = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

            this.Day = other.Day
            && same this.Account other.Account
            && same this.Instrument other.Instrument
            && same this.Currency other.Currency
            && same this.Type other.Type

    override this.Equals other =
        match other with
        | :? MatchKey as key -> (this :> IEquatable<MatchKey>).Equals key
        | _ -> false

    override this.GetHashCode() =
        let hash (text: string) = StringComparer.OrdinalIgnoreCase.GetHashCode text
        HashCode.Combine(this.Day, hash this.Account, hash this.Instrument, hash this.Currency, hash this.Type)

/// One side's rows and which of them are taken. Taking a row takes every row that repeats its id.
[<Sealed>]
type private MatchSide(ids: string array, evidence: string array, name: string) =
    let taken = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let memberKeys = lazy (ids |> Array.map (fun id -> name + ":" + id.ToUpperInvariant()))

    member _.Id index = ids[index]
    member _.Evidence index = evidence[index]
    /// Unique across both sides.
    member _.MemberKey index = memberKeys.Value[index]
    member _.IsFree index = not (taken.Contains ids[index])
    /// False when the id was already taken.
    member _.Take index = taken.Add ids[index]
    member _.TakeAll indexes = for index in indexes do taken.Add ids[index] |> ignore
    member this.Free = [| for index in 0 .. ids.Length - 1 do if this.IsFree index then index |]

    member _.ById(indexes: seq<int>) =
        indexes |> Seq.sortWith (fun a b -> StringComparer.Ordinal.Compare(ids[a], ids[b])) |> Seq.toArray

/// A settlement group found for one anchor row, or the rows considered when none is unique.
type private SplitProposal =
    { Statements: int array
      Internals: int array
      Decision: TransactionDecision voption }

/// Decides which broker statement rows match which internal rows: exact first, then configured
/// tolerances in order, then candidates for review. Each stage only sees rows earlier stages left.
[<AbstractClass; Sealed>]
type StatementMatching private () =

    static let ordinal = StringComparer.Ordinal

    static let optionalText (text: string) = if String.IsNullOrWhiteSpace text then String.Empty else text.Trim()

    static let key account instrument day =
        { Account = (account: string).Trim()
          Instrument = (instrument: string).Trim()
          Currency = String.Empty
          Type = String.Empty
          Day = day }

    static let sameOptionalText left right =
        String.Equals(optionalText left, optionalText right, StringComparison.OrdinalIgnoreCase)

    static let days (left: DateOnly) (right: DateOnly) = TimeSpan.FromDays(left.DayNumber - right.DayNumber)

    static let oneDay = TimeSpan.FromDays 1.0

    /// The distance a window of a day or more measures: business days when a calendar is supplied,
    /// so a Friday and the next Monday are one day apart, not three. A shorter window, or no
    /// calendar, measures calendar days. The shorter of the two distances applies.
    static let measured (businessDays: Func<DateOnly, DateOnly, int>) (window: TimeSpan) (left: DateOnly) (right: DateOnly) =
        let calendar = days left right

        if isNull businessDays || window.Duration() < oneDay then
            calendar
        else
            let business = TimeSpan.FromDays(float (businessDays.Invoke(right, left)))
            if business.Duration() < calendar.Duration() then business else calendar

    /// Whole days between two dates for the candidate window, in business days when a calendar is supplied.
    static let daysApart (businessDays: Func<DateOnly, DateOnly, int>) (left: DateOnly) (right: DateOnly) =
        let calendar = abs (left.DayNumber - right.DayNumber)

        if isNull businessDays then
            calendar
        else
            min calendar (abs (businessDays.Invoke(right, left)))

    /// Only values both sides state can keep rows apart.
    static let gap (left: Nullable<decimal>) (right: Nullable<decimal>) =
        if left.HasValue && right.HasValue then abs (left.Value - right.Value) else 0m

    static let variance (left: Nullable<decimal>) (right: Nullable<decimal>) =
        if left.HasValue && right.HasValue then Nullable(left.Value - right.Value) else Nullable()

    static let size (value: Nullable<decimal>) = if value.HasValue then abs value.Value else 0m

    /// The part of its tolerance a difference uses up, so different units can be added.
    static let share difference tolerance = if tolerance = 0m then 0m else difference / abs tolerance

    /// 0.95 for no variance, falling to 0.75 at the edge of the tolerance.
    static let confidence variance tolerance =
        if tolerance <= 0m then
            if variance = 0m then 1.00m else 0.75m
        else
            Decimal.Round(0.75m + Math.Clamp(1m - variance / tolerance, 0m, 1m) * 0.20m, 2)

    /// Rows by key, each group in input order.
    static let groupBy (keyOf: int -> 'K) indexes =
        let groups = Dictionary<'K, List<int>>()

        for index in indexes do
            let key = keyOf index

            match groups.TryGetValue key with
            | true, group -> group.Add index
            | _ -> groups.Add(key, List<int>([ index ]))

        groups

    static let members (groups: Dictionary<'K, List<int>>) key : IReadOnlyList<int> =
        match groups.TryGetValue key with
        | true, group -> group
        | _ -> Array.Empty<int>()

    /// Takes the best-scoring pairs that share a key. The lowest score wins, then ids, then evidence.
    static let bestPairs
        (statements: MatchSide)
        (internals: MatchSide)
        (statementKey: int -> MatchKey)
        (internalKey: int -> MatchKey)
        (score: int -> int -> decimal voption)
        (decide: int -> int -> StatementPair)
        (results: List<StatementPair>)
        =
        let candidates = groupBy internalKey internals.Free
        let pairs = List<struct (int * int * decimal)>()

        for statement in statements.Free do
            for other in members candidates (statementKey statement) do
                match score statement other with
                | ValueSome value -> pairs.Add(struct (statement, other, value))
                | ValueNone -> ()

        let better (struct (statementA, internalA, scoreA)) (struct (statementB, internalB, scoreB)) =
            match Decimal.Compare(scoreA, scoreB) with
            | 0 ->
                match ordinal.Compare(statements.Id statementA, statements.Id statementB) with
                | 0 ->
                    match ordinal.Compare(internals.Id internalA, internals.Id internalB) with
                    | 0 ->
                        match ordinal.Compare(statements.Evidence statementA, statements.Evidence statementB) with
                        | 0 -> ordinal.Compare(internals.Evidence internalA, internals.Evidence internalB)
                        | order -> order
                    | order -> order
                | order -> order
            | order -> order

        let selected =
            ReconciliationMatching.SelectAssignment(
                Seq.sortWith better pairs,
                fun (struct (statement, other, _)) -> [| statements.MemberKey statement; internals.MemberKey other |]
            )

        for struct (statement, other, _) in selected do
            statements.Take statement |> ignore
            internals.Take other |> ignore
            results.Add(decide statement other)

    static let unmatched (pairs: List<StatementPair>) (statements: MatchSide) (internals: MatchSide) : StatementPairs =
        { Pairs = pairs.ToArray()
          UnmatchedStatements = statements.Free
          UnmatchedInternals = internals.ById internals.Free }

    /// The stated price, or the one implied by market value.
    static let positionPrice (row: StatementPositionRow) =
        if row.Price.HasValue then
            row.Price
        elif row.MarketValue.HasValue && row.Quantity <> 0m then
            Nullable(abs (row.MarketValue.Value / row.Quantity))
        else
            Nullable()

    /// The quantity-weighted price of a split, when every leg states one.
    static let splitPrice (rows: StatementTransactionRow array) (legs: int array) =
        if legs |> Array.exists (fun leg -> not rows[leg].Price.HasValue) then
            Nullable()
        else
            let quantity = legs |> Array.sumBy (fun leg -> abs rows[leg].Quantity)

            if quantity = 0m then
                Nullable()
            else
                Nullable((legs |> Array.sumBy (fun leg -> abs rows[leg].Quantity * rows[leg].Price.Value)) / quantity)

    /// Matches positions. Null rules means none are configured, so the two limits apply instead;
    /// prices are then not compared.
    static member Positions
        (
            statements: StatementPositionRow array,
            internals: StatementPositionRow array,
            quantityLimit: decimal,
            marketValueLimit: decimal,
            rules: PositionTolerance array
        ) : StatementPairs =
        let left = MatchSide(statements |> Array.map _.Id, statements |> Array.map _.Evidence, "statement")
        let right = MatchSide(internals |> Array.map _.Id, internals |> Array.map _.Evidence, "internal")
        let results = List<StatementPair>()

        let dated (rows: StatementPositionRow array) index =
            key rows[index].Account rows[index].SecurityId rows[index].AsOf.DayNumber

        let undated (rows: StatementPositionRow array) index = key rows[index].Account rows[index].SecurityId 0

        let largestVariance statement other =
            Math.Max(
                abs (statements[statement].Quantity - internals[other].Quantity),
                gap statements[statement].MarketValue internals[other].MarketValue
            )

        let priceGap statement other = gap (positionPrice statements[statement]) (positionPrice internals[other])

        let pair stage rule allowedQuantity allowedValue confidence statement other =
            { Statement = statement
              Internal = other
              Stage = stage
              Rule = rule
              Confidence = confidence
              QuantityVariance = Nullable(statements[statement].Quantity - internals[other].Quantity)
              AmountVariance = variance statements[statement].MarketValue internals[other].MarketValue
              AllowedQuantity = allowedQuantity
              AllowedAmount = allowedValue
              OnlyValueUnavailable = false }

        let allowedValue (rule: PositionTolerance) other =
            rule.AllowedMarketValue(internals[other].MarketValue.GetValueOrDefault())

        let valuesCompared statement other =
            statements[statement].MarketValue.HasValue && internals[other].MarketValue.HasValue

        // Basis points reach the price only alongside a compared value; otherwise only the fixed limit applies.
        let allowedPrice (rule: PositionTolerance) statement other =
            if valuesCompared statement other then
                rule.AllowedPrice((positionPrice internals[other]).GetValueOrDefault())
            else
                abs rule.Price

        // With basis points set, two prices both worked out from value and quantity repeat checks already
        // made, and rounding could fail a difference exactly at the limit.
        let rulePriceGap (rule: PositionTolerance) statement other =
            if
                rule.MarketValueBasisPoints.GetValueOrDefault() <> 0m
                && valuesCompared statement other
                && not statements[statement].Price.HasValue
                && not internals[other].Price.HasValue
            then
                0m
            else
                priceGap statement other

        let comparableValueLimit statement other =
            if valuesCompared statement other then
                if isNull rules then
                    marketValueLimit
                else
                    rules |> Array.fold (fun limit rule -> Math.Max(limit, allowedValue rule other)) marketValueLimit
            else
                0m

        let stage statementKey internalKey score decide =
            bestPairs left right statementKey internalKey score decide results

        let valueNeedsReview statement other =
            statements[statement].ValueNotComparable
            && (internals[other].MarketValue.HasValue || internals[other].ValueNotComparable)

        let accepting score =
            stage (dated statements) (dated internals) (fun statement other ->
                if valueNeedsReview statement other then ValueNone else score statement other)

        accepting
            (fun statement other ->
                if
                    statements[statement].Quantity = internals[other].Quantity
                    && gap statements[statement].MarketValue internals[other].MarketValue = 0m
                    && (isNull rules || priceGap statement other = 0m)
                then
                    ValueSome 0m
                else
                    ValueNone)
            (pair StatementMatchStage.Exact -1 0m 0m 1.00m)

        if isNull rules then
            accepting
                (fun statement other ->
                    let row, internalRow = statements[statement], internals[other]

                    if
                        abs (row.Quantity - internalRow.Quantity) <= quantityLimit
                        && (not row.MarketValue.HasValue
                            || not internalRow.MarketValue.HasValue
                            || gap row.MarketValue internalRow.MarketValue <= marketValueLimit)
                    then
                        ValueSome(largestVariance statement other)
                    else
                        ValueNone)
                (fun statement other ->
                    let valueLimit = comparableValueLimit statement other

                    pair
                        StatementMatchStage.Tolerance
                        -1
                        quantityLimit
                        valueLimit
                        (confidence (largestVariance statement other) (Math.Max(quantityLimit, valueLimit)))
                        statement
                        other)
        else
            rules
            |> Array.iteri (fun index rule ->
                accepting
                    (fun statement other ->
                        let quantityGap = abs (statements[statement].Quantity - internals[other].Quantity)
                        let valueGap = gap statements[statement].MarketValue internals[other].MarketValue

                        if quantityGap <= abs rule.Quantity && valueGap <= allowedValue rule other then
                            let priceGap = rulePriceGap rule statement other

                            if priceGap <= allowedPrice rule statement other then
                                ValueSome(
                                    share quantityGap rule.Quantity
                                    + share valueGap (allowedValue rule other)
                                    + share priceGap (allowedPrice rule statement other)
                                )
                            else
                                ValueNone
                        else
                            ValueNone)
                    (fun statement other ->
                        let allowed = Math.Max(abs rule.Quantity, allowedValue rule other)

                        pair
                            StatementMatchStage.Tolerance
                            index
                            (abs rule.Quantity)
                            (allowedValue rule other)
                            (confidence (largestVariance statement other) allowed)
                            statement
                            other))

        stage
            (undated statements)
            (undated internals)
            (fun statement other ->
                let daysApart = abs (statements[statement].AsOf.DayNumber - internals[other].AsOf.DayNumber)
                ValueSome(largestVariance statement other + decimal daysApart))
            (fun statement other ->
                let row, internalRow = statements[statement], internals[other]

                { pair
                      StatementMatchStage.Candidate
                      -1
                      quantityLimit
                      (comparableValueLimit statement other)
                      0.55m
                      statement
                      other with
                    OnlyValueUnavailable =
                        valueNeedsReview statement other
                        && row.AsOf = internalRow.AsOf
                        && abs (row.Quantity - internalRow.Quantity) <= quantityLimit })

        unmatched results left right

    /// Matches cash balances. Null rules means none are configured, so the limit applies instead.
    static member Cash
        (statements: StatementCashRow array, internals: StatementCashRow array, limit: decimal, rules: CashTolerance array)
        : StatementPairs =
        StatementMatching.Cash(statements, internals, limit, rules, null)

    /// Matches cash balances. A settlement window of a day or more is measured in business days when
    /// <paramref name="businessDays"/> (the signed business days in (from, to]) is supplied.
    static member Cash
        (
            statements: StatementCashRow array,
            internals: StatementCashRow array,
            limit: decimal,
            rules: CashTolerance array,
            businessDays: Func<DateOnly, DateOnly, int>
        ) : StatementPairs =
        let left = MatchSide(statements |> Array.map _.Id, statements |> Array.map _.Evidence, "statement")
        let right = MatchSide(internals |> Array.map _.Id, internals |> Array.map _.Evidence, "internal")
        let results = List<StatementPair>()

        let dated (rows: StatementCashRow array) index =
            key rows[index].Account rows[index].Currency rows[index].AsOf.DayNumber

        let undated (rows: StatementCashRow array) index = key rows[index].Account rows[index].Currency 0
        let apart statement other = abs (statements[statement].Amount - internals[other].Amount)
        let datesApart (rule: CashTolerance) statement other =
            measured businessDays rule.SettlementWindow statements[statement].AsOf internals[other].AsOf

        let pair stage rule allowed confidence statement other =
            { Statement = statement
              Internal = other
              Stage = stage
              Rule = rule
              Confidence = confidence
              QuantityVariance = Nullable()
              AmountVariance = Nullable(statements[statement].Amount - internals[other].Amount)
              AllowedQuantity = 0m
              AllowedAmount = allowed
              OnlyValueUnavailable = false }

        let stage statementKey internalKey admits score decide =
            bestPairs
                left
                right
                statementKey
                internalKey
                (fun statement other ->
                    if statements[statement].IsPeriodEnd && admits statement other then
                        ValueSome(score statement other)
                    else
                        ValueNone)
                decide
                results

        let sameDay = stage (dated statements) (dated internals)

        sameDay
            (fun statement other -> statements[statement].Amount = internals[other].Amount)
            (fun _ _ -> 0m)
            (pair StatementMatchStage.Exact -1 limit 1.00m)

        if isNull rules then
            sameDay
                (fun statement other -> apart statement other <= limit)
                apart
                (fun statement other ->
                    pair StatementMatchStage.Tolerance -1 limit (confidence (apart statement other) limit) statement other)
        else
            rules
            |> Array.iteri (fun index rule ->
                stage
                    (undated statements)
                    (undated internals)
                    (fun statement other ->
                        rule.Allows(internals[other].Amount, statements[statement].Amount, datesApart rule statement other))
                    (fun statement other ->
                        share (apart statement other) (rule.AllowedFor internals[other].Amount)
                        + share
                            (abs (decimal (datesApart rule statement other).Ticks))
                            (decimal rule.SettlementWindow.Ticks))
                    (fun statement other ->
                        let allowed = rule.AllowedFor internals[other].Amount

                        pair
                            StatementMatchStage.Tolerance
                            index
                            allowed
                            (confidence (apart statement other) allowed)
                            statement
                            other))

        sameDay (fun _ _ -> true) apart (pair StatementMatchStage.Candidate -1 limit 0.60m)

        unmatched results left right

    /// Matches transactions. Rows that share an external id are compared only with each other; the
    /// rest match on economics. A tie is never broken: every row involved goes to review together.
    /// Null rules means none are configured, so the limits apply instead.
    static member Transactions
        (
            statements: StatementTransactionRow array,
            internals: StatementTransactionRow array,
            windowStart: Nullable<DateOnly>,
            windowEnd: Nullable<DateOnly>,
            limits: TransactionLimits,
            rules: TransactionTolerance array,
            maxSplitLegs: int,
            maxSplitCandidates: int
        ) : TransactionDecisions =
        StatementMatching.Transactions(
            statements,
            internals,
            windowStart,
            windowEnd,
            limits,
            rules,
            maxSplitLegs,
            maxSplitCandidates,
            null
        )

    /// Matches transactions, measuring settlement windows of a day or more and the candidate window in
    /// business days when <paramref name="businessDays"/> (the signed business days in (from, to]) is supplied.
    static member Transactions
        (
            statements: StatementTransactionRow array,
            internals: StatementTransactionRow array,
            windowStart: Nullable<DateOnly>,
            windowEnd: Nullable<DateOnly>,
            limits: TransactionLimits,
            rules: TransactionTolerance array,
            maxSplitLegs: int,
            maxSplitCandidates: int,
            businessDays: Func<DateOnly, DateOnly, int>
        ) : TransactionDecisions =
        let left = MatchSide(statements |> Array.map _.Id, statements |> Array.map _.Evidence, "statement")
        let right = MatchSide(internals |> Array.map _.Id, internals |> Array.map _.Evidence, "internal")
        let results = List<TransactionDecision>()

        /// A decision that leaves its rows for an operator.
        let review outcome statementRows internalRows =
            { Outcome = outcome
              Statements = statementRows
              Internals = internalRows
              Stage = StatementMatchStage.Candidate
              Rule = -1
              Confidence = 0m
              Difference = TransactionDifference.None
              QuantityVariance = Nullable()
              AmountVariance = Nullable()
              AllowedQuantity = limits.Quantity
              AllowedAmount = limits.NetAmount }

        let pair outcome stage confidence statement other =
            { review outcome [| statement |] [| other |] with
                Stage = stage
                Confidence = confidence
                QuantityVariance = Nullable(statements[statement].Quantity - internals[other].Quantity)
                AmountVariance = Nullable(statements[statement].NetAmount - internals[other].NetAmount) }

        let underRule outcome index (rule: TransactionTolerance) statement other =
            let apart = abs (statements[statement].NetAmount - internals[other].NetAmount)

            { pair outcome StatementMatchStage.Tolerance (confidence apart (abs rule.Amount)) statement other with
                Rule = index
                AllowedQuantity = 0m
                AllowedAmount = abs rule.Amount }

        let withinLimits outcome statement other =
            let quantity = abs (statements[statement].Quantity - internals[other].Quantity)
            let amount = abs (statements[statement].NetAmount - internals[other].NetAmount)
            let level = confidence (Math.Max(quantity, amount)) (Math.Max(limits.Quantity, limits.NetAmount))
            pair outcome StatementMatchStage.Tolerance level statement other

        let limitsAllow statement other =
            abs (statements[statement].Quantity - internals[other].Quantity) <= limits.Quantity
            && abs (statements[statement].NetAmount - internals[other].NetAmount) <= limits.NetAmount

        let ruleAllows (rule: TransactionTolerance) statement other =
            abs (statements[statement].NetAmount - internals[other].NetAmount) <= abs rule.Amount
            && (measured businessDays rule.SettlementWindow statements[statement].SettlementDate internals[other].SettlementDate)
                .Duration()
               <= rule.SettlementWindow.Duration()
            && gap statements[statement].Price internals[other].Price <= abs rule.Price

        let sameSettlement statement other =
            statements[statement].SettlementDate = internals[other].SettlementDate

        let pricesAgree statement other =
            isNull rules || gap statements[statement].Price internals[other].Price = 0m

        // Outside the statement window

        let outside (rows: StatementTransactionRow array) (side: MatchSide) =
            [| for index in 0 .. rows.Length - 1 do
                   if
                       (windowStart.HasValue && rows[index].TradeDate < windowStart.Value)
                       || (windowEnd.HasValue && rows[index].TradeDate > windowEnd.Value)
                   then
                       index |]
            |> side.ById

        for statement in outside statements left do
            left.Take statement |> ignore
            results.Add(review TransactionOutcome.OutsideWindow [| statement |] Array.empty)

        for other in outside internals right do
            right.Take other |> ignore
            results.Add(review TransactionOutcome.OutsideWindow Array.empty [| other |])

        // Shared external ids

        let compareShared statement other =
            let row, internalRow = statements[statement], internals[other]
            let sameCurrency = sameOptionalText row.Currency internalRow.Currency

            let sameTrade =
                sameOptionalText row.SecurityId internalRow.SecurityId
                && String.Equals(row.TransactionType.Trim(), internalRow.TransactionType.Trim(), StringComparison.OrdinalIgnoreCase)

            let sameDates = row.TradeDate = internalRow.TradeDate && sameSettlement statement other
            let sameQuantity = sameTrade && row.Quantity = internalRow.Quantity

            let sameEconomics =
                sameQuantity && sameCurrency && row.NetAmount = internalRow.NetAmount && pricesAgree statement other

            let governing =
                if isNull rules || not sameQuantity || row.TradeDate <> internalRow.TradeDate then
                    -1
                else
                    rules |> Array.tryFindIndex (fun rule -> ruleAllows rule statement other) |> Option.defaultValue -1

            let shared = TransactionOutcome.SharedExternalId

            if sameCurrency && sameTrade && sameDates && sameEconomics then
                pair shared StatementMatchStage.Exact 1.00m statement other
            elif sameCurrency && sameTrade && governing >= 0 then
                underRule shared governing rules[governing] statement other
            elif sameCurrency && sameTrade && isNull rules && sameDates && limitsAllow statement other then
                withinLimits shared statement other
            else
                let compared = pair shared StatementMatchStage.Candidate 0.50m statement other

                { compared with
                    QuantityVariance = if sameTrade then compared.QuantityVariance else Nullable()
                    AmountVariance = if sameCurrency then compared.AmountVariance else Nullable()
                    Difference =
                        if not (sameCurrency && sameTrade) then TransactionDifference.Identity
                        elif sameDates then TransactionDifference.Amount
                        elif sameEconomics then TransactionDifference.Timing
                        else TransactionDifference.AmountAndTiming }

        let byExternalId (rows: StatementTransactionRow array) (side: MatchSide) =
            let upper (text: string) = if isNull text then String.Empty else text.Trim().ToUpperInvariant()

            side.Free
            |> Array.filter (fun index -> not (String.IsNullOrWhiteSpace rows[index].ExternalId))
            |> groupBy (fun index -> struct (upper rows[index].Account, upper rows[index].ExternalId))

        let statementIds, internalIds = byExternalId statements left, byExternalId internals right

        let everyId = HashSet<struct (string * string)>(statementIds.Keys)
        everyId.UnionWith internalIds.Keys

        let orderedIds =
            everyId
            |> Seq.sortWith (fun (struct (accountA, idA)) (struct (accountB, idB)) ->
                match ordinal.Compare(accountA, accountB) with
                | 0 -> ordinal.Compare(idA, idB)
                | order -> order)

        for id in orderedIds do
            let external = members statementIds id |> Seq.toArray
            let retained = members internalIds id |> Seq.toArray

            if external.Length > 1 || retained.Length > 1 then
                left.TakeAll external
                right.TakeAll retained
                results.Add(review TransactionOutcome.RepeatedExternalId external retained)
            elif external.Length = 1 && retained.Length = 1 then
                left.TakeAll external
                right.TakeAll retained
                results.Add(compareShared external[0] retained[0])

        // Everything below matches on economics, for rows not both identified externally.

        let economicKeys (rows: StatementTransactionRow array) (side: MatchSide) =
            Array.init rows.Length (fun index ->
                if side.IsFree index then
                    let row = rows[index]

                    { Account = row.Account.Trim()
                      Instrument = optionalText row.SecurityId
                      Currency = optionalText row.Currency
                      Type = row.TransactionType.Trim()
                      Day = row.TradeDate.DayNumber }
                else
                    Unchecked.defaultof<MatchKey>)

        let statementKeys, internalKeys = economicKeys statements left, economicKeys internals right
        let anyDay (keys: MatchKey array) index = { keys[index] with Day = 0 }

        let bothIdentified statement other =
            not (String.IsNullOrWhiteSpace statements[statement].ExternalId)
            && not (String.IsNullOrWhiteSpace internals[other].ExternalId)

        let sameId = StringComparer.OrdinalIgnoreCase

        /// Takes pairs where neither row has another qualifying partner. Rows connected by several
        /// qualifying pairs become one review decision.
        let uniquePairs statementKey internalKey qualifies decide =
            let candidates = groupBy internalKey right.Free
            let pairs = List<struct (int * int)>()

            for statement in left.ById left.Free do
                for other in members candidates (statementKey statement) do
                    if not (bothIdentified statement other) && qualifies statement other then
                        pairs.Add(struct (statement, other))

            let byStatement = Dictionary<string, List<struct (int * int)>>(sameId)
            let byInternal = Dictionary<string, List<struct (int * int)>>(sameId)

            let add (index: Dictionary<string, List<struct (int * int)>>) id pair =
                match index.TryGetValue id with
                | true, group -> group.Add pair
                | _ -> index.Add(id, List([ pair ]))

            for struct (statement, other) as pair in pairs do
                add byStatement (left.Id statement) pair
                add byInternal (right.Id other) pair

            for struct (statement, other) in pairs do
                if left.IsFree statement then
                    if byStatement[left.Id statement].Count = 1 && byInternal[right.Id other].Count = 1 then
                        left.Take statement |> ignore
                        right.Take other |> ignore
                        results.Add(decide statement other)
                    else
                        let pending = Queue<int>()
                        let statementRows = List<int>()
                        let internalRows = List<int>()

                        let reach row =
                            if left.Take row then
                                statementRows.Add row
                                pending.Enqueue row

                        reach statement

                        while pending.Count > 0 do
                            for struct (_, partner) in byStatement[left.Id(pending.Dequeue())] do
                                if right.Take partner then
                                    internalRows.Add partner

                                    for struct (neighbour, _) in byInternal[right.Id partner] do
                                        reach neighbour

                        results.Add(
                            review TransactionOutcome.AmbiguousPairs (statementRows.ToArray()) (internalRows.ToArray())
                        )

        let sameDayPairs qualifies decide =
            uniquePairs (Array.get statementKeys) (Array.get internalKeys) qualifies decide

        /// Finds rows that settle as several rows on the other side. Proposals that share a row, or
        /// whose group is not unique, become one review decision.
        let splits ruleIndex (rule: TransactionTolerance voption) amountLimit =
            let proposals = List<SplitProposal>()

            let settles (anchor: StatementTransactionRow) (leg: StatementTransactionRow) =
                match rule with
                | ValueNone -> anchor.SettlementDate = leg.SettlementDate
                | ValueSome rule ->
                    (measured businessDays rule.SettlementWindow anchor.SettlementDate leg.SettlementDate).Duration()
                    <= rule.SettlementWindow.Duration()

            let propose
                (anchors: StatementTransactionRow array)
                (anchorSide: MatchSide)
                (anchorKeys: MatchKey array)
                (legRows: StatementTransactionRow array)
                (legSide: MatchSide)
                (legKeys: MatchKey array)
                (decision: int array -> int array -> decimal -> decimal -> SplitProposal)
                (unresolved: int array -> int array -> SplitProposal)
                =
                let candidates = groupBy (Array.get legKeys) legSide.Free

                for anchor in anchorSide.ById anchorSide.Free do
                    let row = anchors[anchor]
                    let seen = HashSet<string>(ordinal)

                    // A repeated id keeps only its first row.
                    let pool =
                        members candidates anchorKeys[anchor]
                        |> Seq.filter (fun leg ->
                            (String.IsNullOrWhiteSpace row.ExternalId || String.IsNullOrWhiteSpace legRows[leg].ExternalId)
                            && settles row legRows[leg])
                        |> Seq.sortWith (fun a b ->
                            match ordinal.Compare(legSide.Id a, legSide.Id b) with
                            | 0 -> ordinal.Compare(legSide.Evidence a, legSide.Evidence b)
                            | order -> order)
                        |> Seq.filter (fun leg -> seen.Add(legSide.Id leg))
                        |> Seq.toArray

                    if pool.Length >= 2 then
                        let accept (chosen: int array) =
                            let legs = chosen |> Array.map (Array.get pool)

                            abs (row.Quantity - (legs |> Array.sumBy (fun leg -> legRows[leg].Quantity))) <= limits.Quantity
                            && match rule with
                               | ValueNone -> true
                               | ValueSome rule ->
                                   abs (row.NetAmount - (legs |> Array.sumBy (fun leg -> legRows[leg].NetAmount)))
                                   <= abs rule.Amount
                                   && gap row.Price (splitPrice legRows legs) <= abs rule.Price

                        let found =
                            ReconciliationMatching.FindSplit(
                                row.NetAmount,
                                pool |> Array.map legSide.Id,
                                pool |> Array.map (fun leg -> legRows[leg].NetAmount),
                                amountLimit,
                                maxSplitLegs,
                                maxSplitCandidates,
                                accept,
                                true
                            )

                        match found.Status with
                        | SplitSearchStatus.Found ->
                            // The pool is in id order.
                            let legs = found.Legs |> Array.sort |> Array.map (Array.get pool)
                            let quantity = row.Quantity - (legs |> Array.sumBy (fun leg -> legRows[leg].Quantity))
                            proposals.Add(decision [| anchor |] legs quantity found.Residual)
                        | SplitSearchStatus.Ambiguous -> proposals.Add(unresolved [| anchor |] pool)
                        | _ -> ()

            let settled statementRows internalRows quantity amount =
                let exact =
                    match rule with
                    | ValueNone -> amount = 0m && quantity = 0m
                    | ValueSome _ -> ruleIndex < 0

                { Statements = statementRows
                  Internals = internalRows
                  Decision =
                    ValueSome
                        { review TransactionOutcome.Split statementRows internalRows with
                            Stage = if exact then StatementMatchStage.Exact else StatementMatchStage.Tolerance
                            Rule = ruleIndex
                            Confidence =
                                confidence (Math.Max(abs amount, abs quantity)) (Math.Max(amountLimit, limits.Quantity))
                            QuantityVariance = Nullable quantity
                            AmountVariance = Nullable amount
                            AllowedAmount = amountLimit } }

            let unresolved statementRows internalRows =
                { Statements = statementRows
                  Internals = internalRows
                  Decision = ValueNone }

            propose statements left statementKeys internals right internalKeys settled unresolved

            propose internals right internalKeys statements left statementKeys
                (fun anchor legs quantity amount -> settled legs anchor (-quantity) (-amount))
                (fun anchor legs -> unresolved legs anchor)

            let index rowsOf (side: MatchSide) =
                let groups = Dictionary<string, List<int>>(sameId)

                proposals
                |> Seq.iteri (fun proposal content ->
                    for row in rowsOf content do
                        match groups.TryGetValue(side.Id row) with
                        | true, group -> group.Add proposal
                        | _ -> groups.Add(side.Id row, List<int>([ proposal ])))

                groups

            let byStatement = index _.Statements left
            let byInternal = index _.Internals right
            let visited = HashSet<int>()

            for first in 0 .. proposals.Count - 1 do
                if visited.Add first then
                    let pending = Queue<int>([ first ])
                    let statementRows = List<int>()
                    let internalRows = List<int>()
                    let mutable connected = 0

                    let claim (side: MatchSide) (index: Dictionary<string, List<int>>) (group: List<int>) rows =
                        for row in rows do
                            if side.Take row then
                                group.Add row

                                for neighbour in index[side.Id row] do
                                    if visited.Add neighbour then
                                        pending.Enqueue neighbour

                    while pending.Count > 0 do
                        let proposal = proposals[pending.Dequeue()]
                        connected <- connected + 1
                        claim left byStatement statementRows proposal.Statements
                        claim right byInternal internalRows proposal.Internals

                    match proposals[first].Decision with
                    | ValueSome decision when connected = 1 -> results.Add decision
                    | _ ->
                        results.Add(
                            review TransactionOutcome.AmbiguousSplits (statementRows.ToArray()) (internalRows.ToArray())
                        )

        let economicPair = TransactionOutcome.Pair

        sameDayPairs
            (fun statement other ->
                sameSettlement statement other
                && statements[statement].Quantity = internals[other].Quantity
                && statements[statement].NetAmount = internals[other].NetAmount
                && pricesAgree statement other)
            (pair economicPair StatementMatchStage.Exact 1.00m)

        if isNull rules then
            sameDayPairs
                (fun statement other -> sameSettlement statement other && limitsAllow statement other)
                (withinLimits economicPair)

            splits -1 ValueNone limits.NetAmount
        else
            let nothing: TransactionTolerance = { Amount = 0m; SettlementWindow = TimeSpan.Zero; Price = 0m }
            splits -1 (ValueSome nothing) 0m

            rules
            |> Array.iteri (fun index rule ->
                sameDayPairs
                    (fun statement other ->
                        statements[statement].Quantity = internals[other].Quantity && ruleAllows rule statement other)
                    (underRule economicPair index rule)

                splits index (ValueSome rule) (abs rule.Amount))

        uniquePairs
            (anyDay statementKeys)
            (anyDay internalKeys)
            (fun statement other ->
                daysApart businessDays statements[statement].TradeDate internals[other].TradeDate
                <= limits.CandidateDays)
            (pair economicPair StatementMatchStage.Candidate 0.50m)

        { Decisions = results.ToArray()
          UnmatchedStatements = left.Free
          UnmatchedInternals = right.ById right.Free }
