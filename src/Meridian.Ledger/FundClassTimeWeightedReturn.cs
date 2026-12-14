using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Ledger;

/// <summary>An approved class NAV per unit at the close of <see cref="Date"/>. <see langword="null"/> is unavailable, not zero.</summary>
public sealed record FundNavPerUnitMark(DateOnly Date, decimal? NavPerUnit, string Source);

/// <summary>A distribution per unit that went ex on <see cref="ExDate"/>; the closing NAV of that date is after it.</summary>
public sealed record FundDistributionPerUnit(string DistributionId, DateOnly ExDate, decimal AmountPerUnit);

/// <summary>The dated class prices and per-unit distributions a class return is linked from.</summary>
public sealed record FundClassReturnRequest(
    string FundId,
    string ShareClassId,
    string Currency,
    IReadOnlyList<FundNavPerUnitMark> Marks,
    IReadOnlyList<FundDistributionPerUnit>? Distributions = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundClassReturnStatus>))]
public enum FundClassReturnStatus
{
    /// <summary>Every sub-period was priced, so the cumulative return is stated.</summary>
    Complete = 0,

    /// <summary>A mark is unavailable; the sub-periods touching it and the cumulative return are not stated.</summary>
    Blocked = 1,
}

/// <summary>
/// One sub-period between consecutive marks: <c>(EndNav + DistributionsPerUnit) ÷ StartNav − 1</c>.
/// </summary>
public sealed record FundClassReturnPeriod(
    DateOnly Start,
    DateOnly End,
    decimal? StartNavPerUnit,
    decimal? EndNavPerUnit,
    decimal DistributionsPerUnit,
    decimal? Return);

/// <summary>A class time-weighted return over the marked range.</summary>
/// <param name="CumulativeReturn">Π(1 + sub-period return) − 1, rounded to 10 places; <see langword="null"/> when blocked.</param>
public sealed record FundClassReturnResult(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly Start,
    DateOnly End,
    string Method,
    FundClassReturnStatus Status,
    decimal? CumulativeReturn,
    IReadOnlyList<FundClassReturnPeriod> Periods,
    IReadOnlyList<FundDealingDiagnostic> Diagnostics,
    string InputDigest);

/// <summary>
/// Links a share class's NAV per unit marks into a time-weighted return, the fund-level measure that
/// sits beside each investor's money-weighted figure on the unit statement.
/// </summary>
/// <remarks>
/// <para>Method <c>nav-per-unit-chain-linked-twr-v1</c>. Under forward pricing a subscription or
/// redemption deals at NAV per unit and leaves the price unchanged, so the price series already
/// excludes capital flows; the return of one unit held throughout is the class return. A
/// distribution per unit that goes ex inside a sub-period is added back to that sub-period's closing
/// price, which treats it as reinvested at that closing mark. That is exact when a mark falls on the
/// ex-date and an approximation otherwise; the result names each distribution that needs a mark.</para>
/// <para>NAV per unit is taken as approved and net of fees: the return is net of whatever the price
/// is net of and this calculator accrues nothing. An unavailable mark blocks the sub-periods on
/// either side of it and the cumulative figure; a missing price is never zero. Investors who came and
/// went at different times earn different money-weighted returns from the same class return; neither
/// figure is attributed to the other.</para>
/// </remarks>
public static class FundClassTimeWeightedReturnCalculator
{
    public const string Method = "nav-per-unit-chain-linked-twr-v1";

    public static FundClassReturnResult Calculate(FundClassReturnRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ShareClassId);
        var currency = InvestorCommitment.NormalizeCurrency(request.Currency, nameof(request.Currency));
        var marks = (request.Marks ?? []).Select(mark => mark ?? throw new ArgumentException("A NAV mark cannot be empty.", nameof(request)))
            .OrderBy(static mark => mark.Date).ToArray();
        if (marks.Length < 2)
            throw new ArgumentException("A return needs at least an opening and a closing NAV per unit mark.", nameof(request));
        for (var index = 1; index < marks.Length; index++)
        {
            if (marks[index].Date == marks[index - 1].Date)
                throw new ArgumentException($"More than one NAV per unit mark is dated {marks[index].Date:yyyy-MM-dd}; one approved price per date.", nameof(request));
        }

        if (marks.Any(static mark => mark.NavPerUnit is <= 0m))
            throw new ArgumentException("A NAV per unit mark must be positive; leave it empty when it is unavailable.", nameof(request));

        var start = marks[0].Date;
        var end = marks[^1].Date;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var distributions = new List<FundDistributionPerUnit>();
        foreach (var distribution in request.Distributions ?? [])
        {
            if (distribution is null || string.IsNullOrWhiteSpace(distribution.DistributionId))
                throw new ArgumentException("Every distribution per unit needs a distribution.", nameof(request));
            var id = distribution.DistributionId.Trim();
            if (!ids.Add(id))
                throw new ArgumentException($"Distribution '{id}' appears more than once; it would be added back twice.", nameof(request));
            if (distribution.AmountPerUnit <= 0m)
                throw new ArgumentException($"Distribution '{id}' must be a positive amount per unit.", nameof(request));
            if (distribution.ExDate <= start || distribution.ExDate > end)
                throw new ArgumentException($"Distribution '{id}' goes ex on {distribution.ExDate:yyyy-MM-dd}, outside the marked range after {start:yyyy-MM-dd} up to {end:yyyy-MM-dd}.", nameof(request));
            distributions.Add(distribution with { DistributionId = id });
        }

        distributions.Sort(static (left, right) => left.ExDate != right.ExDate
            ? left.ExDate.CompareTo(right.ExDate)
            : string.CompareOrdinal(left.DistributionId, right.DistributionId));

        var diagnostics = new List<FundDealingDiagnostic>();
        foreach (var mark in marks.Where(static mark => mark.NavPerUnit is null))
            diagnostics.Add(new("fund.class-return.mark-unavailable",
                $"The NAV per unit at the close of {mark.Date:yyyy-MM-dd} is unavailable; the sub-periods either side of it and the cumulative return are not stated."));
        var markDates = marks.Select(static mark => mark.Date).ToHashSet();
        foreach (var distribution in distributions.Where(item => !markDates.Contains(item.ExDate)))
            diagnostics.Add(new("fund.class-return.distribution-between-marks",
                $"Distribution '{distribution.DistributionId}' went ex on {distribution.ExDate:yyyy-MM-dd} with no mark that day; it is treated as reinvested at the next mark, which approximates the return. Add the ex-date mark for an exact figure."));

        var periods = new List<FundClassReturnPeriod>();
        var growth = 1m;
        for (var index = 1; index < marks.Length; index++)
        {
            var open = marks[index - 1];
            var close = marks[index];
            var perUnit = distributions.Where(item => item.ExDate > open.Date && item.ExDate <= close.Date).Sum(static item => item.AmountPerUnit);
            decimal? periodReturn = null;
            if (open.NavPerUnit is { } startNav && close.NavPerUnit is { } endNav)
            {
                var exact = (endNav + perUnit) / startNav;
                growth *= exact;
                periodReturn = Math.Round(exact - 1m, 10, MidpointRounding.ToEven);
            }

            periods.Add(new FundClassReturnPeriod(open.Date, close.Date, open.NavPerUnit, close.NavPerUnit, perUnit, periodReturn));
        }

        var blocked = periods.Any(static period => period.Return is null);
        return new FundClassReturnResult(
            request.FundId.Trim(),
            request.ShareClassId.Trim(),
            currency,
            start,
            end,
            Method,
            blocked ? FundClassReturnStatus.Blocked : FundClassReturnStatus.Complete,
            blocked ? null : Math.Round(growth - 1m, 10, MidpointRounding.ToEven),
            periods,
            diagnostics,
            ComputeDigest(request.FundId.Trim(), request.ShareClassId.Trim(), currency, marks, distributions));
    }

    private static string ComputeDigest(string fundId, string classId, string currency,
        IReadOnlyList<FundNavPerUnitMark> marks, IReadOnlyList<FundDistributionPerUnit> distributions)
    {
        var builder = new System.Text.StringBuilder();
        builder.Field(Method).Field(fundId).Field(classId).Field(currency);
        foreach (var mark in marks)
            builder.Field("mark").Field(mark.Date.ToString("O"))
                .Field(mark.NavPerUnit is { } nav ? FundUnitMovementRegister.Canonical(nav) : "unavailable")
                .Field((mark.Source ?? string.Empty).Trim());
        foreach (var distribution in distributions)
            builder.Field("distribution").Field(distribution.DistributionId).Field(distribution.ExDate.ToString("O"))
                .Field(FundUnitMovementRegister.Canonical(distribution.AmountPerUnit));
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
