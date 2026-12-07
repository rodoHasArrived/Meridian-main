using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Since-inception private-capital performance for one investor capital account, or for the fund's
/// limited partners in one currency: paid-in capital, distributions, residual value, the DPI, RVPI,
/// and TVPI multiples, and the net money-weighted return (W10-PERF-001).
/// </summary>
/// <remarks>
/// Definitions follow the customary private-markets ratios: DPI = distributions / paid-in capital,
/// RVPI = residual value / paid-in capital, TVPI = DPI + RVPI. Paid-in capital is capital calls plus
/// subscriptions; distributions are distributions plus redemptions. Management fees charged to the
/// capital account are not external flows: they reduce the residual value and so are part of the net
/// return. The residual value comes only from a released certified Partners' Capital closing balance;
/// when there is none, RVPI, TVPI, and the return are null (missing, never zero) and a reason says so.
/// Multiples are rounded to 4 decimal places, midpoint away from zero.
/// </remarks>
/// <param name="Scope"><c>Investor</c> for one capital account, <c>Fund</c> for every account in one currency.</param>
/// <param name="CapitalAccountId">The measured capital account; null for fund scope.</param>
/// <param name="InvestorId">The measured investor; null for fund scope.</param>
/// <param name="Currency">Currency of every amount; amounts in other currencies are never summed.</param>
/// <param name="InceptionDate">Date of the first included paid-in flow; null when there is none.</param>
/// <param name="AsOf">The measurement date: the certified residual's as-of date, else the last included flow.</param>
/// <param name="PaidIn">Capital calls plus subscriptions dated on or before <paramref name="AsOf"/>.</param>
/// <param name="Distributed">Distributions plus redemptions dated on or before <paramref name="AsOf"/>.</param>
/// <param name="ResidualValue">Certified closing capital at <paramref name="AsOf"/>; null when not certified.</param>
/// <param name="ResidualValueSource">Where the residual came from, for example <c>certified-partners-capital:{runId}</c>.</param>
/// <param name="Dpi">Distributions to paid-in; null when nothing was paid in.</param>
/// <param name="Rvpi">Residual value to paid-in; null when the residual or paid-in capital is missing.</param>
/// <param name="Tvpi">Total value to paid-in; null when <paramref name="Rvpi"/> is null.</param>
/// <param name="NetReturn">Money-weighted figure from the shared return kernel; null when no residual value exists.</param>
/// <param name="Status"><c>Reported</c>, <c>ProForma</c> (rests on unposted activity), or <c>ReviewRequired</c>.</param>
/// <param name="Reasons">Why any figure is missing, pro-forma, or review-required.</param>
/// <param name="Flows">The dated external flows behind the figures, in date order.</param>
/// <param name="ExcludedEntries">Subledger entries deliberately left out, each with the reason.</param>
public sealed record PrivateCapitalPerformanceDto(
    string Scope,
    string? CapitalAccountId,
    string? InvestorId,
    string Currency,
    DateOnly? InceptionDate,
    DateOnly? AsOf,
    decimal PaidIn,
    decimal Distributed,
    decimal? ResidualValue,
    string? ResidualValueSource,
    decimal? Dpi,
    decimal? Rvpi,
    decimal? Tvpi,
    PerformanceReturnFigureDto? NetReturn,
    string Status,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<PrivateCapitalPerformanceFlowDto> Flows,
    IReadOnlyList<PrivateCapitalPerformanceExclusionDto> ExcludedEntries)
{
    public const string InvestorScope = "Investor";
    public const string FundScope = "Fund";
    public const string Methodology =
        "Since inception. DPI = distributions / paid-in; RVPI = certified closing capital / paid-in; TVPI = DPI + RVPI. " +
        "Paid-in = capital calls + subscriptions; distributions = distributions + redemptions. Management fees charged to the " +
        "capital account are not external flows. Net return is money-weighted (XIRR, Actual/365, end-of-day flows) from the " +
        "investor's side. Multiples round to 4 decimal places.";
}

/// <summary>One dated external flow used by a private-capital performance figure.</summary>
/// <param name="Date">Effective date of the fund event.</param>
/// <param name="Kind"><c>PaidIn</c> or <c>Distribution</c>.</param>
/// <param name="Amount">Positive magnitude of the flow in the measured currency.</param>
/// <param name="FundEventType">The fund event type as recorded on the subledger entry.</param>
/// <param name="SubledgerEntryId">The subledger entry the flow came from.</param>
/// <param name="CapitalAccountId">The capital account the flow belongs to.</param>
/// <param name="IsPosted">Whether the ledger has posted the flow; unposted flows make figures pro-forma.</param>
public sealed record PrivateCapitalPerformanceFlowDto(
    DateOnly Date,
    string Kind,
    decimal Amount,
    string FundEventType,
    string SubledgerEntryId,
    string CapitalAccountId,
    bool IsPosted);

/// <summary>A capital-account subledger entry left out of a performance figure, and why.</summary>
public sealed record PrivateCapitalPerformanceExclusionDto(
    string SubledgerEntryId,
    string FundEventType,
    DateOnly EffectiveDate,
    decimal GrossAmount,
    string Reason);
