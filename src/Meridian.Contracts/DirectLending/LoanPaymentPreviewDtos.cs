namespace Meridian.Contracts.DirectLending;

/// <summary>
/// How a payment would be applied to a loan as it stands now. A preview records nothing: it carries no
/// cash transaction, allocation or journal identity, and the amounts change if servicing changes first.
/// </summary>
/// <param name="ServicingRevision">The servicing revision the preview was calculated on.</param>
/// <param name="Resolution">The allocation and excess routing the payment command would record.</param>
/// <param name="BalancesBefore">Balances at <paramref name="ServicingRevision"/>.</param>
/// <param name="BalancesAfter">Balances the payment command would leave.</param>
/// <param name="Warnings">Conditions to review before recording. They do not block the command.</param>
public sealed record LoanPaymentPreviewDto(
    Guid LoanId,
    CurrencyCode Currency,
    long ServicingRevision,
    decimal Amount,
    DateOnly EffectiveDate,
    string? ExternalRef,
    MixedPaymentResolutionDto Resolution,
    OutstandingBalancesDto BalancesBefore,
    OutstandingBalancesDto BalancesAfter,
    decimal AvailableToDrawAfter,
    IReadOnlyList<LoanPaymentPreviewWarningDto> Warnings);

/// <summary>A condition found while previewing a payment; see <see cref="LoanPaymentPreviewWarningCodes"/>.</summary>
public sealed record LoanPaymentPreviewWarningDto(string Code, string Message);

public static class LoanPaymentPreviewWarningCodes
{
    /// <summary>A retained, non-voided cash transaction on this loan already carries the same external reference.</summary>
    public const string ReferenceAlreadyRecorded = "ReferenceAlreadyRecorded";

    /// <summary>The loan is not active; a payment is still accepted, for example on a loan in workout.</summary>
    public const string LoanNotActive = "LoanNotActive";

    /// <summary>The payment is dated after the day the preview was calculated.</summary>
    public const string FutureDated = "FutureDated";

    /// <summary>The payment is dated before the last recorded accrual, so interest accrued since then is already in the balances.</summary>
    public const string BeforeLastAccrual = "BeforeLastAccrual";
}
