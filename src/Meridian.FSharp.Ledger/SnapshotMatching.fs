namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// How far two positions may differ and still match. Signs are ignored.
[<Struct>]
type PositionTolerance =
    { Quantity: decimal
      MarketValue: decimal
      Price: decimal
      MarketValueBasisPoints: Nullable<decimal> }

    /// The larger of the fixed value tolerance and the basis points of the expected value.
    member this.AllowedMarketValue(expectedMarketValue: decimal) =
        Math.Max(
            abs this.MarketValue,
            abs expectedMarketValue * abs (this.MarketValueBasisPoints.GetValueOrDefault()) / 10_000m
        )

    /// The larger of the fixed price tolerance and the value basis points of the expected price. A price
    /// tolerance of zero would otherwise cancel the value tolerance. The fixed value amount never widens
    /// a stated price: on a small position it could hide a large price error.
    member this.AllowedPrice(expectedPrice: decimal) =
        Math.Max(abs this.Price, abs expectedPrice * abs (this.MarketValueBasisPoints.GetValueOrDefault()) / 10_000m)

    member this.Allows
        (
            expectedQuantity: decimal,
            actualQuantity: decimal,
            expectedMarketValue: decimal,
            actualMarketValue: decimal,
            expectedPrice: decimal,
            actualPrice: decimal
        ) =
        abs (actualQuantity - expectedQuantity) <= abs this.Quantity
        && abs (actualMarketValue - expectedMarketValue) <= this.AllowedMarketValue expectedMarketValue
        && abs (actualPrice - expectedPrice) <= this.AllowedPrice expectedPrice

/// How far two cash amounts and their posting times may differ and still match. Signs are ignored.
[<Struct>]
type CashTolerance =
    { Absolute: decimal
      BasisPoints: Nullable<decimal>
      SettlementWindow: TimeSpan }

    /// The larger of the absolute tolerance and the basis points of the expected amount.
    member this.AllowedFor(expectedAmount: decimal) =
        let relative =
            if this.BasisPoints.HasValue then
                abs expectedAmount * abs this.BasisPoints.Value / 10_000m
            else
                0m

        Math.Max(abs this.Absolute, relative)

    member this.Allows(expectedAmount: decimal, actualAmount: decimal, settlementDelta: TimeSpan) =
        abs (actualAmount - expectedAmount) <= this.AllowedFor expectedAmount
        && settlementDelta.Duration() <= this.SettlementWindow.Duration()

/// One source row. Key identifies the row across snapshots; Id only within its own snapshot.
type PositionLine =
    { Key: string
      Id: string
      SnapshotId: string
      SourceOrder: int
      Currency: string
      Quantity: decimal
      Price: decimal
      MarketValue: decimal }

/// One source row. Key identifies the row across snapshots; Id only within its own snapshot.
type CashLine =
    { Key: string
      Id: string
      SnapshotId: string
      SourceOrder: int
      Amount: decimal
      PostedAt: DateTimeOffset
      Period: DateOnly
      CounterpartyReference: string
      SettlementId: string
      Comment: string }

/// Left, Right and Rule index into the caller's arrays. Left comes from the earlier source.
[<Struct>]
type PositionPair =
    { Left: int
      Right: int
      Rule: int
      Score: decimal
      QuantityDelta: decimal
      PriceDelta: decimal
      MarketValueDelta: decimal }

    member this.MaxDelta =
        Math.Max(this.QuantityDelta, Math.Max(this.PriceDelta, this.MarketValueDelta))

/// Left, Right and Rule index into the caller's arrays. Left comes from the earlier source.
[<Struct>]
type CashPair =
    { Left: int
      Right: int
      Rule: int
      Score: decimal
      AmountDelta: decimal
      Allowed: decimal
      /// Admitted by business-day distance after the wall-clock window refused it.
      ByBusinessDay: bool }

type SharedReference =
    | None = 0
    | Counterparty = 1
    | Settlement = 2
    | Comment = 3

[<Struct>]
type ReferencePair =
    { Left: int
      Right: int
      MatchedOn: SharedReference }

/// Equal cash amounts: groups where three or more sources agree, and pairs where two do.
type ExactCashMatches =
    { Groups: int array array
      Pairs: struct (int * int) array }

/// One row that several rows of another source add up to. All indexes are into the caller's arrays.
type SplitMatch =
    { Anchor: int
      Legs: int array
      Rule: int
      Residual: decimal
      Allowed: decimal }

/// Decides which rows from different sources match, for one instrument or one account and currency.
/// Rows of the same source never match each other. Tolerances are tried in order and the first that
/// allows a pair governs it.
[<AbstractClass; Sealed>]
type SnapshotMatching private () =

    static let ordinal = StringComparer.Ordinal
    static let oneDay = TimeSpan.FromDays 1.0

    static let sameText (left: string) (right: string) =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    static let sharedReference (left: CashLine) (right: CashLine) =
        if not (String.IsNullOrWhiteSpace left.CounterpartyReference)
           && sameText left.CounterpartyReference right.CounterpartyReference then
            SharedReference.Counterparty
        elif not (String.IsNullOrWhiteSpace left.SettlementId)
             && sameText left.SettlementId right.SettlementId then
            SharedReference.Settlement
        else
            SharedReference.None

    static let commentsOverlap (left: CashLine) (right: CashLine) =
        not (String.IsNullOrWhiteSpace left.Comment)
        && not (String.IsNullOrWhiteSpace right.Comment)
        && (right.Comment.Contains(left.Comment, StringComparison.OrdinalIgnoreCase)
            || left.Comment.Contains(right.Comment, StringComparison.OrdinalIgnoreCase))

    /// Takes one row per source each round while at least two sources still have rows, so extra
    /// duplicates inside one source stay unmatched.
    static let rounds (idOf: int -> string) (snapshotOf: int -> string) (orderOf: int -> int) (rows: int array) =
        let byId left right = ordinal.Compare(idOf left, idOf right)

        let queues =
            rows
            |> Seq.groupBy snapshotOf
            |> Seq.map (fun (_, queue) -> queue |> Seq.sortWith byId |> Seq.toArray)
            |> Seq.sortBy (fun queue -> orderOf queue[0])
            |> Seq.toArray

        Seq.initInfinite (fun round ->
            queues
            |> Seq.filter (fun queue -> queue.Length > round)
            |> Seq.map (fun queue -> queue[round])
            |> Seq.sortWith byId
            |> Seq.toArray)
        |> Seq.takeWhile (fun members -> members.Length >= 2)
        |> Seq.toArray

    static let firstRule count allows =
        let rec next rule =
            if rule = count then -1
            elif allows rule then rule
            else next (rule + 1)

        next 0

    static let share (delta: decimal) (tolerance: decimal) =
        if tolerance = 0m then 0m else abs delta / abs tolerance

    static let withinBusinessDays (businessDays: Func<DateOnly, DateOnly, int>) (window: TimeSpan) (left: CashLine) (right: CashLine) =
        window >= oneDay
        && abs (businessDays.Invoke(left.Period, right.Period)) <= int window.TotalDays

    /// Tries every source against every other for each tolerance in turn, largest unmatched row
    /// first. A row taken by one split is not offered to the next.
    static let splits
        (lineCount: int)
        (keyOf: int -> string)
        (idOf: int -> string)
        (snapshotOf: int -> string)
        (orderOf: int -> int)
        (sizeOf: int -> decimal)
        ruleCount
        (allowedFor: int -> int -> decimal)
        (mayJoin: int -> int -> int -> bool)
        (accept: int -> int -> Func<int array, bool>)
        maxLegs
        maxCandidates
        =
        let taken = HashSet<string>(ordinal)
        let found = List<SplitMatch>()
        let isFree row = not (taken.Contains(keyOf row))

        let sources =
            [| 0 .. lineCount - 1 |]
            |> Array.groupBy snapshotOf
            |> Seq.map snd
            |> Seq.sortBy (fun rows -> orderOf rows[0])
            |> Seq.toArray

        let bySize left right =
            match compare (abs (sizeOf right)) (abs (sizeOf left)) with
            | 0 -> ordinal.Compare(idOf left, idOf right)
            | order -> order

        for rule in 0 .. ruleCount - 1 do
            for anchorSource in 0 .. sources.Length - 1 do
                for legSource in 0 .. sources.Length - 1 do
                    if anchorSource <> legSource then
                        let anchors =
                            sources[anchorSource] |> Seq.filter isFree |> Seq.sortWith bySize |> Seq.toArray

                        for anchor in anchors do
                            let legs =
                                if isFree anchor then
                                    sources[legSource]
                                    |> Array.filter (fun leg -> isFree leg && mayJoin rule anchor leg)
                                else
                                    Array.empty

                            if legs.Length >= 2 then
                                let ids = legs |> Array.map idOf
                                let distinct = HashSet<string>(ordinal)

                                for id in ids do
                                    if not (distinct.Add id) then
                                        invalidArg "lines" $"Row id '{id}' is repeated within one source."

                                let allowed = allowedFor rule anchor
                                let acceptRows = accept rule anchor

                                let acceptLegs =
                                    if isNull acceptRows then
                                        null
                                    else
                                        Func<int array, bool>(fun chosen ->
                                            acceptRows.Invoke(chosen |> Array.map (fun i -> legs[i])))

                                let result =
                                    ReconciliationMatching.FindSplit(
                                        sizeOf anchor,
                                        ids,
                                        legs |> Array.map sizeOf,
                                        allowed,
                                        maxLegs,
                                        maxCandidates,
                                        acceptLegs,
                                        false
                                    )

                                if result.Status = SplitSearchStatus.Found then
                                    let chosen = result.Legs |> Array.map (fun i -> legs[i])
                                    taken.Add(keyOf anchor) |> ignore

                                    for leg in chosen do
                                        taken.Add(keyOf leg) |> ignore

                                    found.Add
                                        { Anchor = anchor
                                          Legs = chosen
                                          Rule = rule
                                          Residual = result.Residual
                                          Allowed = allowed }

        found.ToArray()

    /// Groups of positions whose quantity, price, market value and currency are all equal.
    static member ExactPositions(lines: PositionLine array) =
        [| 0 .. lines.Length - 1 |]
        |> Array.groupBy (fun i -> struct (lines[i].Quantity, lines[i].Price, lines[i].MarketValue, lines[i].Currency))
        |> Array.filter (fun (_, rows) -> rows.Length > 1)
        |> Array.sortBy fst
        |> Array.collect (fun (_, rows) ->
            rounds (fun i -> lines[i].Id) (fun i -> lines[i].SnapshotId) (fun i -> lines[i].SourceOrder) rows)

    /// Best pairs within tolerance: lowest score, then smallest largest difference, then lowest ids.
    /// The score weighs quantity 50%, market value 30% and price 20%, each as a share of tolerance.
    static member PositionPairs(lines: PositionLine array, tolerances: PositionTolerance array) =
        let rows =
            [| 0 .. lines.Length - 1 |]
            |> Seq.sortWith (fun a b -> ordinal.Compare(lines[a].Id, lines[b].Id))
            |> Seq.toArray

        let candidates = List<PositionPair>()

        for i in 0 .. rows.Length - 1 do
            for j in i + 1 .. rows.Length - 1 do
                let first = lines[rows[i]]
                let second = lines[rows[j]]

                if not (ordinal.Equals(first.SnapshotId, second.SnapshotId))
                   && ordinal.Equals(first.Currency, second.Currency) then
                    let struct (leftRow, rightRow) =
                        if first.SourceOrder <= second.SourceOrder then
                            struct (rows[i], rows[j])
                        else
                            struct (rows[j], rows[i])

                    let left = lines[leftRow]
                    let right = lines[rightRow]

                    let rule =
                        firstRule tolerances.Length (fun rule ->
                            tolerances[rule]
                                .Allows(
                                    left.Quantity,
                                    right.Quantity,
                                    left.MarketValue,
                                    right.MarketValue,
                                    left.Price,
                                    right.Price
                                ))

                    if rule >= 0 then
                        let tolerance = tolerances[rule]
                        let quantityDelta = abs (left.Quantity - right.Quantity)
                        let priceDelta = abs (left.Price - right.Price)
                        let marketValueDelta = abs (left.MarketValue - right.MarketValue)

                        candidates.Add
                            { Left = leftRow
                              Right = rightRow
                              Rule = rule
                              Score =
                                (0.5m * share quantityDelta tolerance.Quantity)
                                + (0.3m * share marketValueDelta (tolerance.AllowedMarketValue left.MarketValue))
                                + (0.2m * share priceDelta (tolerance.AllowedPrice left.Price))
                              QuantityDelta = quantityDelta
                              PriceDelta = priceDelta
                              MarketValueDelta = marketValueDelta }

        let better (a: PositionPair) (b: PositionPair) =
            match compare a.Score b.Score with
            | 0 ->
                match compare a.MaxDelta b.MaxDelta with
                | 0 ->
                    match ordinal.Compare(lines[a.Left].Id, lines[b.Left].Id) with
                    | 0 -> ordinal.Compare(lines[a.Right].Id, lines[b.Right].Id)
                    | order -> order
                | order -> order
            | order -> order

        ReconciliationMatching.SelectAssignment(
            Seq.sortWith better candidates,
            fun pair -> [| lines[pair.Left].Key; lines[pair.Right].Key |]
        )

    /// Positions that two or more positions of another source add up to by quantity, where the legs
    /// also meet the same tolerance for total market value and implied price.
    static member PositionSplits
        (lines: PositionLine array, tolerances: PositionTolerance array, maxLegs: int, maxCandidates: int)
        =
        let accept rule anchor =
            Func<int array, bool>(fun legs ->
                let quantity = legs |> Array.fold (fun sum leg -> sum + lines[leg].Quantity) 0m
                let marketValue = legs |> Array.fold (fun sum leg -> sum + lines[leg].MarketValue) 0m

                abs (lines[anchor].MarketValue - marketValue)
                <= tolerances[rule].AllowedMarketValue lines[anchor].MarketValue
                && (quantity = 0m
                    || abs ((marketValue / quantity) - lines[anchor].Price)
                       <= tolerances[rule].AllowedPrice lines[anchor].Price))

        splits
            lines.Length
            (fun i -> lines[i].Key)
            (fun i -> lines[i].Id)
            (fun i -> lines[i].SnapshotId)
            (fun i -> lines[i].SourceOrder)
            (fun i -> lines[i].Quantity)
            tolerances.Length
            (fun rule _ -> tolerances[rule].Quantity)
            (fun _ anchor leg -> ordinal.Equals(lines[anchor].Currency, lines[leg].Currency))
            accept
            maxLegs
            maxCandidates

    /// Equal amounts in the same accounting period. When only two sources agree, a shared reference
    /// wins, then the closest posting times, then the lowest ids.
    static member ExactCash(lines: CashLine array) =
        let groups = List<int array>()
        let candidates = List<struct (int * int)>()

        let sameAmount =
            [| 0 .. lines.Length - 1 |]
            |> Array.groupBy (fun i -> struct (lines[i].Amount, lines[i].Period))
            |> Array.filter (fun (_, rows) -> rows.Length > 1)
            |> Array.sortBy fst

        for _, rows in sameAmount do
            match rows |> Seq.distinctBy (fun i -> lines[i].SnapshotId) |> Seq.length with
            | 1 -> ()
            | 2 ->
                for i in 0 .. rows.Length - 1 do
                    for j in i + 1 .. rows.Length - 1 do
                        let first = lines[rows[i]]
                        let second = lines[rows[j]]

                        if not (ordinal.Equals(first.SnapshotId, second.SnapshotId)) then
                            candidates.Add(
                                if first.SourceOrder <= second.SourceOrder then
                                    struct (rows[i], rows[j])
                                else
                                    struct (rows[j], rows[i])
                            )
            | _ ->
                rows
                |> rounds (fun i -> lines[i].Id) (fun i -> lines[i].SnapshotId) (fun i -> lines[i].SourceOrder)
                |> groups.AddRange

        let ranked =
            candidates
            |> Seq.map (fun (struct (left, right)) ->
                let shared = sharedReference lines[left] lines[right] <> SharedReference.None
                let apart = abs (lines[right].PostedAt - lines[left].PostedAt).Ticks
                struct (left, right, shared, apart))

        let better (struct (leftA, rightA, sharedA, apartA)) (struct (leftB, rightB, sharedB, apartB)) =
            if sharedA <> sharedB then (if sharedA then -1 else 1)
            elif apartA <> apartB then compare (apartA: int64) apartB
            else
                match ordinal.Compare(lines[leftA].Id, lines[leftB].Id) with
                | 0 -> ordinal.Compare(lines[rightA].Id, lines[rightB].Id)
                | order -> order

        { Groups = groups.ToArray()
          Pairs =
            ReconciliationMatching.SelectAssignment(
                Seq.sortWith better ranked,
                fun (struct (left, right, _, _)) -> [| lines[left].Key; lines[right].Key |]
            )
            |> Seq.map (fun (struct (left, right, _, _)) -> struct (left, right))
            |> Seq.toArray }

    /// All candidate pairs within tolerance: lowest score, then smallest amount difference, then closest
    /// posting times, then lowest ids. The score weighs amount 70% and time 30%, each as a share of
    /// tolerance, less 0.2 for a shared reference. A window of a day or longer also admits rows that
    /// many business days apart. Lines must be sorted by amount.
    static member CashCandidates(lines: CashLine array, tolerances: CashTolerance array, businessDays: Func<DateOnly, DateOnly, int>) =
        let candidates = List<CashPair>()

        // No tolerance can allow a larger difference than this, so later rows need not be tried.
        let widest =
            if lines.Length = 0 || tolerances.Length = 0 then
                0m
            else
                let absolute = tolerances |> Seq.map (fun t -> abs t.Absolute) |> Seq.max
                let basisPoints = tolerances |> Seq.map (fun t -> abs (t.BasisPoints.GetValueOrDefault())) |> Seq.max
                let amount = lines |> Seq.map (fun line -> abs line.Amount) |> Seq.max
                Math.Max(absolute, amount * basisPoints / 10_000m)

        for i in 0 .. lines.Length - 1 do
            let mutable j = i + 1

            while j < lines.Length && lines[j].Amount - lines[i].Amount <= widest do
                if not (ordinal.Equals(lines[i].SnapshotId, lines[j].SnapshotId)) then
                    let struct (leftRow, rightRow) =
                        if lines[i].SourceOrder <= lines[j].SourceOrder then struct (i, j) else struct (j, i)

                    let left = lines[leftRow]
                    let right = lines[rightRow]
                    let apart = right.PostedAt - left.PostedAt
                    let byClock rule = tolerances[rule].Allows(left.Amount, right.Amount, apart)

                    let rule =
                        firstRule tolerances.Length (fun rule ->
                            byClock rule
                            || (withinBusinessDays businessDays (tolerances[rule].SettlementWindow.Duration()) left right
                                && tolerances[rule].Allows(left.Amount, right.Amount, TimeSpan.Zero)))

                    if rule >= 0 then
                        let allowed = tolerances[rule].AllowedFor left.Amount
                        let amountDelta = abs (right.Amount - left.Amount)
                        let windowMinutes = abs tolerances[rule].SettlementWindow.TotalMinutes
                        let amountShare = if allowed = 0m then 0m else amountDelta / allowed

                        // Rows admitted by business day are past the wall-clock window, so cap their share.
                        let timeShare =
                            if windowMinutes = 0.0 then
                                0m
                            else
                                Math.Min(1m, decimal (abs apart.TotalMinutes / windowMinutes))

                        let bonus = if sharedReference left right = SharedReference.None then 0m else 0.2m

                        candidates.Add
                            { Left = leftRow
                              Right = rightRow
                              Rule = rule
                              Score = Math.Max(0m, (0.7m * amountShare) + (0.3m * timeShare) - bonus)
                              AmountDelta = amountDelta
                              Allowed = allowed
                              ByBusinessDay = not (byClock rule) }

                j <- j + 1

        let ticksApart (pair: CashPair) =
            abs (lines[pair.Right].PostedAt - lines[pair.Left].PostedAt).Ticks

        let better (a: CashPair) (b: CashPair) =
            match compare a.Score b.Score with
            | 0 ->
                match compare a.AmountDelta b.AmountDelta with
                | 0 ->
                    match compare (ticksApart a) (ticksApart b) with
                    | 0 ->
                        match ordinal.Compare(lines[a.Left].Id, lines[b.Left].Id) with
                        | 0 -> ordinal.Compare(lines[a.Right].Id, lines[b.Right].Id)
                        | order -> order
                    | order -> order
                | order -> order
            | order -> order

        candidates |> Seq.sortWith better |> Seq.toArray

    /// The canonical best-first assignment remains unchanged. Diagnostics inspect the same ranking.
    static member CashPairs(lines: CashLine array, tolerances: CashTolerance array, businessDays: Func<DateOnly, DateOnly, int>) =
        ReconciliationMatching.SelectAssignment(
            SnapshotMatching.CashCandidates(lines, tolerances, businessDays),
            fun pair -> [| lines[pair.Left].Key; lines[pair.Right].Key |]
        )

    /// Cash rows that two or more rows of another source add up to, all inside the settlement window.
    static member CashSplits
        (
            lines: CashLine array,
            tolerances: CashTolerance array,
            businessDays: Func<DateOnly, DateOnly, int>,
            maxLegs: int,
            maxCandidates: int
        ) =
        let withinWindow rule anchor leg =
            let window = tolerances[rule].SettlementWindow.Duration()

            (lines[leg].PostedAt - lines[anchor].PostedAt).Duration() <= window
            || withinBusinessDays businessDays window lines[anchor] lines[leg]

        splits
            lines.Length
            (fun i -> lines[i].Key)
            (fun i -> lines[i].Id)
            (fun i -> lines[i].SnapshotId)
            (fun i -> lines[i].SourceOrder)
            (fun i -> lines[i].Amount)
            tolerances.Length
            (fun rule anchor -> tolerances[rule].AllowedFor lines[anchor].Amount)
            withinWindow
            (fun _ _ -> null)
            maxLegs
            maxCandidates

    /// Rows that only share a reference, whatever their amounts. A hint for the operator, not a match.
    /// Comments are compared only when there are at most maxCommentRows rows.
    static member ReferencePairs(lines: CashLine array, maxCommentRows: int) =
        let rows =
            [| 0 .. lines.Length - 1 |]
            |> Seq.sortWith (fun a b -> ordinal.Compare(lines[a].Id, lines[b].Id))
            |> Seq.toArray

        let candidates = List<ReferencePair>()

        for i in 0 .. rows.Length - 1 do
            for j in i + 1 .. rows.Length - 1 do
                let first = lines[rows[i]]
                let second = lines[rows[j]]

                if not (ordinal.Equals(first.SnapshotId, second.SnapshotId)) then
                    let shared =
                        match sharedReference first second with
                        | SharedReference.None when rows.Length <= maxCommentRows && commentsOverlap first second ->
                            SharedReference.Comment
                        | reference -> reference

                    if shared <> SharedReference.None then
                        let inOrder = first.SourceOrder <= second.SourceOrder

                        candidates.Add
                            { Left = (if inOrder then rows[i] else rows[j])
                              Right = (if inOrder then rows[j] else rows[i])
                              MatchedOn = shared }

        let byIds (a: ReferencePair) (b: ReferencePair) =
            match ordinal.Compare(lines[a.Left].Id, lines[b.Left].Id) with
            | 0 -> ordinal.Compare(lines[a.Right].Id, lines[b.Right].Id)
            | order -> order

        ReconciliationMatching.SelectAssignment(
            Seq.sortWith byIds candidates,
            fun pair -> [| lines[pair.Left].Key; lines[pair.Right].Key |]
        )
