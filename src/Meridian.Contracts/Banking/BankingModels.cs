using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Banking;

// ---------------------------------------------------------------------------
// Payment initiation & approval workflow
// ---------------------------------------------------------------------------

/// <summary>Lifecycle status of a payment that is routed through the approval workflow.</summary>
public enum PaymentApprovalStatus : byte
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Cancelled = 3
}

/// <summary>
/// Which way money moves between Meridian's side and the external bank account a payment names.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PaymentDirection>))]
public enum PaymentDirection : byte
{
    /// <summary>Money is pulled out of the external bank account.</summary>
    Debit = 1,

    /// <summary>Money is paid into the external bank account.</summary>
    Credit = 2
}

/// <summary>Request body to submit a payment for approval before it is applied.</summary>
public sealed record InitiatePaymentRequest(
    decimal Amount,
    DateOnly EffectiveDate,
    string? ExternalRef,
    string? Notes,
    /// <summary>
    /// Recognized three-letter currency code. This trailing nullable member preserves transport
    /// compatibility with older clients; banking services require it for every new intent.
    /// </summary>
    string? Currency = null,
    /// <summary>
    /// Ledger book the payment is released from. When set, the server confirms the book belongs to
    /// the authenticated tenant and company and binds the intent to it, and approval then requires
    /// the book to be the book of record (a shadow book cannot release payments).
    /// </summary>
    Guid? LedgerBookId = null,
    /// <summary>
    /// Which way the money moves. Supplied together with <paramref name="ExternalBankAccountId"/> or
    /// not at all. A bank transfer can only be created for a payment that was approved with both.
    /// </summary>
    PaymentDirection? Direction = null,
    /// <summary>
    /// Provider account id of the linked external bank account the payment uses (for Plaid, the
    /// item's <c>account_id</c>). Never an account or routing number.
    /// </summary>
    string? ExternalBankAccountId = null,
    /// <summary>
    /// Caller-chosen key for this one request, unique within the entity. Repeating the request with
    /// the same key returns the payment it created, whatever has been decided since; the same key
    /// with other details is refused. Without a key every request creates a payment.
    /// Use a random value such as a UUID: every caller for the entity shares the same keys.
    /// </summary>
    string? RequestKey = null)
{
    /// <summary>Authenticated tenant the server bound the intent to; never read from the request body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BoundTenantId { get; init; }

    /// <summary>Authenticated company the server bound the intent to; never read from the request body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BoundCompanyId { get; init; }

    /// <summary>Authenticated operator who initiated the intent; never read from the request body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BoundInitiatedBy { get; init; }
}

/// <summary>A payment that is awaiting an approval decision.</summary>
public sealed record PendingPaymentDto(
    Guid PendingPaymentId,
    /// <summary>Opaque entity identifier — e.g. a loan id, account id, or counterparty id.</summary>
    Guid EntityId,
    decimal Amount,
    DateOnly EffectiveDate,
    string? ExternalRef,
    string? Notes,
    PaymentApprovalStatus Status,
    string? ReviewedBy,
    string? ReviewNotes,
    DateTimeOffset InitiatedAt,
    DateTimeOffset? ReviewedAt,
    /// <summary>
    /// Normalized recognized three-letter currency code. Null identifies a legacy intent that must
    /// be remediated before bank evidence or transfer authorization can proceed.
    /// </summary>
    string? Currency = null,
    /// <summary>Human operator who repaired a legacy missing-currency intent.</summary>
    string? CurrencyRemediatedBy = null,
    /// <summary>Retained explanation for the legacy currency repair.</summary>
    string? CurrencyRemediationReason = null,
    /// <summary>When the legacy currency repair was retained.</summary>
    DateTimeOffset? CurrencyRemediatedAt = null,
    /// <summary>
    /// Tenant and company that own the intent, and the ledger book it is released from. Tenant and
    /// company are set together or not at all; the book is set only with both. An intent without a
    /// book cannot be checked against shadow-mode book status, and one without a company is of
    /// unknown ownership.
    /// </summary>
    string? TenantId = null,
    string? CompanyId = null,
    Guid? LedgerBookId = null,
    /// <summary>
    /// Operator who initiated the intent. Null for an intent retained before initiators were
    /// recorded; approval cannot check separation for such an intent.
    /// </summary>
    string? InitiatedBy = null,
    /// <summary>
    /// The calling operator's approver-separation result, computed per request on the pending
    /// listing from the rule approval enforces. Never persisted.
    /// </summary>
    PaymentApproverSeparationDto? ApproverSeparation = null,
    /// <summary>
    /// Which way the approved money moves. Set together with <see cref="ExternalBankAccountId"/> at
    /// initiation and never changed afterwards. Null identifies an intent that did not state it: a
    /// bank transfer is refused for such a payment, and the direction is never inferred.
    /// </summary>
    PaymentDirection? Direction = null,
    /// <summary>Provider account id of the external bank account the approval covers.</summary>
    string? ExternalBankAccountId = null,
    /// <summary>The caller's key for the request that created this payment, when it sent one.</summary>
    string? RequestKey = null);

/// <summary>
/// One company's pending payments, all of them, oldest first. <paramref name="HasUnattributed"/> says
/// only that some pending payment records no company; whose it is, how many and how much stay unstated.
/// </summary>
public sealed record CompanyPendingPayments(IReadOnlyList<PendingPaymentDto> Payments, bool HasUnattributed);

/// <summary>Whether the calling operator may approve a pending payment, and why not.</summary>
public sealed record PaymentApproverSeparationDto(bool CanApprove, string? Reason, string Approver);

/// <summary>
/// Governed repair request for a legacy Pending payment whose currency was never retained.
/// The command is compare-and-set: it cannot alter economics, replace an existing currency, or
/// repair a payment after a review decision.
/// </summary>
public sealed record RemediatePaymentCurrencyRequest(
    string Currency,
    string Reason,
    string? RemediatedBy,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator);

/// <summary>Approve a pending payment request.</summary>
public sealed record ApprovePaymentRequest(
    string? ReviewNotes,
    string? ReviewedBy,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator);

/// <summary>Reject a pending payment request.</summary>
public sealed record RejectPaymentRequest(
    string Reason,
    string? ReviewedBy,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator);

/// <summary>Record retained bank-side evidence for an approved Meridian payment intent.</summary>
public sealed record RecordPaymentBankEvidenceRequest(
    string EvidenceType,
    DateOnly? TransactionDate = null,
    DateOnly? SettlementDate = null,
    decimal? Amount = null,
    string? Currency = null,
    string? ExternalRef = null,
    string? RecordedBy = null,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator,
    /// <summary>
    /// Caller-stable idempotency key for this bank evidence item. The key is unique within the
    /// pending payment and must be reused only with identical evidence input.
    /// </summary>
    string? EvidenceId = null);

// ---------------------------------------------------------------------------
// Bank transaction records
// ---------------------------------------------------------------------------

/// <summary>
/// A single bank-side transaction record.  This is distinct from a loan-level
/// <c>CashTransactionDto</c> in the DirectLending module; the two may be
/// reconciled but are not the same object.
/// </summary>
public sealed record BankTransactionDto(
    Guid BankTransactionId,
    /// <summary>Opaque entity identifier — e.g. a loan id, account id, or counterparty id.</summary>
    Guid EntityId,
    string TransactionType,
    DateOnly EffectiveDate,
    DateOnly TransactionDate,
    DateOnly SettlementDate,
    decimal Amount,
    string Currency,
    string? ExternalRef,
    DateTimeOffset RecordedAt,
    bool IsVoided,
    string? RecordedBy = null,
    /// <summary>Payment intent this evidence proves; null for generic bank transactions.</summary>
    Guid? PendingPaymentId = null,
    /// <summary>Caller-stable evidence id, scoped to <see cref="PendingPaymentId"/>.</summary>
    string? EvidenceId = null,
    /// <summary>SHA-256 hash of the canonical payment-evidence input used for replay checks.</summary>
    string? CanonicalInputHash = null);

// ---------------------------------------------------------------------------
// Bank transaction seeding (development / demo use)
// ---------------------------------------------------------------------------

/// <summary>
/// Request to seed representative bank transactions for one or more entities.
/// When <see cref="EntityIds"/> is null or empty, all known entities are seeded.
/// </summary>
public sealed record BankTransactionSeedRequest(
    IReadOnlyList<Guid>? EntityIds,
    int CountPerEntity,
    DateOnly? FromDate,
    DateOnly? ToDate);

/// <summary>Result returned after seeding bank transactions.</summary>
public sealed record BankTransactionSeedResultDto(
    int EntitiesProcessed,
    int TransactionsSeeded,
    IReadOnlyList<Guid> ProcessedEntityIds);

// ---------------------------------------------------------------------------
// Cross-domain read abstraction
// ---------------------------------------------------------------------------

/// <summary>
/// Read-only banking data source for cross-domain integrations such as
/// reconciliation.  Services outside the Banking module can depend on this
/// narrow interface instead of the full <c>IBankingService</c>.
/// </summary>
public interface IBankTransactionSource
{
    /// <summary>
    /// Return bank transactions.  When <paramref name="entityId"/> is provided
    /// the result is scoped to that entity; otherwise all transactions are returned.
    /// </summary>
    Task<IReadOnlyList<BankTransactionDto>> GetBankTransactionsAsync(
        Guid? entityId = null,
        CancellationToken ct = default);
}
