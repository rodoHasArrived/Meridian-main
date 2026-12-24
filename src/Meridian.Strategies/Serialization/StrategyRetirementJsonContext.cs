using System.Text.Json.Serialization;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained retirement post-mortems.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StrategyRunPostMortem))]
internal sealed partial class StrategyRetirementJsonContext : JsonSerializerContext
{
}
