using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>One holder of record's share of a declared distribution, as allocated.</summary>
public sealed record FundInvestorDistributionEntitlement(
    string DistributionId,
    string InvestorId,
    DateOnly RecordDate,
    decimal Amount);

/// <summary>
/// Everything a single-class investor statement for one period is built from.
/// </summary>
/// <param name="PeriodStart">Opening position is the register at the close of this date.</param>
/// <param name="PeriodEnd">Closing position is the register at the close of this date.</param>
/// <param name="OpeningNavPerUnit">Approved NAV per unit at the opening close; <see langword="null"/> means unavailable, not zero.</param>
/// <param name="ClosingNavPerUnit">Approved NAV per unit at the closing close, net of fees and declared distributions.</param>
/// <param name="Movements">Inception-to-date dealt movements for the class.</param>
/// <param name="Distributions">Allocated distribution entitlements; those with a record date in the period are reported.</param>
public sealed record FundInvestorUnitStatementRequest(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal? OpeningNavPerUnit,
    decimal? ClosingNavPerUnit,
    IReadOnlyList<FundUnitMovement> Movements,
    IReadOnlyList<FundInvestorDistributionEntitlement>? Distributions = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundInvestorUnitStatementStatus>))]
public enum FundInvestorUnitStatementStatus
{
    /// <summary>Every value and result was established.</summary>
    Complete = 0,

    /// <summary>A NAV the period needs is unavailable; units and flows are shown, values and results are not.</summary>
    Blocked = 1,
}

/// <summary>
/// One investor's capital rollforward for the period. Value and result fields are
/// <see langword="null"/> when the statement is blocked.
/// </summary>
/// <param name="Subscriptions">Cash subscribed at dealings in the period.</param>
/// <param name="Redemptions">Redemption proceeds owed for dealings in the period.</param>
/// <param name="Distributions">Distributions with a record date in the period (entitlements, paid or not).</param>
/// <param name="InvestmentResult">
/// Closing value − opening value − subscriptions + redemptions + distributions: the change in the
/// investor's value that capital flows do not explain.
/// </param>
/// <param name="ModifiedDietzReturn">
/// Investment result ÷ (opening value + day-weighted net flows); <see langword="null"/> when that
/// average capital is not positive.
/// </param>
public sealed record FundInvestorUnitStatementLine(
    string InvestorId,
    decimal OpeningUnits,
    decimal UnitsIssued,
    decimal UnitsCancelled,
    decimal ClosingUnits,
    decimal OpeningOwnership,
    decimal ClosingOwnership,
    decimal? OpeningValue,
    decimal Subscriptions,
    decimal Redemptions,
    decimal Distributions,
    decimal? ClosingValue,
    decimal? InvestmentResult,
    decimal? ModifiedDietzReturn);

/// <summary>
/// A class-level investor capital statement for one period, with the class rollforward and the
/// rounding left between the class valuation and the sum of investor values.
/// </summary>
/// <param name="ClassOpeningValue">Opening units outstanding × opening NAV per unit, at currency precision.</param>
/// <param name="OpeningValuationResidual">Class opening value − Σ investor opening values.</param>
/// <param name="ClosingValuationResidual">Class closing value − Σ investor closing values.</param>
/// <param name="InputDigest">SHA-256 of the canonical inputs, so a retained statement can be matched to what built it.</param>
public sealed record FundInvestorUnitStatement(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Method,
    FundInvestorUnitStatementStatus Status,
    decimal? OpeningNavPerUnit,
    decimal? ClosingNavPerUnit,
    decimal OpeningUnitsOutstanding,
    decimal ClosingUnitsOutstanding,
    decimal? ClassOpeningValue,
    decimal? ClassClosingValue,
    decimal TotalSubscriptions,
    decimal TotalRedemptions,
    decimal TotalDistributions,
    decimal? TotalInvestmentResult,
    decimal? OpeningValuationResidual,
    decimal? ClosingValuationResidual,
    IReadOnlyList<FundInvestorUnitStatementLine> Lines,
    IReadOnlyList<FundDealingDiagnostic> Diagnostics,
    string InputDigest);

/// <summary>
/// Builds a single-class investor capital statement from the dealt unit register, allocated
/// distributions and the approved NAV per unit at the opening and closing dates.
/// </summary>
/// <remarks>
/// <para>Method <c>unit-register-capital-rollforward-v1</c>. Each investor's value is units held ×
/// NAV per unit at the opening and closing close. Subscriptions and redemptions enter at their dealt
/// cash amounts, so a subscription at NAV adds as much to value as it adds to contributions and
/// never shows as investment result, and a redemption at NAV never shows as a loss. Distributions
/// are added back because the closing NAV is after the payable: the investor receives in cash what
/// the unit price gave up.</para>
/// <para>Entitlement amounts are taken as allocated; this builder does not re-derive them from units
/// held at the record date (that is <see cref="FundUnitDistributionCalculator"/>'s job).</para>
/// <para>The money-weighted return is Modified Dietz: flows are weighted by the days from their
/// dealing or record date to the period end over the days in the period. It is an approximation
/// of an investor IRR for the period, not a class time-weighted return; investors in the same class
/// who came and went at different times correctly see different returns. A large flow close to the
/// period end leaves little average capital, so the ratio can be extreme; read it beside the amount.</para>
/// <para>The statement fails closed. A NAV needed for a period with units outstanding that is not
/// supplied blocks every value and result; the register's units and flows are still reported. NAV
/// per unit is taken as the net, approved class price: fees, accruals and distribution payables are
/// already inside it, and this statement neither recomputes NAV nor accrues anything.</para>
/// </remarks>
public static class FundInvestorUnitStatementBuilder
{
    public const string Method = "unit-register-capital-rollforward-v1";

    public static FundInvestorUnitStatement Build(FundInvestorUnitStatementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ShareClassId);
        var currency = InvestorCommitment.NormalizeCurrency(request.Currency, nameof(request.Currency));
        if (request.PeriodEnd <= request.PeriodStart)
            throw new ArgumentException("A statement period must end after it starts.", nameof(request));
        if (request.OpeningNavPerUnit is < 0m || request.ClosingNavPerUnit is < 0m)
            throw new ArgumentException("A NAV per unit cannot be negative; leave it empty when it is unavailable.", nameof(request));

        var fundId = request.FundId.Trim();
        var classId = request.ShareClassId.Trim();
        var movements = FundUnitMovementRegister.Normalize(request.Movements, currency);
        var distributions = NormalizeDistributions(request.Distributions, movements, currency);
        var digest = ComputeDigest(request, fundId, classId, currency, movements, distributions);

        var opening = FundUnitMovementRegister.HoldingsAt(movements, request.PeriodStart);
        var closing = FundUnitMovementRegister.HoldingsAt(movements, request.PeriodEnd);
        var inPeriod = movements.Where(movement => movement.DealingDate > request.PeriodStart && movement.DealingDate <= request.PeriodEnd).ToArray();
        var periodDistributions = distributions.Where(entitlement => entitlement.RecordDate > request.PeriodStart && entitlement.RecordDate <= request.PeriodEnd).ToArray();
        var openingUnits = opening.Values.Sum();
        var closingUnits = closing.Values.Sum();

        var diagnostics = new List<FundDealingDiagnostic>();
        if (openingUnits > 0m && request.OpeningNavPerUnit is null)
            diagnostics.Add(new("fund.statement.opening-nav-unavailable",
                $"{openingUnits} units are outstanding at the close of {request.PeriodStart:yyyy-MM-dd} but no NAV per unit was supplied. A missing price is not zero, so no opening value was stated."));
        if (closingUnits > 0m && request.ClosingNavPerUnit is null)
            diagnostics.Add(new("fund.statement.closing-nav-unavailable",
                $"{closingUnits} units are outstanding at the close of {request.PeriodEnd:yyyy-MM-dd} but no NAV per unit was supplied. A missing price is not zero, so no closing value was stated."));
        var blocked = diagnostics.Count > 0;
        var openingNav = request.OpeningNavPerUnit ?? 0m;
        var closingNav = request.ClosingNavPerUnit ?? 0m;
        var periodDays = (decimal)(request.PeriodEnd.DayNumber - request.PeriodStart.DayNumber);

        // An investor who left before the period and dealt nothing in it has no line.
        var investors = opening.Where(static pair => pair.Value != 0m).Select(static pair => pair.Key)
            .Concat(closing.Where(static pair => pair.Value != 0m).Select(static pair => pair.Key))
            .Concat(inPeriod.Select(static movement => movement.InvestorId))
            .Concat(periodDistributions.Select(static entitlement => entitlement.InvestorId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        var movementsByInvestor = inPeriod.ToLookup(static movement => movement.InvestorId, StringComparer.Ordinal);
        var distributionsByInvestor = periodDistributions.ToLookup(static entitlement => entitlement.InvestorId, StringComparer.Ordinal);
        var lines = new List<FundInvestorUnitStatementLine>();
        foreach (var investorId in investors)
        {
            var own = movementsByInvestor[investorId];
            var subscriptions = own.Where(static movement => movement.Kind == FundDealingOrderKind.Subscription).ToArray();
            var redemptions = own.Where(static movement => movement.Kind == FundDealingOrderKind.Redemption).ToArray();
            var paid = distributionsByInvestor[investorId].ToArray();
            var unitsOpen = opening.GetValueOrDefault(investorId);
            var unitsClose = closing.GetValueOrDefault(investorId);
            var subscribed = subscriptions.Sum(static movement => movement.CashAmount);
            var redeemed = redemptions.Sum(static movement => movement.CashAmount);
            var distributed = paid.Sum(static entitlement => entitlement.Amount);

            decimal? openValue = null, closeValue = null, result = null, dietz = null;
            if (!blocked)
            {
                openValue = LedgerCurrencyRounding.RoundCurrency(unitsOpen * openingNav, currency);
                closeValue = LedgerCurrencyRounding.RoundCurrency(unitsClose * closingNav, currency);
                result = closeValue - openValue - subscribed + redeemed + distributed;

                var weightedFlows = subscriptions.Sum(movement => movement.CashAmount * Weight(movement.DealingDate))
                    - redemptions.Sum(movement => movement.CashAmount * Weight(movement.DealingDate))
                    - paid.Sum(entitlement => entitlement.Amount * Weight(entitlement.RecordDate));
                var averageCapital = openValue.Value + weightedFlows;
                dietz = averageCapital > 0m ? Math.Round(result.Value / averageCapital, 10, MidpointRounding.ToEven) : null;
            }

            lines.Add(new FundInvestorUnitStatementLine(
                investorId,
                unitsOpen,
                subscriptions.Sum(static movement => movement.Units),
                redemptions.Sum(static movement => movement.Units),
                unitsClose,
                openingUnits > 0m ? Math.Round(unitsOpen / openingUnits, 10, MidpointRounding.ToEven) : 0m,
                closingUnits > 0m ? Math.Round(unitsClose / closingUnits, 10, MidpointRounding.ToEven) : 0m,
                openValue,
                subscribed,
                redeemed,
                distributed,
                closeValue,
                result,
                dietz));
        }

        decimal? classOpen = blocked ? null : LedgerCurrencyRounding.RoundCurrency(openingUnits * openingNav, currency);
        decimal? classClose = blocked ? null : LedgerCurrencyRounding.RoundCurrency(closingUnits * closingNav, currency);
        decimal? totalResult = blocked ? null : lines.Sum(static line => line.InvestmentResult!.Value);

        return new FundInvestorUnitStatement(fundId, classId, currency, request.PeriodStart, request.PeriodEnd, Method,
            blocked ? FundInvestorUnitStatementStatus.Blocked : FundInvestorUnitStatementStatus.Complete,
            request.OpeningNavPerUnit, request.ClosingNavPerUnit, openingUnits, closingUnits, classOpen, classClose,
            lines.Sum(static line => line.Subscriptions), lines.Sum(static line => line.Redemptions),
            lines.Sum(static line => line.Distributions), totalResult,
            classOpen - (blocked ? null : lines.Sum(static line => line.OpeningValue!.Value)),
            classClose - (blocked ? null : lines.Sum(static line => line.ClosingValue!.Value)),
            lines, diagnostics, digest);

        decimal Weight(DateOnly date) => (request.PeriodEnd.DayNumber - date.DayNumber) / periodDays;
    }

    private static IReadOnlyList<FundInvestorDistributionEntitlement> NormalizeDistributions(
        IReadOnlyList<FundInvestorDistributionEntitlement>? distributions, IReadOnlyList<FundUnitMovement> movements, string currency)
    {
        var keys = new HashSet<(string, string)>();
        var recordDates = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        // One declaration names many investors, all measured against the same class-wide holdings.
        var holdings = new Dictionary<DateOnly, IReadOnlyDictionary<string, decimal>>();
        var normalized = new List<FundInvestorDistributionEntitlement>();
        foreach (var entitlement in distributions ?? [])
        {
            if (entitlement is null || string.IsNullOrWhiteSpace(entitlement.DistributionId) || string.IsNullOrWhiteSpace(entitlement.InvestorId))
                throw new ArgumentException("Every distribution entitlement needs a distribution and an investor.", nameof(distributions));
            var trimmed = entitlement with { DistributionId = entitlement.DistributionId.Trim(), InvestorId = entitlement.InvestorId.Trim() };
            if (!keys.Add((trimmed.DistributionId, trimmed.InvestorId)))
                throw new ArgumentException($"Investor '{trimmed.InvestorId}' has distribution '{trimmed.DistributionId}' more than once; it would be counted twice.", nameof(distributions));
            if (recordDates.TryGetValue(trimmed.DistributionId, out var recordDate) && recordDate != trimmed.RecordDate)
                throw new ArgumentException($"Distribution '{trimmed.DistributionId}' has more than one record date; one declaration has one record date.", nameof(distributions));
            recordDates[trimmed.DistributionId] = trimmed.RecordDate;
            if (trimmed.Amount <= 0m || LedgerCurrencyRounding.RoundCurrency(trimmed.Amount, currency) != trimmed.Amount)
                throw new ArgumentException($"Distribution '{trimmed.DistributionId}' for '{trimmed.InvestorId}' must be a positive {currency} amount at currency precision.", nameof(distributions));
            if (!holdings.TryGetValue(trimmed.RecordDate, out var atRecord))
                holdings[trimmed.RecordDate] = atRecord = FundUnitMovementRegister.HoldingsAt(movements, trimmed.RecordDate);
            if (atRecord.GetValueOrDefault(trimmed.InvestorId) <= 0m)
                throw new ArgumentException($"Investor '{trimmed.InvestorId}' held no units at the record date of '{trimmed.DistributionId}', so is not a holder of record.", nameof(distributions));
            normalized.Add(trimmed);
        }

        return normalized.OrderBy(static entitlement => entitlement.RecordDate)
            .ThenBy(static entitlement => entitlement.DistributionId, StringComparer.Ordinal)
            .ThenBy(static entitlement => entitlement.InvestorId, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ComputeDigest(FundInvestorUnitStatementRequest request, string fundId, string classId, string currency,
        IReadOnlyList<FundUnitMovement> movements, IReadOnlyList<FundInvestorDistributionEntitlement> distributions)
    {
        var builder = new System.Text.StringBuilder();
        builder.Field(Method).Field(fundId).Field(classId).Field(currency)
            .Field(request.PeriodStart.ToString("O")).Field(request.PeriodEnd.ToString("O"))
            .Field(request.OpeningNavPerUnit is { } open ? FundUnitMovementRegister.Canonical(open) : "unavailable")
            .Field(request.ClosingNavPerUnit is { } close ? FundUnitMovementRegister.Canonical(close) : "unavailable");
        FundUnitMovementRegister.AppendDigest(builder, movements);
        foreach (var entitlement in distributions)
            builder.Field("e").Field(entitlement.DistributionId).Field(entitlement.InvestorId)
                .Field(entitlement.RecordDate.ToString("O")).Field(FundUnitMovementRegister.Canonical(entitlement.Amount));
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}

/// <summary>How one investor's figures differ between a retained statement and its correction.</summary>
public sealed record FundInvestorUnitStatementChange(
    string InvestorId,
    decimal OriginalClosingUnits,
    decimal CorrectedClosingUnits,
    decimal? OriginalClosingValue,
    decimal? CorrectedClosingValue,
    decimal? ClosingValueChange,
    decimal? OriginalInvestmentResult,
    decimal? CorrectedInvestmentResult,
    decimal? InvestmentResultChange,
    bool FlowsChanged)
{
    public decimal? OriginalModifiedDietzReturn { get; init; }
    public decimal? CorrectedModifiedDietzReturn { get; init; }
}

/// <summary>
/// A retained statement set beside its correction for the same class and period. Neither
/// statement is changed; the comparison only names what differs.
/// </summary>
public sealed record FundInvestorUnitStatementRestatement(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string OriginalInputDigest,
    string CorrectedInputDigest,
    bool InputsChanged,
    decimal? OriginalClosingNavPerUnit,
    decimal? CorrectedClosingNavPerUnit,
    IReadOnlyList<FundInvestorUnitStatementChange> Changes,
    IReadOnlyList<string> UnchangedInvestorIds);

public static class FundInvestorUnitStatementRestatementComparer
{
    /// <summary>Lists the investors whose units, flows, closing value or result differ.</summary>
    /// <exception cref="ArgumentException">The statements are for different classes, currencies or periods.</exception>
    public static FundInvestorUnitStatementRestatement Compare(FundInvestorUnitStatement original, FundInvestorUnitStatement corrected)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(corrected);
        if (original.FundId != corrected.FundId || original.ShareClassId != corrected.ShareClassId
            || original.Currency != corrected.Currency || original.PeriodStart != corrected.PeriodStart
            || original.PeriodEnd != corrected.PeriodEnd)
            throw new ArgumentException("A correction must restate the same fund, class, currency and period as the retained statement.");

        var before = original.Lines.ToDictionary(static line => line.InvestorId, StringComparer.Ordinal);
        var after = corrected.Lines.ToDictionary(static line => line.InvestorId, StringComparer.Ordinal);
        var changes = new List<FundInvestorUnitStatementChange>();
        var unchanged = new List<string>();
        foreach (var investorId in before.Keys.Concat(after.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var o = before.GetValueOrDefault(investorId);
            var c = after.GetValueOrDefault(investorId);
            var flowsChanged = o?.Subscriptions != c?.Subscriptions || o?.Redemptions != c?.Redemptions
                || o?.Distributions != c?.Distributions || o?.UnitsIssued != c?.UnitsIssued || o?.UnitsCancelled != c?.UnitsCancelled;
            var changed = flowsChanged || o?.ClosingUnits != c?.ClosingUnits || o?.OpeningValue != c?.OpeningValue
                || o?.ClosingValue != c?.ClosingValue || o?.InvestmentResult != c?.InvestmentResult
                || o?.ModifiedDietzReturn != c?.ModifiedDietzReturn;
            if (!changed)
            {
                unchanged.Add(investorId);
                continue;
            }

            changes.Add(new FundInvestorUnitStatementChange(
                investorId,
                o?.ClosingUnits ?? 0m,
                c?.ClosingUnits ?? 0m,
                o?.ClosingValue,
                c?.ClosingValue,
                c?.ClosingValue - o?.ClosingValue,
                o?.InvestmentResult,
                c?.InvestmentResult,
                c?.InvestmentResult - o?.InvestmentResult,
                flowsChanged)
            {
                OriginalModifiedDietzReturn = o?.ModifiedDietzReturn,
                CorrectedModifiedDietzReturn = c?.ModifiedDietzReturn
            });
        }

        return new FundInvestorUnitStatementRestatement(original.FundId, original.ShareClassId, original.Currency,
            original.PeriodStart, original.PeriodEnd, original.InputDigest, corrected.InputDigest,
            !string.Equals(original.InputDigest, corrected.InputDigest, StringComparison.Ordinal),
            original.ClosingNavPerUnit, corrected.ClosingNavPerUnit, changes, unchanged);
    }
}

/// <summary>
/// A retained statement's inputs, the corrected inputs and, optionally, the digest the retained
/// statement carries, so the comparison is proven to start from what was actually retained.
/// </summary>
public sealed record FundInvestorUnitStatementRestatementRequest(
    FundInvestorUnitStatementRequest Original,
    FundInvestorUnitStatementRequest Corrected,
    string? RetainedOriginalInputDigest = null);

public static class FundInvestorUnitStatementRestatementPreview
{
    /// <summary>Rebuilds both statements and compares them.</summary>
    /// <exception cref="ArgumentException">
    /// The rebuilt original does not reproduce the retained digest, or the statements cover different scopes.
    /// </exception>
    public static FundInvestorUnitStatementRestatement Preview(FundInvestorUnitStatementRestatementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Original is null || request.Corrected is null)
            throw new ArgumentException("A restatement needs the retained statement's inputs and the corrected inputs.", nameof(request));
        var original = FundInvestorUnitStatementBuilder.Build(request.Original);
        if (request.RetainedOriginalInputDigest is { } retained && !string.IsNullOrWhiteSpace(retained)
            && !string.Equals(retained.Trim(), original.InputDigest, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The original inputs do not reproduce the retained statement's digest; compare against the inputs that were actually retained.", nameof(request));
        return FundInvestorUnitStatementRestatementComparer.Compare(original, FundInvestorUnitStatementBuilder.Build(request.Corrected));
    }
}
