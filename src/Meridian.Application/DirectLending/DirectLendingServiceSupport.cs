using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.FSharp.DirectLendingInterop;
using Meridian.Storage.DirectLending;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Text;

namespace Meridian.Application.DirectLending;

internal static class DirectLendingServiceSupport
{
    public static Guid CreateRunIdentity(Guid loanId, string kind, DirectLendingCommandMetadataDto? metadata)
    {
        var identity = metadata?.CommandId ?? (metadata?.ReplayFlag == true ? metadata.CausationId : null);
        if (identity is null)
            return Guid.NewGuid();
        var bytes = Sha256Digest.ComputeBytesUtf8(
            $"meridian/direct-lending/{kind}/{loanId:N}/{identity.Value:N}");
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static readonly JsonSerializerOptions HashJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);

    public static DirectLendingCommandError? ValidateCreateRequest(CreateLoanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FacilityName))
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Facility name is required.");
        }

        return ValidateTerms(request.Terms);
    }

    public static DirectLendingCommandError? ValidateTerms(DirectLendingTermsDto terms)
    {
        if (terms.ProjectionVersion is not (null or 1 or 2) || terms.AccrualFormulaVersion is not (null or 1 or 2))
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Unsupported loan calculation version.");

        if (terms.AccrualFormulaVersion == 2 && terms.CommitmentFeeRate is < 0m)
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Commitment fee rate cannot be negative.");

        if ((terms.ProjectionVersion == 2 || terms.AccrualFormulaVersion == 2) &&
            (terms.MaturityDate <= terms.OriginationDate || !Enum.IsDefined(terms.PaymentFrequency)
                || !Enum.IsDefined(terms.DayCountBasis) || terms.BaseCurrency == CurrencyCode.Other || !Enum.IsDefined(terms.BaseCurrency)))
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Contractual calculations require valid dates, currency, payment frequency and day count.");

        if (terms.CommitmentAmount <= 0m)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Commitment amount must be positive.");
        }

        if (DirectLendingAmountPrecision.ValidateError(terms.CommitmentAmount, terms.BaseCurrency, "Commitment amount") is { } commitmentScale)
        {
            return commitmentScale;
        }

        if (terms.MaturityDate < terms.OriginationDate)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Maturity date cannot be earlier than origination date.");
        }

        if (terms.RateTypeKind == RateTypeKind.Fixed && terms.FixedAnnualRate is null)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Fixed-rate terms require a fixed annual rate.");
        }

        if (terms.RateTypeKind == RateTypeKind.Floating && string.IsNullOrWhiteSpace(terms.InterestIndexName))
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Floating-rate terms require an interest index name.");
        }

        if (terms.EffectiveRateFloor is { } floor && terms.EffectiveRateCap is { } cap && cap < floor)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Effective rate cap must be greater than or equal to the effective rate floor.");
        }

        if (DirectLendingServicingPolicyValidator.Validate(terms) is { } policyError)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, policyError);
        }

        return null;
    }

    public static DirectLendingCommandError? ValidateSecurityMasterReferenceRequired(DirectLendingTermsDto terms)
        => terms.SecurityMasterReference is null || terms.SecurityMasterReference.SecurityId == Guid.Empty
            ? new DirectLendingCommandError(
                DirectLendingErrorCode.Validation,
                "Direct lending durable writes require a Security Master reference when MERIDIAN_DIRECT_LENDING_REQUIRE_SECURITY_MASTER_REFERENCE is enabled.")
            : null;

    public static DirectLendingCommandError? EnsureActive(LoanContractDetailDto contract)
        => EnsureActive(contract.Status);

    public static DirectLendingCommandError? EnsureActive(LoanStatus status)
        => status == LoanStatus.Active
            ? null
            : new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Loan must be active before servicing actions can be applied.");

    /// <summary>
    /// Activation starts a new facility. A loan already in servicing keeps its activation date, and a
    /// suspended, impaired or closed loan returns to Active through a status transition with a reason.
    /// </summary>
    public static DirectLendingCommandError? EnsureCanActivate(LoanStatus status)
        => status is LoanStatus.Draft or LoanStatus.Approved
            ? null
            : new DirectLendingCommandError(DirectLendingErrorCode.Conflict,
                $"Only a draft or approved loan can be activated; this loan is {status}.");

    /// <summary>
    /// Rules every status transition must meet. Activation is a separate command because it sets the
    /// activation date, and a loan is closed only when neither side owes the other anything.
    /// </summary>
    public static DirectLendingCommandError? ValidateStatusTransition(
        LoanStatus current, LoanServicingStateDto servicing, TransitionLoanStatusRequest request)
    {
        static DirectLendingCommandError Refuse(DirectLendingErrorCode code, string message) => new(code, message);

        if (string.IsNullOrWhiteSpace(request.Reason))
            return Refuse(DirectLendingErrorCode.Validation, "A reason is required to change the loan status.");
        if (!Enum.IsDefined(request.NewStatus))
            return Refuse(DirectLendingErrorCode.Validation, "The new loan status is not recognised.");
        if (request.NewStatus == current)
            return Refuse(DirectLendingErrorCode.Conflict, $"The loan is already {current}.");
        if (current is LoanStatus.Draft or LoanStatus.Approved)
        {
            return request.NewStatus is LoanStatus.Approved or LoanStatus.Closed
                ? null
                : Refuse(DirectLendingErrorCode.Conflict, $"A {current} loan starts servicing by being activated, not by a status change.");
        }

        if (request.NewStatus is LoanStatus.Draft or LoanStatus.Approved)
            return Refuse(DirectLendingErrorCode.Conflict, $"A loan already in servicing cannot return to {request.NewStatus}.");
        if (request.NewStatus == LoanStatus.Closed)
        {
            // Deferred PIK interest and prepaid interest are owed too, one to each side.
            if (servicing.PikInterestAccruedUnpaid != 0m)
                return Refuse(DirectLendingErrorCode.Conflict, "The loan cannot be closed while PIK interest is waiting to be added to principal.");
            if (servicing.Balances.PrepaidInterest != 0m)
                return Refuse(DirectLendingErrorCode.Conflict, "The loan cannot be closed while prepaid interest is held for the borrower.");
            if (servicing.Balances != new OutstandingBalancesDto(0m, 0m, 0m, 0m, 0m))
                return Refuse(DirectLendingErrorCode.Conflict, "The loan cannot be closed while any balance is outstanding or cash is held for the borrower.");
        }
        return null;
    }

    public static string? ValidateCollateral(string description, decimal estimatedValue)
        => string.IsNullOrWhiteSpace(description)
            ? "A collateral description is required."
            : ValidateCollateralValue(estimatedValue);

    public static string? ValidateCollateralValue(decimal estimatedValue)
        => estimatedValue < 0m ? "Collateral value cannot be negative." : null;

    public static DirectLendingCommandError? ValidateExceptionResolution(ResolveReconciliationExceptionRequest request)
        => string.IsNullOrWhiteSpace(request.ResolutionNote)
            ? new DirectLendingCommandError(DirectLendingErrorCode.Validation, "A resolution note is required.")
            : null;

    public static DirectLendingCommandResult<decimal> ResolveAnnualRate(DirectLendingTermsDto terms, RateResetDto? currentRateReset)
    {
        return terms.RateTypeKind switch
        {
            RateTypeKind.Fixed when terms.FixedAnnualRate is { } fixedRate => DirectLendingCommandResult<decimal>.Success(fixedRate),
            RateTypeKind.Floating when currentRateReset is not null => DirectLendingCommandResult<decimal>.Success(currentRateReset.AllInRate),
            RateTypeKind.Floating => DirectLendingCommandResult<decimal>.Failure(DirectLendingErrorCode.Validation, "Floating-rate loans require a current rate reset before accrual."),
            _ => DirectLendingCommandResult<decimal>.Failure(DirectLendingErrorCode.Validation, "Unable to resolve annual rate.")
        };
    }

    /// <summary>
    /// Refuses a daily accrual whose bounded all-in rate is negative. The day-count kernels return
    /// zero for a non-positive rate, which silently posted a zero accrual for a loan whose rate had
    /// gone negative; only a declared <see cref="DirectLendingTermsDto.EffectiveRateFloor"/> may
    /// floor the rate. Returns null when the rate is supported.
    /// </summary>
    public static DirectLendingCommandError? EnsureSupportedAccrualRate(DirectLendingTermsDto terms, decimal annualRate)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var bounded = Meridian.FSharp.DirectLendingInterop.DirectLendingInterop.ApplyRateBounds(
            terms.EffectiveRateFloor, terms.EffectiveRateCap, annualRate);
        return bounded < 0m
            ? new DirectLendingCommandError(
                DirectLendingErrorCode.NegativeInterestUnsupported,
                $"{Meridian.Contracts.SecurityMaster.SecurityInterestSupport.NegativeInterestUnsupported}: the loan's all-in rate {bounded} is negative and no contractual floor is declared. "
                + Meridian.Contracts.SecurityMaster.SecurityInterestSupport.NegativeInterestReason)
            : null;
    }

    public static LoanTermsVersionDto CreateTermsVersion(
        int versionNumber,
        DirectLendingTermsDto terms,
        string sourceAction,
        string? amendmentReason,
        DateTimeOffset recordedAt)
    {
        return new LoanTermsVersionDto(
            versionNumber,
            ComputeTermsHash(terms),
            terms,
            sourceAction,
            amendmentReason,
            recordedAt);
    }

    public static string ComputeTermsHash(DirectLendingTermsDto terms)
    {
        var json = JsonSerializer.Serialize(terms, HashJsonOptions);
        var bytes = Sha256Digest.ComputeBytesUtf8(json);
        return Convert.ToHexString(bytes);
    }

    public static JsonDocument CreatePayloadDocument(object payload)
        => JsonSerializer.SerializeToDocument(payload, EventJsonOptions);

    public static DirectLendingEventWriteMetadata CreateEventMetadata(DirectLendingCommandMetadataDto? metadata, string defaultSourceSystem)
    {
        var commandId = metadata?.CommandId ?? Guid.NewGuid();
        var correlationId = metadata?.CorrelationId ?? commandId;
        return new DirectLendingEventWriteMetadata(
            CausationId: metadata?.CausationId,
            CorrelationId: correlationId,
            CommandId: commandId,
            SourceSystem: metadata?.SourceSystem ?? defaultSourceSystem,
            ReplayFlag: metadata?.ReplayFlag ?? false)
        {
            Remittance = metadata?.Remittance
        };
    }

    public static bool LifecycleRequestMatches(Guid loanId, LoanEventLineageDto entry, object request)
    {
        try
        {
            using var document = JsonDocument.Parse(entry.PayloadJson);
            var fields = document.RootElement.EnumerateObject()
                .ToDictionary(static property => property.Name, static property => property.Value, StringComparer.OrdinalIgnoreCase);
            if (fields.TryGetValue("loanId", out var retainedLoanId) && retainedLoanId.GetGuid() != loanId)
                return false;

            IReadOnlyDictionary<string, JsonElement> requestFields = fields;
            if (entry.EventType == "loan.collateral-added")
            {
                if (!fields.TryGetValue("collateral", out var collateral))
                    return false;
                requestFields = collateral.EnumerateObject()
                    .ToDictionary(static property => property.Name, static property => property.Value, StringComparer.OrdinalIgnoreCase);
            }
            if (entry.EventType == "loan.mixed-payment-applied" &&
                (!fields.ContainsKey("breakdown") || !fields.ContainsKey("externalRef")))
                return false;
            if (entry.EventType == "loan.unapplied-cash-applied" && !fields.ContainsKey("requestedBreakdown"))
                return false;
            if (entry.EventType == "loan.rate-reset-applied" && !fields.ContainsKey("requestedSpreadBps"))
                return false;

            var expected = JsonSerializer.SerializeToElement(request, request.GetType(), EventJsonOptions);
            foreach (var property in expected.EnumerateObject())
            {
                // Applied-only legacy events cannot prove the original requested amount.
                var name = (entry.EventType is "loan.write-off-applied" or "loan.principal-payment-applied")
                    && property.Name == "amount"
                    ? "requestedAmount"
                    : entry.EventType == "loan.unapplied-cash-applied" && property.Name == "breakdown"
                        ? "requestedBreakdown"
                        : entry.EventType == "loan.rate-reset-applied" && property.Name == "spreadBps"
                            ? "requestedSpreadBps" : property.Name;
                if (!requestFields.TryGetValue(name, out var actual))
                {
                    if (property.Value.ValueKind == JsonValueKind.Null)
                        continue;
                    return false;
                }
                if (entry.EventType == "loan.unapplied-cash-refunded" && property.Name == "externalRef" &&
                    property.Value.ValueKind == JsonValueKind.String && actual.ValueKind == JsonValueKind.String)
                {
                    if (!string.Equals(TextPrimitives.NormalizeOptional(actual.GetString()),
                            TextPrimitives.NormalizeOptional(property.Value.GetString()), StringComparison.Ordinal))
                        return false;
                    continue;
                }
                if (!JsonElement.DeepEquals(actual, property.Value))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Recognises a restructuring retry before comparing its haircut with the already reduced
    /// principal. The command identity belongs to the complete request, including replacement terms.
    /// </summary>
    public static CommittedCommandMatch FindCommittedRestructuringCommand(
        IEnumerable<LoanEventLineageDto> history,
        Guid? commandId,
        RestructureLoanRequest request)
    {
        if (commandId is not Guid id || id == Guid.Empty)
        {
            return CommittedCommandMatch.None;
        }

        var committed = history.FirstOrDefault(entry => entry.CommandId == id);
        if (committed is null)
        {
            return CommittedCommandMatch.None;
        }

        if (committed.EventType is not ("loan.restructured" or "LoanRestructured"))
        {
            return CommittedCommandMatch.Conflict;
        }

        try
        {
            using var payload = JsonDocument.Parse(committed.PayloadJson);
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
            {
                return CommittedCommandMatch.Conflict;
            }

            // Historical events retain HaircutAmount; newer events also carry explicit applied
            // aliases for journals and replay. Contradictory retained amounts are not a receipt.
            var amountFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in payload.RootElement.EnumerateObject())
            {
                var isRequestAmount = string.Equals(property.Name, "haircutAmount", StringComparison.OrdinalIgnoreCase);
                if (!isRequestAmount
                    && !string.Equals(property.Name, "principalHaircut", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(property.Name, "appliedPrincipalHaircut", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!amountFields.Add(property.Name))
                {
                    return CommittedCommandMatch.Conflict;
                }

                var isOmittedHaircut = isRequestAmount && property.Value.ValueKind == JsonValueKind.Null;
                if (isOmittedHaircut ? (request.HaircutAmount ?? 0m) != 0m
                    : property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetDecimal(out var retainedAmount)
                        || retainedAmount != (request.HaircutAmount ?? 0m))
                {
                    return CommittedCommandMatch.Conflict;
                }
            }

            var recorded = payload.RootElement.Deserialize<RestructureLoanRequest>(EventJsonOptions);
            return recorded is not null
                && recorded.RestructuringType == request.RestructuringType
                && string.Equals(recorded.Reason, request.Reason, StringComparison.Ordinal)
                && recorded.EffectiveDate == request.EffectiveDate
                && (!committed.EffectiveDate.HasValue || committed.EffectiveDate.Value == request.EffectiveDate)
                && (recorded.HaircutAmount ?? 0m) == (request.HaircutAmount ?? 0m)
                && JsonElement.DeepEquals(
                    JsonSerializer.SerializeToElement(recorded.NewTerms, EventJsonOptions),
                    JsonSerializer.SerializeToElement(request.NewTerms, EventJsonOptions))
                    ? CommittedCommandMatch.Replay
                    : CommittedCommandMatch.Conflict;
        }
        catch (JsonException)
        {
            return CommittedCommandMatch.Conflict;
        }
    }

    /// <summary>Validates a new restructuring before either service changes retained state.</summary>
    public static DirectLendingCommandError? ValidateRestructuringRequest(
        RestructureLoanRequest request, decimal principalOutstanding, int currentTermsVersion)
        => request.ExpectedTermsVersion is { } expected && expected != currentTermsVersion
            ? new DirectLendingCommandError(DirectLendingErrorCode.Conflict,
                "The loan terms changed after they were read. Reload the loan before restructuring it.")
            : request.Reason is null
            ? new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Restructuring reason must be supplied.")
            : ValidateRestructuringHaircut(request.HaircutAmount, principalOutstanding)
                ?? (request.NewTerms is not null ? ValidateTerms(request.NewTerms) : null);

    /// <summary>A restructuring cannot increase principal or write off more than is outstanding.</summary>
    public static DirectLendingCommandError? ValidateRestructuringHaircut(decimal? haircutAmount, decimal principalOutstanding)
    {
        var amount = haircutAmount ?? 0m;
        if (amount < 0m)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Restructuring haircut must not be negative.");
        }

        if (amount > principalOutstanding)
        {
            return new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Restructuring haircut must not exceed outstanding principal.");
        }

        return null;
    }

    /// <summary>
    /// Applies the admitted amount to principal and drawdown lots using the same earliest-drawdown
    /// policy as principal payments. It preserves commitment, draw history and all other balances.
    /// </summary>
    public static LoanServicingStateDto ApplyRestructuringHaircut(LoanServicingStateDto servicing, decimal appliedHaircut)
    {
        var error = ValidateRestructuringHaircut(appliedHaircut, servicing.Balances.PrincipalOutstanding);
        if (error is not null)
        {
            throw new DirectLendingCommandException(error);
        }

        var lots = servicing.DrawdownLots.OrderBy(static lot => lot.DrawdownDate).ToArray();
        var remaining = appliedHaircut;
        for (var index = 0; index < lots.Length && remaining > 0m; index++)
        {
            var appliedToLot = Math.Min(remaining, Math.Max(0m, lots[index].RemainingPrincipal));
            lots[index] = lots[index] with { RemainingPrincipal = lots[index].RemainingPrincipal - appliedToLot };
            remaining -= appliedToLot;
        }

        return servicing with
        {
            Balances = servicing.Balances with { PrincipalOutstanding = servicing.Balances.PrincipalOutstanding - appliedHaircut },
            DrawdownLots = lots
        };
    }

    /// <summary>Cash transaction type for an outgoing refund of unapplied cash (PRD-115).</summary>
    public const string UnappliedCashRefundTransactionType = "UnappliedCashRefund";

    /// <summary>
    /// True for cash the loan received. Reconciliation matches expected receipts only against these,
    /// so an outgoing refund can never satisfy a projected payment.
    /// </summary>
    public static bool IsIncomingReceipt(CashTransactionDto transaction)
        => !string.Equals(transaction.TransactionType, UnappliedCashRefundTransactionType, StringComparison.Ordinal);

    /// <summary>
    /// PRD-115: a refund's external reference identifies the outgoing payment, so a second refund under
    /// the same reference is a retry, not a new refund. Refusing it keeps a lost response from moving
    /// held cash and posting Cash twice. Returns the conflict message, or null when the reference is new.
    /// </summary>
    public static string? FindDuplicateRefund(IEnumerable<CashTransactionDto> existing, string externalRef)
        => existing.Any(transaction =>
                string.Equals(transaction.TransactionType, UnappliedCashRefundTransactionType, StringComparison.Ordinal) &&
                string.Equals(transaction.ExternalRef?.Trim(), externalRef.Trim(), StringComparison.Ordinal))
            ? $"A refund under external reference '{externalRef.Trim()}' is already recorded for this loan."
            : null;

    /// <summary>
    /// PRD-115: the amount to apply or refund must be positive and no more than the loan's unapplied
    /// cash. Returns the validation message, or null when the amount is acceptable.
    /// </summary>
    public static string? ValidateUnappliedCashAmount(decimal amount, decimal unappliedCash, string action)
        => amount <= 0m
            ? $"Amount to {action} must be positive."
            : amount > unappliedCash
                ? $"Amount to {action} ({amount:0.00}) exceeds the loan's unapplied cash ({unappliedCash:0.00})."
                : null;

    /// <summary>
    /// Resolves a mixed payment exactly as the F# servicing aggregate does: allocate to amounts owed
    /// (the automatic waterfall, or a manual breakdown capped at the amount owed), then route any
    /// excess by the loan's <see cref="ExcessPaymentApplication"/> rule (PRD-115).
    /// </summary>
    public static MixedPaymentResolutionDto ResolveMixedPayment(
        LoanServicingStateDto servicing,
        DirectLendingTermsDto terms,
        decimal amount,
        PaymentBreakdownDto? requestedBreakdown,
        DateOnly effectiveDate)
    {
        ArgumentNullException.ThrowIfNull(servicing);
        ArgumentNullException.ThrowIfNull(terms);
        if (amount <= 0m)
        {
            return new MixedPaymentResolutionDto(new PaymentBreakdownDto(0m, 0m, 0m, 0m, 0m), "Invalid", null, amount);
        }

        return RouteExcess(servicing, terms, AllocateToAmountsOwed(servicing, terms, amount, requestedBreakdown, effectiveDate));
    }

    /// <summary>
    /// Allocates cash to amounts owed, without routing what is left: the automatic waterfall, or a
    /// manual breakdown capped at what is owed. <see cref="MixedPaymentResolutionDto.UnappliedAmount"/>
    /// is the cash not allocated. Mirrors the F# aggregate's <c>autoAllocate</c> / <c>buildResolution</c>.
    /// </summary>
    public static MixedPaymentResolutionDto AllocateToAmountsOwed(
        LoanServicingStateDto servicing,
        DirectLendingTermsDto terms,
        decimal amount,
        PaymentBreakdownDto? requestedBreakdown,
        DateOnly effectiveDate)
    {
        var remaining = amount;
        var owed = servicing.Balances;
        if (requestedBreakdown is not null)
        {
            // A manual breakdown says where cash goes, but never more than is owed in a bucket:
            // allocating 1,000 to interest when 10 is accrued would record 990 of income that
            // does not exist. Each line is capped at the requested amount, the cash still
            // unallocated, and the bucket's outstanding balance; the rest is returned unallocated.
            decimal Take(decimal requested, decimal outstanding)
            {
                var applied = Math.Min(remaining, Math.Min(Math.Max(0m, requested), Math.Max(0m, outstanding)));
                remaining -= applied;
                return applied;
            }

            var manual = new PaymentBreakdownDto(
                Take(requestedBreakdown.ToInterest, owed.InterestAccruedUnpaid),
                Take(requestedBreakdown.ToCommitmentFee, owed.CommitmentFeeAccruedUnpaid),
                Take(requestedBreakdown.ToFees, owed.FeesAccruedUnpaid),
                Take(requestedBreakdown.ToPenalty, owed.PenaltyAccruedUnpaid),
                Take(requestedBreakdown.ToPrincipal, owed.PrincipalOutstanding));

            return new MixedPaymentResolutionDto(manual, "Manual", "manual-v1", remaining);
        }

        decimal TakeAll(decimal outstanding)
        {
            var applied = remaining <= 0m || outstanding <= 0m ? 0m : Math.Min(remaining, outstanding);
            remaining -= applied;
            return applied;
        }

        var toInterest = TakeAll(owed.InterestAccruedUnpaid);
        var toCommitmentFee = TakeAll(owed.CommitmentFeeAccruedUnpaid);
        var toFees = TakeAll(owed.FeesAccruedUnpaid);
        var toPenalty = TakeAll(owed.PenaltyAccruedUnpaid);
        // During the interest-only period scheduled principal is 0 in the automatic waterfall.
        var toPrincipal = DirectLendingInterop.IsInterestOnlyPeriod(terms.OriginationDate, terms.InterestOnlyMonths, effectiveDate)
            ? 0m
            : TakeAll(owed.PrincipalOutstanding);

        return new MixedPaymentResolutionDto(
            new PaymentBreakdownDto(toInterest, toCommitmentFee, toFees, toPenalty, toPrincipal),
            "WaterfallAuto",
            "waterfall-v1",
            remaining);
    }

    /// <summary>
    /// Routes the cash left after allocation (<see cref="MixedPaymentResolutionDto.UnappliedAmount"/> on
    /// entry) by the loan's excess rule. Mirrors <c>ServicingAggregate.routeExcess</c> in F#.
    /// </summary>
    public static MixedPaymentResolutionDto RouteExcess(LoanServicingStateDto servicing, DirectLendingTermsDto terms, MixedPaymentResolutionDto allocated)
    {
        var excess = allocated.UnappliedAmount;
        if (excess <= 0m)
        {
            return allocated;
        }

        var rule = terms.EffectiveExcessPaymentApplication;
        MixedPaymentResolutionDto Routed(decimal held, decimal toPrincipal, decimal toPrepaid, decimal penalty, string? note)
            => allocated with
            {
                UnappliedAmount = held,
                ExcessToPrincipal = toPrincipal,
                ExcessToPrepaidInterest = toPrepaid,
                ExcessRuleApplied = rule,
                ExcessRuleNote = note,
                PrepaymentPenaltyCharged = penalty
            };

        switch (rule)
        {
            case ExcessPaymentApplication.PrincipalPrepayment when !terms.PrepaymentAllowed:
                return Routed(excess, 0m, 0m, 0m, ExcessPaymentRuleNotes.PrepaymentNotAllowed);

            case ExcessPaymentApplication.PrincipalPrepayment:
                {
                    var principalAfterAllocation = Math.Max(0m, servicing.Balances.PrincipalOutstanding - allocated.Breakdown.ToPrincipal);
                    var toPrincipal = Math.Min(excess, principalAfterAllocation);
                    var held = excess - toPrincipal;
                    var rate = terms.PrepaymentPenaltyRate ?? 0m;
                    var penalty = rate > 0m && toPrincipal > 0m
                        ? Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(toPrincipal * rate, terms.BaseCurrency.ToString())
                        : 0m;
                    return Routed(held, toPrincipal, 0m, penalty, held > 0m ? ExcessPaymentRuleNotes.ExceedsOutstandingPrincipal : null);
                }

            case ExcessPaymentApplication.PrepaidInterest:
                return Routed(0m, 0m, excess, 0m, null);

            default:
                return Routed(excess, 0m, 0m, 0m, null);
        }
    }

    public static DirectLendingPersistenceBatch WithOutbox(
        Guid loanId,
        Guid sourceEventId,
        string eventType,
        DateOnly? effectiveDate,
        long servicingRevision,
        DirectLendingEventWriteMetadata metadata,
        DirectLendingPersistenceBatch? batch,
        bool includeReconciliation = true)
    {
        if (metadata.ReplayFlag)
        {
            return batch ?? DirectLendingPersistenceBatch.Empty;
        }

        var messages = new List<DirectLendingOutboxMessageWrite>();
        messages.Add(CreateOutboxMessage("direct-lending.projection.requested"));
        messages.Add(CreateOutboxMessage("direct-lending.journal.requested"));
        if (includeReconciliation)
        {
            messages.Add(CreateOutboxMessage("direct-lending.reconciliation.requested"));
        }

        return new DirectLendingPersistenceBatch(
            batch?.CashTransactions ?? [],
            batch?.PaymentAllocations ?? [],
            batch?.FeeBalances ?? [],
            (batch?.OutboxMessages ?? []).Concat(messages).ToArray());

        DirectLendingOutboxMessageWrite CreateOutboxMessage(string topic)
            => new(
                topic,
                // Every event drafts its own journal, and each restructuring and committed remittance
                // needs its own handoff. A loan-wide key collides with loan.created under the
                // (topic, message_key) unique constraint, which silently drops the later message.
                // Projection and reconciliation stay loan-wide otherwise: a projection starts at its
                // as-of date, so one per event would drop amounts already due from the obligations.
                topic == "direct-lending.journal.requested" || metadata.Remittance is not null || eventType is "loan.restructured" or "LoanRestructured"
                    ? $"{loanId:D}/{sourceEventId:D}"
                    : loanId.ToString("D"),
                JsonSerializer.Serialize(new
                {
                    loanId,
                    sourceEventId,
                    eventType,
                    effectiveDate,
                    servicingRevision,
                    metadata.CommandId,
                    metadata.CorrelationId,
                    metadata.CausationId,
                    metadata.SourceSystem
                }, EventJsonOptions),
                JsonSerializer.Serialize(new
                {
                    metadata.CommandId,
                    metadata.CorrelationId,
                    metadata.CausationId,
                    metadata.SourceSystem
                }, EventJsonOptions),
                DateTimeOffset.UtcNow,
                (DateTimeOffset?)null);
    }

    public static IReadOnlyList<DrawdownLotDto> ApplyPaymentToLots(IReadOnlyList<DrawdownLotDto> lots, decimal appliedAmount)
    {
        var updated = lots.ToArray();
        var remaining = appliedAmount;
        foreach (var i in Enumerable.Range(0, updated.Length).OrderBy(index => updated[index].DrawdownDate))
        {
            if (remaining <= 0m)
                break;
            var lot = updated[i];
            if (lot.RemainingPrincipal <= 0m)
            {
                continue;
            }

            var appliedToLot = Math.Min(remaining, lot.RemainingPrincipal);
            updated[i] = lot with
            {
                RemainingPrincipal = lot.RemainingPrincipal - appliedToLot
            };
            remaining -= appliedToLot;
        }

        return updated;
    }

    public static IReadOnlyList<ServicingRevisionDto> PrependRevision(
        IReadOnlyList<ServicingRevisionDto> history,
        long revisionNumber,
        string sourceType,
        DateOnly effectiveAsOf,
        string notes)
    {
        return new[]
        {
            new ServicingRevisionDto(
                revisionNumber,
                sourceType,
                effectiveAsOf,
                DateTimeOffset.UtcNow,
                notes)
        }.Concat(history).ToArray();
    }

    public static T RequireSuccess<T>(DirectLendingCommandResult<T> result)
        => result.IsSuccess
            ? result.Value!
            : throw new DirectLendingCommandException(result.Error!);

    public static T? RequireSuccessOrNotFound<T>(DirectLendingCommandResult<T> result) where T : class
        => result.Error?.Code == DirectLendingErrorCode.NotFound
            ? null
            : RequireSuccess(result);

    public static System.Nullable<decimal> ToNullable(decimal? value) =>
        value.HasValue ? new System.Nullable<decimal>(value.Value) : new System.Nullable<decimal>();
}

/// <summary>Outcome of <see cref="DirectLendingServiceSupport.FindCommittedCommand"/>.</summary>
public enum CommittedCommandMatch
{
    /// <summary>The command id is not recorded: process the command.</summary>
    None,

    /// <summary>The same request already committed: return the committed state.</summary>
    Replay,

    /// <summary>The command id was used for a different mutation or different inputs.</summary>
    Conflict
}
