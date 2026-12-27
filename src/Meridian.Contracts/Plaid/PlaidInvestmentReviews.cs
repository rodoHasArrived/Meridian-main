using System.Text.Json.Serialization;

namespace Meridian.Contracts.Plaid;

/// <summary>A quantity and optional reported mark. A price date is not an as-of date for the position.</summary>
public sealed record InvestmentHoldingObservation(string SecurityId, string? Symbol, string? Name,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    string? Currency,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? MarketValue,
    DateOnly? PriceDate, string? Isin, string? Cusip);

public sealed record PlaidHoldingRead(string ItemId, string PlaidAccountId, string RequestId,
    DateTimeOffset ReadAt, DateTimeOffset? ConsentExpiresAt, IReadOnlyList<InvestmentHoldingObservation> Holdings);

public interface IPlaidHoldingReader
{
    Task<PlaidHoldingRead> ReadHoldingsAsync(PlaidClientCredentials credentials, string accessToken,
        string itemId, string accountId, CancellationToken ct);
}

/// <summary>One retained observation for comparison. The credential and raw provider payload are excluded.</summary>
public sealed record PlaidInvestmentCapture(string BindingKey, Guid FundAccountId, Guid EntityId,
    DateTimeOffset ApprovedAt, string ApprovedBy, PlaidHoldingRead Source);

public interface IPlaidInvestmentRepository
{
    Task<PlaidInvestmentCapture?> GetInvestmentCaptureAsync(string itemId, CancellationToken ct);
    Task SaveInvestmentCaptureAsync(PlaidItemDto prior, PlaidInvestmentCapture capture, CancellationToken ct);
    Task ForgetInvestmentCaptureAsync(PlaidItemDto prior, string connectionAccountId, CancellationToken ct);
}

public sealed record InvestmentComparisonRow(string Classification, InvestmentHoldingObservation? Plaid,
    string? BrokerSymbol, string? BrokerQuantity, string? BrokerCurrency, string? BrokerSecurityId);

public sealed record PlaidInvestmentReview(string ItemId, string ConnectionId, string Institution, string PlaidAccountId,
    Guid FundAccountId, string AccountName, string Version, bool CanRead, bool HasCapture,
    DateTimeOffset? ConsentExpiresAt, DateTimeOffset? ReadAt, string? RequestId, string? Broker,
    DateTimeOffset? BrokerReadAt, string BrokerStatus, IReadOnlyList<InvestmentComparisonRow> Rows);

public sealed record PlaidInvestmentAction(string Version, bool Confirm);
