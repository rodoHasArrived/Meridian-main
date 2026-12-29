using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

public sealed partial class SecurityMasterAccountingEventService
{
    private static AccrualComparisonDto CompareAccrual(SecurityMasterAccountingEventRequest request,
        SecurityMasterAccountingSecurity security, SecurityMasterAccountingPosition position,
        AccountingTermsHistory history, AccrualCalculationResultDto? existing)
    {
        var evidence = history.Intervals.Select(interval => new AccrualComparisonIntervalDto(
            interval.Start, interval.EndExclusive, interval.Sources.Select(s => s.StreamVersion).ToArray(),
            null, null, null)).ToArray();
        AccrualComparisonDto Review(string reason) => new(security.SecurityId, position.AccountId, existing?.EventId,
            history.Change, existing?.AccruedAmount, null, reason, evidence);

        if (history.Change == AccrualChangeKind.IncompleteCoverage)
            return Review("Contractual history is incomplete or inconsistent. Review period coverage.");
        if (history.Change == AccrualChangeKind.RetroactiveCorrection)
            return Review("Terms were recorded after taking effect. Review the correction and any affected closed periods.");
        if (existing is null || existing.AccrualStartDate != request.PeriodStart ||
            existing.AccrualEndDate != request.PeriodEnd || security.Currency != "USD" ||
            history.Intervals.Count < 2)
            return Review("The period has no comparable full-period USD accrual.");

        var baseline = history.Intervals[^1].Sources[^1].Definition;
        var results = new List<AccrualComparisonIntervalDto>();
        decimal total = 0;
        var days = 0;
        foreach (var interval in history.Intervals)
        {
            var definition = interval.Sources[0].Definition;
            if (interval.Start.UtcDateTime.TimeOfDay != TimeSpan.Zero || interval.EndExclusive.UtcDateTime.TimeOfDay != TimeSpan.Zero ||
                interval.Sources.Any(source => !IsSupportedCd(source.Definition, baseline)))
                return Review("Only a rate change on a quarterly fixed USD 30/360 CD at midnight UTC can be compared. Review contractual repricing.");

            var input = SecurityMasterAccountingEventSourceAdapter.ToAccountingSecurity(definition);
            var terms = input.FixedIncomeTerms!;
            if (terms is not
                {
                    CouponRate: > 0m, CouponRateUnit: RateUnit.Percent, CouponType: "Fixed",
                    DayCountConvention: "30/360", PaymentFrequencyPerYear: 4
                } ||
                terms.IssueDate is null || terms.IssueDate > request.PeriodStart ||
                terms.MaturityDate is null || terms.MaturityDate < request.PeriodEnd ||
                (terms with { CouponRate = security.FixedIncomeTerms!.CouponRate }) != security.FixedIncomeTerms ||
                input.AccountingRule != security.AccountingRule ||
                !ResolveCouponRate(input, terms.CouponRate.Value).Resolution.TryGetFraction(out var rate))
                return Review("The CD terms differ from the period-end inputs beyond the supported coupon change.");

            var from = DateOnly.FromDateTime(interval.Start.UtcDateTime);
            var to = DateOnly.FromDateTime(interval.EndExclusive.UtcDateTime);
            var count = DayCountConventions.Days(DayCountConvention.Thirty360, from, to);
            decimal amount;
            try
            {
                amount = position.ParAmount * rate * DayCountConventions.Fraction(DayCountConvention.Thirty360, from, to);
                total += amount;
            }
            catch (OverflowException)
            {
                return Review("The historical coupon exceeds the supported calculation range.");
            }
            days += count;
            results.Add(evidence[results.Count] with { AccrualDays = count, AnnualRate = rate, UnroundedAmount = amount });
        }

        if (days != existing.AccrualDays || results.Any(item => item.AccrualDays <= 0) ||
            SecurityMasterAccountingEventSourceAdapter.ToAccountingSecurity(baseline).FixedIncomeTerms != security.FixedIncomeTerms)
            return Review("The contractual intervals do not reconcile to the existing day count or period-end terms.");

        return new(security.SecurityId, position.AccountId, existing.EventId, history.Change,
            existing.AccruedAmount, RoundMoney(total, security.Currency), null, results);
    }

    // Allow only the economic-only fixture shape. Additional schedule or repricing clauses
    // require Accounting review even when the current mapper would ignore them.
    private static bool IsSupportedCd(SecurityEconomicDefinitionRecord definition, SecurityEconomicDefinitionRecord baseline)
    {
        if (definition is not
            {
                AssetClass: "CertificateOfDeposit", TypeName: "CertificateOfDeposit",
                SubType: "CertificateOfDeposit", Currency: "USD", Status: SecurityStatusDto.Active,
                LegacyAssetClass: "CertificateOfDeposit", LegacyAssetSpecificTerms: null
            } ||
            definition.CommonTerms.ValueKind != JsonValueKind.Object || definition.CommonTerms.GetPropertyCount() != 1 ||
            !definition.CommonTerms.TryGetProperty("accountingClassification", out _) ||
            !JsonElement.DeepEquals(definition.CommonTerms, baseline.CommonTerms))
            return false;

        var economic = definition.EconomicTerms;
        return economic.ValueKind == JsonValueKind.Object && economic.GetPropertyCount() == 5 &&
            economic.TryGetProperty("schemaVersion", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.TryGetInt32(out var number) && number == 2 &&
            economic.TryGetProperty("termsFormat", out var format) && format.ValueKind == JsonValueKind.String &&
            format.ValueEquals("economic") &&
            economic.TryGetProperty("coupon", out var coupon) && coupon.ValueKind == JsonValueKind.Object &&
            coupon.GetPropertyCount() == 4 &&
            economic.TryGetProperty("maturity", out var maturity) && maturity.ValueKind == JsonValueKind.Object &&
            maturity.GetPropertyCount() == 2 &&
            economic.TryGetProperty("rateConvention", out var unit) && unit.ValueKind == JsonValueKind.Object &&
            unit.GetPropertyCount() == 1;
    }
}
