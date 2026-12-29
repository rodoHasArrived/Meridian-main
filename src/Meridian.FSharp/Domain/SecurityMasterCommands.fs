namespace Meridian.FSharp.Domain

open System
open System.Text.Json
open Meridian.Contracts.SecurityMaster

type CreateSecurity = {
    SecurityId: SecurityId
    Common: CommonTerms
    Identifiers: Identifier list
    Kind: SecurityKind
    EffectiveFrom: DateTimeOffset
    Provenance: Provenance
}

type AmendTerms = {
    SecurityId: SecurityId
    ExpectedVersion: int64
    Common: CommonTerms option
    Kind: SecurityKind option
    IdentifiersToAdd: Identifier list
    IdentifiersToExpire: Identifier list
    EffectiveFrom: DateTimeOffset
    Provenance: Provenance
}

type DeactivateSecurity = {
    SecurityId: SecurityId
    ExpectedVersion: int64
    EffectiveTo: DateTimeOffset
    Provenance: Provenance
}

type SecurityValidationError = {
    Code: string
    Message: string
}

[<RequireQualifiedAccess>]
module SecurityMaster =
    let private error code message =
        { Code = code; Message = message }

    let private require condition validationError =
        if condition then [] else [ validationError ]

    let private requireNotBlank code fieldName value =
        require
            (not (String.IsNullOrWhiteSpace value))
            (error code $"{fieldName} must not be blank.")

    let private validateCommonTerms (common: CommonTerms) =
        []
        @ requireNotBlank "display_name_required" "DisplayName" common.DisplayName
        @ requireNotBlank "currency_required" "Currency" common.Currency
        @ require (common.RoundLotSize |> Option.forall (fun size -> size > 0))
            (error "round_lot_invalid" "RoundLotSize must be positive.")

    /// Write-only. Normalization upper-cases the currency, which turns GBp (pence) into GBP, and it
    /// also runs when stored events replay, so it cannot change. A new command that states such a
    /// code is refused instead. This is never applied to a stored record.
    let private validateStatedCurrencyUnit (common: CommonTerms) =
        []
        @ require (not (ProviderCurrencyCodes.FoldsToMajorUnit common.Currency))
            (error
                "currency_minor_unit"
                $"Currency '{common.Currency}' names a minor unit and would be stored as its major currency. For a security quoted in pence use {ProviderCurrencyCodes.PenceSterling}; otherwise state the major currency.")

    let private validateProvenance (provenance: Provenance) =
        []
        @ requireNotBlank "source_system_required" "SourceSystem" provenance.SourceSystem
        @ requireNotBlank "updated_by_required" "UpdatedBy" provenance.UpdatedBy

    /// The CustomAsset envelope rules, over the three values CustomAssetTerms and the
    /// profile-envelope module both carry. ADR-027 stage 3 (S3-E4) moved them onto the
    /// definition surface when the envelope gained its module home.
    let private validateProfileEnvelope (customProfileId: string) (profileVersion: int) (termsJson: string) =
        // Write-path envelope validation: the DOCUMENT must declare the governance envelope the
        // schema requires (numeric profileVersion, object-valued profileFields), so a tolerant
        // read-side default can never let an incomplete envelope become a canonical record.
        // Reads stay tolerant — this validation runs only on create/amend commands.
        let envelopeErrors =
            if String.IsNullOrWhiteSpace termsJson then
                []
            else
                try
                    use document = JsonDocument.Parse termsJson
                    let root = document.RootElement
                    if root.ValueKind <> JsonValueKind.Object then
                        [ error "custom_asset_terms_invalid" "CustomAsset terms must be a JSON object." ]
                    else
                        []
                        @ (let namesSecuritizedProduct (element: JsonElement) =
                               [ "category"; "subType"; "accountingClassification" ]
                               |> List.exists (fun key ->
                                   match element.TryGetProperty key with
                                   | true, value when value.ValueKind = JsonValueKind.String ->
                                       Meridian.Contracts.SecurityMaster.SecurityCanonicalAssetHomes.IsSecuritizedLabel(value.GetString())
                                   | _ -> false)
                           let noncanonical =
                               namesSecuritizedProduct root
                               || (match root.TryGetProperty "profileFields" with
                                   | true, fields when fields.ValueKind = JsonValueKind.Object -> namesSecuritizedProduct fields
                                   | _ -> false)
                           let resolvesToStructuredCredit =
                               not (String.IsNullOrWhiteSpace customProfileId)
                               && (match Meridian.Contracts.SecurityMaster.SecurityAssetPackRegistry.ProfileAssetClasses.TryGetValue customProfileId with
                                   | true, assetClass -> assetClass = "StructuredCredit"
                                   | _ -> false)
                           require (not noncanonical || resolvesToStructuredCredit)
                               (error "custom_asset_securitized_noncanonical" "Securitized products must resolve to StructuredCredit through a reclassifying profile or a first-class StructuredCredit definition."))
                        @ (match root.TryGetProperty "profileVersion" with
                           | true, value when value.ValueKind = JsonValueKind.Number ->
                               // A JSON number is not enough: a fractional value such as 1.5
                               // would pass here, persist verbatim in the canonical document,
                               // and then read back through the tolerant default as version 1.
                               // Require an actual positive integer on the write path.
                               (match value.TryGetInt32() with
                                | true, version when version > 0 -> []
                                | _ ->
                                    [ error
                                          "custom_asset_profile_version_invalid"
                                          "CustomAsset terms profileVersion must be a positive integer." ])
                           | _ -> [ error "custom_asset_profile_version_missing" "CustomAsset terms must declare a numeric profileVersion." ])
                        @ (match root.TryGetProperty "profileFields" with
                           | true, value when value.ValueKind = JsonValueKind.Object -> []
                           | _ -> [ error "custom_asset_profile_fields_missing" "CustomAsset terms must declare an object-valued profileFields." ])
                with :? JsonException ->
                    [ error "custom_asset_terms_invalid" "CustomAsset terms must be valid JSON." ]

        []
        @ requireNotBlank "custom_asset_profile_required" "CustomProfileId" customProfileId
        @ require (profileVersion > 0)
            (error "custom_asset_profile_version_invalid" "CustomAsset ProfileVersion must be greater than zero.")
        @ requireNotBlank "custom_asset_terms_required" "TermsJson" termsJson
        @ envelopeErrors

    // ── ADR-027 stage 2 (S2-B1): the validation surface over the economic definition ────────────
    //
    // validateDefinitionTerms re-expresses, over SecurityTermModules, every validateKindTerms rule
    // whose subject data has a module home under SecurityMasterLegacyUpgrade.termsFromKind. Rules
    // are gated by the classification's TypeName exactly as validateKindTerms is gated by the kind
    // case, so the two validators agree code-for-code on the expressible set — the equivalence the
    // stage-2 tests pin per class. Rules whose data had no module home stayed with a codec-side
    // remainder until the stage-3 contraction gave every per-class field a shared module; the
    // remainder's rules then moved here, and it no longer exists.

    let private moduleString (value: string option) = value |> Option.defaultValue String.Empty

    let private validateDefinitionTerms (typeName: string) (modules: SecurityTermModules) =
        // Shared modules make formerly mandatory per-class fields optional for other classes.
        // Presence remains mandatory here; zero, Guid.Empty and MinValue keep their old value rules.
        let requireSupplied field supplied =
            require supplied (error "required_module_value_missing" (sprintf "%s.%s must be supplied." typeName field))
        let maturityDate = modules.Maturity |> Option.bind (fun m -> m.MaturityDate)
        let effectiveDate = modules.Maturity |> Option.bind (fun m -> m.EffectiveDate)
        let issueDate = modules.Maturity |> Option.bind (fun m -> m.IssueDate)
        let couponRate = modules.Coupon |> Option.bind (fun c -> c.CouponRate)
        let discountRate = modules.Discount |> Option.bind (fun d -> d.DiscountRate)
        let yieldRate = modules.Discount |> Option.bind (fun d -> d.YieldRate)
        let issuerName = modules.Issuer |> Option.bind (fun i -> i.IssuerName)
        let requireOrderedWhenBoth earlier later validationError =
            require
                (match earlier, later with
                 | Some earlierDate, Some laterDate -> earlierDate <= laterDate
                 | _ -> true)
                validationError
        let contractMultiplier = modules.TradingParameters |> Option.bind (fun t -> t.ContractMultiplier)
        let optionRight = moduleString (modules.Exercise |> Option.bind (fun e -> e.OptionRight))
        let strikePrice = modules.Exercise |> Option.bind (fun e -> e.StrikePrice)
        let isOneOf (values: string list) (value: string) =
            values |> List.exists (fun candidate -> String.Equals(candidate, value, StringComparison.OrdinalIgnoreCase))
        let baseCurrency = moduleString (modules.CurrencyPair |> Option.bind (fun p -> p.BaseCurrency))
        let quoteCurrency = moduleString (modules.CurrencyPair |> Option.bind (fun p -> p.QuoteCurrency))
        let pairDiffers = not (String.Equals(baseCurrency, quoteCurrency, StringComparison.OrdinalIgnoreCase))
        let forwardRate = modules.CurrencyPair |> Option.bind (fun p -> p.ForwardRate)
        let notional = modules.Notional |> Option.bind (fun n -> n.Notional)
        let committedAmount = modules.Notional |> Option.bind (fun n -> n.CommittedAmount)
        let unfundedAmount = modules.Notional |> Option.bind (fun n -> n.UnfundedAmount)
        let valuation = modules.PrivateAssetValuation
        // Covenant entries are shared by the two loan classes that carry them.
        let covenantErrors =
            modules.LoanCovenants
            |> Option.map (fun covenants -> covenants.Entries)
            |> Option.defaultValue []
            |> List.collect (fun covenant ->
                []
                @ requireNotBlank "covenant_type_required" "CovenantType" covenant.CovenantType
                @ requireNotBlank "covenant_threshold_required" "Threshold" covenant.Threshold)
        match typeName with
        | "FxSpot" ->
            []
            @ requireNotBlank "fx_base_currency_required" "BaseCurrency" baseCurrency
            @ requireNotBlank "fx_quote_currency_required" "QuoteCurrency" quoteCurrency
            @ require pairDiffers (error "fx_currency_pair_invalid" "BaseCurrency and QuoteCurrency must differ.")
        | "CryptoCurrency" ->
            []
            @ requireNotBlank "crypto_base_currency_required" "BaseCurrency" baseCurrency
            @ requireNotBlank "crypto_quote_currency_required" "QuoteCurrency" quoteCurrency
            @ require pairDiffers (error "crypto_currency_pair_invalid" "BaseCurrency and QuoteCurrency must differ.")
        | "Option" ->
            []
            @ requireSupplied "underlyingId" (modules.Exercise |> Option.bind (fun terms -> terms.UnderlyingSecurityId) |> Option.isSome)
            @ requireSupplied "expiry" (maturityDate.IsSome)
            @ requireNotBlank "option_put_call_required" "PutCall" optionRight
            @ require (isOneOf [ "Put"; "Call" ] optionRight)
                (error "option_put_call_invalid" "Option PutCall must be either 'Put' or 'Call'.")
            @ require (strikePrice |> Option.exists (fun strike -> strike > 0m))
                (error "option_strike_invalid" "Option strike must be greater than zero.")
            @ require (contractMultiplier |> Option.exists (fun multiplier -> multiplier > 0m))
                (error "option_multiplier_invalid" "Option multiplier must be greater than zero.")
            // The exercise module holds the style as text, the flat writer writes it verbatim and
            // the option decode reads any spelling but these three as no style, so another spelling
            // would be accepted and then lost on the next read. The match is exact because the
            // reader's is.
            @ require
                (modules.Exercise
                 |> Option.bind (fun terms -> terms.ExerciseStyle)
                 |> Option.forall (fun style -> List.contains style [ "American"; "European"; "Bermudan" ]))
                (error "option_exercise_style_invalid" "Option ExerciseStyle must be American, European or Bermudan when present.")
        | "Future" ->
            []
            @ requireSupplied "expiry" (maturityDate.IsSome)
            @ require (contractMultiplier |> Option.exists (fun multiplier -> multiplier > 0m))
                (error "future_multiplier_invalid" "Future multiplier must be greater than zero.")
            @ requireNotBlank "future_root_symbol_required" "RootSymbol"
                (moduleString (modules.ListingDetail |> Option.bind (fun listing -> listing.RootSymbol)))
            @ requireNotBlank "future_contract_month_required" "ContractMonth"
                (moduleString (modules.ListingDetail |> Option.bind (fun listing -> listing.ContractMonth)))
        | "Swaption" ->
            []
            @ requireSupplied "expiry" (maturityDate.IsSome)
            @ requireSupplied "strikeRate" (modules.Exercise |> Option.bind (fun terms -> terms.StrikeRate) |> Option.isSome)
            @ require (isOneOf [ "Payer"; "Receiver" ] optionRight)
                (error "swaption_payer_receiver_invalid" "Swaption PayerReceiver must be either 'Payer' or 'Receiver'.")
            @ require (modules.Exercise |> Option.bind (fun e -> e.ExerciseStyle) |> Option.forall (isOneOf [ "European"; "American"; "Bermudan" ]))
                (error "swaption_exercise_style_invalid" "Swaption ExerciseStyle must be European, American or Bermudan when present.")
            @ require (notional |> Option.exists (fun amount -> amount > 0m))
                (error "swaption_notional_invalid" "Swaption Notional must be greater than zero.")
            // Expiry is the maturity module's date, and the underlying swap's own dates are its
            // effective date there and the underlying-swap module's maturity.
            @ (let underlyingMaturity = modules.UnderlyingSwap |> Option.map (fun underlying -> underlying.MaturityDate)
               []
               @ requireOrderedWhenBoth maturityDate underlyingMaturity
                   (error "swaption_expiry_invalid" "Swaption Expiry must be on or before UnderlyingMaturityDate.")
               @ require
                   (match effectiveDate, maturityDate, underlyingMaturity with
                    | Some effective, Some expiry, Some underlyingEnd -> expiry <= effective && effective < underlyingEnd
                    | _ -> true)
                   (error "swaption_underlying_dates_invalid" "Swaption UnderlyingEffectiveDate must fall on or after Expiry and before UnderlyingMaturityDate when present."))
        | "Bond" ->
            []
            @ requireSupplied "maturity" (maturityDate.IsSome)
            @ require (couponRate |> Option.forall (fun rate -> rate >= 0m))
                (error "bond_coupon_invalid" "Bond coupon rate must be zero or greater when present.")
            @ (let subclassLabel =
                   modules.DebtClassification |> Option.map (fun debt -> BondSubclass.label debt.Subclass) |> Option.defaultValue String.Empty
               let principal = modules.PrincipalSchedule |> Option.map (fun schedule -> schedule.Payments) |> Option.defaultValue []
               let par = modules.BondRedemption |> Option.bind (fun redemption -> redemption.Par)
               let structure = modules.BondCoupon |> Option.map (fun coupon -> coupon.Structure)
               let steps =
                   match structure with
                   | Some (BondCouponStructure.Step(schedule, _)) -> Some schedule
                   | _ -> None
               []
               @ require (not (Meridian.Contracts.SecurityMaster.SecurityCanonicalAssetHomes.IsSecuritizedLabel subclassLabel))
                   (error "bond_securitized_subclass_noncanonical" "Securitized products must be modeled as StructuredCredit, not Bond.")
               @ require (not (Meridian.Contracts.SecurityMaster.SecurityCanonicalAssetHomes.IsBankLoanLabel subclassLabel))
                   (error "bond_bank_loan_subclass_noncanonical" "Bank loans must be modeled as DirectLoan, not Bond.")
               @ require (principal |> List.forall (fun entry -> entry.Amount > 0m))
                   (error "bond_principal_schedule_invalid" "Bond principal schedule amounts must be greater than zero.")
               @ require
                   (principal
                    |> List.forall (fun entry ->
                        (maturityDate |> Option.forall (fun maturity -> entry.PaymentDate <= maturity))
                        && (issueDate |> Option.forall (fun issued -> entry.PaymentDate >= issued))))
                   (error
                       "bond_principal_schedule_date_invalid"
                       "Bond principal schedule dates must fall on or after IssueDate (when present) and on or before Maturity — out-of-term instalments are silently dropped by cash-flow projections instead of paying down principal.")
               @ require
                   (match par with
                    | Some face -> (principal |> List.sumBy (fun entry -> entry.Amount)) <= face
                    | None -> true)
                   (error
                       "bond_principal_schedule_exceeds_par"
                       "Bond principal schedule amounts must not sum to more than Par — projections cap instalments at the outstanding balance, so an over-committed schedule silently pays less than its persisted amounts.")
               @ require (principal.IsEmpty || par.IsSome)
                   (error
                       "bond_principal_schedule_requires_par"
                       "Bond principal schedules require Par — without a face value, projections substitute a 100-unit basis and cap instalments against it, silently contradicting the persisted contractual amounts.")
               @ require (steps |> Option.forall (fun schedule -> not schedule.IsEmpty))
                   (error
                       "bond_step_schedule_required"
                       "Step-coupon bonds must carry at least one dated step entry — an empty schedule leaves every accrual period without a payable rate.")
               @ require (steps |> Option.forall (List.forall (fun entry -> entry.Rate >= 0m)))
                   (error "bond_step_rate_invalid" "Step-coupon rates must be zero or greater.")
               @ require
                   (steps
                    |> Option.forall (fun schedule ->
                        (schedule |> List.map (fun entry -> entry.EffectiveDate) |> List.distinct |> List.length) = schedule.Length))
                   (error
                       "bond_step_dates_duplicate"
                       "Step-coupon effective dates must be unique — two rates on one date make the payable coupon depend on input ordering.")
               @ require
                   (steps
                    |> Option.forall (List.forall (fun entry ->
                        maturityDate |> Option.forall (fun maturity -> entry.EffectiveDate <= maturity))))
                   (error
                       "bond_step_date_after_maturity"
                       "Step-coupon effective dates must fall on or before Maturity — a step past maturity can never take effect.")
               @ require
                   (match structure with
                    | Some (BondCouponStructure.InflationLinked(realRate, _, _, _, _)) -> realRate >= 0m
                    | _ -> true)
                   (error "bond_inflation_real_rate_invalid" "Inflation-linked real coupon rate must be zero or greater.")
               @ require
                   (match structure with
                    | Some (BondCouponStructure.InflationLinked(_, indexName, _, _, _)) -> not (String.IsNullOrWhiteSpace indexName)
                    | _ -> true)
                   (error "bond_inflation_index_required" "Inflation-linked bonds must name their reference index (e.g. CPI-U).")
               @ require
                   (match structure with
                    | Some (BondCouponStructure.InflationLinked(_, _, baseIndexValue, indexRatio, _)) ->
                        (baseIndexValue |> Option.forall (fun value -> value > 0m))
                        && (indexRatio |> Option.forall (fun ratio -> ratio > 0m))
                    | _ -> true)
                   (error
                       "bond_inflation_index_values_invalid"
                       "Inflation-linked base index value and index ratio must be greater than zero when present — a non-positive ratio zeroes or inverts index-adjusted principal."))
        | "OtherSecurity" ->
            let category =
                modules.ClassificationDetail |> Option.map (fun detail -> detail.Category) |> Option.defaultValue String.Empty
            []
            @ requireNotBlank "other_security_category_required" "Category" category
            @ require (not (Meridian.Contracts.SecurityMaster.SecurityCanonicalAssetHomes.IsSecuritizedLabel category))
                (error "other_security_securitized_noncanonical" "Securitized products must be modeled as StructuredCredit, not OtherSecurity.")
        | "CertificateOfDeposit" ->
            []
            @ requireSupplied "maturity" (maturityDate.IsSome)
            @ requireNotBlank "cd_issuer_required" "IssuerName" (moduleString issuerName)
            @ require (couponRate |> Option.forall (fun rate -> rate >= 0m))
                (error "cd_coupon_invalid" "CertificateOfDeposit CouponRate must be zero or greater when present.")
            @ requireOrderedWhenBoth (modules.Call |> Option.bind (fun c -> c.FirstCallDate)) maturityDate
                (error "cd_callable_date_invalid" "CertificateOfDeposit CallableDate must be on or before Maturity when present.")
        | "Deposit" ->
            []
            @ requireNotBlank "deposit_type_required" "DepositType" (moduleString (modules.Issuer |> Option.bind (fun i -> i.IssuerProgram)))
            @ requireNotBlank "deposit_institution_required" "InstitutionName" (moduleString (modules.Issuer |> Option.bind (fun i -> i.InstitutionName)))
            // InterestRate is signed (negative-rate deposits are legal; owner decision of 2026-11-29).
            // The application validator flags a negative rate as a Warning for review.
        | "MoneyMarketFund" ->
            []
            @ require (modules.Fund |> Option.bind (fun f -> f.WeightedAverageMaturityDays) |> Option.forall (fun days -> days >= 0))
                (error "mmf_wam_invalid" "MoneyMarketFund WeightedAverageMaturityDays must be zero or greater when present.")
        | "CommercialPaper" ->
            []
            @ requireSupplied "maturity" (maturityDate.IsSome)
            @ requireNotBlank "commercial_paper_issuer_required" "IssuerName" (moduleString issuerName)
            @ require (discountRate |> Option.forall (fun rate -> rate >= 0m))
                (error "commercial_paper_discount_rate_invalid" "CommercialPaper DiscountRate must be zero or greater when present.")
        | "TreasuryBill" ->
            []
            @ requireSupplied "maturity" (maturityDate.IsSome)
            @ requireOrderedWhenBoth (modules.Auction |> Option.bind (fun a -> a.AuctionDate)) maturityDate
                (error "treasury_bill_auction_date_invalid" "TreasuryBill AuctionDate must be on or before Maturity when present.")
            @ require (discountRate |> Option.forall (fun rate -> rate >= 0m))
                (error "treasury_bill_discount_rate_invalid" "TreasuryBill DiscountRate must be zero or greater when present.")
        | "Repo" ->
            []
            @ requireSupplied "startDate" (modules.Financing |> Option.bind (fun terms -> terms.OpenDate) |> Option.isSome)
            @ requireSupplied "endDate" (modules.Financing |> Option.bind (fun terms -> terms.CloseDate) |> Option.isSome)
            @ requireNotBlank "repo_counterparty_required" "Counterparty" (moduleString (modules.Financing |> Option.bind (fun f -> f.Counterparty)))
            @ requireOrderedWhenBoth (modules.Financing |> Option.bind (fun f -> f.OpenDate)) (modules.Financing |> Option.bind (fun f -> f.CloseDate))
                (error "repo_date_range_invalid" "Repo StartDate must be on or before EndDate.")
            // RepoRate is signed (repo specials trade below zero; owner decision of 2026-11-29).
            @ require (modules.Financing |> Option.bind (fun f -> f.Haircut) |> Option.forall (fun haircut -> haircut >= 0m))
                (error "repo_haircut_invalid" "Repo Haircut must be zero or greater when present.")
        | "CashSweep" ->
            []
            @ requireNotBlank "cash_sweep_program_required" "ProgramName" (moduleString (modules.Sweep |> Option.bind (fun s -> s.ProgramName)))
            @ requireNotBlank "cash_sweep_vehicle_required" "SweepVehicleType"
                (moduleString (modules.Sweep |> Option.bind (fun s -> s.SweepVehicleType) |> Option.map SweepVehicle.label))
            // YieldRate is signed (negative-yield sweep vehicles; owner decision of 2026-11-29).
        | "StructuredCredit" ->
            let structured = modules.StructuredProduct
            let factorEntries = structured |> Option.map (fun s -> s.FactorScheduleEntries) |> Option.defaultValue []
            []
            @ requireNotBlank "structured_credit_tranche_required" "Tranche" (moduleString (structured |> Option.bind (fun s -> s.TrancheClass)))
            @ requireNotBlank "structured_credit_collateral_required" "CollateralType" (moduleString (structured |> Option.bind (fun s -> s.CollateralType)))
            @ require (structured |> Option.bind (fun s -> s.NotionalBalance) |> Option.exists (fun face -> face > 0m))
                (error "structured_credit_original_face_invalid" "StructuredCredit OriginalFace must be greater than zero.")
            @ require (structured |> Option.bind (fun s -> s.Factor) |> Option.forall (fun factor -> factor >= 0m && factor <= 1m))
                (error "structured_credit_current_factor_invalid" "StructuredCredit CurrentFactor must be between zero and one when present — factors above one project cash flows exceeding the original principal.")
            @ requireNotBlank "structured_credit_coupon_index_required" "CouponOrIndex" (moduleString (modules.FloatingRate |> Option.bind (fun f -> f.ReferenceIndex)))
            @ require (factorEntries |> List.forall (fun entry -> entry.Factor >= 0m && entry.Factor <= 1m))
                (error "structured_credit_factor_schedule_invalid" "StructuredCredit factor schedule factors must be between zero and one — factors above one project cash flows exceeding the original principal.")
            @ require
                (factorEntries |> List.map (fun entry -> entry.AsOfDate) |> List.distinct |> List.length = List.length factorEntries)
                (error
                    "structured_credit_factor_schedule_duplicate_date"
                    "StructuredCredit factor schedule dates must be unique — two factors on the same date make the effective outstanding principal depend on input ordering, and readers keep only one of them.")
            @ require
                (factorEntries
                 |> List.sortBy (fun entry -> entry.AsOfDate)
                 |> List.pairwise
                 |> List.forall (fun (earlier, later) -> later.Factor <= earlier.Factor))
                (error
                    "structured_credit_factor_schedule_not_monotonic"
                    "StructuredCredit factor schedule must be non-increasing in date order — a rising factor would grow outstanding principal, which the factor-paydown workflow treats as invalid retained evidence.")
            @ require
                (match maturityDate with
                 | Some maturity -> factorEntries |> List.forall (fun entry -> entry.AsOfDate <= maturity)
                 | None -> true)
                (error
                    "structured_credit_factor_after_maturity"
                    "StructuredCredit factor schedule observations must fall on or before the retained maturity — a factor decline after the legal final date would emit principal paydowns for a tranche that has already reached term.")
            @ require (structured |> Option.bind (fun s -> s.WeightedAvgCoupon) |> Option.forall (fun coupon -> coupon >= 0m))
                (error "structured_credit_weighted_average_coupon_invalid" "StructuredCredit WeightedAverageCoupon must be zero or greater when present.")
            @ require (structured |> Option.bind (fun s -> s.WeightedAvgMaturityMonths) |> Option.forall (fun months -> months >= 0))
                (error "structured_credit_weighted_average_maturity_invalid" "StructuredCredit WeightedAverageMaturityMonths must be zero or greater when present.")
            @ require (structured |> Option.bind (fun s -> s.WeightedAvgLoanAgeMos) |> Option.forall (fun months -> months >= 0))
                (error "structured_credit_weighted_average_loan_age_invalid" "StructuredCredit WeightedAverageLoanAgeMonths must be zero or greater when present.")
            @ (let attachment = modules.TrancheContract |> Option.bind (fun tranche -> tranche.AttachmentPoint)
               let detachment = modules.TrancheContract |> Option.bind (fun tranche -> tranche.DetachmentPoint)
               let periodEnds =
                   [ modules.TrancheContract |> Option.bind (fun tranche -> tranche.ReinvestmentPeriodEnd)
                     modules.TrancheContract |> Option.bind (fun tranche -> tranche.NonCallPeriodEnd) ]
               []
               @ require (attachment |> Option.forall (fun point -> point >= 0m && point <= 1m))
                   (error "structured_credit_attachment_point_invalid" "StructuredCredit AttachmentPoint must be between zero and one when present — it is a fraction of the deal balance, not a percentage.")
               @ require (detachment |> Option.forall (fun point -> point >= 0m && point <= 1m))
                   (error "structured_credit_detachment_point_invalid" "StructuredCredit DetachmentPoint must be between zero and one when present — it is a fraction of the deal balance, not a percentage.")
               @ require
                   (match attachment, detachment with
                    | Some lower, Some upper -> lower <= upper
                    | _ -> true)
                   (error "structured_credit_attachment_above_detachment" "StructuredCredit AttachmentPoint must not exceed DetachmentPoint — the tranche absorbs losses from attachment up to detachment.")
               @ require
                   (match maturityDate with
                    | Some maturity -> periodEnds |> List.forall (Option.forall (fun date -> date <= maturity))
                    | None -> true)
                   (error "structured_credit_period_after_maturity" "StructuredCredit reinvestment and non-call period ends must fall on or before the retained maturity."))
        | "Commodity" ->
            []
            @ require (modules.TradingParameters |> Option.bind (fun t -> t.ContractMultiplier) |> Option.forall (fun size -> size > 0m))
                (error "commodity_contract_size_invalid" "Commodity ContractSize must be greater than zero when present.")
            @ requireNotBlank "commodity_type_required" "CommodityType"
                (modules.CommodityContract |> Option.map (fun contract -> contract.CommodityType) |> Option.defaultValue String.Empty)
        | "Cfd" ->
            // Leverage maps to MarginRequirementPct = 1/leverage * 100 (zero carried as zero), so
            // leverage > 0 holds exactly when the carried margin percentage is positive.
            []
            @ require (modules.TradingParameters |> Option.bind (fun t -> t.MarginRequirementPct) |> Option.forall (fun margin -> margin > 0m))
                (error "cfd_leverage_invalid" "CFD Leverage must be greater than zero when present.")
            @ requireNotBlank "cfd_underlying_asset_class_required" "UnderlyingAssetClass"
                (modules.UnderlyingExposure |> Option.map (fun exposure -> exposure.UnderlyingAssetClass) |> Option.defaultValue String.Empty)
        | "Warrant" ->
            []
            @ requireSupplied "underlyingId" (modules.Exercise |> Option.bind (fun terms -> terms.UnderlyingSecurityId) |> Option.isSome)
            @ requireNotBlank "warrant_type_required" "WarrantType" optionRight
            @ require (isOneOf [ "Call"; "Put" ] optionRight)
                (error "warrant_type_invalid" "Warrant WarrantType must be either 'Call' or 'Put'.")
            @ require (strikePrice |> Option.forall (fun strike -> strike > 0m))
                (error "warrant_strike_invalid" "Warrant Strike must be greater than zero when present.")
            @ require (contractMultiplier |> Option.forall (fun multiplier -> multiplier > 0m))
                (error "warrant_multiplier_invalid" "Warrant Multiplier must be greater than zero when present.")
        | "CapFloor" ->
            []
            @ requireSupplied "effectiveDate" (effectiveDate.IsSome)
            @ requireSupplied "maturityDate" (maturityDate.IsSome)
            @ requireNotBlank "cap_floor_reference_index_required" "ReferenceIndex" (moduleString (modules.FloatingRate |> Option.bind (fun f -> f.ReferenceIndex)))
            @ require
                (match modules.FloatingRate |> Option.bind (fun f -> f.FloorRate), modules.FloatingRate |> Option.bind (fun f -> f.CapRate) with
                 | Some floor, Some cap -> floor <= cap
                 | _ -> true)
                (error "cap_floor_strike_order_invalid" "CapFloor FloorStrike must be at or below CapStrike when both are present.")
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "cap_floor_date_range_invalid" "CapFloor EffectiveDate must be on or before MaturityDate.")
            @ require (isOneOf [ "Cap"; "Floor"; "Collar" ] optionRight)
                (error "cap_floor_type_invalid" "CapFloor CapFloorType must be Cap, Floor or Collar.")
            @ require (not (isOneOf [ "Cap"; "Collar" ] optionRight) || (modules.FloatingRate |> Option.bind (fun f -> f.CapRate)).IsSome)
                (error "cap_floor_cap_strike_required" "CapFloor CapStrike is required for a Cap or Collar.")
            @ require (not (isOneOf [ "Floor"; "Collar" ] optionRight) || (modules.FloatingRate |> Option.bind (fun f -> f.FloorRate)).IsSome)
                (error "cap_floor_floor_strike_required" "CapFloor FloorStrike is required for a Floor or Collar.")
            @ require (modules.Exercise |> Option.bind (fun e -> e.PremiumAmount) |> Option.forall (fun premium -> premium >= 0m))
                (error "cap_floor_premium_invalid" "CapFloor PremiumAmount must be zero or greater when present.")
            @ require (notional |> Option.exists (fun amount -> amount > 0m))
                (error "cap_floor_notional_invalid" "CapFloor Notional must be greater than zero.")
        | "Swap" ->
            []
            @ requireSupplied "effectiveDate" (effectiveDate.IsSome)
            @ requireSupplied "maturityDate" (maturityDate.IsSome)
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "swap_date_range_invalid" "Swap EffectiveDate must be on or before MaturityDate.")
            @ (let legs = modules.SwapLegs |> Option.map (fun swapLegs -> swapLegs.Legs) |> Option.defaultValue []
               []
               @ require (not legs.IsEmpty) (error "swap_legs_required" "Swap definitions must include at least one leg.")
               @ (legs
                  |> List.collect (fun leg ->
                      []
                      @ requireNotBlank "swap_leg_type_required" "SwapLeg.LegType" leg.LegType
                      @ requireNotBlank "swap_leg_currency_required" "SwapLeg.Currency" leg.Currency
                      @ require (leg.Notional |> Option.forall (fun amount -> amount > 0m))
                          (error "swap_leg_notional_invalid" "SwapLeg Notional must be greater than zero when present.")
                      @ require (leg.Direction |> Option.forall (isOneOf [ "Pay"; "Receive" ]))
                          (error "swap_leg_direction_invalid" "SwapLeg Direction must be either 'Pay' or 'Receive' when present.")
                      @ require (leg.PaymentFrequency |> Option.forall (String.IsNullOrWhiteSpace >> not))
                          (error "swap_leg_payment_frequency_invalid" "SwapLeg PaymentFrequency must not be blank when present.")
                      @ require (leg.NotionalSchedule |> List.forall (fun step -> step.Notional > 0m))
                          (error "swap_leg_notional_schedule_invalid" "SwapLeg NotionalSchedule steps must have a notional greater than zero.")
                      @ require
                          (leg.NotionalSchedule
                           |> List.pairwise
                           |> List.forall (fun (earlier, later) -> earlier.EffectiveDate < later.EffectiveDate))
                          (error "swap_leg_notional_schedule_order_invalid" "SwapLeg NotionalSchedule dates must be strictly ascending.")
                      @ require
                          (leg.NotionalSchedule
                           |> List.forall (fun step ->
                               (effectiveDate |> Option.forall (fun effective -> step.EffectiveDate >= effective))
                               && (maturityDate |> Option.forall (fun maturity -> step.EffectiveDate <= maturity))))
                          (error "swap_leg_notional_schedule_range_invalid" "SwapLeg NotionalSchedule dates must fall within the swap's effective and maturity dates.")
                      @ require
                          (leg.ResetSchedule
                           |> List.pairwise
                           |> List.forall (fun (earlier, later) -> earlier.ResetDate < later.ResetDate))
                          (error "swap_leg_reset_schedule_order_invalid" "SwapLeg ResetSchedule dates must be strictly ascending."))))
        | "CreditDefaultSwap" ->
            []
            @ requireSupplied "effectiveDate" (effectiveDate.IsSome)
            @ requireSupplied "maturityDate" (maturityDate.IsSome)
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "cds_date_range_invalid" "CreditDefaultSwap EffectiveDate must be on or before MaturityDate.")
            @ require (couponRate |> Option.exists (fun rate -> rate >= 0m))
                (error "cds_fixed_coupon_invalid" "CreditDefaultSwap FixedCouponBps must be zero or greater.")
            @ require (notional |> Option.exists (fun amount -> amount > 0m))
                (error "cds_notional_invalid" "CreditDefaultSwap Notional must be greater than zero.")
            @ requireNotBlank "cds_reference_entity_required" "ReferenceEntity"
                (modules.CreditProtection |> Option.map (fun protection -> protection.ReferenceEntity) |> Option.defaultValue String.Empty)
            @ require
                (isOneOf [ "Buy"; "Sell" ]
                    (modules.CreditProtection |> Option.map (fun protection -> protection.ProtectionSide) |> Option.defaultValue String.Empty))
                (error "cds_protection_side_invalid" "CreditDefaultSwap ProtectionSide must be either 'Buy' or 'Sell'.")
            @ require
                (modules.CreditProtection
                 |> Option.bind (fun protection -> protection.RecoveryRateAssumption)
                 |> Option.forall (fun rate -> rate >= 0m && rate <= 1m))
                (error "cds_recovery_rate_invalid" "CreditDefaultSwap RecoveryRateAssumption must be between 0 and 1 when present.")
        | "NonDeliverableForward" ->
            []
            @ requireSupplied "fixingDate" (effectiveDate.IsSome)
            @ requireSupplied "valueDate" (maturityDate.IsSome)
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "ndf_fixing_date_invalid" "NonDeliverableForward FixingDate must be on or before ValueDate.")
            @ requireNotBlank "ndf_base_currency_required" "BaseCurrency" baseCurrency
            @ requireNotBlank "ndf_quote_currency_required" "QuoteCurrency" quoteCurrency
            @ requireNotBlank "ndf_settlement_currency_required" "SettlementCurrency"
                (moduleString (modules.CurrencyPair |> Option.bind (fun p -> p.SettlementCurrency)))
            @ require pairDiffers (error "ndf_currency_pair_invalid" "NonDeliverableForward BaseCurrency and QuoteCurrency must differ.")
            @ require (forwardRate |> Option.forall (fun rate -> rate > 0m))
                (error "ndf_rate_invalid" "NonDeliverableForward ForwardRate must be greater than zero when present.")
            @ require (notional |> Option.forall (fun amount -> amount > 0m))
                (error "ndf_notional_invalid" "NonDeliverableForward Notional must be greater than zero when present.")
        | "FxForward" ->
            []
            @ requireSupplied "valueDate" (maturityDate.IsSome)
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "fx_forward_trade_date_invalid" "FxForward TradeDate must be on or before ValueDate when present.")
            @ requireNotBlank "fx_forward_base_currency_required" "BaseCurrency" baseCurrency
            @ requireNotBlank "fx_forward_quote_currency_required" "QuoteCurrency" quoteCurrency
            @ require pairDiffers (error "fx_forward_currency_pair_invalid" "FxForward BaseCurrency and QuoteCurrency must differ.")
            @ require (forwardRate |> Option.forall (fun rate -> rate > 0m))
                (error "fx_forward_rate_invalid" "FxForward ForwardRate must be greater than zero when present.")
            @ require (notional |> Option.forall (fun amount -> amount > 0m))
                (error "fx_forward_notional_invalid" "FxForward Notional must be greater than zero when present.")
        | "StructuredNote" ->
            []
            @ requireSupplied "maturity" (maturityDate.IsSome)
            @ requireNotBlank "structured_note_issuer_required" "IssuerName" (moduleString issuerName)
            @ requireOrderedWhenBoth issueDate maturityDate
                (error "structured_note_issue_date_invalid" "StructuredNote IssueDate must be on or before Maturity when present.")
            @ require (couponRate |> Option.forall (fun rate -> rate >= 0m))
                (error "structured_note_coupon_invalid" "StructuredNote CouponRate must be zero or greater when present.")
            @ require (modules.Notional |> Option.bind (fun n -> n.Denomination) |> Option.forall (fun denomination -> denomination > 0m))
                (error "structured_note_denomination_invalid" "StructuredNote Denomination must be greater than zero when present.")
            @ requireNotBlank "structured_note_underlying_required" "UnderlyingDescription"
                (modules.StructuredPayoff |> Option.map (fun payoff -> payoff.UnderlyingDescription) |> Option.defaultValue String.Empty)
            @ require (modules.StructuredPayoff |> Option.bind (fun payoff -> payoff.PrincipalProtectionPct) |> Option.forall (fun pct -> pct >= 0m))
                (error "structured_note_protection_invalid" "StructuredNote PrincipalProtectionPct must be zero or greater when present (1 = fully protected; above 1 is allowed).")
            @ require (modules.StructuredPayoff |> Option.bind (fun payoff -> payoff.ParticipationRate) |> Option.forall (fun rate -> rate >= 0m))
                (error "structured_note_participation_invalid" "StructuredNote ParticipationRate must be zero or greater when present.")
            @ require (modules.StructuredPayoff |> Option.bind (fun payoff -> payoff.ReturnCap) |> Option.forall (fun cap -> cap >= 0m))
                (error "structured_note_return_cap_invalid" "StructuredNote ReturnCap must be zero or greater when present.")
            @ require (modules.StructuredPayoff |> Option.bind (fun payoff -> payoff.BarrierLevel) |> Option.forall (fun barrier -> barrier > 0m))
                (error "structured_note_barrier_invalid" "StructuredNote BarrierLevel must be greater than zero when present.")
        | "CommitmentGuarantee" ->
            []
            @ requireSupplied "effectiveDate" (effectiveDate.IsSome)
            @ requireNotBlank "commitment_guarantee_counterparty_required" "Counterparty" (moduleString issuerName)
            @ requireOrderedWhenBoth effectiveDate maturityDate
                (error "commitment_guarantee_date_range_invalid" "CommitmentGuarantee EffectiveDate must be on or before ExpiryDate when present.")
            @ require (committedAmount |> Option.exists (fun amount -> amount > 0m))
                (error "commitment_guarantee_amount_invalid" "CommitmentGuarantee CommittedAmount must be greater than zero.")
            @ require (unfundedAmount |> Option.forall (fun amount -> amount >= 0m))
                (error "commitment_guarantee_exposure_invalid" "CommitmentGuarantee UnfundedAmount must be zero or greater when present.")
            @ require (modules.ContractualRate |> Option.bind (fun rate -> rate.FeeRate) |> Option.forall (fun rate -> rate >= 0m))
                (error "commitment_guarantee_fee_invalid" "CommitmentGuarantee FeeRate must be zero or greater when present.")
            @ covenantErrors
        | "DirectLoan" ->
            []
            @ requireNotBlank "direct_loan_borrower_required" "Borrower" (moduleString issuerName)
            @ covenantErrors
        | "PrivateFundInterest" ->
            []
            @ requireSupplied "navDate" (modules.PrivateAssetValuation |> Option.bind (fun terms -> terms.NavDate) |> Option.isSome)
            @ requireNotBlank "private_fund_gp_required" "GpSponsor" (moduleString issuerName)
            @ requireNotBlank "private_fund_strategy_required" "Strategy" (moduleString (modules.Issuer |> Option.bind (fun i -> i.IssuerProgram)))
            @ require (committedAmount |> Option.exists (fun amount -> amount > 0m))
                (error "private_fund_commitment_invalid" "PrivateFundInterest Commitment must be greater than zero.")
            @ require (modules.Notional |> Option.bind (fun n -> n.FundedAmount) |> Option.forall (fun amount -> amount >= 0m))
                (error "private_fund_funded_invalid" "PrivateFundInterest FundedAmount must be zero or greater when present.")
            @ require (unfundedAmount |> Option.forall (fun amount -> amount >= 0m))
                (error "private_fund_unfunded_invalid" "PrivateFundInterest UnfundedAmount must be zero or greater when present.")
            @ require (valuation |> Option.bind (fun terms -> terms.Vintage) |> Option.exists (fun vintage -> vintage > 0))
                (error "private_fund_vintage_invalid" "PrivateFundInterest Vintage must be greater than zero.")
        | "PrivateCompanyEquity" ->
            []
            @ requireNotBlank "private_company_issuer_required" "Issuer" (moduleString issuerName)
            @ requireNotBlank "private_company_share_class_required" "ShareClass" (moduleString (modules.EquityBehavior |> Option.bind (fun e -> e.ShareClass)))
            @ requireNotBlank "private_company_round_required" "Round" (moduleString (modules.Issuer |> Option.bind (fun i -> i.IssuerProgram)))
            @ require (valuation |> Option.bind (fun terms -> terms.OwnershipPercent) |> Option.forall (fun percent -> percent >= 0m))
                (error "private_company_ownership_invalid" "PrivateCompanyEquity OwnershipPercent must be zero or greater when present.")
            @ require (valuation |> Option.bind (fun terms -> terms.CostBasis) |> Option.exists (fun basis -> basis > 0m))
                (error "private_company_cost_basis_invalid" "PrivateCompanyEquity CostBasis must be greater than zero.")
            @ require (valuation |> Option.bind (fun terms -> terms.LatestValuation) |> Option.forall (fun amount -> amount >= 0m))
                (error "private_company_valuation_invalid" "PrivateCompanyEquity LatestValuation must be zero or greater when present.")
        | "RealEstateHolding" ->
            []
            @ requireSupplied "valuationDate" (modules.PrivateAssetValuation |> Option.bind (fun terms -> terms.ValuationDate) |> Option.isSome)
            @ requireNotBlank "real_estate_property_type_required" "PropertyType" (moduleString (modules.Issuer |> Option.bind (fun i -> i.IssuerProgram)))
            @ requireNotBlank "real_estate_market_required" "AddressOrMarket"
                (moduleString (valuation |> Option.bind (fun terms -> terms.AddressOrMarket)))
            @ require (valuation |> Option.bind (fun terms -> terms.OwnershipPercent) |> Option.exists (fun percent -> percent > 0m))
                (error "real_estate_ownership_invalid" "RealEstateHolding OwnershipPercent must be greater than zero.")
            @ require (valuation |> Option.bind (fun terms -> terms.AppraisalValue) |> Option.exists (fun value -> value > 0m))
                (error "real_estate_appraisal_invalid" "RealEstateHolding AppraisalValue must be greater than zero.")
        | "CustomAsset" ->
            // A definition without the module fails exactly as an empty envelope would.
            match modules.ProfileEnvelope with
            | Some envelope -> validateProfileEnvelope envelope.CustomProfileId envelope.ProfileVersion envelope.TermsJson
            | None -> validateProfileEnvelope String.Empty 0 String.Empty
        | _ -> []

    /// The kind rule set is the definition rule set over the kind's modules. ADR-027 stage 2
    /// (S2-B2) made it a composition of validateDefinitionTerms with a codec-only remainder — the
    /// rules whose data had no module home. The stage-3 contraction put every per-class field on
    /// a shared module, so each of those rules is now expressed there and the remainder is gone:
    /// the definition surface is the only place a term rule lives. Every command path (create,
    /// amend, record validation, the facade's standalone checks) validates through it.
    let private validateKindTerms (kind: SecurityKind) =
        validateDefinitionTerms (AssetClassRegistry.assetClassName kind) (SecurityMasterLegacyUpgrade.modulesFromKind kind)

    let private validateKind (kind: SecurityKind) =
        let dayCounts =
            match kind with
            | SecurityKind.Bond terms -> [ BondTerms.dayCount terms ]
            | SecurityKind.Deposit terms -> [ terms.DayCount ]
            | SecurityKind.CertificateOfDeposit terms -> [ terms.DayCount ]
            | SecurityKind.CommercialPaper terms -> [ terms.DayCount ]
            | SecurityKind.Swap terms -> terms.Legs |> List.map (fun leg -> leg.DayCount)
            | SecurityKind.CreditDefaultSwap terms -> [ terms.DayCount ]
            | SecurityKind.Swaption terms -> [ terms.FixedLegDayCount ]
            | SecurityKind.CapFloor terms -> [ terms.DayCount ]
            | _ -> []
        validateKindTerms kind
        @ require
            (dayCounts |> List.forall (Option.forall (fun value ->
                Enum.IsDefined value && value <> Meridian.Contracts.SecurityMaster.DayCountConvention.Unknown)))
            (error "day_count_invalid" "Supplied day-count conventions must name a supported convention.")
        // A record holds whole term modules, so its type no longer limits it to the members its
        // class's flat row carries. A value anywhere else would be accepted, carried by the
        // economic definition and dropped by the next write of the row, so it is refused here.
        // These are rules over the record, not over the definition: an economic document may
        // hold members no flat row has, and keeps them in its retained document.
        @ (match SecurityKindPersistence.unpersistedMembers kind with
           | [] -> []
           | members ->
               [ error
                     "term_member_not_persisted"
                     (sprintf
                         "%s does not persist %s; a value there would be dropped by the next write of the record."
                         (AssetClassRegistry.assetClassName kind)
                         (String.Join(", ", members))) ])
        @ (match SecurityKindPersistence.derivedMemberConflicts kind with
           | [] -> []
           | members ->
               [ error
                     "term_member_value_not_persisted"
                     (sprintf
                         "%s derives %s from its other terms; a different value would be replaced by the next read of the record."
                         (AssetClassRegistry.assetClassName kind)
                         (String.Join(", ", members))) ])

    let private validateIdentifier (identifier: Identifier) =
        []
        @ requireNotBlank "identifier_value_required" "Identifier.Value" identifier.Value
        @ (match identifier.Kind with
           | IdentifierKind.ProviderSymbol provider ->
               requireNotBlank "identifier_provider_required" "Identifier.Provider" provider
           | _ -> [])
        @ require (SecurityIdentifier.providerMetadataMatchesKind identifier)
            (error
                "identifier_provider_mismatch"
                "ProviderSymbol metadata must match the authoritative provider namespace carried by Identifier.Kind.")
        @ require (identifier.ValidTo |> Option.forall (fun validTo -> validTo > identifier.ValidFrom))
            (error "identifier_date_range_invalid" "Identifier ValidTo must be later than ValidFrom when present.")

    let private validateActiveIdentifierSet (identifiers: Identifier list) (asOf: DateTimeOffset) =
        let activeIdentifiers =
            identifiers
            |> List.filter (SecurityIdentifier.isActiveAt asOf)

        let primaryCount =
            activeIdentifiers
            |> List.filter (fun identifier -> identifier.IsPrimary)
            |> List.length

        let duplicateCount =
            activeIdentifiers
            |> List.countBy (fun identifier ->
                SecurityIdentifier.kindName identifier,
                SecurityIdentifier.normalizeIdentifierValue identifier.Kind identifier.Value,
                identifier |> SecurityIdentifier.provider |> Option.defaultValue String.Empty |> SecurityIdentifier.normalizeValue)
            |> List.filter (fun (_, count) -> count > 1)
            |> List.length

        // UPI and Markit RED codes name a product or reference entity shared by many contracts;
        // as a primary identifier the normalized primary-identifier unique index (migration 032)
        // would refuse the second contract, so creates and amends refuse it here.
        let sharedReferencePrimary =
            activeIdentifiers
            |> List.exists (fun identifier ->
                identifier.IsPrimary
                && Meridian.Contracts.SecurityMaster.SecurityIdentifierNormalizer.IsSharedReferenceKind(
                    SecurityIdentifier.toContractKind identifier.Kind))

        []
        @ require (primaryCount = 1)
            (error "primary_identifier_invalid" "Active security identifiers must contain exactly one primary identifier.")
        @ require (not sharedReferencePrimary)
            (error
                "primary_identifier_shared_reference"
                "A UPI or Markit RED code is shared by many contracts and cannot be the primary identifier; mark a contract-level identifier as primary.")
        @ require (duplicateCount = 0)
            (error "duplicate_identifier_active" "Active security identifiers must not contain duplicate kind/value/provider combinations.")

    let private validateRecord (record: SecurityMasterRecord) (asOf: DateTimeOffset) =
        []
        @ validateCommonTerms record.Common
        @ validateProvenance record.Provenance
        @ validateKind record.Kind
        @ (record.Identifiers |> List.collect validateIdentifier)
        @ validateActiveIdentifierSet record.Identifiers asOf

    let private validateCreate (command: CreateSecurity) =
        []
        @ validateCommonTerms command.Common
        @ validateStatedCurrencyUnit command.Common
        @ validateProvenance command.Provenance
        @ validateKind command.Kind
        @ (command.Identifiers |> List.collect validateIdentifier)
        @ validateActiveIdentifierSet command.Identifiers command.EffectiveFrom

    let private validateAmend (current: SecurityMasterRecord) (command: AmendTerms) (nextIdentifiers: Identifier list) =
        // Only primaries this command closes count: one already closed by an earlier amend at the
        // same instant (a prior rotation) carries ValidTo = EffectiveFrom too, but is not expired here.
        let expiringPrimaries =
            current.Identifiers
            |> List.filter (fun identifier ->
                identifier.IsPrimary
                && SecurityIdentifier.isActiveAt command.EffectiveFrom identifier
                && command.IdentifiersToExpire |> List.exists (SecurityIdentifier.sameIdentity identifier))

        // Primary-identifier rotation (integrity plan slice 2a): a primary may close at
        // EffectiveFrom only when the same command opens exactly one primary of the same kind at
        // that instant, so the security never has a gap or an overlap in its primary identity and
        // keeps the same SecurityId (a ticker change such as ABC -> XYZ). Any other primary expiry
        // through TermsAmended is still refused.
        let replacementPrimaries (kind: IdentifierKind) =
            command.IdentifiersToAdd
            |> List.filter (fun identifier ->
                identifier.IsPrimary
                && identifier.Kind = kind
                && identifier.ValidFrom = command.EffectiveFrom
                && identifier.ValidTo.IsNone)

        let primaryExpiryIsRotation =
            match expiringPrimaries with
            | [] -> true
            | [ expiring ] -> (replacementPrimaries expiring.Kind |> List.length) = 1
            | _ -> false

        []
        @ require (current.SecurityId = command.SecurityId)
            (error "security_id_mismatch" "AmendTerms.SecurityId must match the current aggregate SecurityId.")
        @ require (current.Version = command.ExpectedVersion)
            (error "version_conflict" "ExpectedVersion does not match the current security version.")
        @ require (current.Status = SecurityStatus.Active)
            (error "security_inactive" "Inactive securities cannot be amended.")
        @ require (command.EffectiveFrom >= current.EffectiveFrom)
            (error "amend_effective_from_invalid" "AmendTerms.EffectiveFrom cannot be earlier than the security EffectiveFrom.")
        @ require (command.IdentifiersToExpire |> List.forall (fun target ->
            current.Identifiers |> List.exists (fun identifier ->
                SecurityIdentifier.isActiveAt command.EffectiveFrom identifier
                && SecurityIdentifier.sameIdentity identifier target)))
            (error "identifier_expiry_not_active" "An identifier can only be expired while it is active at EffectiveFrom.")
        @ require primaryExpiryIsRotation
            (error
                "primary_identifier_expiry_forbidden"
                "A primary identifier can be expired through TermsAmended only by rotating it: the same command must add exactly one primary of the same kind valid from EffectiveFrom.")
        @ (command.Common |> Option.map validateCommonTerms |> Option.defaultValue [])
        @ (command.Common |> Option.map validateStatedCurrencyUnit |> Option.defaultValue [])
        @ validateProvenance command.Provenance
        @ (command.Kind |> Option.map validateKind |> Option.defaultValue [])
        @ (command.IdentifiersToAdd |> List.collect validateIdentifier)
        @ validateActiveIdentifierSet nextIdentifiers command.EffectiveFrom

    let private validateDeactivate (current: SecurityMasterRecord) (command: DeactivateSecurity) =
        []
        @ require (current.SecurityId = command.SecurityId)
            (error "security_id_mismatch" "DeactivateSecurity.SecurityId must match the current aggregate SecurityId.")
        @ require (current.Version = command.ExpectedVersion)
            (error "version_conflict" "ExpectedVersion does not match the current security version.")
        @ require (current.Status <> SecurityStatus.Inactive)
            (error "already_inactive" "Security is already inactive.")
        @ require (command.EffectiveTo >= current.EffectiveFrom)
            (error "deactivation_effective_to_invalid" "DeactivateSecurity.EffectiveTo cannot be earlier than EffectiveFrom.")
        @ validateProvenance command.Provenance

    let private collectExpiredIdentifiers (identifiersToExpire: Identifier list) (effectiveFrom: DateTimeOffset) (identifiers: Identifier list) =
        identifiers
        |> List.map (fun identifier ->
            // The same canonical identifier can recur in disjoint eras. Expiry closes
            // the live interval only, never an earlier interval or a future assignment.
            if SecurityIdentifier.isActiveAt effectiveFrom identifier
               && identifiersToExpire |> List.exists (SecurityIdentifier.sameIdentity identifier) then
                { identifier with ValidTo = Some effectiveFrom }
            else
                identifier)

    /// Standalone kind-invariant validation for the C# write path: a profile-backed record
    /// reclassified to its resolved first-class kind must satisfy that kind's rule set too, which
    /// can be stricter than the pinned profile's (e.g. PrivateFundInterest requires a strictly
    /// positive commitment while the profile's field range starts at zero).
    let validateKindInvariants (kind: SecurityKind) = validateKind kind

    /// Standalone definition-invariant validation for the stage-2 equivalence tests (and, from
    /// S2-B2, the command write path): the module-expressible subset of the kind rule set, gated
    /// by the classification's canonical TypeName.
    let validateDefinitionInvariants (typeName: string) (modules: SecurityTermModules) =
        validateDefinitionTerms typeName modules

    /// Per-class ledger of the term-rule error codes, each of which the definition surface
    /// expresses. Through ADR-027 stage 2 this was one side of a partition: a code absent here
    /// was codec-only, its subject data lacking a module home. With every per-class field on a
    /// shared module (stage 3) the remaining codes moved here, so the ledger is the complete
    /// list and the equivalence suite proves each entry on both surfaces.
    let definitionExpressibleCodes : Map<string, string list> =
        Map.ofList [
            "Option",
            [ "required_module_value_missing"; "option_put_call_required"; "option_put_call_invalid"; "option_strike_invalid"
              "option_multiplier_invalid"; "option_exercise_style_invalid" ]
            "Future",
            [ "required_module_value_missing"; "future_multiplier_invalid"; "future_root_symbol_required"
              "future_contract_month_required" ]
            "Bond",
            [ "required_module_value_missing"; "bond_coupon_invalid"; "bond_securitized_subclass_noncanonical"
              "bond_bank_loan_subclass_noncanonical"; "bond_principal_schedule_invalid"; "bond_principal_schedule_date_invalid"
              "bond_principal_schedule_exceeds_par"; "bond_principal_schedule_requires_par"; "bond_step_schedule_required"
              "bond_step_rate_invalid"; "bond_step_dates_duplicate"; "bond_step_date_after_maturity"
              "bond_inflation_real_rate_invalid"; "bond_inflation_index_required"; "bond_inflation_index_values_invalid" ]
            "OtherSecurity", [ "other_security_category_required"; "other_security_securitized_noncanonical" ]
            "CertificateOfDeposit", [ "required_module_value_missing"; "cd_issuer_required"; "cd_coupon_invalid"; "cd_callable_date_invalid" ]
            "Deposit", [ "deposit_type_required"; "deposit_institution_required" ]
            "MoneyMarketFund", [ "mmf_wam_invalid" ]
            "CommercialPaper", [ "required_module_value_missing"; "commercial_paper_issuer_required"; "commercial_paper_discount_rate_invalid" ]
            "TreasuryBill", [ "required_module_value_missing"; "treasury_bill_auction_date_invalid"; "treasury_bill_discount_rate_invalid" ]
            "Repo", [ "required_module_value_missing"; "repo_counterparty_required"; "repo_date_range_invalid"; "repo_haircut_invalid" ]
            "CashSweep", [ "cash_sweep_program_required"; "cash_sweep_vehicle_required" ]
            "StructuredCredit",
            [ "structured_credit_tranche_required"; "structured_credit_collateral_required"
              "structured_credit_original_face_invalid"; "structured_credit_current_factor_invalid"
              "structured_credit_coupon_index_required"; "structured_credit_factor_schedule_invalid"
              "structured_credit_factor_schedule_duplicate_date"; "structured_credit_factor_schedule_not_monotonic"
              "structured_credit_factor_after_maturity"; "structured_credit_weighted_average_coupon_invalid"
              "structured_credit_weighted_average_maturity_invalid"; "structured_credit_weighted_average_loan_age_invalid"
              "structured_credit_attachment_point_invalid"; "structured_credit_detachment_point_invalid"
              "structured_credit_attachment_above_detachment"; "structured_credit_period_after_maturity" ]
            "Commodity", [ "commodity_contract_size_invalid"; "commodity_type_required" ]
            "Cfd", [ "cfd_leverage_invalid"; "cfd_underlying_asset_class_required" ]
            "Warrant", [ "required_module_value_missing"; "warrant_type_required"; "warrant_type_invalid"; "warrant_strike_invalid"; "warrant_multiplier_invalid" ]
            "Swaption",
            [ "required_module_value_missing"; "swaption_payer_receiver_invalid"; "swaption_exercise_style_invalid"; "swaption_notional_invalid"
              "swaption_expiry_invalid"; "swaption_underlying_dates_invalid" ]
            "CapFloor",
            [ "required_module_value_missing"; "cap_floor_reference_index_required"; "cap_floor_strike_order_invalid"; "cap_floor_date_range_invalid"
              "cap_floor_type_invalid"; "cap_floor_cap_strike_required"; "cap_floor_floor_strike_required"
              "cap_floor_premium_invalid"; "cap_floor_notional_invalid" ]
            "Swap",
            [ "required_module_value_missing"; "swap_date_range_invalid"; "swap_legs_required"; "swap_leg_type_required"
              "swap_leg_currency_required"; "swap_leg_notional_invalid"; "swap_leg_direction_invalid"
              "swap_leg_payment_frequency_invalid"; "swap_leg_notional_schedule_invalid"
              "swap_leg_notional_schedule_order_invalid"; "swap_leg_notional_schedule_range_invalid"
              "swap_leg_reset_schedule_order_invalid" ]
            "CreditDefaultSwap",
            [ "required_module_value_missing"; "cds_date_range_invalid"; "cds_fixed_coupon_invalid"; "cds_notional_invalid"
              "cds_reference_entity_required"; "cds_protection_side_invalid"; "cds_recovery_rate_invalid" ]
            "FxSpot", [ "fx_base_currency_required"; "fx_quote_currency_required"; "fx_currency_pair_invalid" ]
            "CryptoCurrency", [ "crypto_base_currency_required"; "crypto_quote_currency_required"; "crypto_currency_pair_invalid" ]
            "NonDeliverableForward",
            [ "required_module_value_missing"; "ndf_fixing_date_invalid"; "ndf_base_currency_required"; "ndf_quote_currency_required"
              "ndf_settlement_currency_required"; "ndf_currency_pair_invalid"; "ndf_rate_invalid"; "ndf_notional_invalid" ]
            "FxForward",
            [ "required_module_value_missing"; "fx_forward_trade_date_invalid"; "fx_forward_base_currency_required"; "fx_forward_quote_currency_required"
              "fx_forward_currency_pair_invalid"; "fx_forward_rate_invalid"; "fx_forward_notional_invalid" ]
            "StructuredNote",
            [ "required_module_value_missing"; "structured_note_issuer_required"; "structured_note_issue_date_invalid"; "structured_note_coupon_invalid"
              "structured_note_denomination_invalid"; "structured_note_underlying_required"; "structured_note_protection_invalid"
              "structured_note_participation_invalid"; "structured_note_return_cap_invalid"; "structured_note_barrier_invalid" ]
            "CommitmentGuarantee",
            [ "required_module_value_missing"; "commitment_guarantee_counterparty_required"; "commitment_guarantee_date_range_invalid"
              "commitment_guarantee_amount_invalid"; "commitment_guarantee_exposure_invalid"; "commitment_guarantee_fee_invalid"
              "covenant_type_required"; "covenant_threshold_required" ]
            "DirectLoan", [ "direct_loan_borrower_required"; "covenant_type_required"; "covenant_threshold_required" ]
            "PrivateFundInterest",
            [ "required_module_value_missing"; "private_fund_gp_required"; "private_fund_strategy_required"; "private_fund_commitment_invalid"
              "private_fund_funded_invalid"; "private_fund_unfunded_invalid"; "private_fund_vintage_invalid" ]
            "PrivateCompanyEquity",
            [ "private_company_issuer_required"; "private_company_share_class_required"; "private_company_round_required"
              "private_company_ownership_invalid"; "private_company_cost_basis_invalid"; "private_company_valuation_invalid" ]
            "RealEstateHolding",
            [ "required_module_value_missing"; "real_estate_property_type_required"; "real_estate_market_required"
              "real_estate_ownership_invalid"; "real_estate_appraisal_invalid" ]
            "CustomAsset",
            [ "custom_asset_profile_required"; "custom_asset_profile_version_invalid"; "custom_asset_terms_required"
              "custom_asset_terms_invalid"; "custom_asset_securitized_noncanonical"
              "custom_asset_profile_version_missing"; "custom_asset_profile_fields_missing" ]
        ]

    let create (command: CreateSecurity) =
        match validateCreate command with
        | [] ->
            let record: SecurityMasterRecord = {
                SecurityId = command.SecurityId
                Status = SecurityStatus.Active
                Common = command.Common
                Identifiers = command.Identifiers
                Kind = command.Kind
                Version = 1L
                EffectiveFrom = command.EffectiveFrom
                EffectiveTo = None
                Provenance = command.Provenance
            }

            match validateRecord record command.EffectiveFrom with
            | [] -> Ok [ SecurityMasterEvent.SecurityCreated record ]
            | errors -> Error errors
        | errors -> Error errors

    let amend (current: SecurityMasterRecord) (command: AmendTerms) =
        let nextIdentifiers =
            current.Identifiers
            |> collectExpiredIdentifiers command.IdentifiersToExpire command.EffectiveFrom
            |> fun identifiers -> identifiers @ command.IdentifiersToAdd

        match validateAmend current command nextIdentifiers with
        | [] ->
            let nextRecord: SecurityMasterRecord = {
                current with
                    Common = defaultArg command.Common current.Common
                    Kind = defaultArg command.Kind current.Kind
                    Identifiers = nextIdentifiers
                    Version = current.Version + 1L
                    Provenance = command.Provenance
            }

            match validateRecord nextRecord command.EffectiveFrom with
            | [] -> Ok [ SecurityMasterEvent.TermsAmended(current.Version, nextRecord) ]
            | errors -> Error errors
        | errors -> Error errors

    let deactivate (current: SecurityMasterRecord) (command: DeactivateSecurity) =
        match validateDeactivate current command with
        | [] ->
            Ok [
                SecurityMasterEvent.SecurityDeactivated(
                    current.SecurityId,
                    current.Version + 1L,
                    command.EffectiveTo,
                    command.Provenance)
            ]
        | errors -> Error errors

    let evolve (state: SecurityMasterRecord option) (event: SecurityMasterEvent) =
        SecurityMasterEvent.evolve state event
