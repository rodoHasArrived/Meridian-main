/// Pure source selection. The store has already applied the knowledge cutoff.
/// Historical receipt reads must never run this policy again.
module Meridian.FSharp.Pricing.PriceSelection

open System
open System.Collections.Generic
open Meridian.Contracts.SecurityMaster

[<Literal>]
let PolicyVersion = 2

/// This tolerance only annotates evidence. It cannot change the hierarchy or authorize a close.
[<Literal>]
let AdvisoryTolerancePercent = 1.0m

type private Source =
    | Conflict of SecurityRawPriceDto array
    | Observation of SecurityRawPriceDto

let private sourceKey (id: string) = id.Trim()
let private sameSource (a: string) (b: string) =
    StringComparer.OrdinalIgnoreCase.Equals(sourceKey a, sourceKey b)

let private compareSource (a: string) (b: string) = StringComparer.Ordinal.Compare(a,b)

let private validUnit (p: SecurityRawPriceDto) =
    p.Unit <> SecurityPriceUnit.Unspecified && Enum.IsDefined p.Unit

// Retain only ties at the latest eligible instant. Never fall back to a superseded
// value when the most recent observations disagree.
let private normalize (prices: seq<SecurityRawPriceDto>) asOf =
    let latest = Dictionary<string, ResizeArray<SecurityRawPriceDto>>(StringComparer.OrdinalIgnoreCase)
    for p in prices do
        if not (isNull p) && not (String.IsNullOrWhiteSpace p.SourceId) &&
           p.PriceAsOf <> DateTimeOffset.MinValue && p.PriceAsOf <= asOf then
            let key = sourceKey p.SourceId
            let mutable rows = Unchecked.defaultof<ResizeArray<SecurityRawPriceDto>>
            if latest.TryGetValue(key, &rows) then
                if p.PriceAsOf > rows.[0].PriceAsOf then rows.Clear()
                if rows.Count = 0 || p.PriceAsOf = rows.[0].PriceAsOf then rows.Add p
            else latest.Add(key, ResizeArray [p])

    let tieKey (p: SecurityRawPriceDto) =
        let quotation =
            if isNull p.Quotation then None
            else
                let q = p.Quotation
                Some (q.Basis,q.Convention,q.Status,q.SettlementDate,q.SettlementBasis)
        p.Price,p.Unit,p.PriceAsOf.Offset,p.QuoteCurrency,quotation
    // Numerically equal decimals can serialize with different scales. Resolve
    // ties explicitly to retain the most precise representation on every replay.
    let representation (price: decimal) = -(int price.Scale), Decimal.IsNegative price
    let result = Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase)
    for KeyValue(key,rows) in latest do
        let sorted =
            rows |> Seq.sortWith (fun a b ->
                let order = compareSource a.SourceId b.SourceId
                if order <> 0 then order
                else
                    let byValue = compare (tieKey a) (tieKey b)
                    if byValue <> 0 then byValue else compare (representation a.Price) (representation b.Price))
            |> Seq.toArray
        let basis (p: SecurityRawPriceDto) = p.Price,p.Unit,p.Quotation,p.QuoteCurrency
        result.Add(key, if sorted |> Array.forall (fun p -> basis p = basis sorted.[0])
                        then Observation sorted.[0] else Conflict sorted)
    result

let private observations (sources: Dictionary<string, Source>) =
    let eligible = Dictionary<string,SecurityRawPriceDto>(StringComparer.OrdinalIgnoreCase)
    for KeyValue(key,value) in sources do
        match value with
        | Observation price -> eligible.Add(key,price)
        | Conflict _ -> ()
    eligible

[<CompiledName("LatestEligible")>]
let latestEligible prices asOf = normalize prices asOf |> observations

let private comparable securityCurrency (selected: SecurityRawPriceDto) (p: SecurityRawPriceDto) =
    let currency (x: SecurityRawPriceDto) = if isNull x.QuoteCurrency then securityCurrency else x.QuoteCurrency
    p.Unit = selected.Unit && SecurityPriceQuotationEvidence.IsValidFor(p.Unit, p.Quotation) &&
        currency p = currency selected &&
        SecurityPriceQuotationEvidence.EconomicallyComparable(p.Quotation,selected.Quotation)

let private deviation (price: decimal) (reference: decimal) =
    if reference = 0m then None
    else
        try
            let gap = price - reference
            // Dividing first can erase a one-unit difference at Decimal.MaxValue.
            if abs gap <= Decimal.MaxValue / 100m then Some (gap * 100m / reference)
            else Some (gap / reference * 100m)
        with :? OverflowException -> None

let private median (values: decimal array) =
    if values.Length = 0 then None
    else
        Array.sortInPlace values
        let i = values.Length / 2
        if values.Length % 2 = 1 then Some values.[i]
        else
            let lo, hi = values.[i-1],values.[i]
            Some (if lo <= Decimal.MaxValue - hi then (lo + hi) / 2m else lo + (hi - lo) / 2m)

type private Assessment =
    | Excluded of string
    | Eligible of ageDays:int * stale:bool

let private assess securityId account hierarchy (price: SecurityRawPriceDto) asOf =
    let result = StaleMarkPolicy.Evaluate(securityId,account,hierarchy,price.SourceId,price.PriceAsOf,asOf)
    match result.Outcome with
    | MarkFreshness.Fresh | MarkFreshness.Stale ->
        Eligible(result.AgeDays.Value, result.Outcome = MarkFreshness.Stale)
    | _ -> Excluded result.Reason

type PriceDecision =
    | Unavailable
    | Rejected
    | RequiresReview
    | Accepted

type Selection = {
    Decision: PriceDecision
    Selected: SecurityRawPriceDto
    IsStale: bool
    AgeDays: int
    Comparisons: SecurityComparisonPriceDto array
    Evidence: PriceSelectionEvidenceDto
}

/// One hierarchy definition for admission, explicit observation choice and selection.
/// Empty lists clear a configuration. They cannot select an observation.
[<CompiledName("ValidHierarchy")>]
let validHierarchy (hierarchy: SecurityPricingHierarchyDto) =
    let sources = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let priorities = HashSet<int>()
    not (isNull hierarchy || isNull hierarchy.Entries) &&
    (hierarchy.Entries |> Seq.forall (fun e ->
        not (isNull e) && e.MaxDaysStale >= 0 && priorities.Add e.Priority &&
        not (String.IsNullOrWhiteSpace e.SourceId) && sources.Add(sourceKey e.SourceId)))

/// Compare only positive, fresh, configured sources on the selected quotation basis.
/// Off-hierarchy sources still appear in legacy comparisons and close dispersion checks.
[<CompiledName("Evaluate")>]
let evaluate securityId account (securityCurrency: string) (hierarchy: SecurityPricingHierarchyDto) (prices: seq<SecurityRawPriceDto>)
             (asOf: DateTimeOffset) (tolerancePercent: decimal) =
    if tolerancePercent < 0m then invalidArg (nameof tolerancePercent) "Tolerance cannot be negative."
    let sources = normalize prices asOf
    let latest = observations sources
    let hierarchyIssue =
        if isNull hierarchy then Some "MissingHierarchy"
        elif not (validHierarchy hierarchy) then Some "InvalidHierarchy"
        elif hierarchy.AsOf > asOf then Some "HierarchyNotEffective"
        else None
    let ranked =
        if hierarchyIssue.IsSome then [||]
        else
            hierarchy.Entries
            |> Seq.sortWith (fun a b ->
                let byRank = compare a.Priority b.Priority
                if byRank <> 0 then byRank else compareSource a.SourceId b.SourceId)
            |> Seq.toArray
    let outcomes = Dictionary<string,Assessment>(StringComparer.OrdinalIgnoreCase)
    for entry in ranked do
        let key = sourceKey entry.SourceId
        outcomes.[key] <-
            match sources.TryGetValue key with
            | false,_ -> Excluded "Missing"
            | true,Conflict _ -> Excluded "ConflictingObservations"
            | true,Observation p when not (validUnit p) -> Excluded "InvalidUnit"
            | true,Observation p when not (SecurityPriceQuotationEvidence.IsValidFor(p.Unit, p.Quotation)) -> Excluded "InvalidQuotation"
            | true,Observation p -> assess securityId account hierarchy p asOf
    let candidates =
        ranked |> Array.choose (fun entry ->
            let key = sourceKey entry.SourceId
            match outcomes.[key] with
            | Eligible(age,stale) -> Some (latest.[key],age,stale)
            | Excluded _ -> None)
    let chosen =
        candidates |> Array.tryFind (fun (_,_,stale) -> not stale)
        |> Option.orElseWith (fun () -> Array.tryHead candidates)
    let selected,age,stale = chosen |> Option.defaultValue (null,0,false)
    let isSelected (p: SecurityRawPriceDto) = not (isNull selected) && sameSource selected.SourceId p.SourceId
    let comparisons =
        latest.Values
        |> Seq.filter (fun p -> not (isSelected p))
        |> Seq.sortWith (fun a b -> compareSource a.SourceId b.SourceId)
        |> Seq.map (fun p ->
            let diff =
                if isNull selected || not (comparable securityCurrency selected p) then Nullable()
                else deviation p.Price selected.Price |> Option.map (fun x -> Math.Round(x,4)) |> Option.toNullable
            SecurityComparisonPriceDto(p.SourceId,p.Price,p.PriceAsOf,diff,p.Unit,Quotation=p.Quotation,QuoteCurrency=p.QuoteCurrency))
        |> Seq.toArray
    // Two matching prices in a foreign currency do not make a usable risk
    // reference. Preserve the selected raw observation for the valuation guard.
    let unsupportedCurrency =
        not (isNull selected) &&
        (not (Iso4217Currencies.IsRecognized(ProviderCurrencyCodes.Canonicalize securityCurrency)) ||
         not (isNull (SecurityPriceCurrency.Express(selected.Price, selected.Unit, selected.QuoteCurrency, securityCurrency).Blocker)))
    let freshComparable =
        candidates |> Array.choose (fun (p,_,old) ->
            if unsupportedCurrency || old || p.Price <= 0m || not (comparable securityCurrency selected p) then None else Some p.Price)
    let reference = median freshComparable
    let rows = ResizeArray<PriceSourceEvidenceDto>()
    let mutable concerns = false
    let add source (price: SecurityRawPriceDto) reason =
        let diff =
            if isNull price || isNull selected || not (comparable securityCurrency selected price) then None
            else reference |> Option.bind (deviation price.Price)
        let flag =
            match reason, diff with
            | ("Selected" | "LowerPriority"),Some d -> abs d > tolerancePercent
            | ("Selected" | "LowerPriority"),None -> true
            | _ -> false
        if flag || reason = "ConflictingObservations" || reason = "InvalidUnit" ||
           reason = "Incomparable" || reason = "NonPositive" || reason = "InvalidQuotation" ||
           reason = "UnsupportedCurrency" then concerns <- true
        rows.Add(PriceSourceEvidenceDto(source, price, reason, Option.toNullable diff, flag))
    for entry in ranked do
        let key = sourceKey entry.SourceId
        match sources.TryGetValue key, outcomes.[key] with
        | (false,_),_ -> add key null "Missing"
        | (true,Conflict group),_ -> for p in group do add p.SourceId p "ConflictingObservations"
        | (true,Observation p),Excluded reason -> add p.SourceId p reason
        | (true,Observation p),Eligible(_,old) ->
            let reason =
                if p.Price <= 0m then "NonPositive"
                elif old then if isSelected p then "StaleFallback" else "Stale"
                elif unsupportedCurrency && comparable securityCurrency selected p then "UnsupportedCurrency"
                elif isSelected p then "Selected"
                elif not (comparable securityCurrency selected p) then "Incomparable"
                else "LowerPriority"
            add p.SourceId p reason
    let outside =
        sources.Values
        |> Seq.collect (function Observation p -> [|p|] | Conflict rows -> rows)
        |> Seq.filter (fun p -> not (outcomes.ContainsKey(sourceKey p.SourceId)))
        |> Seq.sortWith (fun a b -> compareSource a.SourceId b.SourceId)
    let outsideReason = defaultArg hierarchyIssue "OutsideHierarchy"
    for p in outside do add p.SourceId p outsideReason
    let decision =
        if isNull selected then (if sources.Count = 0 || ranked.Length = 0 then Unavailable else Rejected)
        elif stale || concerns || freshComparable.Length < 2 then RequiresReview
        else Accepted
    let confidence =
        match decision with
        | Unavailable | Rejected -> "None"
        | RequiresReview -> "Low"
        | Accepted when freshComparable.Length >= 3 -> "High"
        | Accepted -> "Moderate"
    { Selected = selected; IsStale = stale; AgeDays = age; Decision = decision
      Comparisons = comparisons
      Evidence = PriceSelectionEvidenceDto(PolicyVersion, string decision, confidence, tolerancePercent,
                                            Option.toNullable reference, freshComparable.Length, rows.ToArray()) }
