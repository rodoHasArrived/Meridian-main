using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// A declared class distribution to allocate across the holders of record.
/// </summary>
/// <param name="DistributionId">Identity of the declaration; an identifier already declared is refused.</param>
/// <param name="RecordDate">Holders at the close of this date are entitled.</param>
/// <param name="PaymentDate">Date the payable is due; it is never paid by this calculation.</param>
/// <param name="DeclaredAmount">Total declared in <paramref name="Currency"/>.</param>
/// <param name="Movements">Inception-to-date dealt movements for the class.</param>
/// <param name="NetAssetsAtRecordDate">
/// Class net assets before the distribution, when known. <see langword="null"/> means unknown,
/// not zero: the NAV-per-unit effect is then not stated.
/// </param>
/// <param name="PreviouslyDeclaredDistributionIds">Declarations already allocated for this class.</param>
public sealed record FundUnitDistributionRequest(
    string FundId,
    string ShareClassId,
    string DistributionId,
    string Currency,
    DateOnly RecordDate,
    DateOnly PaymentDate,
    decimal DeclaredAmount,
    IReadOnlyList<FundUnitMovement> Movements,
    decimal? NetAssetsAtRecordDate = null,
    IReadOnlyList<string>? PreviouslyDeclaredDistributionIds = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundUnitDistributionStatus>))]
public enum FundUnitDistributionStatus
{
    /// <summary>The declared amount was split across holders of record.</summary>
    Allocated = 0,

    /// <summary>Nothing was allocated; see the diagnostics.</summary>
    Blocked = 1,
}

/// <summary>One holder of record's entitlement.</summary>
/// <param name="EligibleUnits">Units held at the close of the record date.</param>
/// <param name="UnitsAtPaymentDate">Units held at the payment date, shown so a later redemption is visibly not a reason to withhold.</param>
/// <param name="ExactAmount">Unrounded pro-rata amount.</param>
/// <param name="Amount">Entitlement at the currency precision; a payable, not a payment.</param>
/// <param name="ResidualUnits">Minor units this holder received from the largest-remainder residual.</param>
public sealed record FundUnitDistributionLine(
    string InvestorId,
    decimal EligibleUnits,
    decimal UnitsAtPaymentDate,
    decimal Ownership,
    decimal ExactAmount,
    decimal Amount,
    int ResidualUnits);

/// <summary>
/// The allocation of one declared distribution. When <see cref="Status"/> is
/// <see cref="FundUnitDistributionStatus.Blocked"/> the per-unit and allocated figures are
/// <see langword="null"/> and there are no lines.
/// </summary>
/// <param name="DistributionPerUnit">Declared amount ÷ eligible units, at price precision; informational.</param>
/// <param name="AllocatedTotal">Sum of the lines; equals the declared amount at the currency precision.</param>
/// <param name="NavPerUnitBefore">Net assets ÷ eligible units before the distribution, when net assets were supplied.</param>
/// <param name="NavPerUnitAfter">
/// The same after the payable is recognised; the drop is the distribution, not a loss. Each price is
/// rounded to <see cref="NavPerUnitCalculator.PriceDecimals"/> on its own, so the rounded drop can
/// differ from <see cref="FundUnitDistributionResult.DistributionPerUnit"/> by one price increment.
/// </param>
public sealed record FundUnitDistributionResult(
    string FundId,
    string ShareClassId,
    string DistributionId,
    string Currency,
    DateOnly RecordDate,
    DateOnly PaymentDate,
    string Method,
    FundUnitDistributionStatus Status,
    decimal DeclaredAmount,
    decimal EligibleUnits,
    decimal? DistributionPerUnit,
    decimal? AllocatedTotal,
    int ResidualUnitsDistributed,
    decimal? NetAssetsBefore,
    decimal? NetAssetsAfter,
    decimal? NavPerUnitBefore,
    decimal? NavPerUnitAfter,
    IReadOnlyList<FundUnitDistributionLine> Lines,
    IReadOnlyList<FundDealingDiagnostic> Diagnostics,
    string InputDigest);

/// <summary>
/// Allocates a declared class distribution to the holders of record by units held at the close of
/// the record date.
/// </summary>
/// <remarks>
/// <para>Method <c>record-date-units-largest-remainder-v1</c>. Eligibility is the unit register at
/// the record-date close, so a holder who subscribes after the record date receives nothing and a
/// holder who redeems after it keeps the entitlement. The declared amount is split with
/// <see cref="FundAmountAllocator"/>, so the lines sum exactly to the declared amount and every
/// rounding cent is assigned to a named holder.</para>
/// <para>The result is a payable. It pays nothing, issues no reinvestment units and makes no tax
/// classification; the declared amount carries no character beyond its currency. A distribution
/// lowers net assets and NAV per unit by the same per-unit amount the holder receives, so it is
/// neither a gain nor a loss to the holder.</para>
/// <para>The allocation fails closed when the declaration was already allocated, when no units are
/// outstanding at the record date, or when known net assets are smaller than the declared amount.</para>
/// </remarks>
public static class FundUnitDistributionCalculator
{
    public const string Method = "record-date-units-largest-remainder-v1";

    public static FundUnitDistributionResult Allocate(FundUnitDistributionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ShareClassId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DistributionId);
        var currency = InvestorCommitment.NormalizeCurrency(request.Currency, nameof(request.Currency));
        if (request.PaymentDate < request.RecordDate)
            throw new ArgumentException("A distribution cannot be payable before its record date.", nameof(request));
        if (request.DeclaredAmount <= 0m)
            throw new ArgumentException("A declared distribution must be a positive amount.", nameof(request));
        if (LedgerCurrencyRounding.RoundCurrency(request.DeclaredAmount, currency) != request.DeclaredAmount)
            throw new ArgumentException($"Declared amount {request.DeclaredAmount} has more precision than {currency} allows.", nameof(request));
        if (request.NetAssetsAtRecordDate is < 0m)
            throw new ArgumentException("Net assets at the record date cannot be negative; leave them empty when unknown.", nameof(request));

        var fundId = request.FundId.Trim();
        var classId = request.ShareClassId.Trim();
        var distributionId = request.DistributionId.Trim();
        var movements = FundUnitMovementRegister.Normalize(request.Movements, currency);
        var digest = ComputeDigest(request, fundId, classId, distributionId, currency, movements);

        var atRecord = FundUnitMovementRegister.HoldingsAt(movements, request.RecordDate)
            .Where(static pair => pair.Value > 0m).ToArray();
        var atPayment = FundUnitMovementRegister.HoldingsAt(movements, request.PaymentDate);
        var eligibleUnits = atRecord.Sum(static pair => pair.Value);

        var diagnostics = new List<FundDealingDiagnostic>();
        if ((request.PreviouslyDeclaredDistributionIds ?? []).Any(id => string.Equals(id?.Trim(), distributionId, StringComparison.Ordinal)))
            diagnostics.Add(new("fund.distribution.already-declared",
                $"Distribution '{distributionId}' was already allocated; allocating it again would create a second payable."));
        if (eligibleUnits <= 0m)
            diagnostics.Add(new("fund.distribution.no-holders-of-record",
                $"No units are outstanding at the close of {request.RecordDate:yyyy-MM-dd}, so nobody is entitled to the distribution."));
        if (request.NetAssetsAtRecordDate is { } known && request.DeclaredAmount > known)
            diagnostics.Add(new("fund.distribution.exceeds-net-assets",
                $"The declared {request.DeclaredAmount} {currency} exceeds net assets of {known} {currency} at the record date."));

        if (diagnostics.Count > 0)
        {
            return new FundUnitDistributionResult(fundId, classId, distributionId, currency, request.RecordDate,
                request.PaymentDate, Method, FundUnitDistributionStatus.Blocked, request.DeclaredAmount, eligibleUnits,
                null, null, 0, request.NetAssetsAtRecordDate, null, null, null, [], diagnostics, digest);
        }

        var split = FundAmountAllocator.Allocate(new FundAmountAllocationRequest(
            distributionId,
            request.DeclaredAmount,
            currency,
            "units-held-at-record-date",
            atRecord.Select(static pair => new FundAmountAllocationParticipant(pair.Key, pair.Value)).ToArray()));

        var lines = split.Lines.Select(line => new FundUnitDistributionLine(
                line.ParticipantId,
                line.Basis,
                atPayment.GetValueOrDefault(line.ParticipantId),
                Math.Round(line.BasisShare, 10, MidpointRounding.ToEven),
                line.ExactAmount,
                line.AllocatedAmount,
                line.ResidualUnits))
            .ToArray();

        decimal? netBefore = request.NetAssetsAtRecordDate;
        decimal? netAfter = netBefore - request.DeclaredAmount;
        decimal? navBefore = netBefore is { } before ? NavPerUnitCalculator.RoundPrice(before / eligibleUnits) : null;
        decimal? navAfter = netAfter is { } after ? NavPerUnitCalculator.RoundPrice(after / eligibleUnits) : null;
        if (netBefore is null)
            diagnostics.Add(new("fund.distribution.net-assets-not-supplied",
                "Net assets at the record date were not supplied, so the NAV-per-unit effect is not stated."));

        return new FundUnitDistributionResult(fundId, classId, distributionId, currency, request.RecordDate,
            request.PaymentDate, Method, FundUnitDistributionStatus.Allocated, request.DeclaredAmount, eligibleUnits,
            NavPerUnitCalculator.RoundPrice(request.DeclaredAmount / eligibleUnits), split.AllocatedTotal,
            split.ResidualUnitsDistributed, netBefore, netAfter, navBefore, navAfter, lines, diagnostics, digest);
    }

    private static string ComputeDigest(FundUnitDistributionRequest request, string fundId, string classId,
        string distributionId, string currency, IReadOnlyList<FundUnitMovement> movements)
    {
        var builder = new System.Text.StringBuilder();
        builder.Field(Method).Field(fundId).Field(classId).Field(distributionId).Field(currency)
            .Field(request.RecordDate.ToString("O")).Field(request.PaymentDate.ToString("O"))
            .Field(FundUnitMovementRegister.Canonical(request.DeclaredAmount))
            .Field(request.NetAssetsAtRecordDate is { } net ? FundUnitMovementRegister.Canonical(net) : "unknown");
        FundUnitMovementRegister.AppendDigest(builder, movements);
        foreach (var id in (request.PreviouslyDeclaredDistributionIds ?? []).Where(static id => id is not null)
            .Select(static id => id.Trim()).Order(StringComparer.Ordinal))
            builder.Field("d").Field(id);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
