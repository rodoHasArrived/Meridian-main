using System.Text.Json.Serialization;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Plaid;

[JsonConverter(typeof(JsonStringEnumConverter<PlaidEnvironmentDto>))]
public enum PlaidEnvironmentDto
{
    Sandbox,
    Development,
    Production
}

[JsonConverter(typeof(JsonStringEnumConverter<PlaidProductDto>))]
public enum PlaidProductDto
{
    Auth,
    Identity,
    Transactions,
    Investments,
    Transfer
}

public enum PlaidItemStatusDto
{
    Linked,
    RequiresUpdate,
    Revoked,
    Error,
    PendingMapping,
    ExchangeIncomplete,
    RemovalUncertain,
    RemovedAtProvider,
    InvestmentOnly
}

public enum PlaidTransferStatusDto
{
    Disabled,
    PendingAuthorization,
    Authorized,
    Created,
    Rejected,
    Blocked,

    /// <summary>
    /// Plaid was asked to create the transfer but Meridian could not confirm the outcome (timeout,
    /// transport error, 5xx, or cancellation after authorization). The transfer may or may not
    /// exist; it must be reconciled against Plaid transfer events and is never retried automatically.
    /// </summary>
    Uncertain,

    /// <summary>
    /// An operator confirmed that Plaid never created the transfer. This is the only status that
    /// releases a submitted payment. Retained as a number, so add new members after this one.
    /// </summary>
    ConfirmedNotCreated
}

public sealed record PlaidOptions(
    PlaidEnvironmentDto Environment = PlaidEnvironmentDto.Sandbox,
    string? ClientId = null,
    string? Secret = null,
    string? WebhookBaseUrl = null,
    string? WebhookVerificationKeyPem = null,
    string? WebhookVerificationKeyId = null,
    bool EnableTransfers = false,
    bool EnableInvestments = true,
    IReadOnlyList<PlaidProductDto>? DefaultProducts = null,
    bool EnableLiveTransfers = false)
{
    public static PlaidOptions Default => new(
        Environment: PlaidEnvironmentDto.Sandbox,
        DefaultProducts:
        [
            PlaidProductDto.Transactions,
            PlaidProductDto.Auth,
            PlaidProductDto.Identity
        ]);

    /// <summary>
    /// True when an ES256 public key is configured for verifying the <c>Plaid-Verification</c>
    /// header on inbound webhooks. When false the webhook route fails closed: an unverifiable
    /// callback is refused rather than recorded, because the payload hash a webhook carries
    /// authenticates nothing when the caller supplies the payload.
    /// </summary>
    public bool CanVerifyWebhooks => !string.IsNullOrWhiteSpace(WebhookVerificationKeyPem);

    /// <summary>
    /// Decides whether transfers may be created against <paramref name="environment"/>. Callers must
    /// pass the environment that the outbound request will actually be sent to (the resolved
    /// credential environment), never the configured default alone.
    /// </summary>
    public bool AllowsTransferCreationFor(PlaidEnvironmentDto environment) =>
        EnableTransfers &&
        (environment is PlaidEnvironmentDto.Sandbox or PlaidEnvironmentDto.Development || EnableLiveTransfers);
}

public sealed record PlaidClientCredentials(
    string ClientId,
    string Secret,
    PlaidEnvironmentDto Environment);

/// <param name="UpdateItemId">
/// The linked item to renew. Plaid Link then opens in update mode for that item, which keeps its id,
/// access token and accounts, instead of linking a new one. The server supplies the access token.
/// </param>
public sealed record PlaidLinkTokenRequest(
    // Optional client hint only: the endpoint always rewrites this with the authenticated
    // session actor (PlaidEndpoints.ResolveActor), so browsers may omit it entirely.
    string? UserId = null,
    Guid? MeridianAccountId = null,
    IReadOnlyList<PlaidProductDto>? Products = null,
    string? WebhookUrl = null,
    string? ClientName = null,
    string? Language = "en",
    IReadOnlyList<string>? CountryCodes = null,
    string? InstitutionId = null,
    string? InstitutionName = null,
    string? UpdateItemId = null,
    string? ConnectionId = null);

public sealed record PlaidLinkTokenResponse(
    string LinkToken,
    DateTimeOffset? Expiration,
    string? RequestId,
    IReadOnlyList<PlaidProductDto> Products,
    string? InstitutionId = null,
    string? InstitutionName = null,
    PlaidEnvironmentDto? Environment = null);

public sealed record PlaidInstitutionDto(
    string InstitutionId,
    string Name,
    IReadOnlyList<PlaidProductDto> Products,
    IReadOnlyList<string> CountryCodes,
    string? Url,
    string? PrimaryColor,
    string? Logo);

public sealed record PlaidInstitutionSearchResult(
    string Query,
    IReadOnlyList<PlaidInstitutionDto> Institutions,
    string? RequestId);

public sealed record PlaidAccountLinkRequest(
    string PlaidAccountId,
    string Name,
    string? OfficialName,
    string? Mask,
    string Type,
    string? Subtype,
    string? PersistentAccountId = null,
    Guid? MeridianAccountId = null,
    Guid? EntityId = null);

public sealed record PlaidPublicTokenExchangeRequest(
    string PublicToken,
    string? InstitutionId,
    string? InstitutionName,
    IReadOnlyList<PlaidAccountLinkRequest> Accounts,
    // Optional client hint only: the endpoint always rewrites this with the authenticated
    // session actor (PlaidEndpoints.ResolveActor), so browsers may omit it entirely.
    string? RequestedBy = null,
    string? ConnectionId = null);

public sealed record PlaidPublicTokenExchangeResult(
    PlaidItemDto Item,
    IReadOnlyList<PlaidAccountDto> Accounts,
    string? RequestId);

public sealed record PlaidItemDto(
    string ItemId,
    string InstitutionId,
    string InstitutionName,
    PlaidEnvironmentDto Environment,
    PlaidItemStatusDto Status,
    string AccessTokenKey,
    string? TransactionsCursor,
    DateTimeOffset LinkedAt,
    DateTimeOffset? LastSyncedAt,
    DateTimeOffset? ConsentExpiresAt,
    string? LastWebhookType,
    string? LastWebhookCode,
    string? LastError,
    bool TransactionsSyncIncomplete = false)
{
    // Retained in the connection repository. Workstation responses strip this marker and credential fields.
    public string? FinancialOwnerKey { get; init; }
    public string? PendingExternalAccountId { get; init; }
    public string? InvestmentBindingKey { get; init; }
    public Guid? InvestmentRevision { get; init; }

    // Preserve the numeric status contract while exposing names to workstation clients.
    public string StatusName => Status.ToString();
    public bool MappingPending { get; init; }
}

/// <summary>
/// The public token Plaid Link returned when it closed in update mode, if it was used. The server checks
/// with Plaid that the sign-in was for the same item. The token is not retained.
/// </summary>
public sealed record PlaidRestoreAccessRequest(string? PublicToken = null);

/// <summary>What Plaid says about one item's access. A null error means Plaid can reach the bank.</summary>
public sealed record PlaidItemAccessState(string? ErrorCode, DateTimeOffset? ConsentExpiresAt);

public sealed record PlaidAccountDto(
    string PlaidAccountId,
    string ItemId,
    string Name,
    string? OfficialName,
    string? Mask,
    string Type,
    string? Subtype,
    string? PersistentAccountId,
    Guid? MeridianAccountId,
    Guid? EntityId,
    string? VerificationStatus,
    string? OwnerName = null);

public sealed record PlaidBalanceDto(
    string PlaidAccountId,
    decimal? Available,
    decimal? Current,
    string? Currency,
    DateTimeOffset AsOf,
    bool IsFresh)
{
    /// <summary>Account type reported by Plaid on the balance response.</summary>
    public string? AccountType { get; init; }
    /// <summary>
    /// When the institution last updated the balance. Null means it did not say, so the balance's
    /// age is unknown. <see cref="AsOf"/> is only when Meridian read it, and <see cref="IsFresh"/>
    /// only says the read asked the institution instead of a cache.
    /// </summary>
    public DateTimeOffset? ProviderUpdatedAt { get; init; }

    /// <summary>
    /// When the bank's consent for the whole linked item ends, as stated on the balance response.
    /// Null when Plaid stated none, which is not evidence that the consent never ends.
    /// </summary>
    public DateTimeOffset? ItemConsentExpiresAt { get; init; }
}

public sealed record PlaidTransactionDto(
    string TransactionId,
    string PlaidAccountId,
    DateOnly Date,
    DateOnly? AuthorizedDate,
    decimal Amount,
    string Currency,
    string Name,
    string? MerchantName,
    string? Category,
    string? PaymentChannel,
    bool Pending,
    string? TransactionType)
{
    public string? PendingTransactionId { get; init; }
}

public sealed record PlaidRemovedTransactionDto(string TransactionId, string PlaidAccountId);

public sealed record PlaidTransactionsSyncResult(
    string? NextCursor,
    bool HasMore,
    IReadOnlyList<PlaidTransactionDto> Added,
    IReadOnlyList<PlaidTransactionDto> Modified,
    IReadOnlyList<string> RemovedTransactionIds,
    string? RequestId)
{
    public IReadOnlyList<PlaidRemovedTransactionDto> Removed { get; init; } = [];
    public IReadOnlyList<FinancialObservation> InvalidRecords { get; init; } = [];
}

/// <summary>Complete provider update and its account bindings retained before fund-account ingestion.</summary>
public sealed record PlaidTransactionSyncWindow(
    string? StartCursor,
    string NextCursor,
    IReadOnlyList<PlaidTransactionsSyncResult> Pages,
    IReadOnlyDictionary<string, Guid> AccountBindings,
    DateTimeOffset ObservedAt);

public sealed record PlaidInvestmentHoldingDto(
    string PlaidAccountId,
    string SecurityId,
    string? Symbol,
    string? Name,
    decimal Quantity,
    decimal? MarketValue,
    string? Currency,
    DateTimeOffset AsOf);

public sealed record PlaidInvestmentTransactionDto(
    string InvestmentTransactionId,
    string PlaidAccountId,
    string? SecurityId,
    DateOnly Date,
    string Name,
    string Type,
    decimal Quantity,
    decimal Amount,
    string? Currency);

public sealed record PlaidInvestmentsSnapshot(
    IReadOnlyList<PlaidInvestmentHoldingDto> Holdings,
    IReadOnlyList<PlaidInvestmentTransactionDto> Transactions,
    string? RequestId);

public sealed record PlaidIdentitySnapshot(
    string PlaidAccountId,
    string? OwnerName,
    string? OwnerEmail,
    string? OwnerPhone,
    string VerificationStatus,
    DateTimeOffset VerifiedAt);

public sealed record PlaidSyncRequest(
    string ItemId,
    bool SyncBalances = true,
    bool SyncTransactions = true,
    bool SyncInvestments = true,
    bool SyncIdentity = true,
    string RequestedBy = "plaid-sync")
{
    public Guid? CommandId { get; init; }
}

public sealed record PlaidSyncResult(
    string ItemId,
    int BalanceSnapshotsRecorded,
    int BankStatementLinesIngested,
    int InvestmentHoldingsRecorded,
    int InvestmentTransactionsRecorded,
    int IdentityRecordsUpdated,
    DateTimeOffset SyncedAt,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Balance evidence outcomes for the item's mapped fund accounts, when requested.</summary>
    public IReadOnlyList<PlaidBalanceOutcomeDto> BalanceOutcomes { get; init; } = [];
    public FinancialSyncResult? TransactionSync { get; init; }
    public IReadOnlyDictionary<string, FinancialSyncStatus>? StreamOutcomes { get; init; }
}

/// <summary>The result of admitting a Plaid observation for a mapped fund account.</summary>
public sealed record PlaidBalanceOutcomeDto(Guid MeridianAccountId, PlaidBalanceOutcomeStatusDto Status);

/// <summary>Why a mapped fund account did or did not receive a new balance snapshot.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlaidBalanceOutcomeStatusDto>))]
public enum PlaidBalanceOutcomeStatusDto
{
    Recorded,
    NoObservation,
    AmbiguousMapping,
    DuplicateObservation,
    UnsupportedAccountType,
    MissingCurrentBalance,
    MissingOrUnsupportedCurrency,
    AccountUnavailable,
    CurrencyMismatch,
    UnrepresentableBalance
}

public sealed record PlaidWebhookEventDto(
    string EventId,
    string ItemId,
    string WebhookType,
    string WebhookCode,
    DateTimeOffset ReceivedAt,
    string? PayloadHash = null,
    bool Duplicate = false);

public sealed record PlaidTransferRequest(
    string ItemId,
    string PlaidAccountId,
    Guid PendingPaymentId,
    Guid EntityId,
    decimal Amount,
    string Currency,
    string Direction,
    string SecCode,
    string RequestedBy);

public sealed record PlaidTransferResult(
    PlaidTransferStatusDto Status,
    string Message,
    string? AuthorizationId = null,
    string? TransferId = null,
    string? PlaidAccountId = null,
    Guid? PendingPaymentId = null,
    DateTimeOffset? CreatedAt = null,
    string? ItemId = null,
    PlaidEnvironmentDto? Environment = null,
    string? IdempotencyKey = null,
    decimal? Amount = null,
    string? Currency = null,
    /// <summary>
    /// Plaid transfer type sent, or refused: <c>debit</c> pulls money from the external account,
    /// <c>credit</c> pays into it. Null on records retained before the direction was recorded.
    /// </summary>
    string? Direction = null,
    /// <summary>Plaid's own transfer status when last read; <c>Unknown</c> when Meridian does not recognise it.</summary>
    PlaidTransferProviderStatusDto? ProviderStatus = null,
    /// <summary>Plaid's status text, unmodified.</summary>
    string? ProviderStatusText = null,
    DateTimeOffset? ProviderStatusObservedAt = null,
    string? FailureCode = null,
    string? FailureReason = null,
    /// <summary>The operator finding this record rests on, when Meridian could not confirm the outcome itself.</summary>
    PlaidTransferResolutionDto? Resolution = null,
    /// <summary>
    /// SHA-256 digest of the Plaid client id the transfer was sent with, never the id itself. Another
    /// Plaid client cannot say whether the transfer exists. Null on records retained before it was kept.
    /// </summary>
    string? ClientIdDigest = null);

/// <summary>
/// Values Meridian derives for a transfer authorization rather than taking from the operator:
/// the account holder's legal name (from Plaid identity data on the linked account) and the
/// idempotency key (derived from the Meridian payment id).
/// </summary>
public sealed record PlaidTransferAuthorizationContext(string LegalName, string IdempotencyKey);

/// <summary>
/// Defines Plaid API operations for linking institutions, retrieving account data, and transfers.
/// </summary>
public interface IPlaidClient
{
    Task<PlaidLinkTokenResponse> CreateLinkTokenAsync(
        PlaidClientCredentials credentials,
        PlaidLinkTokenRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Creates a Link token that renews the item behind <paramref name="accessToken"/>. With
    /// <paramref name="selectAccounts"/>, the user can share an account again after withdrawing it.
    /// </summary>
    Task<PlaidLinkTokenResponse> CreateUpdateLinkTokenAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidLinkTokenRequest request,
        bool selectAccounts,
        CancellationToken ct = default);

    /// <summary>Reads the item's access state. Throws when the answer is about a different item.</summary>
    Task<PlaidItemAccessState> GetItemAccessAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default);

    /// <summary>The accounts the bank still shares for the item. Reads no balances.</summary>
    Task<IReadOnlyList<string>> GetSharedAccountIdsAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default);

    Task<PlaidInstitutionSearchResult> SearchInstitutionsAsync(
        PlaidClientCredentials credentials,
        string query,
        IReadOnlyList<PlaidProductDto>? products = null,
        IReadOnlyList<string>? countryCodes = null,
        CancellationToken ct = default);

    Task<(string ItemId, string AccessToken, string? RequestId)> ExchangePublicTokenAsync(
        PlaidClientCredentials credentials,
        string publicToken,
        CancellationToken ct = default);

    Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default);

    /// <summary>Reads balances for a specific linked item. The HTTP adapter verifies the response item.</summary>
    Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesForItemAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default) => GetBalancesAsync(credentials, accessToken, ct);

    Task<PlaidTransactionsSyncResult> SyncTransactionsAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string? cursor,
        CancellationToken ct = default);

    Task<PlaidInvestmentsSnapshot> GetInvestmentsAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default);

    Task<IReadOnlyList<PlaidIdentitySnapshot>> GetIdentityAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default);

    Task<(string AuthorizationId, bool Approved, string? DecisionRationale)> AuthorizeTransferAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidTransferRequest request,
        PlaidTransferAuthorizationContext context,
        CancellationToken ct = default);

    Task<(string TransferId, string Status)> CreateTransferAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidTransferRequest request,
        string authorizationId,
        CancellationToken ct = default);

    /// <summary>Reads one transfer by id. A client that cannot read transfers refuses.</summary>
    Task<PlaidTransferObservation> GetTransferAsync(
        PlaidClientCredentials credentials,
        string transferId,
        CancellationToken ct = default)
        => throw new NotSupportedException("This Plaid client cannot read transfers.");

    /// <summary>
    /// Reads the transfer created from one authorization, when its own id was never received. Throws
    /// <see cref="PlaidTransferNotFoundException"/> only when Plaid says that it holds no such transfer.
    /// </summary>
    Task<PlaidTransferObservation> GetTransferByAuthorizationAsync(
        PlaidClientCredentials credentials,
        string authorizationId,
        CancellationToken ct = default)
        => throw new NotSupportedException("This Plaid client cannot read transfers.");
}

/// <summary>
/// Retains Plaid items, accounts, sync cursors, status, and webhook processing state.
/// </summary>
public interface IPlaidConnectionRepository
{
    /// <summary>Persist a non-secret recovery marker before a one-use exchange leaves the host.</summary>
    Task<Guid> BeginLinkAttemptAsync(string tenantId, string companyId, string connectionId, CancellationToken ct);

    /// <summary>Atomically replace the in-flight marker with an inactive item and its unmapped accounts.</summary>
    Task RetainExchangedItemAsync(Guid attemptId, PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct);

    Task<IReadOnlyList<PlaidItemDto>> ListItemsAsync(CancellationToken ct = default);

    Task<PlaidItemDto?> GetItemAsync(string itemId, CancellationToken ct = default);

    Task<IReadOnlyList<PlaidAccountDto>> ListAccountsAsync(string? itemId = null, CancellationToken ct = default);

    Task UpsertItemAsync(PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default);

    /// <summary>Serialize sync and relink operations for the same item across workers sharing this data root.</summary>
    Task<IAsyncDisposable> AcquireItemSyncLeaseAsync(string itemId, CancellationToken ct = default);

    Task<PlaidTransactionSyncWindow?> GetPendingTransactionsAsync(string itemId, CancellationToken ct = default);

    Task StageTransactionsAsync(string itemId, string? expectedCursor, PlaidTransactionSyncWindow window, CancellationToken ct = default);

    Task BeginTransactionSyncAsync(string itemId, string? expectedCursor, CancellationToken ct = default);

    /// <summary>Publish the completed update only if the stored starting cursor still matches.</summary>
    Task CommitTransactionSyncAsync(string itemId, string? expectedCursor, string? nextCursor, DateTimeOffset syncedAt, CancellationToken ct = default);

    Task TouchLastSyncAsync(string itemId, DateTimeOffset syncedAt, CancellationToken ct = default);

    Task UpdateAccountsAsync(string itemId, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default);

    /// <summary>Retains the consent end the bank stated for the item. Relinking or renewing the item replaces it.</summary>
    Task UpdateConsentExpiryAsync(string itemId, DateTimeOffset expiresAt, CancellationToken ct = default);

    /// <summary>
    /// Marks the item linked with the consent end Plaid now states, or none. Its accounts, owner, link
    /// time and transaction checkpoint stay as they were.
    /// </summary>
    Task RestoreItemAccessAsync(string itemId, DateTimeOffset? consentExpiresAt, CancellationToken ct = default);

    Task UpdateTransactionsCursorAsync(string itemId, string? cursor, DateTimeOffset syncedAt, CancellationToken ct = default);

    Task UpdateItemStatusAsync(
        string itemId,
        PlaidItemStatusDto status,
        string? webhookType,
        string? webhookCode,
        string? error,
        CancellationToken ct = default);

    Task<bool> TryAppendWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default);

    Task RecordTransferAsync(PlaidTransferResult result, CancellationToken ct = default);

    /// <summary>Returns every retained transfer record for a Meridian payment, oldest first.</summary>
    Task<IReadOnlyList<PlaidTransferResult>> GetTransfersForPaymentAsync(Guid pendingPaymentId, CancellationToken ct = default);

    /// <summary>
    /// Atomically records the write-ahead <see cref="PlaidTransferStatusDto.Authorized"/> record for a
    /// payment, returning false (and writing nothing) when the payment already reached Plaid and no
    /// operator has confirmed that the transfer was never created.
    /// </summary>
    Task<bool> TryBeginTransferAsync(PlaidTransferResult authorized, CancellationToken ct = default);

    /// <summary>
    /// Appends the record <paramref name="next"/> derives from the payment's retained records, oldest
    /// first, while no other worker can append. Returns null and writes nothing when it derives none.
    /// </summary>
    Task<PlaidTransferResult?> AppendTransferAsync(
        Guid pendingPaymentId,
        Func<IReadOnlyList<PlaidTransferResult>, PlaidTransferResult?> next,
        CancellationToken ct = default);

    /// <summary>Retains that Plaid announced transfer changes. Returns false for a repeated delivery.</summary>
    Task<bool> TryAppendTransferWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default);

    /// <summary>When Plaid last announced transfer changes, for any transfer; null when it never has.</summary>
    Task<DateTimeOffset?> GetLastTransferWebhookAtAsync(CancellationToken ct = default);
}

/// <summary>
/// Coordinates Plaid connection setup, account ingestion, synchronization, and webhook recording.
/// </summary>
public interface IPlaidIngestionService
{
    Task<PlaidLinkTokenResponse> CreateLinkTokenAsync(PlaidLinkTokenRequest request, CancellationToken ct = default);

    Task<PlaidInstitutionSearchResult> SearchInstitutionsAsync(
        string query,
        IReadOnlyList<PlaidProductDto>? products = null,
        IReadOnlyList<string>? countryCodes = null,
        string? connectionId = null,
        CancellationToken ct = default);

    Task<PlaidPublicTokenExchangeResult> ExchangePublicTokenAsync(PlaidPublicTokenExchangeRequest request, CancellationToken ct = default);

    Task<PlaidItemDto> ApproveMappingAsync(string itemId, CancellationToken ct = default);

    Task<IReadOnlyList<PlaidItemDto>> ListItemsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PlaidAccountDto>> ListAccountsAsync(string? itemId = null, CancellationToken ct = default);

    Task<PlaidSyncResult> SyncItemAsync(PlaidSyncRequest request, CancellationToken ct = default);

    /// <summary>
    /// Asks Plaid whether the item's access works again and, only if it does, retains that. Used after
    /// Link closes in update mode, and when consent was renewed at the bank. <paramref name="publicToken"/>
    /// proves a finished sign-in where the item's state alone cannot.
    /// </summary>
    Task<PlaidItemDto> RestoreItemAccessAsync(string itemId, string? publicToken = null, CancellationToken ct = default);

    Task<PlaidWebhookEventDto> RecordWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default);
}

/// <summary>
/// Creates sandbox Plaid transfers from explicit transfer requests and follows what became of them.
/// </summary>
/// <remarks>
/// A payment that does not record the caller's own tenant and company is reported exactly like a missing
/// payment, also when it records none. Leaving <c>caller</c> out therefore refuses every bound payment and
/// is only right in a deployment without tenants.
/// </remarks>
public interface IPlaidTransferService
{
    /// <summary>Throws <see cref="KeyNotFoundException"/> when the caller has no such payment.</summary>
    Task<PlaidTransferResult> CreateSandboxTransferAsync(
        PlaidTransferRequest request,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default);

    /// <summary>The retained transfer state for a payment, or null when no transfer was attempted.</summary>
    Task<PlaidTransferLifecycleDto?> GetTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default);

    /// <summary>Reads the transfer from Plaid and retains the status it reports. Never submits anything.</summary>
    Task<PlaidTransferLifecycleDto?> RefreshTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default);

    /// <summary>
    /// Retains an operator's finding about a transfer whose outcome Meridian could not confirm. Plaid is
    /// asked first: a finding it contradicts is refused, and a payment is released only on its clear answer.
    /// </summary>
    Task<PlaidTransferLifecycleDto?> ResolveTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferResolutionRequest request,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default);
}
