namespace Meridian.Contracts.Plaid;

/// <summary>Consumers with a durable review queue can retain invalid rows without losing their page position.</summary>
public interface IPlaidFinancialRead
{
    Task<PlaidTransactionsSyncResult> ReadForReviewAsync(PlaidClientCredentials credentials, string accessToken,
        string? cursor, CancellationToken ct);
}

public enum PlaidFailureKind { PaginationMutation, ConsentRequired, RateLimited, Transient, Rejected }

/// <summary>A bounded category only. Provider messages and response bodies can contain sensitive data.</summary>
public sealed class PlaidProviderException(PlaidFailureKind kind, TimeSpan? retryAfter = null)
    : HttpRequestException($"Plaid retrieval failed ({kind}).")
{
    public PlaidFailureKind Kind => kind;
    public TimeSpan? RetryAfter => retryAfter;
    /// <summary>The whole item needs a new sign-in or new consent, not only the product that was read.</summary>
    public bool ItemAccessLost { get; init; }
}
