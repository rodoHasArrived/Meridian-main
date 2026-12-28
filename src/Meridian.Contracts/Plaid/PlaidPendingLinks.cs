namespace Meridian.Contracts.Plaid;

/// <summary>An exchange that started but did not yield an item Meridian can identify.</summary>
public sealed record PlaidUnresolvedExchange(Guid AttemptId, string ConnectionId, DateTimeOffset StartedAt);

public sealed record PlaidPendingAccount(string AccountId, string Name, string? Mask, string? Type,
    Guid? TargetId, string? TargetName);

public sealed record PlaidPendingLink(string ItemId, string ConnectionId, string Institution, string Status,
    DateTimeOffset LinkedAt, IReadOnlyList<PlaidPendingAccount> Accounts, bool CanApprove, bool CanRecover, bool CanRemove, string? MappingVersion);

public sealed record PlaidPendingLinks(IReadOnlyList<PlaidPendingLink> Items, IReadOnlyList<PlaidUnresolvedExchange> Attempts);

public sealed record PlaidPendingRemovalRequest(string ConfirmItemId, DateTimeOffset LinkedAt);

public sealed record PlaidPendingActionResult(string ItemId, string Status);

/// <summary>Available only on a host with durable, scoped links.</summary>
public interface IPlaidPendingLinkService
{
    Task<PlaidItemDto> ApproveReviewedMappingAsync(string itemId, string? mappingVersion, CancellationToken ct);
    Task<PlaidPendingLinks> ListPendingAsync(CancellationToken ct);
    Task<PlaidPendingActionResult> RecoverPendingAsync(string itemId, CancellationToken ct);
    Task<PlaidPendingActionResult> RemovePendingAsync(string itemId, PlaidPendingRemovalRequest confirmation, CancellationToken ct);
}

public sealed record PlaidDepositVerification(bool Matches, DateTimeOffset? ConsentExpiresAt);

/// <summary>Confirm the shared identifiers and account types directly before authorizing bank reads.</summary>
public interface IPlaidBankAccountVerifier
{
    Task<PlaidDepositVerification> VerifyDepositsAsync(PlaidClientCredentials credentials, string accessToken,
        string itemId, IReadOnlySet<string> accountIds, CancellationToken ct);
}

/// <summary>Single-dispatch revocation, kept separate from the read client.</summary>
public interface IPlaidItemRemovalClient
{
    Task<string> RemoveItemAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct);
}

/// <summary>Independent removal evidence supplied by the host administrator, never the requesting browser.</summary>
public sealed record PlaidConfirmedRemoval(string TenantId, string CompanyId, string ConnectionId, string ItemId,
    DateTimeOffset LinkedAt, string ProviderReceipt, string VerifiedBy, DateTimeOffset VerifiedAt);

public interface IPlaidPendingLinkRepository
{
    Task<IReadOnlyList<PlaidUnresolvedExchange>> UnresolvedAsync(string tenant, string company,
        IReadOnlySet<string> connections, CancellationToken ct);
    Task BeginRemovalAsync(PlaidItemDto item, string actor, CancellationToken ct);
    Task RecordRemovalAsync(PlaidItemDto item, string requestId, CancellationToken ct);
    Task ConfirmPriorRemovalAsync(PlaidItemDto item, PlaidConfirmedRemoval confirmation, string actor, CancellationToken ct);
    Task CompleteRemovalAsync(PlaidItemDto item, CancellationToken ct);
    Task RestorePendingAsync(PlaidItemDto item, DateTimeOffset? consentExpiresAt, CancellationToken ct);
}
