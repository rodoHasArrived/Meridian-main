using System.Text.Json.Serialization;

namespace Meridian.Storage.Lifecycle;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(MarketDataPreservationHoldRegister))]
[JsonSerializable(typeof(MarketDataPreservationHold[]))]
[JsonSerializable(typeof(MarketDataDispositionReceipt))]
[JsonSerializable(typeof(MarketDataTierTransitionReceipt))]
[JsonSerializable(typeof(MarketDataArchiveRetrievalReceipt))]
internal partial class MarketDataLifecycleJsonContext : JsonSerializerContext;
