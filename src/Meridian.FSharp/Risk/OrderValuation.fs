namespace Meridian.FSharp.Risk

open System
open System.Globalization
open Meridian.Contracts.SecurityMaster
open Meridian.Execution.Sdk
open Meridian.Execution.Services

/// Determines which observations the C# adapter must obtain before valuing the order.
[<Struct; RequireQualifiedAccess>]
type ValuationBasis =
    | BrokerNotional of Amount: decimal
    | Units
    | FaceValue
    | Contract of Multiplier: decimal
    | Package

module OrderValuation =
    let IsOccOptionSymbol (symbol: string) =
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol) |> fst

    let Classify (request: OrderRequest) =
        let package = not (isNull request.Legs) && request.Legs.Count > 0
        // The gateway's face-value marker overrides client-supplied option identity and
        // broker dollar metadata. A package is always routed as its constituent legs.
        if not package && OrderSizingMetadata.UsesFaceValuePercentageOfPar request.Metadata then
            ValuationBasis.FaceValue
        else
            let routed = BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity)
            if routed.HasValue then ValuationBasis.BrokerNotional routed.Value
            elif package then ValuationBasis.Package
            elif not (isNull request.OptionContract) then
                ValuationBasis.Contract (OptionContractSizing.ResolveMultiplier request.OptionContract)
            elif IsOccOptionSymbol request.Symbol then
                ValuationBasis.Contract OptionContractSizing.DefaultContractMultiplier
            else ValuationBasis.Units

    let private quotedPrice (request: OrderRequest) =
        if request.LimitPrice.HasValue then request.LimitPrice else request.StopPrice

    // A leg's own market outranks the net combination price. A present but invalid live
    // quote cannot be replaced by the package debit or silently omitted from gross.
    let private contractValue (request: OrderRequest) ratio multiplier (live: Nullable<decimal>) snapshot =
        let price =
            if live.HasValue then live
            elif snapshot > 0m then Nullable snapshot
            else quotedPrice request
        if price.HasValue && price.Value > 0m then
            Nullable (abs request.Quantity * abs ratio * price.Value * multiplier)
        else Nullable()

    let MeasureLeg (request: OrderRequest, leg: OrderLeg, live, snapshot) =
        // A missing quote for an unknown side cannot authorize a package-price
        // fallback, even for legacy callers that bypass structural admission.
        if not (Enum.IsDefined request.Side && Enum.IsDefined leg.Side) then Nullable()
        else
            let contract = if isNull leg.OptionContract then request.OptionContract else leg.OptionContract
            contractValue request leg.RatioQuantity (OptionContractSizing.ResolveMultiplier contract) live snapshot

    let Measure (request: OrderRequest, basis, live: Nullable<decimal>, snapshot: decimal) =
        match basis with
        | _ when not (Enum.IsDefined request.Side) -> Nullable()
        | ValuationBasis.BrokerNotional amount -> Nullable amount
        | ValuationBasis.Package -> Nullable() // Cannot value a package from the top-level price.
        | ValuationBasis.Contract multiplier -> contractValue request 1m multiplier live snapshot
        | ValuationBasis.Units | ValuationBasis.FaceValue ->
            let mark = if live.HasValue && live.Value > 0m then live.Value else snapshot
            let stated = (quotedPrice request).GetValueOrDefault()
            // A buy limit caps the fill. A sell floor or stop trigger requires a market
            // reference and must never understate the cost of execution at the mark.
            let capped = request.Side = OrderSide.Buy && request.LimitPrice.GetValueOrDefault() > 0m
            if not capped && mark <= 0m then Nullable()
            else
                let price = if capped then stated else max stated mark
                // Scale before multiplying so a representable par value cannot overflow.
                let unitPrice = if basis = ValuationBasis.FaceValue then price / 100m else price
                Nullable (abs request.Quantity * unitPrice)

    /// An amendment's existing reservation is already in the portfolio. A per-order
    /// ceiling still measures the full amended amount even if this delta is zero.
    let Increment (request: OrderRequest) =
        if isNull request.Metadata then Nullable()
        else
            match request.Metadata.TryGetValue RiskEscalationMetadata.IncrementalNotionalMetadataKey with
            | true, raw ->
                match Decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture) with
                | true, value when value >= 0m -> Nullable value
                | _ -> Nullable()
            | _ -> Nullable()

    /// A package has no single direction. Without one, the projection adds gross.
    let Signed (request: OrderRequest, amount: Nullable<decimal>) =
        if not amount.HasValue || (not (isNull request.Legs) && request.Legs.Count > 1) then Nullable()
        else
            match request.Side with
            | OrderSide.Buy -> amount
            | OrderSide.Sell -> Nullable (-amount.Value)
            | _ -> Nullable()
