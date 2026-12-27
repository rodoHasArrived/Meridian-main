using Meridian.Contracts.Banking;

namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// Maker-checker for payment approval: the operator who initiated a payment cannot approve it,
/// and an approval must carry the approver's notes. Both banking services and the pending listing
/// use this one rule, so the browser can state a refusal before the operator acts.
/// </summary>
public static class PaymentApproverSeparation
{
    public const int MaximumApprovalNotesLength = 1_000;

    public const string SelfApprovalRefusal =
        "The operator who initiated this payment cannot approve it; a different approver is required.";

    /// <summary>True when <paramref name="approver"/> is the payment's recorded initiator.</summary>
    public static bool IsInitiator(PendingPaymentDto payment, string? approver)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return !string.IsNullOrWhiteSpace(payment.InitiatedBy)
            && !string.IsNullOrWhiteSpace(approver)
            && string.Equals(payment.InitiatedBy.Trim(), approver.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The calling operator's separation result for <paramref name="payment"/>.</summary>
    public static PaymentApproverSeparationDto For(PendingPaymentDto payment, string approver) =>
        IsInitiator(payment, approver)
            ? new PaymentApproverSeparationDto(false, SelfApprovalRefusal, approver)
            : new PaymentApproverSeparationDto(true, null, approver);

    /// <summary>Refuses approval by the initiator.</summary>
    public static void EnsureIndependent(PendingPaymentDto payment, string? approver)
    {
        if (IsInitiator(payment, approver))
        {
            throw new BankingSeparationException(SelfApprovalRefusal);
        }
    }

    /// <summary>The trimmed approval notes, refusing missing or overlong notes.</summary>
    public static string NormalizeApprovalNotes(string? notes)
    {
        var trimmed = notes?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new BankingException("Payment approval requires the approver's notes.");
        }

        if (trimmed.Length > MaximumApprovalNotesLength)
        {
            throw new BankingException(
                $"Payment approval notes must be {MaximumApprovalNotesLength} characters or fewer.");
        }

        return trimmed;
    }
}
