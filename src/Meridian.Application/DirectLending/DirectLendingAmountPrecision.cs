using System.Globalization;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Ledger;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Boundary check for money a direct-lending command brings in. The loan aggregate and its event
/// payloads are retained as JSON with every digit the caller sent, but the servicing, drawdown,
/// payment, fee and collateral projections are <c>numeric(24,2)</c> columns, and PostgreSQL rounds
/// a value with more decimals on insert instead of refusing it. A drawdown of 1000.005 would
/// therefore be 1000.005 in the aggregate and 1000.01 in the projection that the portfolio,
/// accounting and reconciliation reads use: two different principals for one loan.
/// </summary>
/// <remarks>
/// <para>
/// An amount is accepted only when it is already exact at the scale every store can hold: the
/// currency's minor units, capped at the two decimals the projection columns retain. USD, EUR and
/// GBP allow cents; JPY allows whole yen (a fractional yen is not a payable amount);
/// <see cref="CurrencyCode.Other"/> has no declared minor unit, so only the storage limit applies.
/// </para>
/// <para>
/// The amount is never rounded here. Rounding a caller's figure would change what was booked
/// without anyone deciding to; refusing it leaves the decision with the caller.
/// </para>
/// </remarks>
internal static class DirectLendingAmountPrecision
{
    /// <summary>Decimal places the direct-lending projection columns retain (<c>numeric(24,2)</c>).</summary>
    public const int StoredScale = 2;

    /// <summary>The number of decimal places an amount in <paramref name="currency"/> may carry.</summary>
    public static int AllowedScale(CurrencyCode currency)
        => currency == CurrencyCode.Other
            ? StoredScale
            : Math.Min(StoredScale, CurrencyMinorUnits.GetPrecision(currency.ToString()));

    /// <summary>
    /// Returns a validation message when <paramref name="amount"/> carries more decimals than
    /// <paramref name="currency"/> and the store allow, or <see langword="null"/> when it is exact.
    /// </summary>
    public static string? Validate(decimal amount, CurrencyCode currency, string field)
    {
        var allowed = AllowedScale(currency);
        if (decimal.Round(amount, allowed, MidpointRounding.AwayFromZero) == amount)
        {
            return null;
        }

        var unit = allowed == 0 ? "whole units" : $"{allowed.ToString(CultureInfo.InvariantCulture)} decimal places";
        return $"{field} {amount.ToString(CultureInfo.InvariantCulture)} has more precision than a {currency} loan amount can hold ({unit}); "
            + "send the amount exactly as it is to be booked.";
    }

    /// <summary>Validation error form of <see cref="Validate"/>.</summary>
    public static DirectLendingCommandError? ValidateError(decimal amount, CurrencyCode currency, string field)
        => Validate(amount, currency, field) is { } message
            ? new DirectLendingCommandError(DirectLendingErrorCode.Validation, message)
            : null;
}
