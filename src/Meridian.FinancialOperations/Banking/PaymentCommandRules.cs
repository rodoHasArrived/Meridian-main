using Meridian.Contracts.Banking;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Banking;

internal static class PaymentCommandRules
{
    private const int MaximumRemediationReasonLength = 1_000;
    private const int MaximumExternalBankAccountIdLength = 200;
    private const int MaximumRequestKeyLength = 200;

    // The scale of the retained amount column, which PostgreSQL rounds to half away from zero.
    private const int RetainedAmountDecimals = 4;

    internal static PendingPaymentDto CreatePending(Guid entityId, InitiatePaymentRequest request)
    {
        if (entityId == Guid.Empty)
            throw new BankingException("Payment entity id is required.");
        if (request.Amount <= 0m)
            throw new BankingException("Payment amount must be positive.");

        var currency = PaymentBankEvidenceFactory.NormalizeRequiredCurrency(request.Currency, "Payment");
        EnsureWholeMinorUnits(request.Amount, currency);
        var binding = PaymentBookOfRecordBinding.Resolve(request);
        var externalBankAccountId = NormalizeTransferTerms(request);
        return new PendingPaymentDto(
            PendingPaymentId: Guid.NewGuid(),
            EntityId: entityId,
            Amount: request.Amount,
            EffectiveDate: request.EffectiveDate,
            ExternalRef: request.ExternalRef,
            Notes: request.Notes,
            Status: PaymentApprovalStatus.Pending,
            ReviewedBy: null,
            ReviewNotes: null,
            InitiatedAt: DateTimeOffset.UtcNow,
            ReviewedAt: null,
            Currency: currency,
            TenantId: binding.TenantId,
            CompanyId: binding.CompanyId,
            LedgerBookId: binding.LedgerBookId,
            InitiatedBy: string.IsNullOrWhiteSpace(request.BoundInitiatedBy) ? null : request.BoundInitiatedBy.Trim(),
            Direction: request.Direction,
            ExternalBankAccountId: externalBankAccountId,
            RequestKey: NormalizeRequestKey(request.RequestKey));
    }

    /// <summary>
    /// Refuses an amount finer than its currency can pay. The amount column would round it, so the
    /// amount an approver sees could differ from the one that was requested.
    /// </summary>
    private static void EnsureWholeMinorUnits(decimal amount, string currency)
    {
        var decimals = CurrencyMinorUnits.GetPrecision(currency);
        if (decimal.Round(amount, decimals) != amount)
        {
            throw new BankingException(decimals == 0
                ? $"Payment amount in {currency} cannot have decimal places."
                : $"Payment amount in {currency} cannot have more than {decimals} decimal places.");
        }
    }

    /// <summary>
    /// Refuses to move forward a payment saved before amounts were checked, when its amount cannot be
    /// paid in <paramref name="currency"/>. Rejecting it stays possible.
    /// </summary>
    internal static void EnsurePayable(PendingPaymentDto payment, string? currency)
    {
        var decimals = CurrencyMinorUnits.GetPrecision(currency);
        if (payment.Amount <= 0m)
            throw new BankingException($"Payment '{payment.PendingPaymentId}' has no positive amount, so it can only be rejected.");
        if (currency is not null && decimal.Round(payment.Amount, decimals) != payment.Amount)
        {
            throw new BankingException(
                $"Payment '{payment.PendingPaymentId}' has a finer amount than {currency} can pay ({decimals} decimal places). Reject it and request a new payment.");
        }
    }

    private static string? NormalizeRequestKey(string? key)
    {
        if (key is null)
            return null;
        var normalized = key.Trim();
        // A blank key is a caller mistake: treating it as "no key" would quietly drop the protection.
        if (normalized.Length == 0)
            throw new BankingException("Payment request key cannot be blank. Leave it out to send a request without one.");
        if (normalized.Length > MaximumRequestKeyLength)
            throw new BankingException($"Payment request key cannot exceed {MaximumRequestKeyLength} characters.");
        return normalized;
    }

    /// <summary>
    /// The payment a request created: <paramref name="retained"/> when its key was already used for the
    /// same request. Only what the caller asked for is compared, so a repeat still succeeds after the
    /// payment was approved or rejected.
    /// </summary>
    internal static PendingPaymentDto ResolveRequest(PendingPaymentDto retained, PendingPaymentDto requested)
    {
        if (retained.PendingPaymentId == requested.PendingPaymentId)
            return requested;

        var same = retained.EntityId == requested.EntityId
            && string.Equals(retained.RequestKey, requested.RequestKey, StringComparison.Ordinal)
            && RetainedAmount(retained.Amount) == RetainedAmount(requested.Amount)
            && retained.EffectiveDate == requested.EffectiveDate
            && string.Equals(retained.ExternalRef, requested.ExternalRef, StringComparison.Ordinal)
            && string.Equals(retained.Notes, requested.Notes, StringComparison.Ordinal)
            && string.Equals(retained.Currency, requested.Currency, StringComparison.Ordinal)
            && string.Equals(retained.TenantId, requested.TenantId, StringComparison.Ordinal)
            && string.Equals(retained.CompanyId, requested.CompanyId, StringComparison.Ordinal)
            && retained.LedgerBookId == requested.LedgerBookId
            && string.Equals(retained.InitiatedBy, requested.InitiatedBy, StringComparison.Ordinal)
            && retained.Direction == requested.Direction
            && string.Equals(retained.ExternalBankAccountId, requested.ExternalBankAccountId, StringComparison.Ordinal);
        if (!same)
        {
            throw new BankingConflictException(
                "This payment request key was already used for a different payment request. Use a new key for a new payment.");
        }

        return retained;
    }

    private static decimal RetainedAmount(decimal amount)
        => decimal.Round(amount, RetainedAmountDecimals, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Direction and external account are one decision: an approver who sees only one of them has
    /// not seen where the money goes. A payment that will not be sent as a transfer states neither.
    /// </summary>
    private static string? NormalizeTransferTerms(InitiatePaymentRequest request)
    {
        var accountId = string.IsNullOrWhiteSpace(request.ExternalBankAccountId)
            ? null
            : request.ExternalBankAccountId.Trim();
        if (request.Direction is { } direction && !Enum.IsDefined(direction))
            throw new BankingException("Payment direction must be Debit or Credit.");
        if ((request.Direction is null) != (accountId is null))
        {
            throw new BankingException(
                "Payment direction and external bank account must be supplied together, so the approval covers both.");
        }
        if (accountId?.Length > MaximumExternalBankAccountIdLength)
        {
            throw new BankingException(
                $"External bank account id cannot exceed {MaximumExternalBankAccountIdLength} characters.");
        }
        // A bank transfer is sent in whole cents; a finer amount would be sent as another amount than approved.
        if (accountId is not null && decimal.Round(request.Amount, 2) != request.Amount)
            throw new BankingException("Payment amount cannot have more than two decimal places when it is sent as a bank transfer.");
        return accountId;
    }

    internal static void EnsureHumanOrigin(OperationsActionOriginDto origin, string action)
    {
        if (!OperationsOriginGuard.IsHumanOperator(origin))
            throw new BankingException(OperationsOriginGuard.RefusalMessage(action), OperationsOriginGuard.Refusal(action));
    }

    internal static string NormalizeRemediationActor(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new BankingException("Payment currency remediation requires the human operator identity.");
        return actor.Trim();
    }

    internal static string NormalizeRemediationReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new BankingException("Payment currency remediation requires a reason.");
        var normalized = reason.Trim();
        if (normalized.Length > MaximumRemediationReasonLength)
        {
            throw new BankingException(
                $"Payment currency remediation reason cannot exceed {MaximumRemediationReasonLength} characters.");
        }
        return normalized;
    }

    internal static string NormalizeRejectionReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new BankingException("Rejection reason is required.");
        return reason.Trim();
    }

    internal static void EnsureApprovedForEvidence(PendingPaymentDto payment)
    {
        if (payment.Status != PaymentApprovalStatus.Approved)
        {
            throw new BankingException(
                $"Payment '{payment.PendingPaymentId}' must be approved before bank confirmation, return, or reversal evidence is recorded.");
        }
    }

    internal static void EnsurePendingForReview(PendingPaymentDto payment)
    {
        if (payment.Status != PaymentApprovalStatus.Pending)
        {
            throw new BankingConflictException(
                $"Payment '{payment.PendingPaymentId}' is not in Pending status (current: {payment.Status}).");
        }
    }

    internal static void EnsurePendingForCurrencyRemediation(PendingPaymentDto payment)
    {
        if (payment.Status != PaymentApprovalStatus.Pending)
        {
            throw new BankingConflictException(
                $"Payment '{payment.PendingPaymentId}' cannot be remediated after a review decision (current: {payment.Status}).");
        }
        if (payment.Currency is not null)
        {
            throw new BankingConflictException(
                $"Payment '{payment.PendingPaymentId}' already has retained currency '{payment.Currency}'. Currency is immutable once set.");
        }
    }

    internal static IReadOnlyList<PendingPaymentDto> SelectPending(
        IEnumerable<PendingPaymentDto> payments, Guid? entityId)
        => payments
            .Where(payment => payment.Status == PaymentApprovalStatus.Pending
                && (!entityId.HasValue || payment.EntityId == entityId.Value))
            .OrderByDescending(static payment => payment.InitiatedAt)
            .ToArray();
}
