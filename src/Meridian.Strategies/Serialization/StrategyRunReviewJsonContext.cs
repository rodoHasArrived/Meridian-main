using System.Text.Json.Serialization;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained run reviews.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StoredStrategyRunReview))]
internal sealed partial class StrategyRunReviewJsonContext : JsonSerializerContext
{
}
