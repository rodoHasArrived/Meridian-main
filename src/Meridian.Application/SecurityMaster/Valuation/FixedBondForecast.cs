using System.Globalization;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>
/// Calculation experiment only. Historical DCF must continue to refuse multi-period
/// valuations until the transition and reconciliation have been independently verified.
/// </summary>
internal sealed record FixedBondForecast(
    ContractualCashFlowResult Projection,
    IReadOnlyList<SecurityValuationInputDto> Inputs)
{
    internal static async Task<FixedBondForecast> CalculateAsync(
        ISecurityTermsValidTimeReader reader, Guid securityId, DateOnly valuationDate,
        DateTimeOffset knownAt, CancellationToken ct = default)
    {
        var timeline = await reader.GetTimelineAsync(securityId, knownAt, ct).ConfigureAwait(false);
        var inputs = new List<SecurityValuationInputDto>();
        var steps = new List<StructuredStepCouponEntry>();
        var versions = new HashSet<long>();
        ContractualCashFlowContract? original = null;
        string? originalHash = null;
        DateTimeOffset? next = null;
        decimal? previousRate = null;

        foreach (var period in timeline)
        {
            ct.ThrowIfCancellationRequested();
            if (period.SecurityId != securityId || period.Definition.SecurityId != securityId
                || period.Definition.Version != period.StreamVersion || !versions.Add(period.StreamVersion)
                || period.RecordedAt > knownAt || period.ValidTo <= period.ValidFrom
                || (original is not null && next != period.ValidFrom))
                throw new InvalidOperationException("Expected contiguous governing revisions for one bond at the knowledge cutoff.");

            var detail = SecurityMasterValidTimeQuery.ToDetail(period.Definition);
            if (!SecurityAssetClassCatalog.GetOrDefault(detail.AssetClass).CarriesBondCouponStructure
                || detail.Status != SecurityStatusDto.Active)
                throw new NotSupportedException("Only active bonds can contribute to this forecast.");

            var contract = ContractualCashFlowPreviewService.FromSecurity(detail);
            if (contract.Streams is not [var stream] || contract.Exercises is { Count: > 0 }
                || stream.FixedRate is not decimal rate || stream.IndexName is not null
                || stream.SpreadSteps is { Count: > 0 } || stream.SpreadBps != 0
                || stream.Floor is not null || stream.Cap is not null || stream.CouponPeriods is { Count: > 0 }
                || stream.RateSteps is { Count: > 0 } || stream.CouponAmounts is { Count: > 0 }
                || stream.NotionalSchedule is { Count: > 0 } || stream.PikFraction != 0
                || !stream.ExchangesPrincipal || stream.Direction != CashFlowLegDirection.Receive
                || stream.Amortization is not (CashFlowAmortization.Bullet or CashFlowAmortization.ExplicitPrincipal)
                || stream.DayCount is not (DayCountConvention.Actual360 or DayCountConvention.Actual365)
                || stream.Conventions?.AccrualAdjusted == true)
                throw new NotSupportedException("Expected one fixed coupon on an unadjusted actual-day accrual schedule.");

            var issue = new DateTimeOffset(contract.IssueDate, TimeOnly.MinValue, TimeSpan.Zero);
            var maturity = new DateTimeOffset(contract.MaturityDate, TimeOnly.MinValue, TimeSpan.Zero);
            if (original is null)
            {
                if (!period.Covers(issue) || valuationDate < contract.IssueDate || valuationDate > contract.MaturityDate)
                    throw new InvalidOperationException("The forecast needs coverage from issue and an in-term valuation date.");
                if (stream.PrincipalSchedule is { } payments
                    && (payments.DistinctBy(payment => payment.PaymentDate).Count() != payments.Count
                        || payments.Sum(payment => payment.Amount) > stream.Principal))
                    throw new NotSupportedException("Principal payments must be unique by date and within original face.");
                original = contract;
                originalHash = ContractualCashFlowEngine.Hash(contract);
            }
            else
            {
                // Compare the complete mapped contracts, including dated principal cash, with
                // just the coupon replaced. Record equality alone compares schedule lists by reference.
                var normalized = contract with { Streams = [stream with { FixedRate = original.Streams[0].FixedRate }] };
                if (ContractualCashFlowEngine.Hash(normalized) != originalHash
                    || period.ValidFrom.UtcDateTime.TimeOfDay != TimeSpan.Zero)
                    throw new NotSupportedException("Only coupon changes at UTC day boundaries are supported.");
                if (rate != previousRate)
                    steps.Add(new(DateOnly.FromDateTime(period.ValidFrom.UtcDateTime), rate));
            }

            next = period.ValidTo;
            if (next == maturity || detail.EffectiveTo == maturity)
                throw new NotSupportedException("A change on the redemption date requires principal reconciliation.");
            if (detail.EffectiveFrom > (period.ValidFrom < issue ? issue : period.ValidFrom)
                || detail.EffectiveTo < (next < maturity ? next : maturity))
                throw new InvalidOperationException("The revision expires or starts inside its accrual interval.");

            inputs.Add(new("SecurityTerms", period.StreamVersion.ToString(CultureInfo.InvariantCulture),
                securityId, period.StreamVersion, ContractualCashFlowEngine.Hash(new SecurityTermsDigest(
                    detail.CommonTerms, detail.AssetSpecificTerms)), period.ValidFrom, period.RecordedAt));
            previousRate = rate;
            if (next is null || next > maturity)
            {
                // Walk once from issue. The engine carries balance and unpaid interest over
                // [start, end) slices and filters only emitted payments at the valuation date.
                var combined = original with { Streams = [original.Streams[0] with { RateSteps = steps }] };
                var projection = ContractualCashFlowEngine.Calculate(combined, new(valuationDate, knownAt),
                    sourceVersion: "fixed-bond-forecast-experiment");
                return new(projection, inputs.ToArray());
            }
        }

        throw new InvalidOperationException("Missing bond history through maturity.");
    }
}
