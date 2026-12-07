using System.Text.Json.Serialization;

namespace Meridian.Storage.Lifecycle;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(MarketDataPreservationHoldRegister))]
[JsonSerializable(typeof(MarketDataPreservationHold[]))]
[JsonSerializable(typeof(MarketDataDispositionReceipt))]
internal partial class MarketDataLifecycleJsonContext : JsonSerializerContext;
