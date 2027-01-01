using System.Text.Json;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>Identical evidence for a quote and a calculated bond on the same retained terms.</summary>
internal static class BondPrincipalEvidence
{
    private const string Version = "opening-principal-v1";
    private const string Calendar = "UnadjustedContractualDate";

    // Only the bond and pool single-stream walks can reconcile a published balance to
    // principal payments. A fixed-bullet profile or a leg's own notional must not change.
    internal static SecurityCashFlowBlockerDto? FactorProjectionBlocker(
        SecurityDetailDto security, StructuredCashFlowTerms terms)
    {
        var descriptor = SecurityAssetClassCatalog.GetOrDefault(security.AssetClass);
        if (!terms.HasLegs && (descriptor.CarriesBondCouponStructure
            || descriptor.CashFlowBehavior == SecurityCashFlowBehavior.FactorAmortizing))
            return null;
        return new("UnsupportedFactorObservations",
            $"Published factors cannot be applied to this {security.AssetClass} schedule. Reconcile the factor evidence before projecting.");
    }

    /// <summary>Use the same revision cutoff for quotes and schedules.</summary>
    internal static async Task<(StructuredFactorScheduleEntry[]? Entries, string? Blocker)> ReadFactorsAsync(
        ISecurityFactorObservationStore store, Guid securityId, DateTimeOffset knownAt, CancellationToken ct)
    {
        var rows = await store.ListEffectiveAsync(securityId, knownAt, ct).ConfigureAwait(false);
        if (rows.Count == 0)
            return (null, null);

        var dates = new HashSet<DateOnly>();
        foreach (var row in rows)
        {
            if (row.SecurityId != securityId || row.RecordedAt == default || row.RecordedAt > knownAt
                || row.EffectiveDate == default || row.Factor is < 0m or > 1m || !dates.Add(row.EffectiveDate))
                return (null, "Factor observations must match the security and knowledge cutoff with one valid factor per effective date.");
        }
        return (rows.OrderBy(row => row.EffectiveDate)
            .Select(row => new StructuredFactorScheduleEntry(row.EffectiveDate, row.Factor)).ToArray(), null);
    }

    internal static string? MissingInput(SecurityDetailDto security, StructuredCashFlowTerms terms, DateOnly date)
    {
        var currency = security.Currency?.Trim();
        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetter))
            return "Opening principal requires a three-letter currency.";
        if (date == default)
            return "Opening principal requires an economic date.";
        if (terms.PrincipalFace is not > 0m)
            return "Opening principal requires a positive original face.";
        var issue = terms.IssueDate ?? DateOnly.FromDateTime(security.EffectiveFrom.UtcDateTime);
        if (issue == default || terms.MaturityDate is not { } maturity || maturity <= issue)
            return "Opening principal requires a retained issue or effective date and a later maturity date.";
        if (date < issue || date > maturity)
            return "The calculation date falls outside the bond's contractual lifetime.";
        var sources = StructuredCashFlowTermsResolver.EnumerateTermSources(security).ToArray();
        bool Declared(string key) => sources.Any(source => SecurityTermReader.TryGetProperty(source, key, out var value)
            && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined));
        if (terms.CurrentFactor is null && (Declared("currentFactor") || Declared("factor")))
            return "Opening principal cannot read the supplied current factor.";
        if (terms.CurrentFactor.HasValue && SecurityPrincipalBalance.ReadScalarFactorDate(security) is null
            && (Declared("factorDate") || Declared("currentFactorDate")))
            return "Opening principal cannot read the current factor date.";
        if (terms.CurrentFactor is < 0m or > 1m || terms.FactorSchedule.Any(point => point.Factor is < 0m or > 1m))
            return "Opening principal requires factors in [0, 1].";
        // Apply observations before checking monotonicity. A correction on the same effective
        // date replaces its prior value. An increase across distinct dates is not a paydown.
        IEnumerable<StructuredFactorScheduleEntry> timeline = terms.FactorSchedule;
        if (terms.CurrentFactor is { } scalar && SecurityPrincipalBalance.ReadScalarFactorDate(security) is { } scalarDate)
        {
            if (terms.FactorSchedule.Any(point => point.AsOfDate == scalarDate && point.Factor != scalar))
                return "The scalar and scheduled factors conflict on the same date.";
            timeline = timeline.Append(new(scalarDate, scalar)).OrderBy(point => point.AsOfDate);
        }
        var previous = 1m;
        foreach (var point in timeline)
        {
            if (point.Factor > previous)
                return "An increasing factor history requires a separately governed balance restatement.";
            previous = point.Factor;
        }
        if (terms.PrincipalSchedule?.Any(row => row.Amount < 0m) == true)
            return "Opening principal cannot use negative payments.";
        return null;
    }

    internal static BondOpeningPrincipal Describe(SecurityDetailDto security, StructuredCashFlowTerms terms, DateOnly date,
        IReadOnlyList<StructuredFactorScheduleEntry>? observations = null)
    {
        var balance = SecurityPrincipalBalance.Calculate(security, terms, date, includeDatedScalar: true);
        var currency = security.Currency.Trim().ToUpperInvariant();
        var precision = CurrencyMinorUnits.GetPrecision(currency);
        // Include the resolved operands, not presentation metadata such as aliases, labels or
        // the JSON property order of the upstream provider. Calendar adjustment of future
        // coupons has its own evidence and cannot change this contractual cutoff.
        var operands = new OpeningPrincipalInputs(Version, security.SecurityId, security.Version,
            date, Calendar, currency, precision, 4, "AwayFromZero",
            terms.IssueDate ?? DateOnly.FromDateTime(security.EffectiveFrom.UtcDateTime),
            terms.MaturityDate, balance.Basis, terms.CurrentFactor, SecurityPrincipalBalance.ReadScalarFactorDate(security),
            terms.FactorSchedule, terms.PrincipalSchedule, observations);
        var digest = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(operands,
            SecurityCashFlowReceiptJsonContext.Default.OpeningPrincipalInputs));
        var input = new BondCalculationInput("OpeningPrincipal", Version, security.Version, digest, security.SecurityId,
            new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        return new(input, currency, precision, Calendar, balance.Basis, balance.Factor, balance.FactorSource,
            balance.FactorDate, balance.CompletedPayments, balance.Exact, balance.Schedule,
            LedgerCurrencyRounding.RoundCurrency(balance.Exact, currency));
    }
}

internal sealed record OpeningPrincipalInputs(
    string Calculation, Guid SecurityId, long SecurityVersion, DateOnly EconomicDate, string Calendar, string Currency,
    int CurrencyPrecision, int SchedulePrecision, string Rounding, DateOnly Issue, DateOnly? Maturity, decimal OriginalFace,
    decimal? Scalar, DateOnly? ScalarDate, IReadOnlyList<StructuredFactorScheduleEntry> EffectiveFactors,
    IReadOnlyList<StructuredPrincipalScheduleEntry>? Payments, IReadOnlyList<StructuredFactorScheduleEntry>? Observations);
