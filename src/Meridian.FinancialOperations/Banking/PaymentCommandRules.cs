using Meridian.Contracts.Banking;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Banking;

internal static class PaymentCommandRules
{
    private const int MaximumRemediationReasonLength = 1_000;
    private const int MaximumExternalBankAccountIdLength = 200;

    internal static PendingPaymentDto CreatePending(Guid entityId, InitiatePaymentRequest request)
    {
        if (entityId == Guid.Empty)
            throw new BankingException("Payment entity id is required.");
        if (request.Amount <= 0m)
            throw new BankingException("Payment amount must be positive.");

        var currency = PaymentBankEvidenceFactory.NormalizeRequiredCurrency(request.Currency, "Payment");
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
            ExternalBankAccountId: externalBankAccountId);
    }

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
