using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Application.SecurityMaster.Valuation;

public sealed partial class AssetPositionMarketValuationService
{
    private const string BondModelKey = "fixed-rate-bullet-position";
    private const string BondModelVersion = "v1";
    private const string BondComparisonBasis = "Dirty market value less posted principal and compatible recorded accrued interest, in one native currency and at the same settlement/accounting cutoff. Unposted comparison; not realized or tax P/L.";

    private async Task<AssetPositionMarketValuationDto> ValueBondAsync(AssetPositionMarketValuationRequest request,
        LedgerBookDto book, BookPositionDto position, PositionEconomicStateDto state, SecurityDetailDto security,
        DateTimeOffset asOf, CancellationToken ct)
    {
        var settlement = request.SettlementDate!.Value;
        var blockers = new List<AssetPositionMarketValuationBlockerDto>();
        var diagnostics = new List<string>
        {
            "Observed retained price and posted carrying evidence are separate from hypothetical valuations. No journal or accounting policy is created.",
            "Economic/recorded cutoffs filter eligible retained inputs; they do not certify historical database transaction visibility.",
            "The retained price contract supplies no provider revision number. Source, observation timestamp, immutable selection receipt and content digest remain available; provider revision is unavailable.",
            "Principal-only carrying amount is never subtracted from dirty value as comparable unrealized P/L."
        };
        var inputs = new List<SecurityValuationInputDto>
        {
            new("SecurityTerms", security.Version.ToString(CultureInfo.InvariantCulture), security.SecurityId, security.Version),
            new("PositionEconomicState", state.EconomicStateId.ToString("D"), state.EconomicStateId, state.Version)
        };
        SecurityPriceGoldenCopyDto? selection = null;
        var detail = new AssetPositionBondValuationDto
        {
            SettlementDate = settlement,
            CarryingAsOfDate = request.ValuationDate,
            OriginalFace = state.OriginalFaceAmount,
            SecurityVersion = security.Version,
            SecurityTermsContentSha256 = BondSecurityTermsDigest.Compute(security.CommonTerms, security.AssetSpecificTerms)
        };
        void Block(string code, string reason, string metric = "All") => blockers.Add(new(code, reason, metric));
        AssetPositionMarketValuationDto Result()
        {
            var status = detail.DirtyMarketValue is null ? "Blocked" : blockers.Count == 0 ? "Ready" : "Partial";
            detail = detail with
            {
                Completeness = status == "Ready" ? "Complete" : status == "Partial" ? "Partial" : "Unavailable",
                InputEvidence = JsonSerializer.SerializeToElement(new { security, position, economicState = state, book, priceSelection = selection }, AssetPositionValuationIdentity.JsonOptions)
            };
            var result = new AssetPositionMarketValuationDto(request.SecurityId, request.PositionId, request.LedgerBookId,
                request.AccountId, request.ValuationDate, request.EconomicStateId, request.EconomicStateVersion,
                status, book.FundProfileId, position.Version, state.Currency, book.AccountingBasis.ToString(),
                position.PositionSide, BondModelKey, BondModelVersion,
                "Clean = original face × retained clean price / 100; settlement accrued = face × shared contractual accrued per 100 / 100; dirty = clean + accrued.",
                BondComparisonBasis, state.OriginalFaceAmount, detail.PrincipalCarryingAmount,
                selection?.GoldenCopyPrice, selection?.Unit ?? SecurityPriceUnit.Unspecified,
                detail.DirtyMarketValue, detail.MarketOverBookDifference, selection?.PriceAsOf, selection?.KnowledgeAsOf,
                selection is null ? "Unavailable" : selection.IsStaleFallback ? "Stale" : "Within pricing hierarchy allowance",
                selection?.IsStaleFallback, selection?.DaysStale, selection?.SelectedSource, selection?.SelectionReceiptId,
                inputs, diagnostics, blockers)
            { BondExplanation = detail };
            return result with { CalculationId = AssetPositionValuationIdentity.Compute(result) };
        }

        if (settlement == default || settlement == DateOnly.MaxValue || request.SelectionReceiptId == Guid.Empty)
        { Block("InvalidSettlement", "Choose an explicit valid valuation settlement date and, when supplied, a valid retained price receipt."); return Result(); }
        if (DateOnly.FromDateTime(security.EffectiveFrom.UtcDateTime) > settlement
            || security.EffectiveTo is { } termsEnd && DateOnly.FromDateTime(termsEnd.UtcDateTime) < settlement
            || position.EffectiveFrom > settlement || position.EffectiveTo < settlement)
        { Block("SettlementScopeMismatch", "The retained security terms and position must also be effective on the selected settlement date."); return Result(); }
        if (state.CurrentFactor is not (null or 1m) || state.PriorFactor is not (null or 1m)
            || state.CurrentFaceAmount is { } currentFace && currentFace != state.OriginalFaceAmount)
        { Block("UnsupportedPrincipalAdjustment", "This batch supports unfactored bullet face only. Resolve retained factor/current-face differences in the instrument workbench."); return Result(); }
        if (bondPolicy is not null && await bondPolicy.GetBlockerAsync(security, ct).ConfigureAwait(false) is { } policyReason)
        { Block("CalculationPolicyBlocked", policyReason); return Result(); }

        try
        {
            var terms = StructuredCashFlowTermsResolver.Resolve(security);
            if (terms.CouponKind != SecurityCouponKind.Fixed || HasUnsupportedBondTerms(security)
                || terms.HasFactorSchedule || terms.CurrentFactor is not (null or 1m) || terms.HasPrincipalSchedule
                || terms.HasLegs || terms.HasStepCouponSchedule || terms.InflationIndex is not null)
            { Block("UnsupportedBondStructure", "Use a declared fixed-rate, non-callable, non-puttable bullet bond without ex-coupon, factor, structured or hypothetical cash-flow features."); return Result(); }
            if (terms.IssueDate is not { } issue || terms.MaturityDate is not { } maturity || settlement < issue || settlement >= maturity)
            { Block("SettlementOutsideLife", "Settlement must fall on or after the retained issue date and before maturity."); return Result(); }
            var declared = ScheduleSpecFactory.Resolve(security, terms, calendars);
            if (declared.Status != DeclaredScheduleStatus.Declared)
            { Block("DeclaredScheduleRequired", declared.Refusal?.Message ?? "Declare reviewed coupon units, cash basis and schedule conventions in Security Master."); return Result(); }
            if (declared.Conventions.AccrualAdjusted != false || declared.Conventions.BusinessDayConvention != "Unadjusted"
                || declared.Conventions.PaymentLagBusinessDays is not (null or 0))
            { Block("UnsupportedSettlementConvention", "This first position explanation requires declared unadjusted accrual/payment dates and no payment lag."); return Result(); }
            var rate = declared.Conventions.CouponRateUnit switch
            { "Percent" => terms.CouponRate / 100m, "Fraction" => terms.CouponRate, _ => null };
            if (rate is null or < 0m || declared.Conventions.CouponCashBasis is not ("Level" or "DayCount"))
            { Block("CouponConventionRequired", "A fixed coupon requires an explicit nonnegative rate, Percent/Fraction unit and Level/DayCount cash basis."); return Result(); }
            var schedule = ScheduleGenerator.Generate(declared.Spec!);
            if (!schedule.Succeeded)
            { Block("ScheduleRefused", schedule.Failure.Message); return Result(); }
            if (!BondContractualEconomics.TryBuild(security.SecurityId, terms, declared, schedule, settlement,
                rate.Value, false, BondYieldConvention.NominalPeriodic, out var flows, out var accruedPer100, out var refusal))
            { Block("AccrualUnavailable", refusal ?? "The declared cash-flow kernel cannot support this settlement."); return Result(); }
            var accrualPeriod = schedule.Periods.SingleOrDefault(period => period.AccrualStart <= settlement && settlement < period.AccrualEnd);
            if (accrualPeriod is null)
            { Block("AccrualPeriodUnavailable", "Settlement does not resolve to one contractual accrual period; review the declared schedule."); return Result(); }
            detail = detail with
            {
                AccrualStart = accrualPeriod.AccrualStart,
                AccrualEnd = accrualPeriod.AccrualEnd,
                NextPaymentDate = accrualPeriod.PaymentDate,
                DayCountConvention = terms.DayCountConvention,
                CouponCashBasis = declared.Conventions.CouponCashBasis,
                AnnualCouponRate = rate,
                AccruedInterestPer100 = accruedPer100
            };
            inputs.Add(new("ContractualEconomics", BondContractualEconomics.ModelVersion));
            inputs.Add(new("ScheduleKernel", schedule.KernelVersion));
            inputs.Add(new("ScheduleMapping", ScheduleSpecFactory.DeclaredMappingVersion));
            foreach (var calendar in schedule.CalendarsUsed)
                inputs.Add(new("BusinessDayCalendar", calendar.CalendarId + ":" + calendar.ContentHash));
            diagnostics.Add($"Contractual cash-flow kernel resolved {flows.Count} remaining payments; accrued interest is calculated at settlement, without yield solving.");

            selection = request.SelectionReceiptId is { } receiptId
                ? await pricing.GetGoldenCopySelectionAsync(request.SecurityId, request.AccountId, receiptId, ct).ConfigureAwait(false)
                : await pricing.GetGoldenCopyPriceAsOfAsync(request.SecurityId, request.AccountId, asOf, ct).ConfigureAwait(false);
            if (selection?.SelectionReceiptId is not { } selectedId || selectedId == Guid.Empty)
            { Block("PriceReceiptUnavailable", "Retain an eligible account-scoped price observation under the existing pricing hierarchy."); return Result(); }
            var replay = await pricing.GetGoldenCopySelectionAsync(request.SecurityId, request.AccountId, selectedId, ct).ConfigureAwait(false);
            if (replay is null || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(selection), JsonSerializer.SerializeToElement(replay))
                || selection.SecurityId != request.SecurityId || selection.EvaluatedAsOf != asOf
                || selection.PriceAsOf > asOf || selection.KnowledgeAsOf is null || selection.PriceAsOf > selection.KnowledgeAsOf
                || selection.PriceKind != SecurityPriceKind.MarketGoldenCopy)
            { Block("PriceReceiptMismatch", "Reload a golden-copy selection whose retained receipt matches this security, account, economic date and observation. An individually chosen source is not policy selection."); return Result(); }
            if (selection.IsStaleFallback)
            { Block("StalePrice", "The selected source exceeds its retained pricing policy allowance. Refresh the source or review the pricing policy."); return Result(); }
            var hierarchy = selection.HierarchySnapshot;
            var policyEntries = hierarchy?.Entries.Where(entry => entry.SourceId == selection.SelectedSource).ToArray();
            var age = (int)(asOf - selection.PriceAsOf).TotalDays;
            if (hierarchy is null || hierarchy.SecurityId != request.SecurityId
                || hierarchy.AccountId is not null && hierarchy.AccountId != request.AccountId
                || hierarchy.AsOf != selection.HierarchyAsOf || hierarchy.AsOf > asOf
                || policyEntries is not { Length: 1 } || policyEntries[0].MaxDaysStale < age
                || selection.DaysStale != age || age < 0)
            { Block("PricePolicyEvidenceMismatch", "The selected price cannot be verified against its retained security/account pricing hierarchy and freshness allowance. Re-select under the existing policy."); return Result(); }
            if (selection.Unit != SecurityPriceUnit.PercentOfPar || selection.GoldenCopyPrice < 0m
                || selection.Quotation is not { Basis: SecurityPriceBasis.Clean, Convention: SecurityQuotationConvention.Per100Face } quote
                || quote.Status == SecurityQuoteStatus.Unspecified || !Enum.IsDefined(quote.Status) || string.IsNullOrWhiteSpace(quote.SettlementBasis))
            { Block("IncompatibleQuotationBasis", "Select an observed clean price per 100 face with explicit quote status and settlement basis; yield, dirty and currency-per-unit quotations are unavailable in this batch."); return Result(); }
            if (SecurityPriceCurrency.Differs(selection.QuoteCurrency, security.Currency))
            { Block(SecurityPriceCurrency.MismatchCode, $"The retained price is quoted in {selection.QuoteCurrency}; the bond is in {security.Currency}. No FX conversion is applied."); return Result(); }
            if (quote.SettlementDate != settlement)
            { Block("PriceSettlementMismatch", "Use the retained quote's settlement date or select an eligible quotation with matching settlement facts."); return Result(); }
            var priceHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(selection, AssetPositionValuationIdentity.JsonOptions));
            inputs.Add(new("PriceSelectionReceipt", selection.SelectedSource, selectedId, AsOf: selection.PriceAsOf, RecordedAt: selection.KnowledgeAsOf));
            var faceScale = state.OriginalFaceAmount!.Value / 100m;
            var clean = BondSettlementConsideration.Round(checked(faceScale * selection.GoldenCopyPrice), state.Currency);
            var accrued = BondSettlementConsideration.Round(checked(faceScale * accruedPer100), state.Currency);
            detail = detail with
            {
                Quotation = quote,
                HierarchyAsOf = selection.HierarchyAsOf,
                PriceSelectionContentSha256 = priceHash,
                CleanMarketValue = clean,
                SettlementAccruedInterest = accrued,
                DirtyMarketValue = checked(clean + accrued)
            };
            var accounting = await AssetPositionValuationAccounting.ReadAsync(ledger, incomeEvidence, accountingScope,
                request, book, state, security, accrualPeriod.AccrualStart, accrualPeriod.AccrualEnd, ct).ConfigureAwait(false);
            blockers.AddRange(accounting.Blockers);
            detail = detail with
            {
                PrincipalCarryingAmount = accounting.Principal,
                AccruedInterestCarryingAmount = accounting.Accrued,
                AccountingContributions = accounting.Contributions,
                AccountingEvidence = accounting.Evidence
            };
            if (settlement != request.ValuationDate)
                Block("CarryingSettlementMismatch", "Market accrued interest uses settlement. Recalculate on a matching accounting/settlement date before comparing recorded accrued balances; no future accrual is invented.", "UnrealizedPnl");
            if (accounting.Blockers.Count == 0 && settlement == request.ValuationDate && accounting.Principal is { } principal && accounting.Accrued is { } recordedAccrued)
                detail = detail with
                {
                    ComparableCarryingValue = checked(principal + recordedAccrued),
                    MarketOverBookDifference = checked(detail.DirtyMarketValue!.Value - checked(principal + recordedAccrued))
                };
        }
        catch (SecurityScheduleValidationException ex) { Block("InvalidEconomicSchedule", ex.Message); }
        catch (ArithmeticException) { Block("AmountOverflow", "The retained operands exceed supported decimal calculation bounds; review the face, quote and carrying evidence."); }
        return Result();
    }

    private static bool HasUnsupportedBondTerms(SecurityDetailDto security)
    {
        string[] unsupported = [SecurityVersionedTerms.CallScheduleKey, SecurityVersionedTerms.PutScheduleKey,
            "callDate", "mandatoryPutDate", "preRefundDate",
            "cashFlowContract", "bondWorkflow", "exCouponBusinessDays", "exCouponDays", "exCouponPeriod",
            "principalSchedule", "factorSchedule", "factorScheduleEntries", "factorSchedules", "sinkingFundSchedule",
            "sinkSchedule", "stepSchedule", "stepCouponSchedule", "couponSteps", "legs", "swapLegs", "cashFlowLegs"];
        foreach (var source in StructuredCashFlowTermsResolver.EnumerateTermSources(security))
        {
            if (source.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var field in source.EnumerateObject())
            {
                if (unsupported.Contains(field.Name, StringComparer.OrdinalIgnoreCase) && SecurityAssetTermsSchema.IsPopulatedTermValue(field.Value))
                    return true;
                if (field.Name.Equals("isCallable", StringComparison.OrdinalIgnoreCase)
                    || field.Name.Equals("isPuttable", StringComparison.OrdinalIgnoreCase))
                    if (field.Value.ValueKind != JsonValueKind.False && field.Value.ValueKind != JsonValueKind.Null)
                        return true;
            }
        }
        return false;
    }
}
