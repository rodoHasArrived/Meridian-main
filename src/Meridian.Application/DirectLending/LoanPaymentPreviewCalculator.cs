using System.Globalization;
using Meridian.Contracts.DirectLending;
using Meridian.FSharp.DirectLending.Aggregates;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Previews a mixed payment through the same aggregate decision the durable payment command records.
/// It reads retained state and writes nothing.
/// </summary>
public static class LoanPaymentPreviewCalculator
{
    public static LoanPaymentPreviewDto Calculate(
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        IReadOnlyList<CashTransactionDto> cashTransactions,
        ApplyMixedPaymentRequest request,
        DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(servicing);
        ArgumentNullException.ThrowIfNull(cashTransactions);
        ArgumentNullException.ThrowIfNull(request);

        var terms = contract.CurrentTerms;
        if (request.Amount <= 0m)
            throw Invalid("Payment amount must be positive.");
        if (request.EffectiveDate == default)
            throw Invalid("Payment effective date is required.");
        if (DirectLendingAmountPrecision.Validate(request.Amount, terms.BaseCurrency, "Payment amount") is { } scaleError)
            throw Invalid(scaleError);

        var decision = DirectLendingAggregateInterop.ApplyMixedPayment(servicing, terms, request);
        return new LoanPaymentPreviewDto(
            contract.LoanId,
            terms.BaseCurrency,
            servicing.ServicingRevision,
            request.Amount,
            request.EffectiveDate,
            request.ExternalRef,
            decision.Resolution,
            servicing.Balances,
            decision.Servicing.Balances,
            decision.Servicing.AvailableToDraw,
            BuildWarnings(contract, servicing, cashTransactions, request, today));
    }

    private static IReadOnlyList<LoanPaymentPreviewWarningDto> BuildWarnings(
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        IReadOnlyList<CashTransactionDto> cashTransactions,
        ApplyMixedPaymentRequest request,
        DateOnly today)
    {
        var warnings = new List<LoanPaymentPreviewWarningDto>();
        var reference = request.ExternalRef?.Trim();
        if (!string.IsNullOrEmpty(reference)
            && cashTransactions.FirstOrDefault(item => !item.IsVoided
                && string.Equals(item.ExternalRef?.Trim(), reference, StringComparison.OrdinalIgnoreCase)) is { } recorded)
        {
            warnings.Add(new(LoanPaymentPreviewWarningCodes.ReferenceAlreadyRecorded, string.Create(CultureInfo.InvariantCulture,
                $"Reference '{reference}' is already on a {recorded.Amount} {recorded.Currency} transaction dated {recorded.EffectiveDate:yyyy-MM-dd}. Check that this is not the same receipt.")));
        }

        if (servicing.Status != LoanStatus.Active)
            warnings.Add(new(LoanPaymentPreviewWarningCodes.LoanNotActive, $"The loan is {servicing.Status}, not Active."));
        if (request.EffectiveDate > today)
            warnings.Add(new(LoanPaymentPreviewWarningCodes.FutureDated, "The payment date is in the future."));
        if (servicing.LastAccrualDate is { } lastAccrual && request.EffectiveDate < lastAccrual)
        {
            warnings.Add(new(LoanPaymentPreviewWarningCodes.BeforeLastAccrual, string.Create(CultureInfo.InvariantCulture,
                $"Interest is already accrued through {lastAccrual:yyyy-MM-dd}. The payment is applied to those balances; accruals are not recalculated.")));
        }

        return warnings;
    }

    private static DirectLendingCommandException Invalid(string message)
        => new(new DirectLendingCommandError(DirectLendingErrorCode.Validation, message));
}
