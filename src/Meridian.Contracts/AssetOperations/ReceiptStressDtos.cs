using System.Text.Json.Serialization;

namespace Meridian.Contracts.AssetOperations;

/// <summary>Read-only, as recorded. No new forecast, transfer instruction or certification.</summary>
public sealed record ReceiptStressDto(
    string Method, string SnapshotId, AccountCashForecastScopeDto Scope,
    DateTimeOffset RecordedAtUtc, DateOnly Through, IReadOnlyList<CurrencyReceiptStressDto> Currencies);

[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record CurrencyReceiptStressDto(
    string Currency, decimal Reserve, PortfolioCashLiquidityDto Baseline,
    PortfolioCashLiquidityDto Joint, decimal JointIncrease, bool JointOnlyIncrease,
    decimal BaselineAtJointMinimum, decimal WithheldAtJointMinimum,
    IReadOnlyList<ReceiptDeferralDto> Receipts);

[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record ReceiptDeferralDto(
    string ExpectedFlowId, string VersionId, DateOnly ReceiptDate, decimal Amount,
    PortfolioCashLiquidityDto Deferred, decimal Increase);
