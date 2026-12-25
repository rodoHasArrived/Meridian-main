using Meridian.Contracts.Banking;

namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// Standalone banking service responsible for payment approval workflows and
/// bank-side transaction records.  This service has no dependency on the
/// DirectLending module; the two domains may be integrated at the application
/// composition layer or reconciled asynchronously.
/// </summary>
public interface IBankingService : IBankTransactionSource
{
    // -----------------------------------------------------------------------
    // Payment initiation & approval workflow
    // -----------------------------------------------------------------------

    /// <summary>Submit a payment for review. Returns the pending payment record.</summary>
    Task<PendingPaymentDto> InitiatePaymentAsync(Guid entityId, InitiatePaymentRequest request, CancellationToken ct = default);

    /// <summary>Approve a pending payment intent without recording bank execution.</summary>
    Task<PendingPaymentDto?> ApprovePaymentAsync(Guid pendingPaymentId, ApprovePaymentRequest request, CancellationToken ct = default);

    /// <summary>
    /// Repair the missing currency of a legacy Pending payment while retaining operator evidence.
    /// Existing currencies and reviewed payments are immutable.
    /// </summary>
    Task<PendingPaymentDto?> RemediatePaymentCurrencyAsync(
        Guid pendingPaymentId,
        RemediatePaymentCurrencyRequest request,
        CancellationToken ct = default);

    /// <summary>Reject a pending payment without recording bank evidence.</summary>
    Task<PendingPaymentDto?> RejectPaymentAsync(Guid pendingPaymentId, RejectPaymentRequest request, CancellationToken ct = default);

    /// <summary>Get a payment approval record regardless of reviewed status.</summary>
    Task<PendingPaymentDto?> GetPaymentAsync(Guid pendingPaymentId, CancellationToken ct = default);

    /// <summary>Record retained bank confirmation, return, or reversal evidence for an approved payment.</summary>
    Task<BankTransactionDto?> RecordPaymentBankEvidenceAsync(
        Guid pendingPaymentId,
        RecordPaymentBankEvidenceRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Get all pending payments. When <paramref name="entityId"/> is provided, results are
    /// scoped to that entity; otherwise all pending payments are returned.
    /// </summary>
    Task<IReadOnlyList<PendingPaymentDto>> GetPendingPaymentsAsync(Guid? entityId = null, CancellationToken ct = default);

    /// <summary>
    /// Every pending payment that records exactly this tenant and company, oldest first, and whether
    /// pending payments with no recorded company exist. Throws <see cref="ArgumentException"/> when
    /// either id is blank or the unscoped <c>all</c> value; it never falls back to a wider read.
    /// </summary>
    Task<CompanyPendingPayments> GetPendingPaymentsForCompanyAsync(string tenantId, string companyId, CancellationToken ct = default);

    // -----------------------------------------------------------------------
    // Bank transaction records — inherited from IBankTransactionSource
    // -----------------------------------------------------------------------
    // Task<IReadOnlyList<BankTransactionDto>> GetBankTransactionsAsync(Guid? entityId = null, CancellationToken ct = default);

    // -----------------------------------------------------------------------
    // Bank transaction seeding (development / demo use)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Seed representative bank transactions for one or more entities.
    /// Useful for development, demos, and integration test setup.
    /// </summary>
    Task<BankTransactionSeedResultDto> SeedBankTransactionsAsync(BankTransactionSeedRequest request, CancellationToken ct = default);
}
